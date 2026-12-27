using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Azure.Identity;
using Microsoft.Azure.Cosmos;

namespace CodeAnalyst;

/// <summary>Kataloğa kaydedilmiş, analist tarafından onaylanmış bir iş kuralı cevabı.</summary>
public sealed class CatalogEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Bölümleme anahtarı: ihale tipi (seçilmediyse "genel").</summary>
    [JsonPropertyName("scopeId")] public string ScopeId { get; set; } = CatalogService.NoScope;

    /// <summary>İlk (veya tek) konu. Birden çok konu seçilerek onaylanan cevaplarda hepsi <see cref="TopicIds"/> içindedir.</summary>
    [JsonPropertyName("topicId")] public string? TopicId { get; set; }

    /// <summary>Cevabın sorulduğu tüm konular. Eski kayıtlarda yoktur; o kayıtlarda yalnızca <see cref="TopicId"/> vardır.</summary>
    [JsonPropertyName("topicIds")] public List<string>? TopicIds { get; set; }

    [JsonIgnore] public List<string> AllTopicIds => TopicIds is { Count: > 0 } ? TopicIds : TopicId != null ? [TopicId] : [];

    /// <summary>Konusu belirtilmemiş kayıt her konuda gösterilir; değilse seçili konulardan biriyle kesişmeli.</summary>
    public bool MatchesTopics(IReadOnlyCollection<string> topicIds) =>
        topicIds.Count == 0 || AllTopicIds.Count == 0 || AllTopicIds.Any(topicIds.Contains);
    [JsonPropertyName("question")] public string Question { get; set; } = "";
    [JsonPropertyName("answer")] public string Answer { get; set; } = "";
    [JsonPropertyName("note")] public string? Note { get; set; }
    [JsonPropertyName("approvedBy")] public string ApprovedBy { get; set; } = "";
    [JsonPropertyName("approvedAt")] public DateTime ApprovedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Cevabın üretildiği mod (fast / balanced / deep). Eski kayıtlarda boştur.</summary>
    [JsonPropertyName("mode")] public string? Mode { get; set; }

    /// <summary>
    /// Cevap doğrulama aşamasından geçti mi. Hızlı modda üretilip onaylanan cevaplar false olur.
    /// Eski kayıtlarda alan yoktur (null): o kayıtlar yalnızca doğrulanmış cevaplardan oluştuğu için doğrulanmış sayılır.
    /// </summary>
    [JsonPropertyName("verified")] public bool? Verified { get; set; }

    [JsonIgnore] public bool IsVerified => Verified ?? true;

    /// <summary>
    /// Onaylayan, cevabı kaydetmeden önce düzenlediyse modelin ürettiği ilk metin. Düzenlenmediyse boştur.
    /// "answer" her zaman analistlere gösterilen (düzenlenmiş) metindir.
    /// </summary>
    [JsonPropertyName("originalAnswer")] public string? OriginalAnswer { get; set; }

    [JsonIgnore] public bool IsEdited => !string.IsNullOrEmpty(OriginalAnswer);

    /// <summary>Cevabın üretilmesinde harcanan token ve maliyet (onay anında kaydedilir; eski kayıtlarda yoktur).</summary>
    [JsonPropertyName("usage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CatalogUsage? Usage { get; set; }

    /// <summary>Onaylayanın beyan ettiği kazanç ve doğruluk (onay penceresi; eski kayıtlarda yoktur).</summary>
    [JsonPropertyName("benefit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AnswerBenefit? Benefit { get; set; }

    /// <summary>
    /// Onaylayan cevabı ne kadar değiştirdi (0 = hiç, 1 = tamamen; kelime bazında). Program hesaplar; beyan edilen
    /// doğruluğun yanında objektif bir gösterge olarak raporlanır.
    /// </summary>
    [JsonPropertyName("editRatio"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? EditRatio { get; set; }

    /// <summary>Onaylayanın e-postası (giriş açıksa). Kendi kaydını açması tekrar kullanım sayılmasın diye.</summary>
    [JsonPropertyName("approvedByEmail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ApprovedByEmail { get; set; }

    /// <summary>Cevabın dayandığı kod parçaları ve onay anındaki parmak izleri.</summary>
    [JsonPropertyName("sources")] public List<SourceRef> Sources { get; set; } = [];

    /// <summary>
    /// Sürüm numarası. Aynı ihale tipinde aynı soru yeniden onaylanınca kayıt yenisiyle değişir, numara bir artar ve
    /// önceki hali <see cref="History"/> listesine eklenir. Eski kayıtlarda alan yoktur: sürüm 1 sayılır.
    /// </summary>
    [JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Version { get; set; }

    [JsonIgnore] public int CurrentVersion => Version ?? 1;

    /// <summary>Önceki sürümler, en yeniden eskiye. Dayanak/parmak izi saklanmaz (kod değişikliği takibi yalnızca güncel sürüm için).</summary>
    [JsonPropertyName("history"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<CatalogVersion>? History { get; set; }

    /// <summary>Cosmos'un eşzamanlılık etiketi: iki kişi aynı soruyu aynı anda onaylarsa sürüm kaybolmasın diye.</summary>
    [JsonPropertyName("_etag"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ETag { get; set; }

    /// <summary>
    /// Okurken bu kayda sürüm olarak katılan diğer kayıtların kimlikleri (sürümleme öncesinde aynı soru ayrı kayıt
    /// olarak kaydedilmişse). Veritabanına yazılmaz; eski bağlantılar (ör. ?open=…) bu kimliklerle de açılır.
    /// </summary>
    [JsonIgnore] public List<string> MergedIds { get; set; } = [];

    /// <summary>
    /// Dayandığı kodun değiştiği tarih (UTC): değişiklik ilk tespit edildiğinde arka plan taraması yazar; kod eski
    /// haline dönerse veya soru yeniden onaylanırsa temizlenir. Değişen dosyanın güncellenme tarihinden tahmin edilir.
    /// </summary>
    [JsonPropertyName("codeChangedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTime? CodeChangedAt { get; set; }

    /// <summary>Bu kaydın şimdiki halinin geçmişe yazılacak kopyası.</summary>
    public CatalogVersion ToVersion() => new()
    {
        Version = CurrentVersion, Question = Question, Answer = Answer, Note = Note, ApprovedBy = ApprovedBy,
        ApprovedAt = ApprovedAt, Mode = Mode, Verified = Verified, OriginalAnswer = OriginalAnswer,
        TopicId = TopicId, TopicIds = TopicIds, Usage = Usage, Benefit = Benefit, EditRatio = EditRatio,
    };
}

/// <summary>
/// Denetim kaydı: katalogda geri alınamaz bir işlem (şimdilik silme) yapıldığında kim, ne zaman, neyi yaptı ve
/// silinen içeriğin tam kopyası. Silinen kural/sürüm gerekirse buradaki kopyadan geri getirilebilir.
/// </summary>
public sealed class AuditRecord
{
    public const string DeleteQuestion = "delete-question";
    public const string DeleteVersion = "delete-version";

    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("scopeId")] public string ScopeId { get; set; } = CatalogService.NoScope;
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    [JsonPropertyName("user")] public string User { get; set; } = "";
    [JsonPropertyName("entryId")] public string EntryId { get; set; } = "";
    [JsonPropertyName("version")] public int? Version { get; set; }
    [JsonPropertyName("question")] public string Question { get; set; } = "";
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
    /// <summary>Soru silindiyse: silinen kaydın tamamı (güncel sürüm, dayanaklar ve tüm geçmiş sürümler).</summary>
    [JsonPropertyName("deletedEntry"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CatalogEntry? DeletedEntry { get; set; }
    /// <summary>Soru silindiyse: veritabanından silinen belge kimlikleri (esas kayıt + birleşen eski kopyalar).</summary>
    [JsonPropertyName("deletedDocIds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? DeletedDocIds { get; set; }
    /// <summary>Tek sürüm silindiyse: silinen sürüm.</summary>
    [JsonPropertyName("deletedVersion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CatalogVersion? DeletedVersion { get; set; }
}

/// <summary>Kural kataloğundaki bir sorunun önceki onaylı sürümü.</summary>
public sealed class CatalogVersion
{
    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("question")] public string Question { get; set; } = "";
    [JsonPropertyName("answer")] public string Answer { get; set; } = "";
    [JsonPropertyName("note")] public string? Note { get; set; }
    [JsonPropertyName("approvedBy")] public string ApprovedBy { get; set; } = "";
    [JsonPropertyName("approvedAt")] public DateTime ApprovedAt { get; set; }
    [JsonPropertyName("mode")] public string? Mode { get; set; }
    [JsonPropertyName("verified")] public bool? Verified { get; set; }
    [JsonPropertyName("originalAnswer")] public string? OriginalAnswer { get; set; }
    [JsonPropertyName("topicId")] public string? TopicId { get; set; }
    [JsonPropertyName("topicIds")] public List<string>? TopicIds { get; set; }
    [JsonPropertyName("usage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CatalogUsage? Usage { get; set; }
    [JsonPropertyName("benefit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AnswerBenefit? Benefit { get; set; }
    [JsonPropertyName("editRatio"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? EditRatio { get; set; }
}

/// <summary>
/// Onaylayanın beyanı: bu bilgiyi programsız öğrenmek ne kadar sürerdi, kimin zamanı, cevap ne kadar doğru, ne için
/// kullanılacak. Rapor sayfası kazanılan süreyi ve doğruluğu buradan hesaplar. Değerler <see cref="BenefitCodes"/>'daki
/// sabit listelerden gelir (sunucu doğrular).
/// </summary>
public sealed class AnswerBenefit
{
    /// <summary>Kazanılan süre (dakika).</summary>
    [JsonPropertyName("savedMinutes")] public int SavedMinutes { get; set; }
    /// <summary>Kimin zamanı: developer / analyst / both.</summary>
    [JsonPropertyName("savedFor")] public string SavedFor { get; set; } = "developer";
    /// <summary>Doğruluk yüzdesi: 100 (tam doğru), 75 (küçük düzeltme), 50 (kısmen).</summary>
    [JsonPropertyName("accuracy")] public int Accuracy { get; set; }
    /// <summary>Kullanım amacı: test / analysis / support / bug / info.</summary>
    [JsonPropertyName("purpose")] public string Purpose { get; set; } = "info";
    /// <summary>Nasıl doğrulandı (isteğe bağlı): self / developer / test.</summary>
    [JsonPropertyName("verifiedBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? VerifiedBy { get; set; }
    /// <summary>İlgili iş kaydı (isteğe bağlı, ör. Azure DevOps work item numarası).</summary>
    [JsonPropertyName("workItem"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? WorkItem { get; set; }
}

/// <summary>Kazanç alanlarının izin verilen değerleri (ekrandaki seçeneklerle aynı).</summary>
public static class BenefitCodes
{
    public static readonly string[] SavedFor = ["developer", "analyst", "both"];
    public static readonly int[] Accuracy = [100, 75, 50];
    public static readonly string[] Purpose = ["test", "analysis", "support", "bug", "info"];
    public static readonly string[] VerifiedBy = ["self", "developer", "test"];
    public const int MaxMinutes = 2400;   // 5 iş günü

    /// <summary>
    /// İki metnin kelime bazında ne kadar farklı olduğu (0-1): düzenleme mesafesi / uzun olanın kelime sayısı.
    /// Çok uzun metinlerde (her biri 4.000 kelimeden fazla) satır kümesi farkıyla yaklaşık hesaplanır.
    /// </summary>
    public static double EditRatio(string original, string edited)
    {
        var a = Words(original);
        var b = Words(edited);
        if (a.Length == 0 && b.Length == 0) return 0;
        if (a.Length > 4000 || b.Length > 4000)
        {
            var la = original.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet();
            var lb = edited.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet();
            var union = la.Union(lb).Count();
            return union == 0 ? 0 : Math.Round(1 - la.Intersect(lb).Count() / (double)union, 3);
        }
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return Math.Round(Math.Min(1, prev[b.Length] / (double)Math.Max(a.Length, b.Length)), 3);
    }

    private static string[] Words(string text) =>
        text.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// Onaylı cevabın üretim maliyeti: modele gönderilen girdi (önbellekten okunan dahil), çıktı, istek sayısı ve
/// onay anındaki fiyatlarla hesaplanan dolar tutarı. Maliyet sunucuda hesaplanır (ekrandan gelen tutar kullanılmaz).
/// </summary>
public sealed class CatalogUsage
{
    [JsonPropertyName("inputTokens")] public long InputTokens { get; set; }
    [JsonPropertyName("cachedTokens")] public long CachedTokens { get; set; }
    [JsonPropertyName("outputTokens")] public long OutputTokens { get; set; }
    [JsonPropertyName("requests")] public int Requests { get; set; }
    [JsonPropertyName("seconds")] public double Seconds { get; set; }
    [JsonPropertyName("costUsd")] public double CostUsd { get; set; }
    [JsonPropertyName("model")] public string? Model { get; set; }
}

/// <summary>Cevabın dayandığı bir kod parçası.</summary>
public sealed class SourceRef
{
    [JsonPropertyName("repo")] public string Repo { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";

    /// <summary>"method": bir metodun tamamı (satır kayması sorun olmaz). "range": metot dışında kalan satır aralığı.</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "method";

    [JsonPropertyName("methodId")] public string? MethodId { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("startLine")] public int StartLine { get; set; }
    [JsonPropertyName("endLine")] public int EndLine { get; set; }

    /// <summary>İçeriğin SHA-256 parmak izi (boşluklar normalize edilerek).</summary>
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
}

/// <summary>Bir katalog kaydının bugünkü koda göre durumu.</summary>
/// <summary>
/// Kodun güncel olup olmadığı. ChangedAt: kod değişikliğinin tarihi: kayda yazılmışsa o (ilk tespit edildiği an,
/// bkz. <see cref="CatalogFreshnessSweeper"/>), yazılmamışsa değişen dosyaların güncellenme tarihinden tahmin.
/// </summary>
public sealed record CatalogFreshness(bool UpToDate, List<string> Changes, DateTime? ChangedAt = null);

/// <summary>
/// Cevaptaki "dosya:satır" referanslarından dayanakları çıkarır ve kod değişip değişmediğini kontrol eder.
/// Model kullanmaz. Metot içindeki referanslar metodun tamamıyla izlenir: dosyanın başka yerine kod eklenip
/// satırlar kaysa bile kayıt yanlışlıkla "değişti" görünmez; yalnızca kuralın dayandığı metot değişirse işaretlenir.
/// </summary>
public sealed partial class SourceTracker(CodeTools tools, CodeMapService codeMap, ScopeService scopes)
{
    [GeneratedRegex(@"(?<path>[A-Za-z0-9_\-./]+\.(?:cs|jsx?|tsx?))(?::(?<a>\d+)(?:\s*[-–]\s*(?<b>\d+))?)")]
    private static partial Regex FileRefRegex();

    // `MetotAdi`, `Sinif.MetotAdi` veya `MetotAdi()` biçiminde ters tırnak içinde geçen adlar.
    [GeneratedRegex(@"`(?<id>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?)(?:\(\))?`")]
    private static partial Regex IdentifierRegex();

    private const int MinUnqualifiedIdentifierLength = 8;

    public List<SourceRef> ExtractSources(string answer, string? scopeId = null)
    {
        var queries = codeMap.Current?.Queries;
        var result = new List<SourceRef>();
        var seen = new HashSet<string>();

        // 1) Cevapta adı geçen metotlar. Kapsam seçiliyse yalnızca kapsamdakiler alınır; aynı adlı çok sayıda
        //    metot varsa (ör. her ihale tipinde) belirsiz olduğu için alınmaz.
        if (queries != null)
        {
            var scope = scopes.Build(scopeId == CatalogService.NoScope ? null : scopeId, (string?)null);
            foreach (var id in IdentifierRegex().Matches(answer).Select(m => m.Groups["id"].Value).Distinct())
            {
                var qualified = id.Contains('.');
                if (!qualified && id.Length < MinUnqualifiedIdentifierLength) continue;
                var candidates = queries.FindMethods(id);
                if (scope.HasFileScope)
                    candidates = candidates.Where(c => scope.Files.Contains($"{c.Repo}|{c.File}")).ToList();
                if (candidates.Count == 0 || candidates.Count > 2) continue;

                foreach (var method in candidates)
                {
                    var lines = tools.ReadLines(method.Repo, method.File);
                    if (lines == null || method.EndLine > lines.Length || !seen.Add(method.Id)) continue;
                    result.Add(new SourceRef
                    {
                        Repo = method.Repo, Path = method.File, Kind = "method", MethodId = method.Id,
                        Label = $"{method.Type}.{method.Name}",
                        StartLine = method.StartLine, EndLine = method.EndLine,
                        Hash = Hash(lines, method.StartLine, method.EndLine),
                    });
                }
            }
        }

        // 2) "dosya:satır" referansları

        foreach (Match m in FileRefRegex().Matches(answer))
        {
            var resolved = tools.ResolveFile(m.Groups["path"].Value);
            if (resolved == null) continue;
            var (repo, path) = resolved.Value;
            var lines = tools.ReadLines(repo, path);
            if (lines == null) continue;

            var a = int.Parse(m.Groups["a"].Value);
            var b = m.Groups["b"].Success ? int.Parse(m.Groups["b"].Value) : a;
            if (b < a) (a, b) = (b, a);
            if (a < 1 || a > lines.Length) continue;
            b = Math.Min(b, lines.Length);

            var method = queries?.MethodAt(repo, path, a);
            if (method != null && b <= method.EndLine)
            {
                if (!seen.Add(method.Id)) continue;
                result.Add(new SourceRef
                {
                    Repo = repo, Path = path, Kind = "method", MethodId = method.Id,
                    Label = $"{method.Type}.{method.Name}",
                    StartLine = method.StartLine, EndLine = method.EndLine,
                    Hash = Hash(lines, method.StartLine, method.EndLine),
                });
            }
            else
            {
                if (!seen.Add($"{repo}|{path}|{a}-{b}")) continue;
                result.Add(new SourceRef
                {
                    Repo = repo, Path = path, Kind = "range",
                    Label = $"{System.IO.Path.GetFileName(path)}:{a}-{b}",
                    StartLine = a, EndLine = b,
                    Hash = Hash(lines, a, b),
                });
            }
        }
        return result;
    }

    public CatalogFreshness Check(CatalogEntry entry)
    {
        var queries = codeMap.Current?.Queries;
        var changes = new List<string>();
        DateTime? fileChanged = null;
        void Touch(SourceRef s)
        {
            var t = tools.LastWriteTimeUtc(s.Repo, s.Path);
            if (t != null && (fileChanged == null || t > fileChanged)) fileChanged = t;
        }

        foreach (var s in entry.Sources)
        {
            var lines = tools.ReadLines(s.Repo, s.Path);
            if (lines == null)
            {
                changes.Add($"{s.Label}: dosya bulunamadı ({s.Repo}/{s.Path})");
                continue;
            }

            if (s.Kind == "method" && s.MethodId != null)
            {
                var method = queries?.MethodById(s.MethodId);
                if (method == null)
                {
                    changes.Add($"{s.Label}: metot bulunamadı (silinmiş, taşınmış veya kod haritası eski)");
                    continue;
                }
                if (method.EndLine > lines.Length || Hash(lines, method.StartLine, method.EndLine) != s.Hash)
                {
                    changes.Add($"{s.Label}: metodun içeriği değişti ({s.Repo}/{s.Path}:{method.StartLine})");
                    Touch(s);
                }
            }
            else if (s.EndLine > lines.Length || Hash(lines, s.StartLine, s.EndLine) != s.Hash)
            {
                changes.Add($"{s.Label}: satırların içeriği değişti");
                Touch(s);
            }
        }
        if (changes.Count == 0) return new CatalogFreshness(true, changes);
        // Kayda yazılmış tespit tarihi esas; yoksa dosya tarihinden tahmin. Dosya onaydan eskiyse tarih bilinmiyor:
        // bu, kodun değiştiğini değil, bu bilgisayardaki kodun onaylanan koddan farklı (eski) olduğunu gösterir.
        var recorded = entry.CodeChangedAt is { } r && r > entry.ApprovedAt ? r : (DateTime?)null;
        var estimate = fileChanged is { } f && f > entry.ApprovedAt ? (f > DateTime.UtcNow ? DateTime.UtcNow : f) : (DateTime?)null;
        return new CatalogFreshness(false, changes, recorded ?? estimate);
    }

    private static string Hash(string[] lines, int start, int end)
    {
        var text = string.Join("\n", lines[(start - 1)..end].Select(l => l.Trim()));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

/// <summary>
/// Sorulan soruyu katalogdaki onaylı sorularla karşılaştırır. Model kullanmaz.
/// - Aynı: büyük/küçük harf, noktalama ve boşluk farkları dışında birebir aynı soru.
/// - Benzer: anlamlı kelimelerin örtüşmesi yüksek olan soru (Türkçe ekler için kelime kökü yaklaşık alınır).
/// </summary>
public static partial class QuestionMatcher
{
    private static readonly System.Globalization.CultureInfo Tr = new("tr-TR");

    // Soru kalıpları ve bağlaçlar: anlamı belirlemedikleri için karşılaştırmaya katılmaz.
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "ve", "veya", "ile", "bir", "bu", "şu", "o", "da", "de", "mi", "mı", "mu", "mü", "ne", "neler", "nedir",
        "nelerdir", "nasıl", "nasil", "hangi", "hangisi", "için", "icin", "olan", "olarak", "gibi", "kadar", "çalışır",
        "calisir", "işler", "isler", "olur", "var", "yok", "ise", "ki", "en", "daha", "her", "tüm", "tum", "sırasıyla",
        "anlat", "açıkla", "acikla", "nedir?", "midir", "mıdır",
    };

    [GeneratedRegex(@"[^\p{L}\p{Nd}\s/]")]
    private static partial Regex Punctuation();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // Türkçe küçültmede "I" → "ı" olur ("MIN" → "mın"); karşılaştırmada ı/i farkı yok sayılır.
    public static string Normalize(string text) =>
        Spaces().Replace(Punctuation().Replace(text.ToLower(Tr).Replace('ı', 'i'), " "), " ").Trim();

    /// <summary>Kelime kökü yaklaşığı: Türkçe ekler (-ları, -nde, -ının...) için ilk 5 harf.</summary>
    private static HashSet<string> Terms(string text) =>
        Normalize(text).Replace("/", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 1 && !StopWords.Contains(w))
            .Select(w => w.Length > 5 ? w[..5] : w)
            .ToHashSet(StringComparer.Ordinal);

    public static bool IsSame(string a, string b) => Normalize(a) == Normalize(b);

    /// <summary>
    /// Katalog metin araması: aranan kelimelerin HEPSİ metinde geçmeli (büyük/küçük harf, ı/i ve noktalama farkı yok sayılır).
    /// </summary>
    public static bool ContainsAllTerms(string text, IReadOnlyList<string> normalizedTerms)
    {
        var normalized = Normalize(text);
        return normalizedTerms.All(t => normalized.Contains(t, StringComparison.Ordinal));
    }

    public static List<string> SearchTerms(string query) =>
        Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t.Length > 1).Distinct().ToList();

    /// <summary>Metinde ilk eşleşmenin çevresinden kısa bir alıntı (ekranda gösterilir).</summary>
    public static string? Snippet(string text, IReadOnlyList<string> normalizedTerms, int radius = 90)
    {
        // Normalize, ı→i ve küçültme dışında karakter sayısını korumadığı için eşleşmeyi orijinal metinde
        // Türkçe kültürüyle büyük/küçük harf duyarsız arıyoruz.
        var compare = Tr.CompareInfo;
        foreach (var term in normalizedTerms)
        {
            var index = compare.IndexOf(text, term, System.Globalization.CompareOptions.IgnoreCase);
            if (index < 0) index = compare.IndexOf(text, term.Replace('i', 'ı'), System.Globalization.CompareOptions.IgnoreCase);
            if (index < 0) continue;
            var start = Math.Max(0, index - radius);
            var end = Math.Min(text.Length, index + term.Length + radius);
            // Markdown işaretlerini (#, *, `, >, |) alıntıdan temizle.
            var snippet = Spaces().Replace(Regex.Replace(text[start..end], @"[#*`>|]+", " "), " ").Trim();
            return (start > 0 ? "… " : "") + snippet + (end < text.Length ? " …" : "");
        }
        return null;
    }

    /// <summary>
    /// Sorulan soru ile bir katalog kaydı arasındaki benzerlik (0-1). İki ölçünün büyüğü alınır:
    /// - Soru benzerliği (Jaccard): iki sorunun anlamlı kelimeleri ne kadar örtüşüyor.
    /// - Kapsama: sorudaki anlamlı kelimelerin ne kadarı kaydın sorusunda veya cevabında geçiyor. Aynı şeyi farklı
    ///   kelimelerle soran soruları yakalar; cevap metni uzun olduğu için ağırlığı düşüktür (en fazla 0,7) ve
    ///   tek başına otomatik açma eşiğini geçemez, yalnızca öneri listesine sokar.
    /// </summary>
    public static double Score(string query, string entryQuestion, string entryAnswer)
    {
        var q = Terms(query);
        if (q.Count == 0) return 0;
        var jaccard = Similarity(query, entryQuestion);
        if (q.Count < 3) return jaccard;   // çok kısa sorularda kapsama yanıltıcı olur

        var analystPart = entryAnswer;
        var tech = entryAnswer.IndexOf(AnalystAgent.TechnicalSectionHeading, StringComparison.Ordinal);
        if (tech >= 0) analystPart = entryAnswer[..tech];   // kod terimleri eşleşmeyi şişirmesin
        var known = Terms(entryQuestion);
        known.UnionWith(Terms(analystPart));
        var coverage = (double)q.Count(t => HasMatch(t, known)) / q.Count;
        return Math.Max(jaccard, 0.7 * coverage);
    }

    /// <summary>0-1 arası benzerlik (Jaccard): ortak anlamlı kelime / toplam anlamlı kelime.</summary>
    public static double Similarity(string a, string b)
    {
        var ta = Terms(a);
        var tb = Terms(b);
        if (ta.Count == 0 || tb.Count == 0) return 0;
        var common = Math.Min(ta.Count(t => HasMatch(t, tb)), tb.Count(t => HasMatch(t, ta)));
        return (double)common / (ta.Count + tb.Count - common);
    }

    /// <summary>
    /// İki kelime kökü aynı sayılır mı: birebir aynıysa ya da ilk 4 harfi ortaksa. Türkçe eklerde kök
    /// yaklaşığının son harfi değişebildiği için ("sırasında" → "siras", "sırayla" → "siray") gerekir.
    /// </summary>
    private static bool HasMatch(string term, HashSet<string> others)
    {
        if (others.Contains(term)) return true;
        if (term.Length < 4) return false;
        var prefix = term[..4];
        return others.Any(o => o.Length >= 4 && o.StartsWith(prefix, StringComparison.Ordinal));
    }
}

/// <summary>Kural kataloğunu Azure Cosmos DB'de saklar.</summary>
public sealed class CatalogService(CatalogOptions options, ILogger<CatalogService> logger) : IDisposable
{
    public const string NoScope = "genel";

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CosmosClient? _client;
    private Container? _container;
    private Container? _audit;

    public bool IsConfigured => options.IsConfigured;

    /// <summary>
    /// Onaylı kurallar; aynı ihale tipinde aynı soru tek kayıtta toplanır (bkz. <see cref="GroupVersions"/>).
    /// Konu filtresi birleştirmeden sonra uygulanır: farklı konuyla kaydedilmiş eski kopya da sürüm olarak görünür.
    /// </summary>
    public async Task<List<CatalogEntry>> ListAsync(string? scopeId, string? topicId, CancellationToken ct)
    {
        var grouped = GroupVersions(await ListRawAsync(scopeId, ct));
        return string.IsNullOrEmpty(topicId) ? grouped : grouped.Where(e => e.AllTopicIds.Contains(topicId)).ToList();
    }

    /// <summary>
    /// Sürümleme gelmeden önce aynı soru birden çok kez kaydedilmiş olabilir. Okurken bunlar tek kayıtta birleşir:
    /// en son onaylanan esas kayıttır, diğerleri (ve onların geçmişi) onay tarihine göre sıralanıp sürüm 1, 2, …
    /// olarak numaralanır. Veritabanındaki kayıtlar değiştirilmez ve silinmez; o soru yeniden onaylanınca birleşik
    /// geçmiş esas kayda yazılır. Aynı sürüm iki kez görünmesin diye onay zamanı + onaylayan ile tekilleştirilir.
    /// </summary>
    public static List<CatalogEntry> GroupVersions(IEnumerable<CatalogEntry> raw) => raw
        .GroupBy(e => (e.ScopeId, QuestionMatcher.Normalize(e.Question)))
        .Select(g => g.Count() == 1 ? g.First() : MergeVersions(g.ToList()))
        .OrderByDescending(e => e.ApprovedAt)
        .ToList();

    private static CatalogEntry MergeVersions(List<CatalogEntry> copies)
    {
        var primary = copies.OrderByDescending(e => e.ApprovedAt).ThenByDescending(e => e.CurrentVersion).First();
        var current = (primary.ApprovedAt.Ticks, primary.ApprovedBy);
        var older = copies.Where(e => e != primary)
            .SelectMany(e => new[] { e.ToVersion() }.Concat(e.History ?? []))
            .Concat(primary.History ?? [])
            .Where(v => (v.ApprovedAt.Ticks, v.ApprovedBy) != current)
            .DistinctBy(v => (v.ApprovedAt.Ticks, v.ApprovedBy))
            .OrderBy(v => v.ApprovedAt)
            .ToList();
        for (var i = 0; i < older.Count; i++) older[i].Version = i + 1;
        primary.Version = older.Count + 1;
        older.Reverse();   // en yeniden eskiye
        primary.History = older;
        primary.MergedIds = copies.Where(e => e != primary).Select(e => e.Id).ToList();
        return primary;
    }

    private async Task<List<CatalogEntry>> ListRawAsync(string? scopeId, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var query = new QueryDefinition("SELECT * FROM c ORDER BY c.approvedAt DESC");

        var requestOptions = new QueryRequestOptions();
        if (!string.IsNullOrEmpty(scopeId))
            requestOptions.PartitionKey = new PartitionKey(scopeId);

        var result = new List<CatalogEntry>();
        using var iterator = container.GetItemQueryIterator<CatalogEntry>(query, requestOptions: requestOptions);
        while (iterator.HasMoreResults)
            result.AddRange(await iterator.ReadNextAsync(ct));
        return result;
    }

    /// <summary>Kayıt, aynı sorunun diğer kopyalarıyla birleşmiş haliyle (sürümleriyle) döner; birleşen kopyanın kimliğiyle de bulunur.</summary>
    public async Task<CatalogEntry?> GetAsync(string scopeId, string id, CancellationToken ct) =>
        (await ListAsync(scopeId, null, ct)).FirstOrDefault(e => e.Id == id || e.MergedIds.Contains(id));

    /// <summary>
    /// Soruyu tüm sürümleriyle siler: esas kayıt ve okurken ona birleşen eski kopyalar (aynı sorunun sürümleme öncesi
    /// kayıtları). Silinen sürüm sayısını döner; kayıt yoksa null. Geri alınamaz.
    /// </summary>
    public async Task<int?> DeleteQuestionAsync(string scopeId, string id, string deletedBy, CancellationToken ct)
    {
        var entry = await GetAsync(scopeId, id, ct);
        if (entry == null) return null;
        var container = await GetContainerAsync(ct);
        // Önce denetim kaydı (silinen içeriğin tam kopyasıyla); yazılamazsa hata fırlar ve hiçbir şey silinmez.
        await WriteAuditAsync(new AuditRecord
        {
            ScopeId = scopeId, Action = AuditRecord.DeleteQuestion, EntryId = entry.Id, Version = entry.CurrentVersion,
            Question = entry.Question, User = deletedBy,
            Detail = $"Soru tüm sürümleriyle silindi ({1 + (entry.History?.Count ?? 0)} sürüm).",
            DeletedEntry = entry, DeletedDocIds = [entry.Id, .. entry.MergedIds],
        }, ct);
        foreach (var docId in new[] { entry.Id }.Concat(entry.MergedIds))
        {
            try { await container.DeleteItemAsync<CatalogEntry>(docId, new PartitionKey(scopeId), cancellationToken: ct); }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { /* bu arada silinmiş */ }
        }
        return 1 + (entry.History?.Count ?? 0);
    }

    /// <summary>
    /// Bir önceki sürümü siler; güncel sürüme ve diğer sürümlere dokunmaz. Sürüm, esas kaydın geçmişinden çıkarılır;
    /// sürümleme öncesinden kalan ayrı bir kopyaysa o kopya silinir. Sürümler onay zamanı + onaylayan ile eşleştirilir.
    /// Güncel sürüm buradan silinemez (o, sorunun tamamını silmek demektir). Sonuç: false = sürüm bulunamadı.
    /// </summary>
    public async Task<bool> DeleteVersionAsync(string scopeId, string id, int version, string deletedBy, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var audited = false;
        for (var attempt = 1; ; attempt++)
        {
            var entry = await GetAsync(scopeId, id, ct);
            var target = entry?.History?.FirstOrDefault(v => v.Version == version);
            if (entry == null || target == null) return false;
            var key = (target.ApprovedAt.Ticks, target.ApprovedBy);

            // Önce denetim kaydı (silinen sürümün tam kopyası); yazılamazsa hiçbir şey silinmez. Yeniden denemede tekrar yazılmaz.
            if (!audited)
            {
                await WriteAuditAsync(new AuditRecord
                {
                    ScopeId = scopeId, Action = AuditRecord.DeleteVersion, EntryId = entry.Id, Version = target.Version,
                    Question = entry.Question, User = deletedBy,
                    Detail = $"Sürüm {target.Version} silindi (güncel sürüm {entry.CurrentVersion} ve diğerleri kaldı).",
                    DeletedVersion = target,
                }, ct);
                audited = true;
            }

            // 1) Sürümleme öncesinden kalan ayrı kopya ise o kopyayı sil.
            foreach (var docId in entry.MergedIds)
            {
                CatalogEntry copy;
                try { copy = (await container.ReadItemAsync<CatalogEntry>(docId, new PartitionKey(scopeId), cancellationToken: ct)).Resource; }
                catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { continue; }
                if ((copy.ApprovedAt.Ticks, copy.ApprovedBy) == key)
                    await container.DeleteItemAsync<CatalogEntry>(docId, new PartitionKey(scopeId), cancellationToken: ct);
            }

            // 2) Esas kaydın kayıtlı geçmişinde varsa oradan çıkar (eşzamanlı yazımda ETag ile tekrar dene).
            CatalogEntry raw;
            try { raw = (await container.ReadItemAsync<CatalogEntry>(entry.Id, new PartitionKey(scopeId), cancellationToken: ct)).Resource; }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return true; }
            if (raw.History == null || !raw.History.Any(v => (v.ApprovedAt.Ticks, v.ApprovedBy) == key)) return true;
            var etag = raw.ETag;
            raw.History = raw.History.Where(v => (v.ApprovedAt.Ticks, v.ApprovedBy) != key).ToList();
            if (raw.History.Count == 0) raw.History = null;
            raw.ETag = null;
            try
            {
                await container.ReplaceItemAsync(raw, raw.Id, new PartitionKey(scopeId), new ItemRequestOptions { IfMatchEtag = etag }, ct);
                return true;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed && attempt < 3) { }
        }
    }

    /// <summary>Yalnızca kod değişikliği tarihini günceller (kaydın geri kalanına dokunmaz). null: alanı siler.</summary>
    public async Task SetCodeChangedAtAsync(string scopeId, string id, DateTime? value, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var op = value is { } v ? PatchOperation.Set("/codeChangedAt", v) : PatchOperation.Remove("/codeChangedAt");
        await container.PatchItemAsync<CatalogEntry>(id, new PartitionKey(scopeId), [op], cancellationToken: ct);
    }

    /// <summary>Denetim kaydı yazar (audit container). Hata fırlatır: çağıran işlem kayıtsız devam etmemeli.</summary>
    public async Task WriteAuditAsync(AuditRecord record, CancellationToken ct)
    {
        await GetContainerAsync(ct);
        await _audit!.CreateItemAsync(record, new PartitionKey(record.ScopeId), cancellationToken: ct);
    }

    /// <summary>Son denetim kayıtları (en yeniden eskiye); ihale tipi verilirse yalnızca o bölüm.</summary>
    public async Task<List<AuditRecord>> ListAuditAsync(string? scopeId, int limit, CancellationToken ct)
    {
        await GetContainerAsync(ct);
        var query = new QueryDefinition("SELECT TOP @n * FROM c ORDER BY c.at DESC").WithParameter("@n", Math.Clamp(limit, 1, 500));
        var requestOptions = new QueryRequestOptions();
        if (!string.IsNullOrEmpty(scopeId)) requestOptions.PartitionKey = new PartitionKey(scopeId);
        var result = new List<AuditRecord>();
        using var iterator = _audit!.GetItemQueryIterator<AuditRecord>(query, requestOptions: requestOptions);
        while (iterator.HasMoreResults) result.AddRange(await iterator.ReadNextAsync(ct));
        return result;
    }

    public async Task<CatalogEntry> SaveAsync(CatalogEntry entry, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        return (await container.UpsertItemAsync(entry, new PartitionKey(entry.ScopeId), cancellationToken: ct)).Resource;
    }

    /// <summary>
    /// Sürümlü kayıt: aynı ihale tipinde aynı soru (büyük/küçük harf, boşluk ve noktalama farkı gözetilmez) zaten
    /// varsa yeni cevap o kaydın yeni sürümü olur; önceki hali geçmişe eklenir. Yoksa sürüm 1 olarak yeni kayıt açılır.
    /// İki kişi aynı anda onaylarsa (ETag çakışması) kayıt yeniden okunup tekrar denenir; hiçbir sürüm kaybolmaz.
    /// </summary>
    public async Task<CatalogEntry> SaveVersionAsync(CatalogEntry entry, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        for (var attempt = 1; ; attempt++)
        {
            // Aynı soru birden çok kez (sürümleme öncesinde) kaydedilmişse en son onaylanan esas alınır.
            var existing = (await ListAsync(entry.ScopeId, null, ct))
                .Where(e => QuestionMatcher.IsSame(e.Question, entry.Question))
                .OrderByDescending(e => e.ApprovedAt)
                .FirstOrDefault();
            if (existing == null)
            {
                entry.Version = 1;
                entry.History = null;
                entry.ETag = null;
                return (await container.CreateItemAsync(entry, new PartitionKey(entry.ScopeId), cancellationToken: ct)).Resource;
            }

            entry.Id = existing.Id;
            entry.Version = existing.CurrentVersion + 1;
            entry.History = [existing.ToVersion(), .. existing.History ?? []];
            entry.ETag = null;
            try
            {
                return (await container.ReplaceItemAsync(entry, entry.Id, new PartitionKey(entry.ScopeId),
                    new ItemRequestOptions { IfMatchEtag = existing.ETag }, ct)).Resource;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed && attempt < 3)
            {
                // Bu arada başkası yeni sürüm kaydetti: güncel hali okuyup onun üzerine sürüm ekle.
            }
        }
    }

    private async Task<Container> GetContainerAsync(CancellationToken ct)
    {
        if (!options.IsConfigured)
            throw new InvalidOperationException("Katalog yapılandırılmadı (Catalog:Endpoint boş).");
        if (_container != null) return _container;

        await _initLock.WaitAsync(ct);
        try
        {
            if (_container != null) return _container;

            var clientOptions = new CosmosClientOptions
            {
                ApplicationName = "CodeAnalyst",
                UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(),
            };
            _client = string.IsNullOrWhiteSpace(options.Key)
                ? new CosmosClient(options.Endpoint, new DefaultAzureCredential(), clientOptions)
                : new CosmosClient(options.Endpoint, options.Key, clientOptions);

            try
            {
                // Anahtarla bağlanıldığında veritabanı ve kapsayıcı yoksa oluşturulur.
                // (Entra ID ile bu işlem yetki gerektirir; yoksa Azure'da önceden oluşturulmuş olmalıdır.)
                Database db = await _client.CreateDatabaseIfNotExistsAsync(options.Database, cancellationToken: ct);
                _audit = await db.CreateContainerIfNotExistsAsync(options.AuditContainer, "/scopeId", cancellationToken: ct);
                _container = await db.CreateContainerIfNotExistsAsync(options.Container, "/scopeId", cancellationToken: ct);
            }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                logger.LogWarning("Cosmos veritabanı/kapsayıcı oluşturulamadı ({Status}); var olduğu varsayılıyor.", ex.StatusCode);
                _audit = _client.GetContainer(options.Database, options.AuditContainer);
                _container = _client.GetContainer(options.Database, options.Container);
            }

            logger.LogInformation("Kural kataloğu bağlandı: {Database}/{Container}", options.Database, options.Container);
            return _container;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public void Dispose() => _client?.Dispose();
}
