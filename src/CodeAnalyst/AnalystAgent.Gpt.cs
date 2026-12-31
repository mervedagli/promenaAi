using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;

namespace CodeAnalyst;

/// <summary>
/// GPT karşılaştırma modu: Claude ile aynı ajan akışı (başlangıç paketi, araçlar, ek kanıt paketi, doğrulama),
/// ama model çağrısı Microsoft Foundry'deki OpenAI Responses API'sine gider. SDK eklenmeden düz HTTP ile çalışır.
/// Konuşma durumsuz tutulur (store = false): her istekte konuşmanın tamamı gönderilir, düşünme (reasoning)
/// öğeleri şifreli içerikleriyle geri verilir. Ortak önek OpenAI'ın otomatik önbelleğinden okunur.
/// </summary>
public sealed partial class AnalystAgent
{
    private static readonly TokenCredential AzureCredential = new DefaultAzureCredential();
    private static readonly string[] AzureScopes = ["https://cognitiveservices.azure.com/.default"];
    private static readonly Lazy<JsonArray> GptTools = new(BuildGptTools);

    /// <summary>Responses API konuşması: "input" öğeleri ve ortak önek için önbellek anahtarı.</summary>
    private sealed class GptConversation
    {
        public JsonArray Input { get; } = [];
        public string CacheKey { get; }

        /// <summary>
        /// Cevap metninin uzunluğu (Responses API "text.verbosity": low / medium / high). null: gönderilmez, model
        /// varsayılanı (medium) kullanılır. Kısa cevapta "low", Detaylı seçiminde "high".
        /// </summary>
        public string? Verbosity { get; init; }

        public GptConversation(string shared, string question, AnalysisScope scope)
        {
            // Ortak kısım (kapsam + başlangıç paketi) önde, soru arkada: önek önbelleği sorular arasında tutar.
            var content = new JsonArray();
            if (!string.IsNullOrEmpty(shared)) content.Add(InputText(shared));
            content.Add(InputText("## Soru\n" + question));
            Input.Add(new JsonObject { ["role"] = "user", ["content"] = content });
            CacheKey = PromptCacheKey(scope);
        }

        public void AddUserText(string text) =>
            Input.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(InputText(text)) });

        private static JsonObject InputText(string text) => new() { ["type"] = "input_text", ["text"] = text };
    }

    /// <summary>
    /// prompt_cache_key en fazla 64 karakter olabilir. Kısa anahtar okunur haliyle kalır; uzunsa (ör. üç konu seçilince)
    /// aynı seçim için hep aynı olan kısa bir özetle değiştirilir, böylece önbellek yine tutar.
    /// </summary>
    internal static string PromptCacheKey(AnalysisScope scope)
    {
        var key = "promena-" + (scope.Scope?.Id ?? "genel") + "-" + scope.TopicKey;
        if (key.Length <= 64) return key;
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
        return "promena-" + hash;
    }

    private async Task<LoopResult> RunGptLoopAsync(
        string systemPrompt, GptConversation conv, AnalysisScope scope, int maxTurns, AnswerModeOptions mode,
        Func<AgentEvent, Task> emit, CancellationToken ct, UsageTotals usage, StringBuilder? seen)
    {
        // Claude döngüsüyle aynı kural: araç hakkı bitince araç çalıştırılmaz, modele "cevabı yaz" denir ve bir tur daha verilir.
        for (var turn = 0; turn <= maxTurns + 1; turn++)
        {
            ct.ThrowIfCancellationRequested();
            var overLimit = turn >= maxTurns;

            var body = new JsonObject
            {
                ["model"] = string.IsNullOrWhiteSpace(mode.Deployment) ? openAi.Deployment : mode.Deployment,
                ["instructions"] = systemPrompt,
                ["input"] = conv.Input.DeepClone(),
                ["tools"] = GptTools.Value.DeepClone(),
                ["tool_choice"] = "auto",
                ["parallel_tool_calls"] = true,
                ["reasoning"] = new JsonObject { ["effort"] = GptEffort(mode.Effort) },
                ["max_output_tokens"] = 64000,
                ["store"] = false,
                ["include"] = new JsonArray("reasoning.encrypted_content"),
                ["prompt_cache_key"] = conv.CacheKey,
            };
            if (conv.Verbosity != null && !_verbosityUnsupported)
                body["text"] = new JsonObject { ["verbosity"] = conv.Verbosity };

            var timer = System.Diagnostics.Stopwatch.StartNew();
            var response = await PostGptAsync(body, ct);
            usage.ModelSeconds += timer.Elapsed.TotalSeconds;

            var u = response["usage"];
            usage.AddOpenAi(
                u?["input_tokens"]?.GetValue<long>() ?? 0,
                u?["input_tokens_details"]?["cached_tokens"]?.GetValue<long>() ?? 0,
                u?["output_tokens"]?.GetValue<long>() ?? 0);

            var status = response["status"]?.GetValue<string>();
            if (status == "failed")
                return new LoopResult(false, "GPT isteği başarısız oldu: " + (response["error"]?["message"]?.GetValue<string>() ?? "bilinmeyen hata"));

            var output = response["output"] as JsonArray ?? [];
            var answer = new StringBuilder();
            var calls = new List<(string CallId, string Name, string Arguments)>();
            foreach (var item in output)
            {
                if (item is not JsonObject obj) continue;
                // Modelin ürettiği her öğe (düşünme, mesaj, araç çağrısı) aynen konuşmaya eklenir.
                conv.Input.Add(obj.DeepClone());
                switch (obj["type"]?.GetValue<string>())
                {
                    case "message":
                        foreach (var part in obj["content"] as JsonArray ?? [])
                        {
                            var type = part?["type"]?.GetValue<string>();
                            if (type == "output_text") answer.Append(part!["text"]?.GetValue<string>());
                            else if (type == "refusal")
                                return new LoopResult(false, "Model bu soruyu yanıtlamayı reddetti. Soruyu farklı bir şekilde sormayı deneyin.");
                        }
                        break;
                    case "function_call":
                        calls.Add((obj["call_id"]!.GetValue<string>(), obj["name"]!.GetValue<string>(),
                            obj["arguments"]?.GetValue<string>() ?? "{}"));
                        break;
                }
            }

            if (calls.Count == 0)
            {
                if (status == "incomplete")
                    answer.Append("\n\n> ⚠️ Cevap uzunluk sınırına takıldı ve yarıda kesilmiş olabilir.");
                return new LoopResult(true, answer.ToString());
            }

            if (turn == maxTurns + 1)
                break;   // ek turda da araç istedi: başarısız say

            foreach (var (callId, name, arguments) in calls)
            {
                string result;
                if (overLimit)
                {
                    result = "HATA: Araç kullanma hakkın doldu; bu çağrı çalıştırılmadı. Araç çağırma. " +
                             "Elindeki bilgilerle SON cevabı şimdi eksiksiz yaz; doğrulayamadığın iddiaları cevaba yazma " +
                             "(gerekirse Teknik dayanaklar'da tek satırla belirt).";
                }
                else
                {
                    Dictionary<string, JsonElement> input;
                    try
                    {
                        input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments) ?? [];
                    }
                    catch (JsonException)
                    {
                        input = [];
                    }
                    await emit(new AgentEvent("step", DescribeToolCall(name, input)));
                    result = input.Count == 0 && arguments.Trim() is not ("{}" or "")
                        ? "HATA: Araç parametreleri geçerli JSON değil."
                        : RunTool(name, input, scope, usage, seen).Result;
                }
                conv.Input.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = callId, ["output"] = result });
            }

            if (turn + 1 == maxTurns)
                conv.AddUserText("Araç kullanma hakkın doldu. Daha fazla dosya okuyamazsın. Elindeki bilgilerle şimdi SON cevabı " +
                                 "tam olarak yaz; doğrulayamadığın iddiaları cevaba yazma (gerekirse Teknik dayanaklar'da tek satırla belirt).");
        }

        return new LoopResult(false,
            $"İnceleme {maxTurns} adımda tamamlanamadı. Soruyu daha dar bir kapsamla sormayı deneyin.");
    }

    /// <summary>İsteği gönderir; 429 ve 5xx hatalarında birkaç kez bekleyip yeniden dener.</summary>
    /// <summary>
    /// Dağıtım "text.verbosity" parametresini desteklemiyorsa (400) bir kez işaretlenir; sonraki isteklerde gönderilmez.
    /// Kısa cevap talimatı soru metninde olduğu için cevap yine kısalır, yalnızca parametrenin ek etkisi kaybolur.
    /// </summary>
    private static volatile bool _verbosityUnsupported;

    private async Task<JsonObject> PostGptAsync(JsonObject body, CancellationToken ct)
    {
        var http = httpFactory.CreateClient("openai");
        var payload = body.ToJsonString();
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, openAi.ResponsesUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(openAi.ApiKey))
                request.Headers.Add("api-key", openAi.ApiKey);
            else
            {
                var token = await AzureCredential.GetTokenAsync(new TokenRequestContext(AzureScopes), ct);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            }

            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
                return JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException("GPT cevabı okunamadı.");

            if (response.StatusCode == HttpStatusCode.BadRequest && body.ContainsKey("text")
                && text.Contains("verbosity", StringComparison.OrdinalIgnoreCase))
            {
                _verbosityUnsupported = true;
                logger.LogWarning("GPT dağıtımı text.verbosity parametresini desteklemiyor; parametre gönderilmeden tekrar deneniyor. {Body}",
                    text.Length > 500 ? text[..500] : text);
                body.Remove("text");
                payload = body.ToJsonString();
                continue;
            }

            var retryable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            if (!retryable || attempt >= 4)
            {
                logger.LogError("GPT isteği başarısız: {Status} {Body}", (int)response.StatusCode, text.Length > 2000 ? text[..2000] : text);
                throw new HttpRequestException($"GPT isteği başarısız ({(int)response.StatusCode}): {ExtractError(text)}", null, response.StatusCode);
            }

            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * attempt);
            logger.LogWarning("GPT isteği {Status} döndü; {Seconds} sn sonra yeniden denenecek ({Attempt}/3)",
                (int)response.StatusCode, wait.TotalSeconds, attempt);
            await Task.Delay(wait, ct);
        }
    }

    private static string ExtractError(string text)
    {
        try { return JsonNode.Parse(text)?["error"]?["message"]?.GetValue<string>() ?? text; }
        catch (JsonException) { return text.Length > 500 ? text[..500] : text; }
    }

    private static string GptEffort(string? effort) => effort?.Trim().ToLowerInvariant() switch
    {
        "low" => "low",
        "medium" => "medium",
        _ => "high",   // xhigh / max için GPT'de "high"
    };

    /// <summary>Claude araç tanımlarını (ad, açıklama, giriş şeması) Responses API "function" araçlarına çevirir.</summary>
    private static JsonArray BuildGptTools()
    {
        var result = new JsonArray();
        foreach (var tool in ToolDefinitions)
        {
            var node = JsonSerializer.SerializeToNode(tool) as JsonObject
                ?? throw new InvalidOperationException("Araç tanımı okunamadı.");
            var schema = (node["input_schema"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
            schema["type"] = "object";
            result.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = node["name"]?.DeepClone(),
                ["description"] = node["description"]?.DeepClone(),
                ["parameters"] = schema,
            });
        }
        return result;
    }
}
