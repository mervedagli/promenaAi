using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using Microsoft.Azure.Cosmos;

namespace CodeAnalyst;

/// <summary>
/// Kullanıcı başına aylık token hakkı. Giriş yapan (Active Directory / Entra ID) her kullanıcı ilk girişte
/// "users" kapsayıcısına kaydedilir; her model incelemesinin harcadığı token o ayın kullanımına eklenir. Ay içinde
/// hakkı biten kullanıcı yeni soru soramaz (katalogdaki onaylı cevaplar model çalışmadığı için açılmaya devam eder).
/// Sayılan token, ekrandaki "Harcanan token" ile aynıdır: faturaya yansıyan girdi karşılığı + çıktı.
/// Ay, Türkiye saatine göre değişir (her ayın 1'i 00:00'da hak yenilenir).
/// </summary>
public sealed class QuotaOptions
{
    /// <summary>Kota açık mı. Giriş kapalıysa (kullanıcı bilinmiyorsa) kota uygulanmaz; bkz. <see cref="DevUser"/>.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Kişi başı aylık token hakkı (varsayılan). Bir Dengeli soru ≈ 15-65 bin, Hızlı soru ≈ 6-20 bin token.
    /// Yönetici "Kullanıcılar" sayfasından varsayılanı değiştirirse veritabanındaki değer bunun yerine geçer.
    /// </summary>
    public long MonthlyTokens { get; set; } = 2_000_000;

    /// <summary>
    /// "Kullanıcılar" sayfasını açıp hakları değiştirebilecek yöneticilerin e-postaları. Giriş kapalıysa (yerel
    /// geliştirme) herkes yöneticidir.
    /// </summary>
    public List<string> Admins { get; set; } = [];

    /// <summary>Kişiye özel hak (e-posta → aylık token). Kullanıcı kaydındaki "monthlyLimit" alanı bundan önceliklidir.</summary>
    public Dictionary<string, long> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Kullanıcı kayıtlarının tutulduğu Cosmos kapsayıcısı (katalogla aynı veritabanı, bölümleme anahtarı "/id").</summary>
    public string UsersContainer { get; set; } = "users";

    /// <summary>
    /// Yalnızca yerel deneme için: giriş kapalıyken kota bu e-postayla uygulanır. Boşsa giriş kapalıyken kota yoktur.
    /// </summary>
    public string? DevUser { get; set; }
}

/// <summary>Bir kullanıcının kaydı ve aylık kullanımı ("users" kapsayıcısında; id = küçük harfli e-posta).</summary>
public sealed class UserRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("email")] public string Email { get; set; } = "";
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("firstSeenAt")] public DateTimeOffset FirstSeenAt { get; set; }
    [JsonPropertyName("lastSeenAt")] public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>Bu kullanıcıya özel aylık hak (boşsa ayardaki varsayılan). Cosmos'ta elle değiştirilebilir.</summary>
    [JsonPropertyName("monthlyLimit")] public long? MonthlyLimit { get; set; }

    /// <summary>Kişiye özel hakkı en son kim, ne zaman değiştirdi (Kullanıcılar sayfası).</summary>
    [JsonPropertyName("limitChangedBy")] public string? LimitChangedBy { get; set; }
    [JsonPropertyName("limitChangedAt")] public DateTimeOffset? LimitChangedAt { get; set; }

    /// <summary>
    /// Soru sorma (modeli çalıştırma) ve cevap onaylama / silme yetkisi. Yalnızca "yetki verilenler" modu açıkken
    /// uygulanır (bkz. <see cref="PermissionSettingsRecord"/>); yöneticiler her zaman yetkilidir.
    /// </summary>
    [JsonPropertyName("canAsk")] public bool? CanAsk { get; set; }
    [JsonPropertyName("canApprove")] public bool? CanApprove { get; set; }
    /// <summary>Raporlar sayfasını görme yetkisi (moddan bağımsız; yöneticiler her zaman görür).</summary>
    [JsonPropertyName("canViewReports")] public bool? CanViewReports { get; set; }
    [JsonPropertyName("permissionsChangedBy")] public string? PermissionsChangedBy { get; set; }
    [JsonPropertyName("permissionsChangedAt")] public DateTimeOffset? PermissionsChangedAt { get; set; }

    /// <summary>Ay ("2026-12") → o ayın kullanımı.</summary>
    [JsonPropertyName("months")] public Dictionary<string, MonthUsage> Months { get; set; } = [];

    [JsonPropertyName("_etag"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ETag { get; set; }
}

public sealed class MonthUsage
{
    [JsonPropertyName("tokens")] public long Tokens { get; set; }
    [JsonPropertyName("questions")] public int Questions { get; set; }

    /// <summary>
    /// Ölçülen dolar maliyeti (modelin fiyatlarıyla) ve bu maliyetin karşılık geldiği token. Maliyet kaydı eklenmeden
    /// önceki kullanımda ikisi de 0'dır; o kısım (Tokens − CostTokens) ekranda tahmini fiyatla gösterilir.
    /// </summary>
    [JsonPropertyName("costUsd")] public double CostUsd { get; set; }
    [JsonPropertyName("costTokens")] public long CostTokens { get; set; }
}

/// <summary>
/// Herkese uygulanan varsayılan hak ("users" kapsayıcısında tek kayıt). Yoksa ayardaki
/// <see cref="QuotaOptions.MonthlyTokens"/> geçerlidir.
/// </summary>
public sealed class QuotaSettingsRecord
{
    public const string DocId = "__varsayilan-hak__";
    [JsonPropertyName("id")] public string Id { get; set; } = DocId;
    [JsonPropertyName("monthlyTokens")] public long MonthlyTokens { get; set; }
    [JsonPropertyName("changedBy")] public string? ChangedBy { get; set; }
    [JsonPropertyName("changedAt")] public DateTimeOffset? ChangedAt { get; set; }
}

/// <summary>
/// Soru sorma ve onay yetkisi modu ("users" kapsayıcısında tek kayıt). Restricted false ise giriş yapan herkes soru
/// sorabilir ve onaylayabilir; true ise yalnızca yöneticiler ve Kullanıcılar sayfasında yetki verilenler.
/// </summary>
public sealed class PermissionSettingsRecord
{
    public const string DocId = "__yetkiler__";
    [JsonPropertyName("id")] public string Id { get; set; } = DocId;
    [JsonPropertyName("restricted")] public bool Restricted { get; set; }
    [JsonPropertyName("changedBy")] public string? ChangedBy { get; set; }
    [JsonPropertyName("changedAt")] public DateTimeOffset? ChangedAt { get; set; }
}

/// <summary>Bir kullanıcının etkin yetkileri.</summary>
public sealed record UserPermissions(bool CanAsk, bool CanApprove, bool Restricted, bool IsAdmin, bool CanViewReports);

/// <summary>Ekrana ve uç noktalara dönen kota durumu. LimitSource: "user" (kişiye özel), "config" (ayar dosyası) veya "default".</summary>
public sealed record QuotaStatus(bool Enabled, string Month, long Limit, long Used, int Questions, DateTimeOffset ResetsAt,
    string LimitSource = "default")
{
    public long Remaining => Math.Max(0, Limit - Used);
    public bool Exhausted => Enabled && Used >= Limit;
}

public sealed class QuotaService(QuotaOptions options, CatalogOptions cosmos, ILogger<QuotaService> logger) : IDisposable
{
    private static readonly TimeZoneInfo Turkey = FindTurkey();
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CosmosClient? _client;
    private Container? _users;

    /// <summary>Kota uygulanabilir mi (açık ve kullanıcılar saklanabiliyor).</summary>
    public bool IsActive => options.Enabled && cosmos.IsConfigured;

    /// <summary>
    /// İsteği yapan kullanıcının e-postası (kota anahtarı). Giriş kapalıysa <see cref="QuotaOptions.DevUser"/>,
    /// o da boşsa null (kota uygulanmaz).
    /// </summary>
    public string? UserKey(HttpContext http, AuthSettings auth)
    {
        if (!IsActive) return null;
        if (!auth.Enabled) return string.IsNullOrWhiteSpace(options.DevUser) ? null : options.DevUser.Trim();
        return http.User.Identity?.IsAuthenticated == true ? AuthSetup.Email(http.User) : null;
    }

    public static string CurrentMonth(DateTimeOffset? now = null) =>
        TimeZoneInfo.ConvertTime(now ?? DateTimeOffset.UtcNow, Turkey).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>Bir sonraki ayın 1'i, 00:00 Türkiye saati.</summary>
    public static DateTimeOffset NextReset(DateTimeOffset? now = null)
    {
        var local = TimeZoneInfo.ConvertTime(now ?? DateTimeOffset.UtcNow, Turkey);
        var first = new DateTime(local.Year, local.Month, 1).AddMonths(1);
        return new DateTimeOffset(first, Turkey.GetUtcOffset(first));
    }

    /// <summary>Kullanıcıyı kaydeder (ilk girişte oluşturur, sonra adını ve son görülme zamanını günceller).</summary>
    public async Task<UserRecord> RegisterAsync(string email, string? name, CancellationToken ct)
    {
        var users = await GetUsersAsync(ct);
        var id = Key(email);
        for (var attempt = 0; ; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var user = await ReadAsync(users, id, ct);
            try
            {
                if (user == null)
                {
                    user = new UserRecord { Id = id, Email = email, Name = name, FirstSeenAt = now, LastSeenAt = now };
                    await users.CreateItemAsync(user, new PartitionKey(id), cancellationToken: ct);
                    logger.LogInformation("Yeni kullanıcı kaydedildi: {Email}", email);
                    return user;
                }
                // Her istekte yazmamak için: ad değişmediyse son görülme saatte bir güncellenir.
                if (user.Name == name && now - user.LastSeenAt < TimeSpan.FromHours(1)) return user;
                user.Name = name ?? user.Name;
                user.LastSeenAt = now;
                await users.ReplaceItemAsync(user, id, new PartitionKey(id), new ItemRequestOptions { IfMatchEtag = user.ETag }, ct);
                return user;
            }
            catch (CosmosException ex) when (attempt < 3 && ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            {
                // Aynı anda iki istek kaydı oluşturdu / güncelledi: güncel hali okuyup yeniden dene.
            }
        }
    }

    public async Task<QuotaStatus> GetStatusAsync(string email, CancellationToken ct)
    {
        var user = await ReadAsync(await GetUsersAsync(ct), Key(email), ct);
        return StatusOf(user, email, await GetDefaultLimitAsync(ct));
    }

    // ---- Yönetim (Kullanıcılar sayfası) ----

    /// <summary>Yönetici mi: giriş kapalıysa herkes, açıksa <see cref="QuotaOptions.Admins"/> listesindekiler.</summary>
    public bool IsAdmin(HttpContext http, AuthSettings auth)
    {
        if (!auth.Enabled) return true;
        var email = http.User.Identity?.IsAuthenticated == true ? AuthSetup.Email(http.User) : null;
        return email != null && options.Admins.Any(a => string.Equals(a.Trim(), email, StringComparison.OrdinalIgnoreCase));
    }

    // ---- Soru sorma ve onay yetkisi ----

    private PermissionSettingsRecord? _permCache;
    private DateTimeOffset _permCachedAt;

    /// <summary>Yetki modu (bir dakika bellekte tutulur). Kayıt yoksa herkes yetkilidir.</summary>
    public async Task<PermissionSettingsRecord> GetPermissionSettingsAsync(CancellationToken ct)
    {
        if (_permCache != null && DateTimeOffset.UtcNow - _permCachedAt < TimeSpan.FromMinutes(1)) return _permCache;
        var users = await GetUsersAsync(ct);
        PermissionSettingsRecord? record = null;
        try
        {
            record = (await users.ReadItemAsync<PermissionSettingsRecord>(PermissionSettingsRecord.DocId,
                new PartitionKey(PermissionSettingsRecord.DocId), cancellationToken: ct)).Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        _permCache = record ?? new PermissionSettingsRecord();
        _permCachedAt = DateTimeOffset.UtcNow;
        return _permCache;
    }

    public async Task<PermissionSettingsRecord> SetRestrictedAsync(bool restricted, string changedBy, CancellationToken ct)
    {
        var users = await GetUsersAsync(ct);
        var record = new PermissionSettingsRecord { Restricted = restricted, ChangedBy = changedBy, ChangedAt = DateTimeOffset.UtcNow };
        await users.UpsertItemAsync(record, new PartitionKey(record.Id), cancellationToken: ct);
        _permCache = record;
        _permCachedAt = DateTimeOffset.UtcNow;
        logger.LogInformation("Soru sorma / onay yetkisi modu: {Mode} ({By})", restricted ? "yalnızca yetkililer" : "herkes", changedBy);
        return record;
    }

    /// <summary>
    /// Giriş yapan kullanıcının etkin yetkileri. Giriş kapalıysa veya kullanıcı yöneticiyse tümü açıktır. Soru ve onay
    /// mod "herkes" ise herkese açıktır; rapor görme moddan bağımsız olarak yalnızca yetki verilenlere açıktır.
    /// </summary>
    public async Task<UserPermissions> GetPermissionsAsync(HttpContext http, AuthSettings auth, CancellationToken ct)
    {
        var admin = IsAdmin(http, auth);
        var settings = await GetPermissionSettingsAsync(ct);
        if (!auth.Enabled || admin) return new UserPermissions(true, true, auth.Enabled && settings.Restricted, admin, true);
        var email = http.User.Identity?.IsAuthenticated == true ? AuthSetup.Email(http.User) : null;
        var user = email == null ? null : await ReadAsync(await GetUsersAsync(ct), Key(email), ct);
        var reports = user?.CanViewReports == true;
        return settings.Restricted
            ? new UserPermissions(user?.CanAsk == true, user?.CanApprove == true, true, false, reports)
            : new UserPermissions(true, true, false, false, reports);
    }

    /// <summary>
    /// Kayıtlı kullanıcıların yetkilerini değiştirir (null olan yetki olduğu gibi kalır). Kaydı olmayan (hiç giriş
    /// yapmamış) e-posta atlanır. Dönüş: güncellenen kullanıcı sayısı.
    /// </summary>
    public async Task<int> SetUserPermissionsAsync(IEnumerable<string> emails, bool? canAsk, bool? canApprove, bool? canViewReports,
        string changedBy, CancellationToken ct)
    {
        var users = await GetUsersAsync(ct);
        var updated = 0;
        foreach (var email in emails.Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var id = Key(email);
            for (var attempt = 0; ; attempt++)
            {
                var user = await ReadAsync(users, id, ct);
                if (user == null) break;
                if (canAsk is { } a) user.CanAsk = a;
                if (canApprove is { } b) user.CanApprove = b;
                if (canViewReports is { } r) user.CanViewReports = r;
                user.PermissionsChangedBy = changedBy;
                user.PermissionsChangedAt = DateTimeOffset.UtcNow;
                try
                {
                    await users.ReplaceItemAsync(user, id, new PartitionKey(id), new ItemRequestOptions { IfMatchEtag = user.ETag }, ct);
                    updated++;
                    logger.LogInformation("Yetki değişti: {Email} soru {Ask}, onay {Approve}, rapor {Reports} ({By})",
                        email, user.CanAsk, user.CanApprove, user.CanViewReports, changedBy);
                    break;
                }
                catch (CosmosException ex) when (attempt < 5 && ex.StatusCode is HttpStatusCode.PreconditionFailed) { }
            }
        }
        return updated;
    }

    private long? _defaultCache;
    private DateTimeOffset _defaultCachedAt;

    /// <summary>Varsayılan aylık hak (veritabanında değiştirildiyse o, değilse ayar). Bir dakika bellekte tutulur.</summary>
    public async Task<long> GetDefaultLimitAsync(CancellationToken ct)
    {
        if (_defaultCache is { } cached && DateTimeOffset.UtcNow - _defaultCachedAt < TimeSpan.FromMinutes(1)) return cached;
        var settings = await ReadSettingsAsync(await GetUsersAsync(ct), ct);
        _defaultCache = settings?.MonthlyTokens ?? options.MonthlyTokens;
        _defaultCachedAt = DateTimeOffset.UtcNow;
        return _defaultCache.Value;
    }

    public async Task<QuotaSettingsRecord> GetSettingsAsync(CancellationToken ct) =>
        await ReadSettingsAsync(await GetUsersAsync(ct), ct) ?? new QuotaSettingsRecord { MonthlyTokens = options.MonthlyTokens };

    public async Task<QuotaSettingsRecord> SetDefaultLimitAsync(long tokens, string changedBy, CancellationToken ct)
    {
        var users = await GetUsersAsync(ct);
        var record = new QuotaSettingsRecord { MonthlyTokens = tokens, ChangedBy = changedBy, ChangedAt = DateTimeOffset.UtcNow };
        await users.UpsertItemAsync(record, new PartitionKey(record.Id), cancellationToken: ct);
        _defaultCache = tokens;
        _defaultCachedAt = DateTimeOffset.UtcNow;
        logger.LogInformation("Varsayılan aylık hak {Tokens} token yapıldı ({By})", tokens, changedBy);
        return record;
    }

    /// <summary>
    /// Kayıtlı kullanıcılara kişiye özel hak verir (<paramref name="tokens"/> null ise kişiye özel hak kaldırılır,
    /// varsayılan geçerli olur). Kullanıcılar yalnızca girişte kaydedilir; kaydı olmayan e-posta atlanır.
    /// Dönüş: güncellenen kullanıcı sayısı.
    /// </summary>
    public async Task<int> SetUserLimitsAsync(IEnumerable<string> emails, long? tokens, string changedBy, CancellationToken ct)
    {
        var users = await GetUsersAsync(ct);
        var updated = 0;
        foreach (var email in emails.Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var id = Key(email);
            for (var attempt = 0; ; attempt++)
            {
                var now = DateTimeOffset.UtcNow;
                var user = await ReadAsync(users, id, ct);
                if (user == null) break;   // giriş yapmamış (kayıtlı olmayan) kullanıcı
                user.MonthlyLimit = tokens;
                user.LimitChangedBy = changedBy;
                user.LimitChangedAt = now;
                try
                {
                    await users.ReplaceItemAsync(user, id, new PartitionKey(id), new ItemRequestOptions { IfMatchEtag = user.ETag }, ct);
                    updated++;
                    break;
                }
                catch (CosmosException ex) when (attempt < 5 && ex.StatusCode is HttpStatusCode.PreconditionFailed)
                {
                    // Bu sırada kullanıcı soru sordu (kullanım yazıldı): güncel kaydı okuyup yeniden dene.
                }
            }
        }
        logger.LogInformation("Kişiye özel hak {Tokens} yapıldı: {Emails} ({By})", tokens?.ToString() ?? "varsayılan",
            string.Join(", ", emails), changedBy);
        return updated;
    }

    /// <summary>Bir incelemenin harcadığı token'ı kullanıcının bu ayına ekler.</summary>
    public async Task<QuotaStatus> AddUsageAsync(string email, long tokens, CancellationToken ct, double? costUsd = null)
    {
        var users = await GetUsersAsync(ct);
        var id = Key(email);
        var month = CurrentMonth();
        for (var attempt = 0; ; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var user = await ReadAsync(users, id, ct)
                ?? new UserRecord { Id = id, Email = email, FirstSeenAt = now, LastSeenAt = now };
            if (!user.Months.TryGetValue(month, out var usage)) user.Months[month] = usage = new MonthUsage();
            usage.Tokens += tokens;
            usage.Questions++;
            if (costUsd is { } cost)
            {
                usage.CostUsd += cost;
                usage.CostTokens += tokens;
            }
            user.LastSeenAt = now;
            try
            {
                if (user.ETag == null) await users.CreateItemAsync(user, new PartitionKey(id), cancellationToken: ct);
                else await users.ReplaceItemAsync(user, id, new PartitionKey(id), new ItemRequestOptions { IfMatchEtag = user.ETag }, ct);
                return StatusOf(user, email, await GetDefaultLimitAsync(ct));
            }
            catch (CosmosException ex) when (attempt < 5 && ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            {
                // Aynı kullanıcının iki incelemesi aynı anda bitti: güncel kaydı okuyup yeniden ekle.
            }
        }
    }

    /// <summary>Tüm kullanıcılar ve bu ayki kullanımları (yönetici görünümü için).</summary>
    public async Task<List<(UserRecord User, QuotaStatus Status)>> ListAsync(CancellationToken ct)
    {
        var users = await GetUsersAsync(ct);
        var defaultLimit = await GetDefaultLimitAsync(ct);
        var list = new List<(UserRecord, QuotaStatus)>();
        var query = new QueryDefinition("SELECT * FROM c WHERE c.id != @settings AND c.id != @perms")
            .WithParameter("@settings", QuotaSettingsRecord.DocId).WithParameter("@perms", PermissionSettingsRecord.DocId);
        using var it = users.GetItemQueryIterator<UserRecord>(query);
        while (it.HasMoreResults)
            foreach (var u in await it.ReadNextAsync(ct)) list.Add((u, StatusOf(u, u.Email, defaultLimit)));
        return list;
    }

    /// <summary>
    /// İnceleme başlamadan önce: kullanıcının durumu (kullanıcı bilinmiyorsa null). Kayıtlara erişilemezse soru
    /// engellenmez (kota yüzünden uygulama durmasın); hata loglanır.
    /// </summary>
    public async Task<QuotaStatus?> CheckAsync(string? user, CancellationToken ct)
    {
        if (user == null) return null;
        try { return await GetStatusAsync(user, ct); }
        catch (Exception ex) when (ex is CosmosException or InvalidOperationException or AuthenticationFailedException)
        {
            logger.LogError(ex, "Kota okunamadı ({User}); soru engellenmedi", user);
            return null;
        }
    }

    /// <summary>
    /// İncelemenin olaylarını işe ekler; "usage" olayı gelince harcanan token kullanıcının bu ayına yazılır ve
    /// ekrana güncel durum "quota" olayıyla gider.
    /// </summary>
    public Func<AgentEvent, Task> Track(AskJob job, string? user) => async e =>
    {
        job.Add(e);
        if (user == null || e.Type != "usage") return;
        var tokens = TokensFromUsageEvent(e.Text);
        if (tokens <= 0) return;
        try
        {
            var status = await AddUsageAsync(user, tokens, CancellationToken.None, CostFromUsageEvent(e.Text));
            job.Add(new AgentEvent("quota", JsonSerializer.Serialize(status, JsonSerializerOptions.Web)));
        }
        catch (Exception ex) when (ex is CosmosException or InvalidOperationException or AuthenticationFailedException)
        {
            logger.LogError(ex, "Kullanım kaydedilemedi ({User}, {Tokens} token)", user, tokens);
        }
    };

    /// <summary>Hakkı biten kullanıcıya gösterilecek mesaj.</summary>
    public static string ExhaustedMessage(QuotaStatus s) =>
        $"Bu ayki soru hakkınız doldu ({s.Used:N0} / {s.Limit:N0} token). Hakkınız " +
        $"{TimeZoneInfo.ConvertTime(s.ResetsAt, Turkey).ToString("d MMMM", CultureInfo.GetCultureInfo("tr-TR"))} tarihinde yenilenir. Kayıtlı sorulardaki onaylı cevapları görmeye devam edebilirsiniz; ek hak için yöneticinize başvurun.";

    /// <summary>"usage" olayının JSON'undan harcanan token (faturaya yansıyan girdi karşılığı + çıktı).</summary>
    public static long TokensFromUsageEvent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("phases", out var phases) || phases.ValueKind != JsonValueKind.Array) return 0;
            long total = 0;
            foreach (var p in phases.EnumerateArray())
            {
                if (p.TryGetProperty("billedInput", out var b) && b.TryGetInt64(out var bi)) total += bi;
                if (p.TryGetProperty("output", out var o) && o.TryGetInt64(out var oi)) total += oi;
            }
            return total;
        }
        catch (JsonException) { return 0; }
    }

    /// <summary>"usage" olayının JSON'undan dolar maliyeti; eski biçimde (maliyet yoksa) null.</summary>
    public static double? CostFromUsageEvent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("costUsd", out var c) && c.TryGetDouble(out var v) && v >= 0 ? v : null;
        }
        catch (JsonException) { return null; }
    }

    // Öncelik: kişiye özel hak (sayfadan) > ayar dosyasındaki Overrides > varsayılan (sayfadan veya ayardan).
    private QuotaStatus StatusOf(UserRecord? user, string email, long defaultLimit)
    {
        var month = CurrentMonth();
        var usage = user?.Months.GetValueOrDefault(month);
        var (limit, source) = user?.MonthlyLimit is { } own ? (own, "user")
            : options.Overrides.TryGetValue(email, out var o) ? (o, "config")
            : (defaultLimit, "default");
        return new QuotaStatus(true, month, limit, usage?.Tokens ?? 0, usage?.Questions ?? 0, NextReset(), source);
    }

    private static async Task<QuotaSettingsRecord?> ReadSettingsAsync(Container users, CancellationToken ct)
    {
        try
        {
            var r = await users.ReadItemAsync<QuotaSettingsRecord>(QuotaSettingsRecord.DocId, new PartitionKey(QuotaSettingsRecord.DocId), cancellationToken: ct);
            return r.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private static string Key(string email) => email.Trim().ToLowerInvariant();

    private static async Task<UserRecord?> ReadAsync(Container users, string id, CancellationToken ct)
    {
        try
        {
            var r = await users.ReadItemAsync<UserRecord>(id, new PartitionKey(id), cancellationToken: ct);
            r.Resource.ETag = r.ETag;
            return r.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<Container> GetUsersAsync(CancellationToken ct)
    {
        if (!cosmos.IsConfigured) throw new InvalidOperationException("Kullanıcı kaydı için Catalog:Endpoint gerekli.");
        if (_users != null) return _users;
        await _initLock.WaitAsync(ct);
        try
        {
            if (_users != null) return _users;
            var clientOptions = new CosmosClientOptions
            {
                ApplicationName = "CodeAnalyst",
                UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(),
            };
            _client = string.IsNullOrWhiteSpace(cosmos.Key)
                ? new CosmosClient(cosmos.Endpoint, new DefaultAzureCredential(), clientOptions)
                : new CosmosClient(cosmos.Endpoint, cosmos.Key, clientOptions);
            try
            {
                Database db = await _client.CreateDatabaseIfNotExistsAsync(cosmos.Database, cancellationToken: ct);
                _users = await db.CreateContainerIfNotExistsAsync(options.UsersContainer, "/id", cancellationToken: ct);
            }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                logger.LogWarning("Kullanıcı kapsayıcısı oluşturulamadı ({Status}); var olduğu varsayılıyor.", ex.StatusCode);
                _users = _client.GetContainer(cosmos.Database, options.UsersContainer);
            }
            return _users;
        }
        finally { _initLock.Release(); }
    }

    private static TimeZoneInfo FindTurkey()
    {
        foreach (var id in new[] { "Europe/Istanbul", "Turkey Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (TimeZoneNotFoundException) { }
        return TimeZoneInfo.CreateCustomTimeZone("TR", TimeSpan.FromHours(3), "Türkiye", "Türkiye");
    }

    public void Dispose() => _client?.Dispose();
}
