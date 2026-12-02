// Model karşılaştırma testi: aynı soruları çalışan Promena Rehberi uygulamasına farklı modlarla (ör. Dengeli = Claude,
// GPT (deneme) = GPT) birkaç kez sorar; cevapları, süreyi, istek ve token sayılarını ve tahmini maliyeti kaydeder.
// Katalog atlanır: sorular doğrudan modele gider.
//
// Kullanım (uygulama çalışırken, ayrı bir terminalde):
//   dotnet run --project src/ModelKarsilastirma -- --url http://localhost:5062 --scope aggregated
// Seçenekler:
//   --url       Uygulamanın adresi (varsayılan http://localhost:5062)
//   --scope     İhale tipi kimliği (varsayılan aggregated = İngiliz – Grup Toplamlı)
//   --topic     Konu kimliği (varsayılan yok)
//   --modes     Karşılaştırılacak modlar, virgülle (varsayılan fast,balanced,deep)
//   --repeat    Her soru her modda kaç kez sorulsun (varsayılan 2; tutarlılık için)
//   --questions Soru dosyası (varsayılan sorular.txt)
//   --out       Sonuç klasörü (varsayılan sonuclar/<tarih-saat>)
//   --email     Giriş açıksa e-posta (şifre ekrandan sorulur)
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

var opts = ParseArgs(args);
var baseUrl = opts.GetValueOrDefault("url", "http://localhost:5062").TrimEnd('/');
var scope = opts.GetValueOrDefault("scope", "aggregated");
var topic = opts.GetValueOrDefault("topic", "");
var modes = opts.GetValueOrDefault("modes", "fast,balanced,deep").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var repeat = int.Parse(opts.GetValueOrDefault("repeat", "2"), CultureInfo.InvariantCulture);
var questionsFile = opts.GetValueOrDefault("questions", Path.Combine(AppContext.BaseDirectory, "sorular.txt"));
var outDir = opts.GetValueOrDefault("out", Path.Combine("sonuclar", DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)));

var questions = File.ReadAllLines(questionsFile, Encoding.UTF8)
    .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
if (questions.Count == 0) { Console.Error.WriteLine("Soru dosyası boş: " + questionsFile); return 1; }

var cookies = new CookieContainer();
using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = new Uri(baseUrl + "/"), Timeout = TimeSpan.FromMinutes(40) };

// Giriş açıksa oturum aç.
var me = JsonNode.Parse(await http.GetStringAsync("api/me"))!;
if (me["authEnabled"]?.GetValue<bool>() == true && me["signedIn"]?.GetValue<bool>() != true)
{
    if (me["mode"]?.GetValue<string>() != "ldap")
    {
        Console.Error.WriteLine("Uygulamada Microsoft (Entra) girişi açık; bu araç yalnızca e-posta + şifre girişini destekler.");
        return 1;
    }
    var email = opts.GetValueOrDefault("email") ?? Prompt("E-posta: ");
    var password = ReadPassword("Şifre: ");
    using var login = new HttpRequestMessage(HttpMethod.Post, "auth/login")
    {
        Content = new StringContent(JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"),
    };
    login.Headers.Add("X-Requested-With", "fetch");
    login.Headers.Add("Origin", baseUrl);
    var lr = await http.SendAsync(login);
    if (!lr.IsSuccessStatusCode) { Console.Error.WriteLine("Giriş başarısız: " + await lr.Content.ReadAsStringAsync()); return 1; }
}

// Modların ekrandaki adları (ve var olup olmadıkları).
var config = JsonNode.Parse(await http.GetStringAsync("api/scopes"))!;
var modeLabels = (config["modes"] as JsonArray ?? []).ToDictionary(m => m!["id"]!.GetValue<string>(), m => m!["label"]!.GetValue<string>());
foreach (var m in modes)
    if (!modeLabels.ContainsKey(m))
    {
        Console.Error.WriteLine($"'{m}' modu uygulamada yok. Var olanlar: {string.Join(", ", modeLabels.Keys)}. " +
                                "GPT modu için appsettings.Local.json'da \"OpenAI\" bölümünü doldurun.");
        return 1;
    }

Directory.CreateDirectory(outDir);
var results = new List<RunResult>();
var total = questions.Count * modes.Length * repeat;
var n = 0;
for (var q = 0; q < questions.Count; q++)
    for (var r = 1; r <= repeat; r++)
        foreach (var mode in modes)   // modlar sırayla: zaman içindeki değişiklikler iki modu eşit etkiler
        {
            n++;
            Console.Write($"[{n}/{total}] {modeLabels[mode]} · {r}. deneme · {Short(questions[q], 60)} ... ");
            var res = await AskAsync(http, questions[q], q + 1, mode, modeLabels[mode], r, scope, topic);
            results.Add(res);
            Console.WriteLine($"{res.Outcome}, {res.Seconds:F0} sn, {res.Requests} istek, ${res.CostUsd:F2}");
            await File.WriteAllTextAsync(Path.Combine(outDir, "sonuclar.json"),
                JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }

// Özet tablo ve cevapların yan yana okunabileceği dosya.
var md = new StringBuilder();
md.AppendLine($"# Model karşılaştırması ({DateTime.Now:dd.MM.yyyy HH:mm})");
md.AppendLine($"İhale tipi: {scope}{(topic.Length > 0 ? ", konu: " + topic : "")} · her soru her modda {repeat} kez · katalog atlandı");
md.AppendLine();
md.AppendLine("| Soru | Mod | Deneme | Sonuç | Süre (sn) | İstek | Girdi | Önbellekten | Çıktı | Araç çağrısı | Araç çıktısı (≈token) | Engellenen tekrar | Maliyet ($) |");
md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|");
foreach (var x in results)
    md.AppendLine($"| {x.QuestionNo} | {x.ModeLabel} | {x.Run} | {x.Outcome} | {x.Seconds:F0} | {x.Requests} | {x.InputTokens:N0} | {x.CacheReadTokens:N0} | {x.OutputTokens:N0} | {x.ToolCalls} | {x.ToolOutputTokens:N0} | {x.RepeatedReads} | {x.CostUsd:F2} |");
md.AppendLine();
md.AppendLine("| Mod | Soru başına ortalama ($) | Ortalama süre (sn) | Ortalama istek | Doğrulanmış cevap |");
md.AppendLine("|---|---|---|---|---|");
foreach (var g in results.GroupBy(x => x.ModeLabel))
    md.AppendLine($"| {g.Key} | {g.Average(x => x.CostUsd):F2} | {g.Average(x => x.Seconds):F0} | {g.Average(x => x.Requests):F1} | {g.Count(x => x.Outcome == "doğrulandı")}/{g.Count()} |");
md.AppendLine();
md.AppendLine("Maliyet liste fiyatlarıyla tahmindir (milyon token başına): Claude Sonnet 5 girdi $2, önbellekten okuma $0,20, " +
              "önbelleğe yazma 5 dk $2,50 / 1 saat $4, çıktı $10; GPT-6.2 Sol girdi $2, önbellekten okuma $0,10, çıktı $10 " +
              "(GPT önbelleğe yazmayı ayrıca raporlamaz; ücretlendirilirse tutar biraz artar). Gerçek tutar Azure faturasından doğrulanmalı.");
md.AppendLine();
for (var q = 0; q < questions.Count; q++)
{
    md.AppendLine($"## Soru {q + 1}: {questions[q]}");
    foreach (var x in results.Where(x => x.QuestionNo == q + 1))
    {
        md.AppendLine($"### {x.ModeLabel} · {x.Run}. deneme ({x.Outcome}, {x.Seconds:F0} sn, ${x.CostUsd:F2})");
        md.AppendLine();
        md.AppendLine(x.Answer);
        md.AppendLine();
    }
}
await File.WriteAllTextAsync(Path.Combine(outDir, "cevaplar.md"), md.ToString(), Encoding.UTF8);

Console.WriteLine();
foreach (var g in results.GroupBy(x => x.ModeLabel))
    Console.WriteLine($"{g.Key,-16} soru başı ${g.Average(x => x.CostUsd):F2} · ort. {g.Average(x => x.Seconds):F0} sn · ort. {g.Average(x => x.Requests):F1} istek · doğrulanan {g.Count(x => x.Outcome == "doğrulandı")}/{g.Count()}");
Console.WriteLine($"\nSonuçlar: {Path.GetFullPath(outDir)} (sonuclar.json, cevaplar.md)");
return 0;

static async Task<RunResult> AskAsync(HttpClient http, string question, int no, string mode, string label, int run, string scope, string topic)
{
    var started = DateTime.UtcNow;
    var body = JsonSerializer.Serialize(new { question, scopeId = scope, topicId = topic.Length > 0 ? topic : null, mode });
    using var request = new HttpRequestMessage(HttpMethod.Post, "api/ask") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    string? answer = null, outcome = "hata", error = null;
    JsonNode? usage = null;
    try
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
            error = $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}";
        else
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            while (await reader.ReadLineAsync() is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                var ev = JsonNode.Parse(line[6..]);
                var type = ev?["Type"]?.GetValue<string>();
                var text = ev?["Text"]?.GetValue<string>();
                switch (type)
                {
                    case "answer": answer = text; outcome = "doğrulandı"; break;
                    case "answer-unverified": answer = text; outcome = "doğrulanmadı"; break;
                    case "error": error = text; break;
                    case "usage": usage = JsonNode.Parse(text ?? "{}"); break;
                }
                if (type == "done") break;
            }
        }
    }
    catch (Exception ex) { error = ex.Message; }

    var phases = usage?["phases"] as JsonArray ?? [];
    long Sum(string key) => phases.Sum(p => p?[key]?.GetValue<long>() ?? 0);
    // gpt-modlar dalında bütün modlar GPT ile çalışır; fiyatlar GPT'ye göre hesaplanır.
    var gpt = true;
    long uncached = Sum("uncached"), read = Sum("cacheRead"), write = Sum("cacheWrite"), write1h = Sum("cacheWrite1h"), output = Sum("output");
    var cost = gpt
        ? (uncached * 2.0 + read * 0.10 + output * 10.0) / 1e6
        : (uncached * 2.0 + (write - write1h) * 2.5 + write1h * 4.0 + read * 0.20 + output * 10.0) / 1e6;

    return new RunResult(no, question, mode, label, run, error != null && answer == null ? "hata" : outcome,
        (DateTime.UtcNow - started).TotalSeconds, Sum("requests"), uncached + write + read, read, write, output, Math.Round(cost, 4),
        answer ?? ("HATA: " + error), error, Sum("toolCalls"), Sum("toolChars") / 4, Sum("repeatedReads"));
}

static Dictionary<string, string> ParseArgs(string[] a)
{
    var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < a.Length - 1; i++)
        if (a[i].StartsWith("--")) d[a[i][2..]] = a[++i];
    return d;
}

static string Short(string s, int n) => s.Length <= n ? s : s[..n] + "…";

static string Prompt(string label) { Console.Write(label); return Console.ReadLine() ?? ""; }

static string ReadPassword(string label)
{
    Console.Write(label);
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    var sb = new StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
        sb.Append(k.KeyChar);
    }
    Console.WriteLine();
    return sb.ToString();
}

record RunResult(int QuestionNo, string Question, string Mode, string ModeLabel, int Run, string Outcome, double Seconds,
    long Requests, long InputTokens, long CacheReadTokens, long CacheWriteTokens, long OutputTokens, double CostUsd,
    string Answer, string? Error, long ToolCalls = 0, long ToolOutputTokens = 0, long RepeatedReads = 0);
