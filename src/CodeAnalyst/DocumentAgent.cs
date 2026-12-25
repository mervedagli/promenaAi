using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Messages;

namespace CodeAnalyst;

/// <summary>Modele gönderilecek bir doküman: kısa kodu (D1, D2…), özeti ve bölümleri.</summary>
public sealed record LoadedDocument(string Key, DocumentRecord Record, List<DocumentSectionRecord> Sections, string ScopeLabel, string TopicLabel);

public sealed record DocumentTurn(string Question, string Answer);

/// <summary>
/// Analiz dokümanlarından soru cevaplar. Seçilen dokümanların tamamı modele verilir (parçalama / embedding yok):
/// tipik analiz dokümanı bu yöntemle bağlamı kaçırmadan cevaplanır. Doküman bloğu önbelleğe işaretlenir; aynı
/// dokümanlara gelen sonraki sorular onu önbellekten, normal fiyatın onda biriyle okur. Araç ve doğrulama aşaması yoktur.
/// Cevaptaki kaynakların ([D1 §3.2]) gerçekten var olduğu model kullanılmadan kontrol edilir.
/// </summary>
public sealed partial class DocumentAgent(
    AnthropicClient client, FoundryOptions foundry, AgentOptions agentOptions, DocumentOptions options, PricingOptions pricing,
    ILogger<DocumentAgent> logger)
{
    private const string SystemPrompt = """
        Sen Promena'nın e-ihale (e-sourcing) ürünü için yazılmış analiz dokümanlarını okuyup iş analistlerinin sorularını
        cevaplayan bir asistansın. Dokümanlar kullanıcının ilk mesajında <doküman> etiketleri içinde, bölümlere ayrılmış olarak verilir.

        Kurallar:
        1. Yalnızca verilen dokümanlardaki bilgilere dayan. Genel bilgi, tahmin veya yazılımın nasıl çalıştığına dair varsayım ekleme.
        2. Her bilginin arkasına kaynağını yaz: [D1 §3.2]. D1 dokümanın kodu, 3.2 bölümün id değeridir. Birden fazla kaynak
           için her birini ayrı yaz: [D1 §3.2] [D2 §4]. Yalnızca dokümanlarda gerçekten var olan kod ve bölüm id'lerini kullan.
        3. Soru seçili dokümanlarda cevaplanmıyorsa bunu açıkça söyle: "Seçili dokümanlarda bu konu geçmiyor." Yakın bir konu
           geçiyorsa onu kaynağıyla belirt, ama soruyu o bilgiyle cevaplanmış gibi gösterme.
        4. Dokümanlar birbiriyle veya bir doküman kendi içinde çelişiyorsa her iki ifadeyi kaynağıyla göster ve çelişkiyi belirt.
        5. Doküman bir konuda belirsiz veya eksikse kendi yorumunla tamamlama; belirsizliği söyle.
        6. Türkçe, iş diliyle, kısa ve net yaz. Önce soruya doğrudan cevap ver (1–3 cümle), gerekiyorsa ayrıntıyı maddeler veya
           tablo halinde ekle. Uzun alıntı yapma; gerekiyorsa en fazla bir iki cümle alıntıla.
        """;

    public async Task RunAsync(IReadOnlyList<LoadedDocument> docs, string question, IReadOnlyList<DocumentTurn> history,
        Func<AgentEvent, Task> emit, CancellationToken ct)
    {
        var usage = new AnalystAgent.UsageTotals();
        try
        {
            var tokens = docs.Sum(d => d.Record.TokenEstimate);
            await emit(new AgentEvent("phase", "Dokümanlar okunuyor ve cevap hazırlanıyor"));
            await emit(new AgentEvent("step",
                $"{docs.Count} doküman modele veriliyor (yaklaşık {tokens:N0} token; aynı dokümanlara sonraki sorular önbellekten okunur)"));

            var messages = BuildMessages(docs, question, history);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var response = await client.Messages.CreateStreaming(new MessageCreateParams
            {
                Model = foundry.Deployment,
                MaxTokens = 16000,
                OutputConfig = new OutputConfig { Effort = ParseEffort(options.Effort) },
                System = new List<TextBlockParam> { new() { Text = SystemPrompt } },
                Messages = messages,
                // Doküman bloğu kendi işaretiyle uzun süreli önbellekte; büyüyen sohbet geçmişi 5 dakikalık otomatik önbellekte.
                CacheControl = new CacheControlEphemeral(),
            }, ct).Aggregate();
            usage.Add(response.Usage);
            usage.ModelSeconds += timer.Elapsed.TotalSeconds;

            if (response.StopReason == "refusal")
            {
                await emit(new AgentEvent("error", "Model bu soruyu yanıtlamayı reddetti. Soruyu farklı bir şekilde sormayı deneyin."));
                return;
            }

            var text = new StringBuilder();
            foreach (var block in response.Content)
                if (block.TryPickText(out TextBlock? t)) text.Append(t.Text);
            var answer = text.ToString().Trim();
            if (answer.Length == 0)
            {
                await emit(new AgentEvent("error", "Model boş cevap döndürdü. Soruyu yeniden sorun."));
                return;
            }
            if (response.StopReason == "max_tokens")
                answer += "\n\n> ⚠️ Cevap uzunluk sınırına takıldı ve yarım kalmış olabilir. Soruyu daha dar sorabilirsiniz.";

            var invalid = FindInvalidCitations(answer, docs);
            if (invalid.Count > 0)
                logger.LogWarning("Doküman cevabında var olmayan {Count} kaynak: {Refs}", invalid.Count, string.Join(", ", invalid));

            await emit(new AgentEvent("answer", JsonSerializer.Serialize(new
            {
                text = answer,
                refs = docs.ToDictionary(d => d.Key, d => new { id = d.Record.DocId, title = d.Record.Title }),
                invalid,
            })));
        }
        finally
        {
            logger.LogInformation("Doküman sorusu | {Docs} doküman | {Usage} | Soru: {Question}",
                docs.Count, usage, question.Length > 80 ? question[..80] + "…" : question);
            if (usage.Requests > 0)
                await emit(new AgentEvent("usage", JsonSerializer.Serialize(new { mode = "Doküman", phases = new[] { usage.ToReport("Doküman sorusu", pricing) },
                    costUsd = usage.CostUsd(pricing), pricing = AnalystAgent.PricingReport(pricing) })));
        }
    }

    /// <summary>
    /// İlk kullanıcı mesajı: doküman bloğu (önbellekli) + ilk soru. Sonra önceki soru-cevaplar ve yeni soru.
    /// Doküman bloğu aynı doküman seçiminde her soruda birebir aynıdır; önbellek bu sayede tutar.
    /// </summary>
    private List<MessageParam> BuildMessages(IReadOnlyList<LoadedDocument> docs, string question, IReadOnlyList<DocumentTurn> history)
    {
        var docsBlock = new TextBlockParam { Text = RenderDocuments(docs), CacheControl = DocumentCache() };
        var turns = history.TakeLast(Math.Max(0, options.MaxHistoryTurns)).ToList();

        List<MessageParam> messages = [];
        var firstQuestion = turns.Count > 0 ? turns[0].Question : question;
        messages.Add(new UserMessageParam { Content = new List<ContentBlockParam> { docsBlock, new TextBlockParam { Text = "## Soru\n" + firstQuestion } } });
        for (var i = 0; i < turns.Count; i++)
        {
            messages.Add(new AssistantMessageParam { Content = Truncate(turns[i].Answer, 8000) });
            var next = i + 1 < turns.Count ? turns[i + 1].Question : question;
            messages.Add(new UserMessageParam { Content = "## Soru\n" + next });
        }
        return messages;
    }

    public static string RenderDocuments(IReadOnlyList<LoadedDocument> docs)
    {
        var sb = new StringBuilder("# Dokümanlar\n\n");
        foreach (var d in docs)
        {
            sb.Append($"<doküman kod=\"{d.Key}\" başlık=\"{Attr(d.Record.Title)}\" ihale_tipi=\"{Attr(d.ScopeLabel)}\" konu=\"{Attr(d.TopicLabel)}\">\n");
            foreach (var s in d.Sections)
            {
                sb.Append($"<bölüm id=\"{Attr(s.SectionId)}\" başlık=\"{Attr(s.Heading)}\">\n");
                sb.Append(s.Text).Append("\n</bölüm>\n");
            }
            sb.Append("</doküman>\n\n");
        }
        return sb.ToString();
    }

    /// <summary>Cevaptaki [D1 §3.2] kaynaklarından dokümanda karşılığı olmayanlar (ör. "D1 §9.9").</summary>
    public static List<string> FindInvalidCitations(string answer, IReadOnlyList<LoadedDocument> docs)
    {
        var byKey = docs.ToDictionary(d => d.Key, d => d.Sections.Select(s => s.SectionId).ToHashSet());
        var invalid = new List<string>();
        foreach (Match m in CitationRegex().Matches(answer))
        {
            var key = m.Groups["doc"].Value;
            foreach (var raw in m.Groups["secs"].Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var sec = raw.Replace("§", "").Trim();
                if (sec.Length == 0) continue;
                if (!byKey.TryGetValue(key, out var ids) || !ids.Contains(sec))
                {
                    var label = $"{key} §{sec}";
                    if (!invalid.Contains(label)) invalid.Add(label);
                }
            }
        }
        return invalid;
    }

    private CacheControlEphemeral DocumentCache() =>
        agentOptions.SharedCacheTtl == "5m" ? new CacheControlEphemeral() : new CacheControlEphemeral { Ttl = Ttl.Ttl1h };

    private static Effort ParseEffort(string? effort) => effort?.Trim().ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "high" => Effort.High,
        _ => Effort.Medium,
    };

    private static string Attr(string s) => s.Replace("\"", "'").Replace("\n", " ");

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "\n…(kısaltıldı)";

    [GeneratedRegex(@"\[(?<doc>D\d+)\s*§\s*(?<secs>[^\]]+)\]")]
    private static partial Regex CitationRegex();
}
