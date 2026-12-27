using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using Microsoft.Azure.Cosmos;

namespace CodeAnalyst;

/// <summary>
/// Onaylı bir cevabın bir kullanıcıya bir gün içinde gösterilmesi. Aynı kişi aynı kaydı aynı gün birden çok kez
/// görürse tek kayıt olur (kimlik bu dördünden üretilir). Kazanılan süre gösterim anındaki değerle saklanır; kayıt
/// sonradan değişse de raporlanan geçmiş kazanç değişmez.
/// </summary>
public sealed class ReuseRecord
{
    /// <summary>Soru sorarken katalogdan gelen cevap: tekrar kullanım adayı.</summary>
    public const string KindMatch = "match";
    /// <summary>Kayıtlı sorular sayfasından veya kenar listeden açıp okuma: yalnızca görüntüleme.</summary>
    public const string KindView = "view";

    /// <summary>Cevap yetti (kullanıcı modele sormadı): kazanca eklenir.</summary>
    public const string StatusUsed = "used";
    /// <summary>"Bu değil / Hiçbiri değil, modele sor" veya başka bir öneriyi açtı: eşleşme yanlış soruya gitti.</summary>
    public const string StatusNotThis = "not-this";
    /// <summary>"Yeniden incele": doğru soru ama cevaba güvenmedi.</summary>
    public const string StatusReask = "reask";

    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("month")] public string Month { get; set; } = "";
    [JsonPropertyName("day")] public string Day { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = KindMatch;
    [JsonPropertyName("status")] public string Status { get; set; } = StatusUsed;
    [JsonPropertyName("scopeId")] public string ScopeId { get; set; } = "";
    [JsonPropertyName("entryId")] public string EntryId { get; set; } = "";
    [JsonPropertyName("entryVersion")] public int EntryVersion { get; set; }
    [JsonPropertyName("topicIds")] public List<string> TopicIds { get; set; } = [];
    [JsonPropertyName("user")] public string User { get; set; } = "";
    [JsonPropertyName("userName")] public string? UserName { get; set; }
    /// <summary>Gösterim anında kaydın beyan edilen kazancı (dakika) ve kimin zamanı; kazanç beyanı yoksa 0.</summary>
    [JsonPropertyName("savedMinutes")] public int SavedMinutes { get; set; }
    [JsonPropertyName("savedFor")] public string? SavedFor { get; set; }
    /// <summary>Gösterildiğinde dayandığı kod değişmemiş miydi ("kod değişti" kayıtlar raporda ayrı gösterilir).</summary>
    [JsonPropertyName("codeUpToDate")] public bool CodeUpToDate { get; set; }
    [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("updatedAt")] public DateTimeOffset UpdatedAt { get; set; }
    [JsonPropertyName("_etag"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ETag { get; set; }
}

/// <summary>Bir onaylı cevabın kullanım sayıları (tüm zamanlar).</summary>
public sealed record ReuseStats(int Used, int NotThis, int Reask, int Views)
{
    /// <summary>Güven oranı: kullanıldı ÷ (kullanıldı + yeniden incele). Hiç sinyal yoksa null.</summary>
    public double? Trust => Used + Reask == 0 ? null : Math.Round(Used / (double)(Used + Reask), 3);
}

/// <summary>
/// Onaylı cevapların tekrar kullanımını sayar (Cosmos, <see cref="CatalogOptions.UsageContainer"/>). Kurallar:
/// soru sorarken gösterilen cevap "kullanıldı" başlar; kullanıcı aynı ekranda "Bu değil" veya "Yeniden incele"ye
/// basarsa durumu değişir. Kaydı onaylayan kişinin kendi gösterimleri sayılmaz.
/// </summary>
public sealed class CatalogReuseService(CatalogOptions options, ILogger<CatalogReuseService> logger) : IDisposable
{
    private static readonly TimeZoneInfo Turkey = FindTurkey();
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CosmosClient? _client;
    private Container? _container;

    public bool IsConfigured => options.IsConfigured;

    /// <summary>
    /// Gösterimi kaydeder. Aynı kişi aynı kaydı aynı gün daha önce gördüyse mevcut kayıt döner (yeniden sayılmaz).
    /// Kaydı onaylayan kişiyse null döner.
    /// </summary>
    public async Task<ReuseRecord?> RecordAsync(CatalogEntry entry, string kind, bool codeUpToDate, string user, string? userName,
        CancellationToken ct)
    {
        if (IsApprover(entry, user, userName)) return null;
        var container = await GetContainerAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var local = TimeZoneInfo.ConvertTime(now, Turkey);
        var day = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var record = new ReuseRecord
        {
            Id = Hash($"{kind}|{day}|{entry.ScopeId}|{entry.Id}|{user.ToLowerInvariant()}"),
            Month = local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            Day = day,
            Kind = kind,
            Status = ReuseRecord.StatusUsed,
            ScopeId = entry.ScopeId,
            EntryId = entry.Id,
            EntryVersion = entry.CurrentVersion,
            TopicIds = entry.AllTopicIds,
            User = user,
            UserName = userName,
            SavedMinutes = entry.Benefit?.SavedMinutes ?? 0,
            SavedFor = entry.Benefit?.SavedFor,
            CodeUpToDate = codeUpToDate,
            CreatedAt = now,
            UpdatedAt = now,
        };
        try
        {
            var created = await container.CreateItemAsync(record, new PartitionKey(record.Month), cancellationToken: ct);
            return created.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            return (await container.ReadItemAsync<ReuseRecord>(record.Id, new PartitionKey(record.Month), cancellationToken: ct)).Resource;
        }
    }

    /// <summary>
    /// Kullanıcı katalog cevabından sonra modele sordu: gösterimin durumunu değiştirir. Yalnızca gösterimin sahibi
    /// değiştirebilir; görüntüleme kayıtları değişmez. Kayıt yoksa false.
    /// </summary>
    public async Task<bool> RejectAsync(string month, string id, string status, string user, CancellationToken ct)
    {
        if (status is not (ReuseRecord.StatusNotThis or ReuseRecord.StatusReask)) return false;
        var container = await GetContainerAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            ReuseRecord record;
            try { record = (await container.ReadItemAsync<ReuseRecord>(id, new PartitionKey(month), cancellationToken: ct)).Resource; }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return false; }
            if (record.Kind != ReuseRecord.KindMatch || !string.Equals(record.User, user, StringComparison.OrdinalIgnoreCase)) return false;
            if (record.Status == status) return true;
            record.Status = status;
            record.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await container.ReplaceItemAsync(record, id, new PartitionKey(month), new ItemRequestOptions { IfMatchEtag = record.ETag }, ct);
                return true;
            }
            catch (CosmosException ex) when (attempt < 3 && ex.StatusCode == HttpStatusCode.PreconditionFailed) { }
        }
    }

    /// <summary>Bir kaydın tüm zamanlardaki kullanım sayıları.</summary>
    public async Task<ReuseStats> StatsAsync(string scopeId, string entryId, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var query = new QueryDefinition("SELECT c.kind, c.status FROM c WHERE c.scopeId = @scope AND c.entryId = @id")
            .WithParameter("@scope", scopeId).WithParameter("@id", entryId);
        int used = 0, notThis = 0, reask = 0, views = 0;
        using var it = container.GetItemQueryIterator<JsonElement>(query);
        while (it.HasMoreResults)
            foreach (var r in await it.ReadNextAsync(ct))
            {
                var kind = r.TryGetProperty("kind", out var k) ? k.GetString() : null;
                var status = r.TryGetProperty("status", out var s) ? s.GetString() : null;
                if (kind == ReuseRecord.KindView) views++;
                else if (status == ReuseRecord.StatusUsed) used++;
                else if (status == ReuseRecord.StatusNotThis) notThis++;
                else if (status == ReuseRecord.StatusReask) reask++;
            }
        return new ReuseStats(used, notThis, reask, views);
    }

    /// <summary>Bir ayın (veya ay verilmezse tümünün) kullanım kayıtları: rapor sayfası için.</summary>
    public async Task<List<ReuseRecord>> ListAsync(string? month, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var list = new List<ReuseRecord>();
        var requestOptions = month == null ? null : new QueryRequestOptions { PartitionKey = new PartitionKey(month) };
        using var it = container.GetItemQueryIterator<ReuseRecord>(new QueryDefinition("SELECT * FROM c"), requestOptions: requestOptions);
        while (it.HasMoreResults) list.AddRange(await it.ReadNextAsync(ct));
        return list;
    }

    /// <summary>Ayar kaydı (ör. rapor saat maliyetleri): aynı kapsayıcıda "__settings__" bölümünde. Yoksa null.</summary>
    public async Task<T?> GetSettingAsync<T>(string id, CancellationToken ct) where T : class
    {
        var container = await GetContainerAsync(ct);
        try { return (await container.ReadItemAsync<T>(id, new PartitionKey(ReportRates.Partition), cancellationToken: ct)).Resource; }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task SaveSettingAsync(ReportRates rates, CancellationToken ct) =>
        await (await GetContainerAsync(ct)).UpsertItemAsync(rates, new PartitionKey(ReportRates.Partition), cancellationToken: ct);

    // Kaydı onaylayan kendi cevabını açarsa sayılmaz: e-posta (yeni kayıtlarda) veya görünen ad ile karşılaştırılır.
    private static bool IsApprover(CatalogEntry entry, string user, string? userName) =>
        (!string.IsNullOrEmpty(entry.ApprovedByEmail) && string.Equals(entry.ApprovedByEmail, user, StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrEmpty(userName) && string.Equals(entry.ApprovedBy.Trim(), userName.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32].ToLowerInvariant();

    private async Task<Container> GetContainerAsync(CancellationToken ct)
    {
        if (_container != null) return _container;
        if (!options.IsConfigured) throw new InvalidOperationException("Katalog (Cosmos) yapılandırılmadı.");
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
                Database db = await _client.CreateDatabaseIfNotExistsAsync(options.Database, cancellationToken: ct);
                _container = await db.CreateContainerIfNotExistsAsync(options.UsageContainer, "/month", cancellationToken: ct);
            }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                logger.LogWarning("Kullanım kapsayıcısı oluşturulamadı ({Status}); var olduğu varsayılıyor.", ex.StatusCode);
                _container = _client.GetContainer(options.Database, options.UsageContainer);
            }
            return _container;
        }
        finally
        {
            _initLock.Release();
        }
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

    public void Dispose() => _client?.Dispose();
}
