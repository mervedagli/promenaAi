using System.Text;
using System.Text.RegularExpressions;
using CodeMap;

namespace CodeAnalyst;

/// <summary>
/// Doğrulama aşaması için "kanıt paketi" hazırlar. Model kullanılmaz; program taslak cevaptaki
/// referansları ve kod haritasını kullanarak ilgili kod parçalarını doğrudan dosyalardan keser:
///  - taslakta geçen "dosya:satır" referansları (satır bir metodun içindeyse metodun tamamı),
///  - taslakta `ters tırnak` içinde geçen metot adlarının gövdeleri,
///  - taslakta / kapsamda geçen adreslerin (/api/...) akış ağacı ve bu akıştaki doğrulama metotları
///    (BFF ve HTTP ile çağrılan Sourcing katmanı dahil),
///  - akışı başlatan ekranlardaki doğrulama fonksiyonları, API çağrısı, onu tetikleyen buton ve durum / uyarı koşulları.
/// Böylece doğrulayıcı kodu kendisi aramak / tekrar okumak zorunda kalmaz.
/// </summary>
public sealed partial class EvidenceBuilder(CodeTools tools, CodeMapService codeMap)
{
    private const int MaxTotalChars = 200_000;
    // Kontrol metotları uzun olabilir (ör. ValidateByCompetitionType ~360 satır); yarıda kesilirse
    // doğrulayıcı devamını okumak için adım harcar.
    private const int MaxRangeLines = 420;
    private const int MaxIdentifiers = 40;
    private const int ContextLines = 4;
    /// <summary>Pakete yazılan akış ağacının derinliği (okunurluk için sınırlı).</summary>
    private const int FlowTextDepth = 5;
    /// <summary>Tek kontrol grubuna bakan alt dalda ağaç kısa tutulur: iskelet yeter, ayrıntı kontrol metotlarındadır.</summary>
    private const int CheckBranchTextDepth = 3;
    private const int MaxFlowRoutes = 5;
    /// <summary>Üst dalda her alt daldan en az bir akış girsin diye biraz daha fazla (ör. ihale oluşturmanın altı adımı).</summary>
    private const int MaxBranchFlowRoutes = 6;
    /// <summary>Kontrol metotları için inilen derinlik: ekran → BFF → client → [HTTP] → Sourcing → servis → kontrol.</summary>
    private const int FlowMethodDepth = 10;
    private const int MinUnqualifiedIdentifierLength = 8;

    [GeneratedRegex(@"(?<path>[A-Za-z0-9_\-./]+\.(?:cs|jsx?|tsx?))(?::(?<a>\d+)(?:\s*[-–]\s*(?<b>\d+))?)?")]
    private static partial Regex FileRefRegex();

    [GeneratedRegex(@"`(?<id>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?)(?:\(\))?`")]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex(@"/api/[A-Za-z0-9_\-]+/[A-Za-z0-9_\-]+")]
    private static partial Regex RouteRegex();

    // Kontrol metotları: Validate*/…Validation…/Check*/Kontrol… ve Has…Invalid… (ör. HasInvalidBidIncrement).
    // "MoveToNotValid", "SetValidItemInResult" gibi yardımcılar bilerek dışarıda bırakılır.
    [GeneratedRegex(@"(Validat|Check|Kontrol|^Has\w*Invalid)")]
    private static partial Regex ValidationNameRegex();

    private const int MaxFlowValidationMethods = 40;
    /// <summary>Kurallar konusunda (ValidationsOnly) alınan en fazla kontrol metodu.</summary>
    private const int MaxRuleValidationMethods = 200;

    [GeneratedRegex(@"\b(?:const|let|var|function)\s+(?<n>[\w$]*[Vv]alid[\w$]*)\s*=?\s*(?:async\s*)?(?:\(|function|[\w$]+\s*=>)")]
    private static partial Regex JsValidationFunctionRegex();

    /// <summary>Priority 0: kontrol metotları ve taslak referansları (her zaman önce). 1: bunların yardımcı metotları.</summary>
    private sealed record Range(string Repo, string Path, int Start, int End, string Reason, int Priority = 0);

    private const int MaxHelperMethods = 40;
    private const int EntryChainDepth = 3;
    private const int MaxEntryChainMethods = 8;
    /// <summary>Ekran konusunda (PackFocus = screen) her giriş noktası için alınan veri hazırlama metodu.</summary>
    private const int MaxScreenChainMethods = 14;

    /// <summary>
    /// 1. aşama için başlangıç paketi: konu seçilmişse giriş noktasının akışı, akıştaki kontrol metotları,
    /// bunların yardımcı metotları ve ekran doğrulamaları. Taslak olmadığı için yalnızca kapsamdan hesaplanır.
    /// Giriş noktası yoksa null döner.
    /// </summary>
    public string? BuildStarterPack(AnalysisScope scope)
    {
        if (scope.Topics.Count <= 1) return BuildTopicStarterPack(scope, MaxTotalChars);

        // Birden çok konu: her konu kendi paketini hazırlar. Toplam, tek konunun sınırını geçmez; bir konunun
        // kullanmadığı pay sonrakilere kalır. Önceki konuda verilen kod ve akış ağacı tekrar yazılmaz
        // (ör. teklif göndermenin iki alt dalında ortak olan giriş zinciri).
        var sb = new StringBuilder();
        for (var i = 0; i < scope.Topics.Count; i++)
        {
            var topic = scope.Topics[i];
            var share = Math.Max(10_000, (MaxTotalChars - sb.Length) / (scope.Topics.Count - i));
            var pack = BuildTopicStarterPack(scope.ForTopic(topic), share, sb.ToString());
            if (string.IsNullOrEmpty(pack)) continue;
            sb.AppendLine($"# Konu: {topic.Label}").AppendLine().AppendLine(pack).AppendLine();
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    private string? BuildTopicStarterPack(AnalysisScope scope, int maxChars, string alreadySent = "") =>
        scope.Topic?.IsConcept == true ? BuildConceptPack(scope, scope.Topic, maxChars, ParseCovered(alreadySent)) :
        scope.EntryTargets.Count == 0 ? null : Build("", scope, "Başlangıç kod paketi",
            "Aşağıdaki kod parçaları, seçilen konunun giriş noktasından başlayarak kod haritasıyla bulunan akış ve kontrol " +
            "metotlarıdır; program tarafından doğrudan dosyalardan kesildi. Satır numaraları günceldir.",
            ParseCovered(alreadySent), alreadySent, maxChars);

    public string Build(string draft, AnalysisScope scope) => Build(draft, scope, "Kanıt paketi",
        "Aşağıdaki kod parçaları, taslaktaki referanslar ve kod haritası kullanılarak program tarafından doğrudan " +
        "dosyalardan kesildi. Satır numaraları günceldir.");

    /// <summary>
    /// Doğrulama aynı konuşmada yapılırken kullanılan ek kanıt paketi: konuşmada zaten bulunan kod parçaları
    /// (başlangıç paketi, read_method / read_file sonuçları) ve akış ağaçları tekrar eklenmez; yalnızca eksik
    /// kalan parçalar gelir. Böylece aynı kod iki kez gönderilip ödenmez.
    /// </summary>
    /// <param name="draftOnly">
    /// Başlangıç paketi soruya göre daraltıldıysa true: konunun tüm akışı ve kontrolleri geri eklenmez (daraltmayı
    /// boşa çıkarırdı); yalnızca taslağın andığı ve konuşmada bulunmayan kod gelir.
    /// </param>
    /// <param name="trusted">
    /// Onaylı ve kodu değişmemiş analizlerin dayandığı kod yerleri: zaten doğrulanmış oldukları için pakete eklenmez.
    /// </param>
    public string BuildSupplement(string draft, AnalysisScope scope, string alreadySent, bool draftOnly = false,
        IEnumerable<(string Repo, string Path, int Start, int End)>? trusted = null)
    {
        var covered = ParseCovered(alreadySent);
        foreach (var (repo, path, start, end) in trusted ?? [])
        {
            if (!covered.TryGetValue((repo, path), out var list)) covered[(repo, path)] = list = [];
            list.Add((start, end));
        }
        return Build(draft, scope, "Ek kanıt paketi",
            "Aşağıda yalnızca bu konuşmada henüz bulunmayan kod parçaları var (başlangıç paketindeki ve okuduğun " +
            "parçalar tekrar eklenmedi; onlar yukarıda). Onaylı analizlerin dayandığı kod da eklenmedi: o kod onaydan beri " +
            "değişmedi ve analiz koda karşı doğrulandı. Satır numaraları günceldir.",
            covered, alreadySent, draftOnly: draftOnly);
    }

    /// <summary>Dışarıda seçilmiş kod parçalarını aynı biçimde (satır numaralı, dosyaya göre birleşik) yazar.</summary>
    public string RenderParts(string title, string intro, string index, IEnumerable<CodePart> parts, int maxChars) =>
        Render(title, intro, index, parts.Select(p => new Range(p.Repo, p.Path, p.Start, p.End, p.Reason)).ToList(), maxChars: maxChars);

    [GeneratedRegex(@"^### (?<repo>[^/\s]+)/(?<path>\S+) \(satır (?<a>\d+)-(?<b>\d+)\)", RegexOptions.Multiline)]
    private static partial Regex PackBlockRegex();

    [GeneratedRegex(@"^Dosya: (?<repo>[^/\s]+)/(?<path>\S+) \(toplam \d+ satır, gösterilen (?<a>\d+)-(?<b>\d+)\)", RegexOptions.Multiline)]
    private static partial Regex ReadResultRegex();

    /// <summary>Konuşmadaki paket ve okuma başlıklarından, hangi dosyanın hangi satırlarının zaten gönderildiğini çıkarır.</summary>
    internal static Dictionary<(string Repo, string Path), List<(int A, int B)>> ParseCovered(string text)
    {
        var covered = new Dictionary<(string, string), List<(int, int)>>();
        foreach (var m in PackBlockRegex().Matches(text).Concat(ReadResultRegex().Matches(text)))
        {
            var key = (m.Groups["repo"].Value, m.Groups["path"].Value);
            if (!covered.TryGetValue(key, out var list)) covered[key] = list = [];
            list.Add((int.Parse(m.Groups["a"].Value), int.Parse(m.Groups["b"].Value)));
        }
        return covered;
    }

    internal static bool IsCovered(Dictionary<(string Repo, string Path), List<(int A, int B)>>? covered,
        string repo, string path, int start, int end)
    {
        if (covered == null || !covered.TryGetValue((repo, path), out var list)) return false;
        // Aralıkları birleştirip [start, end] tamamen kapsanıyor mu bak.
        var pos = start;
        foreach (var (a, b) in list.OrderBy(x => x.A))
        {
            if (a > pos) break;
            if (b >= pos) pos = b + 1;
            if (pos > end) return true;
        }
        return pos > end;
    }

    private string Build(string draft, AnalysisScope scope, string title, string intro,
        Dictionary<(string Repo, string Path), List<(int A, int B)>>? covered = null, string? alreadySent = null,
        int maxChars = MaxTotalChars, bool draftOnly = false)
    {
        var ranges = new List<Range>();
        var flowText = new StringBuilder();
        var current = codeMap.Current;
        // Kurallar konusu yalnızca başlangıç paketinde (taslak yokken) farklı davranır; doğrulama paketleri her zamanki gibidir.
        var rulesOnly = draft.Length == 0 && scope.Topic?.ValidationsOnly == true;
        var screenOnly = draft.Length == 0 && scope.Topic?.ScreenOnly == true;
        var queries = current?.Queries;
        var checks = CheckFilter.For(scope.Topic);
        var flowFilter = draft.Length == 0 && !string.IsNullOrWhiteSpace(scope.Topic?.FlowFilterPattern)
            ? new Regex(scope.Topic!.FlowFilterPattern!) : null;

        // 1) Akış ağaçları: taslaktaki ve kapsamdaki adresler
        var routes = RouteRegex().Matches(draft).Select(m => m.Value)
            .Concat(FlowTargets(scope))   // adres veya Sinif.Metot (ör. zamanlanmış görev)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(scope.Topic is { HasOwnEntry: false } ? MaxBranchFlowRoutes : MaxFlowRoutes)
            .ToList();

        if (queries != null && !draftOnly)
        {
            foreach (var route in routes)
            {
                var trace = queries.Trace(route, checks != null ? CheckBranchTextDepth : FlowTextDepth);
                if (trace.Contains("bulunamadı")) continue;
                var header = $"### Akış: {route}";
                if (flowFilter != null)
                {
                    // Süzgeçli konuda (ör. dönüşüm) tam ağaç yazılmaz (çok büyük ve çoğu ilgisiz); dizin yolu gösterir.
                    AddFilteredFlowMethods(queries, route, flowFilter, scope.Topic!.ExcludePattern, ranges, flowText);
                    foreach (var screen in queries.ScreensFor(route).DistinctBy(s => (s.Repo, s.File)).Take(3))
                        AddJsValidationFunctions(screen.Repo, screen.File, ranges);
                    continue;
                }
                if (alreadySent == null || !alreadySent.Contains(header, StringComparison.Ordinal))
                    flowText.AppendLine(header).AppendLine("```").AppendLine(Truncate(trace, 20_000)).AppendLine("```");

                // Akıştaki doğrulama metotları (BFF ve HTTP ile çağrılan Sourcing katmanı).
                // Kapsam seçiliyse diğer ihale tiplerine ait metotlar alınmaz.
                var allChecks = screenOnly ? [] : queries.TraceMethods(route, FlowMethodDepth)
                    .Where(m => ValidationNameRegex().IsMatch(m.Name))
                    .Where(m => !scope.HasFileScope || scope.Files.Contains($"{m.Repo}|{m.File}"))
                    .ToList();
                var flowMethods = allChecks
                    .Where(m => checks == null || checks.Matches(m, tools.ReadLines(m.Repo, m.File)))
                    .Take(rulesOnly ? MaxRuleValidationMethods : MaxFlowValidationMethods)
                    .ToList();
                foreach (var m in flowMethods)
                    ranges.Add(new Range(m.Repo, m.File, m.StartLine, m.EndLine, $"akıştaki kontrol metodu {m.Type}.{m.Name}"));

                if (checks != null && draft.Length == 0)
                {
                    // Alt dal: dışarıda kalan kontrollerin yalnızca yeri yazılır; model gerekirse oradan okur.
                    var others = allChecks.Except(flowMethods).ToList();
                    if (others.Count > 0)
                    {
                        flowText.AppendLine($"### Aynı akışın bu konu dışındaki kontrolleri ({others.Count}; gövdeleri bu konuda verilmedi)");
                        foreach (var m in others) flowText.AppendLine($"- {m.Type}.{m.Name} — {m.Repo}/{m.File}:{m.StartLine}-{m.EndLine}");
                        flowText.AppendLine();
                    }
                }

                if (rulesOnly)
                {
                    // Dizin: pakete sığmayanlar dahil akıştaki tüm kontrol metotları ve yerleri.
                    flowText.AppendLine($"### {route} akışındaki kontrol metotları ({flowMethods.Count})");
                    foreach (var m in flowMethods)
                        flowText.AppendLine($"- {m.Type}.{m.Name} — {m.Repo}/{m.File}:{m.StartLine}-{m.EndLine}");
                    flowText.AppendLine();
                }

                // Giriş zinciri (ör. SendBid → SendBidInternal → PrepareAndSendBid → CompleteSendBid): kontrol
                // sonuçlarına göre işlemin devam edip etmediğine (teklif kaydediliyor mu?) burada karar verilir.
                var entryChain = queries.TraceMethods(route, EntryChainDepth)
                    .Where(m => !scope.HasFileScope || scope.Files.Contains($"{m.Repo}|{m.File}"))
                    .Where(m => m.Repo == queries.TraceMethods(route, 0).FirstOrDefault()?.Repo)
                    .Where(m => !screenOnly || !IsHelperNoise(m.Name) && m.Name != "AddError")
                    .Take(screenOnly ? MaxScreenChainMethods : MaxEntryChainMethods);
                foreach (var m in entryChain)
                    ranges.Add(new Range(m.Repo, m.File, m.StartLine, m.EndLine, $"giriş zinciri {m.Type}.{m.Name}"));

                // Kontrol metotlarının doğrudan çağırdığı yardımcılar (ör. TryGetMinMaxRange, CalculateMinMaxBounds).
                // Düşük öncelikli: yalnızca pakette yer kalırsa eklenir.
                var methodsById = current!.Value.Map.Methods.ToDictionary(x => x.Id);
                var flowIds = flowMethods.Select(m => m.Id).ToHashSet();
                var helpers = flowMethods
                    .SelectMany(m => m.Calls.SelectMany(c => c.Targets))
                    .Distinct()
                    .Where(id => !flowIds.Contains(id))          // kontrol metodu olarak zaten pakette
                    .Where(methodsById.ContainsKey)
                    .Select(id => methodsById[id])
                    .Where(t => !scope.HasFileScope || scope.Files.Contains($"{t.Repo}|{t.File}"))
                    .Where(t => !IsHelperNoise(t.Name) && t.Type != "ResourceHelper")
                    // Alt dalda başka bir dalın kontrolü yardımcı olarak geri gelmesin; yeri zaten listelendi.
                    .Where(t => checks == null || !ValidationNameRegex().IsMatch(t.Name) && checks.ExcludeName?.IsMatch(t.Name) != true)
                    .Take(MaxHelperMethods);
                foreach (var h in helpers)
                    ranges.Add(new Range(h.Repo, h.File, h.StartLine, h.EndLine, $"yardımcı metot {h.Type}.{h.Name}", Priority: 1));

                // Akışı başlatan ekranlar: doğrulama fonksiyonları, API'yi çağıran fonksiyon, onu tetikleyen
                // buton / olay ve durum / uyarı koşulları (ör. disabled={...}, status === Published).
                foreach (var screen in queries.ScreensFor(route).GroupBy(s => (s.Repo, s.File)).Take(3))
                {
                    AddJsValidationFunctions(screen.Key.Repo, screen.Key.File, ranges);
                    AddScreenBehaviour(screen.Key.Repo, screen.Key.File, screen.ToList(), ranges);
                }
            }
        }

        // 2) Taslaktaki dosya:satır referansları
        foreach (Match m in FileRefRegex().Matches(draft))
        {
            if (!m.Groups["a"].Success) continue;   // satırsız dosya adlarını atla
            var resolved = tools.ResolveFile(m.Groups["path"].Value);
            if (resolved == null) continue;
            var (repo, path) = resolved.Value;
            var a = int.Parse(m.Groups["a"].Value);
            var b = m.Groups["b"].Success ? int.Parse(m.Groups["b"].Value) : a;
            if (b < a) (a, b) = (b, a);

            var method = a == b ? queries?.MethodAt(repo, path, a) : null;
            if (method != null)
                ranges.Add(new Range(repo, path, method.StartLine, method.EndLine, $"taslakta {Path.GetFileName(path)}:{a} (metot {method.Name})"));
            else if (a == b && IsJs(path))
                ranges.Add(new Range(repo, path, a - 25, a + 25, $"taslakta {Path.GetFileName(path)}:{a}"));
            else
                ranges.Add(new Range(repo, path, a - ContextLines, b + ContextLines, $"taslakta {Path.GetFileName(path)}:{a}-{b}"));
        }

        // 3) Taslakta adı geçen metotlar
        if (queries != null)
        {
            var ids = IdentifierRegex().Matches(draft).Select(m => m.Groups["id"].Value).Distinct().Take(MaxIdentifiers);
            foreach (var id in ids)
            {
                var candidates = queries.FindMethods(id);
                if (candidates.Count == 0) continue;

                // "Group" gibi kısa, sınıf adı yazılmamış isimler ilgisiz metotlarla eşleşir; bunları alma.
                var qualified = id.Contains('.');
                if (!qualified && id.Length < MinUnqualifiedIdentifierLength) continue;

                // Kapsam seçiliyse yalnızca kapsamdakileri al; aynı adlı çok sayıda metodu (ör. her ihale tipinde) alma.
                var preferred = scope.HasFileScope
                    ? candidates.Where(c => scope.Files.Contains($"{c.Repo}|{c.File}")).ToList()
                    : candidates;
                if (preferred.Count == 0 && (qualified || candidates.Count == 1)) preferred = candidates;
                if (preferred.Count == 0 || preferred.Count > 3) continue;
                foreach (var c in preferred)
                    ranges.Add(new Range(c.Repo, c.File, c.StartLine, c.EndLine, $"taslakta adı geçen {c.Type}.{c.Name}"));
            }
        }

        return Render(title, intro, flowText.ToString(), ranges, covered, maxChars);
    }

    // ---------------- Kavram konuları ----------------

    /// <summary>Bu satır sayısına kadar olan metotlar bütün olarak alınır; daha uzunlarından yalnızca kavramın geçtiği satırlar.</summary>
    private const int ConceptWholeMethodLines = 100;
    private const int ConceptWindowLines = 6;
    private const int ConceptMaxWindowsPerMethod = 10;
    private const int ConceptMaxIndexLines = 80;
    private const string DefaultConceptExclude = @"(^|\.|[a-z])Log([A-Z]|$|\.)|Mock|Tests?\b|Fake";

    /// <summary>
    /// Kavram konusu için başlangıç paketi: seçili ihale tipinin kodunda (kapsam dosyaları) kavramın adlarının geçtiği
    /// metotlar. Önce kısa bir dizin (tüm eşleşen metotlar ve yerleri), sonra önem sırasına göre metot gövdeleri:
    /// kısa metotlar bütün, uzun metotlardan yalnızca kavramın geçtiği satırlar ve çevresi. Ekran dosyalarındaki eşleşen
    /// satırlar da eklenir. Toplam boyut <see cref="TopicDefinition.MaxPackChars"/> ile sınırlıdır.
    /// İhale tipi seçilmemişse (kapsam yoksa) null döner: tüm repolarda bu arama çok geniş olur.
    /// </summary>
    private string? BuildConceptPack(AnalysisScope scope, TopicDefinition topic, int maxChars = MaxTotalChars,
        Dictionary<(string Repo, string Path), List<(int A, int B)>>? covered = null)
    {
        var current = codeMap.Current;
        if (current == null || !scope.HasFileScope) return null;
        var symbol = new Regex(topic.SymbolPattern!, RegexOptions.Compiled);
        var exclude = new Regex(string.IsNullOrWhiteSpace(topic.ExcludePattern) ? DefaultConceptExclude : topic.ExcludePattern);
        var coreTypes = scope.CoreTypes.ToHashSet(StringComparer.Ordinal);
        // Seçili tipin dosyaları + (varsa) konunun ek arama yolu.
        var extraPath = string.IsNullOrWhiteSpace(topic.ConceptPathPattern) ? null : new Regex(topic.ConceptPathPattern);

        var hits = new List<(MethodNode M, int Matches, int Lines, double Score, List<int> MatchLines)>();
        foreach (var m in current.Value.Map.Methods)
        {
            var inScope = scope.Files.Contains($"{m.Repo}|{m.File}") || (extraPath?.IsMatch($"{m.Repo}/{m.File}") ?? false);
            if (!inScope || exclude.IsMatch($"{m.Type}.{m.Name}")) continue;
            var lines = tools.ReadLines(m.Repo, m.File);
            if (lines == null) continue;
            var start = Math.Max(1, m.StartLine);
            var end = Math.Min(lines.Length, m.EndLine);
            var matchLines = new List<int>();
            for (var i = start; i <= end; i++)
                if (symbol.IsMatch(lines[i - 1])) matchLines.Add(i);
            if (matchLines.Count == 0) continue;

            var length = end - start + 1;
            // Yoğunluk (kavram metodun ne kadarını oluşturuyor) + adında kavram geçenler + kontrol metotları + ihale tipinin kendi sınıfları.
            var score = matchLines.Count * 10.0 / Math.Sqrt(length)
                        + (symbol.IsMatch(m.Name) ? 30 : 0)
                        + (ValidationNameRegex().IsMatch(m.Name) ? 10 : 0)
                        + (coreTypes.Contains(m.Type) ? 5 : 0);
            hits.Add((m, matchLines.Count, length, score, matchLines));
        }
        hits = hits.OrderByDescending(h => h.Score).ToList();

        // Kavramın bu tipteki izi (program sayar): tipin kendi sınıfları / ortak taban sınıflar / ekranlar.
        // "X tipinde baz fiyat var mı?" gibi varlık sorularında modelin hızlı ve güvenle cevap vermesini sağlar.
        var frontendFiles = scope.Files.Where(f => f.StartsWith("promena_frontend|", StringComparison.Ordinal))
            .Select(f => f["promena_frontend|".Length..]).ToList();
        var frontendHits = frontendFiles
            .Select(f => (File: f, Count: tools.ReadLines("promena_frontend", f)?.Count(l => symbol.IsMatch(l)) ?? 0))
            .Where(x => x.Count > 0).ToList();
        var footprint = BuildConceptFootprint(scope, topic, hits.Select(h => h.M).ToList(), coreTypes, frontendHits);
        if (hits.Count == 0 && frontendHits.Count == 0)
            return Render("Başlangıç kod paketi",
                $"Seçilen kavram konusu: **{topic.Label}** (koddaki adları: `{topic.SymbolPattern}`).", footprint, []);

        // Dizin: modelin paketi okumadan nerelere bakacağını görmesi için (gövdesi pakete sığmayanlar dahil).
        var index = new StringBuilder(footprint);
        index.AppendLine($"### Kavramın geçtiği metotlar ({hits.Count}; önem sırasıyla)");
        foreach (var h in hits.Take(ConceptMaxIndexLines))
            index.AppendLine($"- {h.M.Type}.{h.M.Name} — {h.M.Repo}/{h.M.File}:{h.M.StartLine}-{h.M.EndLine} ({h.Matches} yerde)");
        if (hits.Count > ConceptMaxIndexLines) index.AppendLine($"- … ve {hits.Count - ConceptMaxIndexLines} metot daha (search_code ile bulunabilir)");
        index.AppendLine();

        // Gövdeler: önem sırasıyla, bütçe dolana kadar.
        var budget = Math.Max(10_000, Math.Min(topic.MaxPackChars, maxChars)) - index.Length;
        var ranges = new List<Range>();
        var used = 0;
        foreach (var h in hits)
        {
            var parts = h.Lines <= ConceptWholeMethodLines
                ? [new Range(h.M.Repo, h.M.File, h.M.StartLine, h.M.EndLine, $"{h.M.Type}.{h.M.Name} (kavram {h.Matches} yerde)")]
                : WindowRanges(h.M, h.MatchLines);
            var cost = parts.Sum(p => EstimateChars(p));
            if (used + cost > budget) continue;   // büyük olan sığmazsa daha küçükler denenir
            used += cost;
            ranges.AddRange(parts);
        }

        // Ekran dosyaları: kavramın geçtiği satırlar (düşük öncelik).
        foreach (var file in scope.Files.Where(f => f.StartsWith("promena_frontend|", StringComparison.Ordinal)))
        {
            var path = file["promena_frontend|".Length..];
            var lines = tools.ReadLines("promena_frontend", path);
            if (lines == null) continue;
            var windows = 0;
            for (var i = 0; i < lines.Length && windows < ConceptMaxWindowsPerMethod; i++)
            {
                if (!symbol.IsMatch(lines[i])) continue;
                var r = new Range("promena_frontend", path, i + 1 - ConceptWindowLines, i + 1 + ConceptWindowLines,
                    "ekranda kavramın geçtiği yer", Priority: 1);
                var cost = EstimateChars(r);
                if (used + cost > budget) break;
                used += cost;
                ranges.Add(r);
                windows++;
                i += ConceptWindowLines;   // aynı pencereye düşen sonraki eşleşmeleri atla
            }
        }

        return Render("Başlangıç kod paketi",
            $"Seçilen kavram konusu: **{topic.Label}** (koddaki adları: `{topic.SymbolPattern}`). Aşağıda seçili ihale tipinin " +
            "kodunda bu adların geçtiği metotlar var; program tarafından kod haritası ve dosyalardan kesildi, satır numaraları " +
            "günceldir. Uzun metotlardan yalnızca kavramın geçtiği satırlar ve çevresi alındı; gerekirse read_method ile tamamını oku.",
            index.ToString(), ranges, covered, maxChars + index.Length);
    }

    /// <summary>
    /// Kavramın seçili tipteki izi: tipin kendi sınıflarında, ortak taban sınıflarda ve ekranlarda kaç yerde geçtiği.
    /// Ortak taban sınıflar tüm tiplerde çalışır ama içlerinde tipe göre koşul olabilir (ör. yalnızca Grup Toplamlı).
    /// </summary>
    private static string BuildConceptFootprint(AnalysisScope scope, TopicDefinition topic, List<MethodNode> methods,
        HashSet<string> coreTypes, List<(string File, int Count)> frontendHits)
    {
        var own = methods.Where(m => coreTypes.Contains(m.Type)).ToList();
        var shared = methods.Where(m => !coreTypes.Contains(m.Type)).ToList();
        var tip = scope.Scope?.Label ?? "seçili tip";
        var sb = new StringBuilder();
        sb.AppendLine($"### Kavramın {tip} kodundaki izi (program saydı)");
        sb.AppendLine($"- Tipin kendi sınıflarında `{topic.SymbolPattern}` geçen metot: **{own.Count}**" +
                      (own.Count > 0 ? $" ({string.Join(", ", own.Take(5).Select(m => m.Type + "." + m.Name))}{(own.Count > 5 ? ", …" : "")})" : ""));
        sb.AppendLine($"- Ortak taban sınıflarda geçen metot: **{shared.Count}**" +
                      (shared.Count > 0 ? " (bu kod birden çok tipte çalışır; içinde tipe göre koşul olup olmadığına bak)" : ""));
        sb.AppendLine($"- Tipin ekran dosyalarında geçen satır: **{frontendHits.Sum(x => x.Count)}** ({frontendHits.Count} dosya)");
        if (own.Count == 0 && frontendHits.Count == 0)
            sb.AppendLine(shared.Count == 0
                ? $"- Sonuç: Kavram {tip} kodunda ve ekranlarında hiç geçmiyor. Varlık sorusuysa cevap büyük olasılıkla \"yok\"tur; " +
                  "tek bir search_code ile teyit et, uzun araştırma yapma."
                : $"- Sonuç: Kavram {tip} tipinin kendi kodunda ve ekranlarında geçmiyor; yalnızca ortak kodda geçiyor. Ortak koddaki " +
                  "geçişlerin bu tipi kapsayıp kapsamadığını (ihale tipi koşulları) kontrol et; kapsamıyorsa cevap \"yok\"tur.");
        sb.AppendLine();
        return sb.ToString();
    }

    private const int MaxFilteredFlowMethods = 40;

    /// <summary>
    /// Akış süzgeci: giriş noktasından aşağı izlenen metotlardan gövdesinde süzgeç ifadesi geçenler (kapsam dosyalarıyla
    /// sınırlanmaz; dönüşüm hedef tipin koduna uzanır). Kısa metotlar bütün, uzunlardan yalnızca eşleşen satırlar.
    /// </summary>
    private void AddFilteredFlowMethods(Queries queries, string route, Regex filter, string? excludePattern,
        List<Range> ranges, StringBuilder flowText)
    {
        var exclude = string.IsNullOrWhiteSpace(excludePattern) ? null : new Regex(excludePattern);
        var hits = new List<(MethodNode M, List<int> Lines)>();
        foreach (var m in queries.TraceMethods(route, FlowMethodDepth))
        {
            if (hits.Count >= MaxFilteredFlowMethods) break;
            if (IsHelperNoise(m.Name) || exclude?.IsMatch($"{m.Type}.{m.Name}") == true) continue;
            var lines = tools.ReadLines(m.Repo, m.File);
            if (lines == null) continue;
            var matchLines = new List<int>();
            for (var i = Math.Max(1, m.StartLine); i <= Math.Min(lines.Length, m.EndLine); i++)
                if (filter.IsMatch(lines[i - 1])) matchLines.Add(i);
            if (matchLines.Count > 0) hits.Add((m, matchLines));
        }

        flowText.AppendLine($"### {route} akışında `{filter}` geçen metotlar ({hits.Count})");
        foreach (var (m, lines) in hits)
        {
            flowText.AppendLine($"- {m.Type}.{m.Name} — {m.Repo}/{m.File}:{m.StartLine}-{m.EndLine} ({lines.Count} yerde)");
            if (m.EndLine - m.StartLine + 1 <= ConceptWholeMethodLines)
                ranges.Add(new Range(m.Repo, m.File, m.StartLine, m.EndLine, $"akışta süzgeçle bulunan {m.Type}.{m.Name}"));
            else
                ranges.AddRange(WindowRanges(m, lines));
        }
        flowText.AppendLine();
    }

    /// <summary>
    /// Akışı açılacak giriş noktaları. Kavram konusunun metot karşılıkları yalnızca modele yol gösterir (bağlam metninde);
    /// kavramın kodu kendi paketindedir, akışları ayrıca açmak doğrulama paketini gereksiz büyütür.
    /// </summary>
    private static IEnumerable<string> FlowTargets(AnalysisScope scope)
    {
        var hintOnly = scope.Topics.Where(t => t.IsConcept && t.Entries.Length > 0)
            .SelectMany(t => scope.EntryTargetsByTopic.GetValueOrDefault(t.Id, [])).Select(e => e.Target)
            .Except(scope.Topics.Where(t => !t.IsConcept)
                .SelectMany(t => scope.EntryTargetsByTopic.GetValueOrDefault(t.Id, [])).Select(e => e.Target))
            .ToHashSet();
        return scope.EntryTargets.Select(e => e.Target).Where(t => !hintOnly.Contains(t));
    }

    /// <summary>Alt dalın kontrol seçimi (<see cref="TopicDefinition.CheckPattern"/> / <see cref="TopicDefinition.CheckExcludePattern"/>).</summary>
    private sealed record CheckFilter(Regex? Include, Regex? ExcludeName)
    {
        public static CheckFilter? For(TopicDefinition? topic) =>
            string.IsNullOrWhiteSpace(topic?.CheckPattern) && string.IsNullOrWhiteSpace(topic?.CheckExcludePattern) ? null
                : new CheckFilter(
                    string.IsNullOrWhiteSpace(topic.CheckPattern) ? null : new Regex(topic.CheckPattern),
                    string.IsNullOrWhiteSpace(topic.CheckExcludePattern) ? null : new Regex(topic.CheckExcludePattern));

        public bool Matches(MethodNode m, string[]? lines)
        {
            if (ExcludeName?.IsMatch(m.Name) == true) return false;
            if (Include == null || Include.IsMatch(m.Name)) return true;
            if (lines == null) return false;
            for (var i = Math.Max(1, m.StartLine); i <= Math.Min(lines.Length, m.EndLine); i++)
                if (Include.IsMatch(lines[i - 1])) return true;
            return false;
        }
    }

    /// <summary>Uzun metottan: imza satırları + kavramın geçtiği satırların çevresi.</summary>
    private static List<Range> WindowRanges(MethodNode m, List<int> matchLines)
    {
        var label = $"{m.Type}.{m.Name} (uzun metot; yalnızca kavramın geçtiği yerler)";
        var result = new List<Range> { new(m.Repo, m.File, m.StartLine, m.StartLine + 2, label) };
        var last = int.MinValue;
        foreach (var line in matchLines)
        {
            if (line <= last + ConceptWindowLines) continue;
            result.Add(new Range(m.Repo, m.File, Math.Max(m.StartLine, line - ConceptWindowLines),
                Math.Min(m.EndLine, line + ConceptWindowLines), label));
            last = line;
            if (result.Count > ConceptMaxWindowsPerMethod) break;
        }
        return result;
    }

    /// <summary>Pakette tutacağı yaklaşık karakter (satır numarası ve girinti dahil).</summary>
    private int EstimateChars(Range r)
    {
        var lines = tools.ReadLines(r.Repo, r.Path);
        if (lines == null) return 0;
        var start = Math.Max(1, r.Start);
        var end = Math.Min(lines.Length, Math.Min(r.End, start + MaxRangeLines - 1));
        var chars = 120;   // başlık
        for (var i = start; i <= end; i++) chars += lines[i - 1].Length + 8;
        return chars;
    }

    /// <summary>İş kuralı taşımayan yardımcılar (mesaj ekleme, sonuç taşıma vb.).</summary>
    private static bool IsHelperNoise(string name) =>
        name.StartsWith("Add") && name.Contains("Message")
        || name is "MoveToNotValid" or "SetValidItemInResult" or "GetOrCreateGroupErr" or "RemoveValidItemsOfGroup"
            or "FindItemResult" or "TryGetColumn" or "GetRequestHeader" or "GetJsonResult";

    private void AddJsValidationFunctions(string repo, string path, List<Range> ranges)
    {
        var lines = tools.ReadLines(repo, path);
        if (lines == null) return;
        for (var i = 0; i < lines.Length; i++)
        {
            var m = JsValidationFunctionRegex().Match(lines[i]);
            if (!m.Success) continue;
            var end = FindJsBlockEnd(lines, i);
            ranges.Add(new Range(repo, path, i + 1, end + 1, $"ekrandaki doğrulama fonksiyonu {m.Groups["n"].Value}"));
        }
    }

    /// <summary>
    /// Ekranın davranışı: API çağrısını yapan fonksiyon ve onu tetikleyen yerler öncelikli (0), durum / uyarı
    /// koşulları düşük öncelikli (1; paket dolarsa önce bunlar dışarıda kalır). Seçim <see cref="ScreenEvidence"/>'ta.
    /// </summary>
    private void AddScreenBehaviour(string repo, string path, List<FrontendCall> calls, List<Range> ranges)
    {
        var lines = tools.ReadLines(repo, path);
        if (lines == null) return;
        foreach (var p in ScreenEvidence.Select(lines, calls.Select(c => (c.Line, c.Function)).ToList()))
            ranges.Add(new Range(repo, path, p.Start, p.End, p.Reason, Priority: p.Important ? 0 : 1));
    }

    /// <summary>Basit süslü parantez sayımıyla bir JS fonksiyonunun bittiği satırı bulur (en fazla 120 satır).</summary>
    private static int FindJsBlockEnd(string[] lines, int start)
    {
        var depth = 0;
        var opened = false;
        for (var i = start; i < lines.Length && i < start + 120; i++)
        {
            foreach (var ch in lines[i])
            {
                if (ch == '{') { depth++; opened = true; }
                else if (ch == '}') depth--;
            }
            if (opened && depth <= 0) return i;
        }
        return Math.Min(lines.Length - 1, start + 60);
    }

    private string Render(string title, string intro, string flowText, List<Range> ranges,
        Dictionary<(string Repo, string Path), List<(int A, int B)>>? covered = null, int maxChars = MaxTotalChars)
    {
        var skipped = 0;
        var sb = new StringBuilder();
        sb.AppendLine($"# {title}");
        sb.AppendLine(intro);
        sb.AppendLine();
        sb.Append(flowText);

        // Önce öncelik 0 (kontrol metotları, taslak referansları), sonra öncelik 1 (yardımcılar).
        // Öncelik 1 aralıkları, zaten eklenmiş bir aralığın içinde kalıyorsa atlanır.
        var primary = MergeRanges(ranges.Where(r => r.Priority == 0));
        var secondary = MergeRanges(ranges.Where(r => r.Priority == 1
            && !primary.Any(p => p.Repo == r.Repo && p.Path == r.Path && p.Start <= r.Start && r.End <= p.End)));

        var truncated = 0;
        foreach (var r in primary.Concat(secondary))
        {
            var lines = tools.ReadLines(r.Repo, r.Path);
            if (lines == null) continue;
            var start = Math.Max(1, r.Start);
            var end = Math.Min(lines.Length, r.End);
            if (end - start + 1 > MaxRangeLines) end = start + MaxRangeLines - 1;
            if (IsCovered(covered, r.Repo, r.Path, start, end)) { skipped++; continue; }

            var block = new StringBuilder();
            block.AppendLine($"### {r.Repo}/{r.Path} (satır {start}-{end}) — {Truncate(r.Reason, 300)}");
            block.AppendLine("```");
            for (var i = start; i <= end; i++)
                block.AppendLine($"{i,6}\t{lines[i - 1]}");
            if (r.End > end) block.AppendLine($"... (devamı kesildi, gerekirse read_file ile {end + 1}. satırdan oku)");
            block.AppendLine("```");

            if (sb.Length + block.Length > maxChars) { truncated++; continue; }
            sb.Append(block);
        }

        if (skipped > 0)
            sb.AppendLine($"\n({skipped} parça bu konuşmada zaten bulunduğu için tekrar eklenmedi.)");
        if (truncated > 0)
            sb.AppendLine($"\n(Paket boyut sınırına ulaştı; {truncated} parça eklenmedi. Gerekirse read_file ile oku.)");
        return sb.ToString();
    }

    /// <summary>
    /// Aynı dosyadaki çakışan / bitişik aralıkları birleştirir. Dosyalar küçükten büyüğe sıralanır:
    /// boyut sınırına gelinirse dışarıda kalan, tek büyük dosyanın son parçaları olur; ekran ve Sourcing
    /// gibi diğer katmanların kısa kontrolleri her zaman pakette yer alır.
    /// </summary>
    private static List<Range> MergeRanges(IEnumerable<Range> ranges) => ranges
        .GroupBy(r => (r.Repo, r.Path))
        .OrderBy(g => g.Sum(r => Math.Min(MaxRangeLines, r.End - r.Start + 1)))
        .SelectMany(g =>
        {
            var result = new List<Range>();
            foreach (var r in g.OrderBy(r => r.Start))
            {
                var start = Math.Max(1, r.Start);
                if (result.Count > 0 && start <= result[^1].End + 3)
                {
                    var last = result[^1];
                    result[^1] = last with
                    {
                        End = Math.Max(last.End, r.End),
                        Reason = last.Reason.Contains(r.Reason) ? last.Reason : last.Reason + "; " + r.Reason,
                    };
                }
                else
                {
                    result.Add(r with { Start = start });
                }
            }
            return result;
        })
        .ToList();

    private static bool IsJs(string path) => path.EndsWith(".js") || path.EndsWith(".jsx") || path.EndsWith(".ts") || path.EndsWith(".tsx");

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + " …";
}
