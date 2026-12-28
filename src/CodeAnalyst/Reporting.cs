using System.Globalization;
using System.Text.Json.Serialization;

namespace CodeAnalyst;

/// <summary>
/// Kazancın dolar karşılığı için saat maliyetleri (yönetici rapor sayfasından değiştirir; Cosmos'ta tek kayıt).
/// Girilmemişse 0'dır: rapor süreyi gösterir, dolar karşılığını göstermez.
/// </summary>
public sealed class ReportRates
{
    public const string DocId = "report-rates";
    public const string Partition = "__settings__";
    [JsonPropertyName("id")] public string Id { get; set; } = DocId;
    [JsonPropertyName("month")] public string Month { get; set; } = Partition;
    [JsonPropertyName("developerHourlyUsd")] public double DeveloperHourlyUsd { get; set; }
    [JsonPropertyName("analystHourlyUsd")] public double AnalystHourlyUsd { get; set; }
    [JsonPropertyName("changedBy")] public string? ChangedBy { get; set; }
    [JsonPropertyName("changedAt")] public DateTimeOffset? ChangedAt { get; set; }
}

/// <summary>Rapor sayfasının bir ayı. Süreler dakika; dolar karşılığını ekran saat maliyetleriyle hesaplar.</summary>
public sealed class ReportMonth
{
    public string Month { get; set; } = "";
    /// <summary>Modele sorulan soru sayısı ve model maliyeti (kota kayıtlarından; katalogdan gelen cevaplar dahil değil).</summary>
    public int Questions { get; set; }
    public double ModelCostUsd { get; set; }
    /// <summary>Maliyet kaydı eklenmeden önceki kullanımın ortalama fiyatla tahmini (ModelCostUsd'ye dahil).</summary>
    public double ModelCostEstimatedUsd { get; set; }
    public int Approvals { get; set; }
    public int ApprovalsWithBenefit { get; set; }
    /// <summary>Onaylanan cevapların üretim maliyeti (onay anında kaydedilen).</summary>
    public double ApprovedAnswerCostUsd { get; set; }
    public int ApprovalMinutesDeveloper { get; set; }
    public int ApprovalMinutesAnalyst { get; set; }
    public int ReuseUsed { get; set; }
    public int ReuseUsedWithBenefit { get; set; }
    public int ReuseMinutesDeveloper { get; set; }
    public int ReuseMinutesAnalyst { get; set; }
    /// <summary>"Kod değişti" işaretliyken kullanılan cevaplar (kazanca dahil, ayrıca gösterilir).</summary>
    public int ReuseUsedCodeChanged { get; set; }
    public int NotThis { get; set; }
    public int Reask { get; set; }
    public int Views { get; set; }
    public int AccuracySum { get; set; }
    public int AccuracyCount { get; set; }
    public double EditRatioSum { get; set; }
    public int EditRatioCount { get; set; }
    public Dictionary<int, int> AccuracyCounts { get; set; } = [];
}

/// <summary>Kırılım satırı (ihale tipi, konu, amaç, kişi).</summary>
public sealed class ReportGroup
{
    public string Key { get; set; } = "";
    public string? Label { get; set; }
    public int Approvals { get; set; }
    public int ReuseUsed { get; set; }
    public int MinutesDeveloper { get; set; }
    public int MinutesAnalyst { get; set; }
    public int AccuracySum { get; set; }
    public int AccuracyCount { get; set; }
}

public sealed class ReportEntry
{
    public string ScopeId { get; set; } = "";
    public string Id { get; set; } = "";
    public string Question { get; set; } = "";
    public int Used { get; set; }
    public int Reask { get; set; }
    public int NotThis { get; set; }
    public int SavedMinutes { get; set; }
    public string? SavedFor { get; set; }
    public double? Trust => Used + Reask == 0 ? null : Math.Round(Used / (double)(Used + Reask), 3);
}

/// <summary>
/// Yönetim raporu: onaylı cevapların beyan edilen kazancı, tekrar kullanımlar ve model maliyeti, ay ay ve
/// kırılımlarla. Kaynaklar: katalog (onaylar ve sürümleri), kullanım kayıtları (tekrar kullanım), kota (maliyet).
/// </summary>
public sealed class ReportService(CatalogService catalog, CatalogReuseService reuse, QuotaService quota, PricingOptions pricing)
{
    private static readonly TimeZoneInfo Turkey = FindTurkey();

    public async Task<ReportRates> GetRatesAsync(CancellationToken ct) =>
        await reuse.GetSettingAsync<ReportRates>(ReportRates.DocId, ct) ?? new ReportRates();

    public async Task<ReportRates> SetRatesAsync(double developer, double analyst, string changedBy, CancellationToken ct)
    {
        var rates = new ReportRates { DeveloperHourlyUsd = developer, AnalystHourlyUsd = analyst, ChangedBy = changedBy, ChangedAt = DateTimeOffset.UtcNow };
        await reuse.SaveSettingAsync(rates, ct);
        return rates;
    }

    /// <summary>"from".."to" aylarını (ikisi dahil, "yyyy-MM") kapsayan rapor.</summary>
    public async Task<object> BuildAsync(string from, string to, CancellationToken ct)
    {
        var months = MonthsBetween(from, to);
        var byMonth = months.ToDictionary(m => m, m => new ReportMonth { Month = m });
        var scopes = new Dictionary<string, ReportGroup>();
        var topics = new Dictionary<string, ReportGroup>();
        var purposes = new Dictionary<string, ReportGroup>();
        var people = new Dictionary<string, ReportGroup>(StringComparer.OrdinalIgnoreCase);
        var entries = new Dictionary<string, ReportEntry>();

        // 1) Onaylar: güncel sürüm ve geçmiş sürümler; her onay kendi beyanıyla sayılır.
        var catalogEntries = await catalog.ListAsync(null, null, ct);
        foreach (var e in catalogEntries)
        {
            var approvals = new List<(DateTime At, AnswerBenefit? Benefit, CatalogUsage? Usage, double? EditRatio, string By, List<string>? Topics)>
                { (e.ApprovedAt, e.Benefit, e.Usage, e.EditRatio, e.ApprovedBy, e.AllTopicIds) };
            foreach (var v in e.History ?? [])
                approvals.Add((v.ApprovedAt, v.Benefit, v.Usage, v.EditRatio, v.ApprovedBy,
                    v.TopicIds is { Count: > 0 } ? v.TopicIds : v.TopicId != null ? [v.TopicId] : e.AllTopicIds));
            foreach (var a in approvals)
            {
                if (!byMonth.TryGetValue(MonthOf(a.At), out var m)) continue;
                m.Approvals++;
                if (a.Usage != null) m.ApprovedAnswerCostUsd += a.Usage.CostUsd;
                if (a.EditRatio is { } er) { m.EditRatioSum += er; m.EditRatioCount++; }
                var (dev, analyst) = Split(a.Benefit?.SavedMinutes ?? 0, a.Benefit?.SavedFor);
                if (a.Benefit is { } b)
                {
                    m.ApprovalsWithBenefit++;
                    m.ApprovalMinutesDeveloper += dev;
                    m.ApprovalMinutesAnalyst += analyst;
                    m.AccuracySum += b.Accuracy; m.AccuracyCount++;
                    m.AccuracyCounts[b.Accuracy] = m.AccuracyCounts.GetValueOrDefault(b.Accuracy) + 1;
                    AddGroup(purposes, b.Purpose, null, approvals: 1, dev, analyst, b.Accuracy);
                }
                AddGroup(scopes, e.ScopeId, null, approvals: 1, dev, analyst, a.Benefit?.Accuracy);
                foreach (var t in a.Topics ?? []) AddGroup(topics, t, null, approvals: 1, dev, analyst, a.Benefit?.Accuracy);
                AddGroup(people, a.By, a.By, approvals: 1, dev, analyst, a.Benefit?.Accuracy);
            }
        }
        var questionOf = catalogEntries.ToDictionary(e => $"{e.ScopeId}|{e.Id}", e => e.Question);

        // 2) Tekrar kullanımlar (her kayıt gösterim anındaki kazanç beyanıyla). Silinmiş sorunun kullanımları sayılmaz:
        // soru silinince onayları da rapordan çıkar (katalogda yoktur), kullanımları da aynı şekilde çıkar.
        foreach (var month in months)
            foreach (var r in await reuse.ListAsync(month, ct))
            {
                var key = $"{r.ScopeId}|{r.EntryId}";
                if (!questionOf.TryGetValue(key, out var question)) continue;
                var m = byMonth[month];
                if (r.Kind == ReuseRecord.KindView) { m.Views++; continue; }
                if (!entries.TryGetValue(key, out var entry))
                    entries[key] = entry = new ReportEntry { ScopeId = r.ScopeId, Id = r.EntryId, Question = question };
                switch (r.Status)
                {
                    case ReuseRecord.StatusNotThis: m.NotThis++; entry.NotThis++; continue;
                    case ReuseRecord.StatusReask: m.Reask++; entry.Reask++; continue;
                }
                m.ReuseUsed++;
                entry.Used++;
                entry.SavedMinutes = r.SavedMinutes;
                entry.SavedFor = r.SavedFor;
                if (!r.CodeUpToDate) m.ReuseUsedCodeChanged++;
                var (dev, analyst) = Split(r.SavedMinutes, r.SavedFor);
                if (r.SavedMinutes > 0) m.ReuseUsedWithBenefit++;
                m.ReuseMinutesDeveloper += dev;
                m.ReuseMinutesAnalyst += analyst;
                AddGroup(scopes, r.ScopeId, null, approvals: 0, dev, analyst, null, reuse: 1);
                foreach (var t in r.TopicIds) AddGroup(topics, t, null, approvals: 0, dev, analyst, null, reuse: 1);
                AddGroup(people, r.UserName ?? r.User, r.UserName ?? r.User, approvals: 0, dev, analyst, null, reuse: 1);
            }

        // 3) Model maliyeti ve soru sayısı (kota kayıtları). Maliyeti ölçülmemiş eski kullanım ortalama fiyatla tahmin edilir.
        var users = await quota.ListAsync(ct);
        long measuredTokens = 0; double measuredCost = 0;
        foreach (var (u, _) in users)
            foreach (var usage in u.Months.Values) { measuredTokens += usage.CostTokens; measuredCost += usage.CostUsd; }
        var usdPerToken = measuredTokens >= 50_000 && measuredCost > 0
            ? measuredCost / measuredTokens
            : (pricing.InputUsdPerMillion * 0.97 + pricing.OutputUsdPerMillion * 0.03) / 1_000_000d;
        foreach (var (u, _) in users)
            foreach (var (month, usage) in u.Months)
            {
                if (!byMonth.TryGetValue(month, out var m)) continue;
                var estimated = Math.Max(0, usage.Tokens - usage.CostTokens) * usdPerToken;
                m.Questions += usage.Questions;
                m.ModelCostUsd += usage.CostUsd + estimated;
                m.ModelCostEstimatedUsd += estimated;
            }

        var used = entries.Values.Where(e => e.Used > 0).OrderByDescending(e => e.Used).ThenByDescending(e => e.SavedMinutes).Take(10).ToList();
        var lowTrust = entries.Values.Where(e => e.Used + e.Reask >= 3 && e.Trust < 0.7).OrderBy(e => e.Trust).Take(10).ToList();
        return new
        {
            from = months[0], to = months[^1],
            pricingModel = pricing.Model,
            monthly = months.Select(m => byMonth[m]),
            byScope = Ordered(scopes), byTopic = Ordered(topics), byPurpose = Ordered(purposes), byPerson = Ordered(people),
            topReused = used, lowTrust,
        };
    }

    // "İkisi" seçildiyse süre hem yazılımcıya hem analiste yazılır (ikisinin de zamanı kazanıldı).
    private static (int Developer, int Analyst) Split(int minutes, string? savedFor) => savedFor switch
    {
        "analyst" => (0, minutes),
        "both" => (minutes, minutes),
        "developer" => (minutes, 0),
        _ => (0, 0),
    };

    private static void AddGroup(Dictionary<string, ReportGroup> groups, string key, string? label, int approvals, int dev, int analyst,
        int? accuracy, int reuse = 0)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (!groups.TryGetValue(key, out var g)) groups[key] = g = new ReportGroup { Key = key, Label = label };
        g.Approvals += approvals;
        g.ReuseUsed += reuse;
        g.MinutesDeveloper += dev;
        g.MinutesAnalyst += analyst;
        if (accuracy is { } a) { g.AccuracySum += a; g.AccuracyCount++; }
    }

    private static List<ReportGroup> Ordered(Dictionary<string, ReportGroup> groups) =>
        groups.Values.OrderByDescending(g => g.MinutesDeveloper + g.MinutesAnalyst).ThenByDescending(g => g.Approvals + g.ReuseUsed).ToList();

    public static string MonthOf(DateTime utc) =>
        TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), Turkey).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public static string CurrentMonth() => MonthOf(DateTime.UtcNow);

    /// <summary>Ay listesi (ikisi dahil). Geçersiz veya ters aralıkta yalnızca bu ay; en fazla 36 ay.</summary>
    public static List<string> MonthsBetween(string? from, string? to)
    {
        static DateTime? Parse(string? s) => DateTime.TryParseExact(s, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        var end = Parse(to) ?? Parse(CurrentMonth())!.Value;
        var start = Parse(from) ?? end;
        if (start > end) start = end;
        if ((end.Year - start.Year) * 12 + end.Month - start.Month >= 36) start = end.AddMonths(-35);
        var list = new List<string>();
        for (var d = start; d <= end; d = d.AddMonths(1)) list.Add(d.ToString("yyyy-MM", CultureInfo.InvariantCulture));
        return list;
    }

    private static TimeZoneInfo FindTurkey()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"); }
        catch (TimeZoneNotFoundException)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Turkey Standard Time"); }
            catch (TimeZoneNotFoundException) { return TimeZoneInfo.CreateCustomTimeZone("TR", TimeSpan.FromHours(3), "Türkiye", "Türkiye"); }
        }
    }
}
