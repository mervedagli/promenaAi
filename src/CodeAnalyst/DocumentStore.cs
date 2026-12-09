using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using Microsoft.Azure.Cosmos;

namespace CodeAnalyst;

/// <summary>Analiz dokümanları ayarları ("Documents" bölümü). Cosmos bağlantısı katalogla ortaktır (Catalog:Endpoint / Key).</summary>
public sealed class DocumentOptions
{
    /// <summary>
    /// Dokümanlar bölümü açık mı. Kapalıyken menüde görünmez, /docs ana sayfaya yönlenir ve doküman API'leri
    /// (durum bilgisi hariç) hiç tanımlanmaz. Kod yerinde durur; açmak için ayarda true yapmak yeterli.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Dokümanların saklandığı Cosmos kapsayıcısı (bölümleme anahtarı /docId).</summary>
    public string Container { get; set; } = "documents";

    /// <summary>Yüklenebilecek en büyük dosya (MB).</summary>
    public int MaxUploadMb { get; set; } = 20;

    /// <summary>
    /// Bir soruda modele gönderilebilecek toplam doküman büyüklüğü (yaklaşık token). Seçilen dokümanların tamamı
    /// gönderildiği için bu sınır soru başına maliyetin üst sınırını da belirler.
    /// </summary>
    public int MaxContextTokens { get; set; } = 150_000;

    /// <summary>Doküman sorularında modelin düşünme seviyesi (low / medium / high).</summary>
    public string Effort { get; set; } = "medium";

    /// <summary>Takip sorularında modele yeniden gönderilen önceki soru-cevap sayısı.</summary>
    public int MaxHistoryTurns { get; set; } = 4;
}

/// <summary>Yüklenmiş bir analiz dokümanının özeti (listede görünen bilgiler).</summary>
public sealed class DocumentRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("docId")] public string DocId { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "doc";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("fileName")] public string FileName { get; set; } = "";
    [JsonPropertyName("format")] public string Format { get; set; } = "";
    [JsonPropertyName("scopeId")] public string ScopeId { get; set; } = "";
    [JsonPropertyName("topicId")] public string TopicId { get; set; } = "";
    [JsonPropertyName("uploadedBy")] public string UploadedBy { get; set; } = "";
    [JsonPropertyName("uploadedByEmail")] public string? UploadedByEmail { get; set; }
    [JsonPropertyName("uploadedAt")] public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    [JsonPropertyName("sectionCount")] public int SectionCount { get; set; }
    [JsonPropertyName("pageCount")] public int? PageCount { get; set; }
    [JsonPropertyName("charCount")] public int CharCount { get; set; }

    /// <summary>Yaklaşık token sayısı (Türkçe metinde karakter / 3). Gerçek kullanım cevapla birlikte gösterilir.</summary>
    [JsonPropertyName("tokenEstimate")] public int TokenEstimate { get; set; }

    /// <summary>Orijinal dosya saklandı mı (indirilebilir mi). Bu özellikten önce yüklenenlerde false.</summary>
    [JsonPropertyName("hasFile")] public bool HasFile { get; set; }
    [JsonPropertyName("fileSize")] public long FileSize { get; set; }
    [JsonPropertyName("contentType")] public string? ContentType { get; set; }
}

/// <summary>
/// Orijinal dosyanın bir parçası (base64). Cosmos kayıtları en fazla 2 MB olabildiği için dosya 1 MB'lık parçalara
/// bölünür; 20 MB'lık bir dosya 20 kayıt eder. Ayrı bir depolama servisi (Blob) gerektirmez.
/// </summary>
public sealed class DocumentFileChunkRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("docId")] public string DocId { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "file";
    [JsonPropertyName("order")] public int Order { get; set; }
    [JsonPropertyName("data")] public string Data { get; set; } = "";
}

/// <summary>Dokümanın bir bölümü. Aynı dokümanın bölümleri aynı bölümleme anahtarında (docId) durur.</summary>
public sealed class DocumentSectionRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("docId")] public string DocId { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "section";
    [JsonPropertyName("order")] public int Order { get; set; }
    [JsonPropertyName("sectionId")] public string SectionId { get; set; } = "";
    [JsonPropertyName("heading")] public string Heading { get; set; } = "";
    [JsonPropertyName("level")] public int Level { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
}

/// <summary>
/// Analiz dokümanlarını Cosmos DB'de saklar. Her doküman bir özet kaydı ve bölüm kayıtlarından oluşur; bölümler ayrı
/// kayıtlardadır (Cosmos'un 2 MB kayıt sınırına takılmamak için). Özet kaydı en son yazılır: listede yalnızca tamamı
/// kaydedilmiş dokümanlar görünür.
/// </summary>
public sealed class DocumentStore(CatalogOptions cosmos, DocumentOptions options, ILogger<DocumentStore> logger) : IDisposable
{
    public static int EstimateTokens(int chars) => (int)Math.Ceiling(chars / 3.0);

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CosmosClient? _client;
    private Container? _container;

    public bool IsConfigured => cosmos.IsConfigured;

    public async Task<List<DocumentRecord>> ListAsync(string? scopeId, string? topicId, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var query = new QueryDefinition(
                "SELECT * FROM c WHERE c.type = 'doc' AND (@scope = null OR c.scopeId = @scope) AND (@topic = null OR c.topicId = @topic)")
            .WithParameter("@scope", string.IsNullOrEmpty(scopeId) ? null : scopeId)
            .WithParameter("@topic", string.IsNullOrEmpty(topicId) ? null : topicId);
        var result = new List<DocumentRecord>();
        using var iterator = container.GetItemQueryIterator<DocumentRecord>(query);
        while (iterator.HasMoreResults)
            result.AddRange(await iterator.ReadNextAsync(ct));
        return result.OrderByDescending(d => d.UploadedAt).ToList();
    }

    public async Task<DocumentRecord?> GetAsync(string docId, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        try
        {
            return (await container.ReadItemAsync<DocumentRecord>(docId, new PartitionKey(docId), cancellationToken: ct)).Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Dokümanın bölümleri, doküman sırasıyla.</summary>
    public async Task<List<DocumentSectionRecord>> GetSectionsAsync(string docId, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var query = new QueryDefinition("SELECT * FROM c WHERE c.type = 'section'");
        var result = new List<DocumentSectionRecord>();
        using var iterator = container.GetItemQueryIterator<DocumentSectionRecord>(query,
            requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(docId) });
        while (iterator.HasMoreResults)
            result.AddRange(await iterator.ReadNextAsync(ct));
        return result.OrderBy(s => s.Order).ToList();
    }

    private const int FileChunkBytes = 1024 * 1024;

    public async Task<DocumentRecord> SaveAsync(DocumentRecord doc, ExtractedDocument extracted, byte[]? file, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var pk = new PartitionKey(doc.DocId);
        if (file != null)
        {
            for (int offset = 0, part = 0; offset < file.Length; offset += FileChunkBytes, part++)
            {
                var chunk = new DocumentFileChunkRecord
                {
                    Id = $"{doc.DocId}_file_{part:D4}", DocId = doc.DocId, Order = part,
                    Data = Convert.ToBase64String(file, offset, Math.Min(FileChunkBytes, file.Length - offset)),
                };
                await container.UpsertItemAsync(chunk, pk, cancellationToken: ct);
            }
            doc.HasFile = true;
            doc.FileSize = file.Length;
        }
        var order = 0;
        foreach (var s in extracted.Sections)
        {
            var record = new DocumentSectionRecord
            {
                Id = $"{doc.DocId}_{order:D4}", DocId = doc.DocId, Order = order, SectionId = s.Id,
                Heading = s.Heading, Level = s.Level, Text = s.Text,
            };
            await container.UpsertItemAsync(record, pk, cancellationToken: ct);
            order++;
        }
        return (await container.UpsertItemAsync(doc, pk, cancellationToken: ct)).Resource;
    }

    /// <summary>Orijinal dosyanın baytları; saklanmamışsa null.</summary>
    public async Task<byte[]?> GetFileAsync(string docId, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var chunks = new List<DocumentFileChunkRecord>();
        using var iterator = container.GetItemQueryIterator<DocumentFileChunkRecord>(
            new QueryDefinition("SELECT * FROM c WHERE c.type = 'file'"),
            requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(docId) });
        while (iterator.HasMoreResults)
            chunks.AddRange(await iterator.ReadNextAsync(ct));
        if (chunks.Count == 0) return null;
        using var ms = new MemoryStream();
        foreach (var c in chunks.OrderBy(c => c.Order))
        {
            var bytes = Convert.FromBase64String(c.Data);
            ms.Write(bytes, 0, bytes.Length);
        }
        return ms.ToArray();
    }

    /// <summary>Özet kaydını önce siler (liste hemen güncellenir), ardından bölümleri.</summary>
    public async Task DeleteAsync(string docId, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        var pk = new PartitionKey(docId);
        try { await container.DeleteItemAsync<DocumentRecord>(docId, pk, cancellationToken: ct); }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

        var ids = new List<string>();
        using (var iterator = container.GetItemQueryIterator<IdOnly>(new QueryDefinition("SELECT c.id FROM c"),
                   requestOptions: new QueryRequestOptions { PartitionKey = pk }))
        {
            while (iterator.HasMoreResults)
                ids.AddRange((await iterator.ReadNextAsync(ct)).Select(x => x.Id));
        }
        foreach (var id in ids)
        {
            try { await container.DeleteItemAsync<IdOnly>(id, pk, cancellationToken: ct); }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        }
    }

    private sealed class IdOnly
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
    }

    private async Task<Container> GetContainerAsync(CancellationToken ct)
    {
        if (!cosmos.IsConfigured)
            throw new InvalidOperationException("Cosmos yapılandırılmadı (Catalog:Endpoint boş).");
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
            _client = string.IsNullOrWhiteSpace(cosmos.Key)
                ? new CosmosClient(cosmos.Endpoint, new DefaultAzureCredential(), clientOptions)
                : new CosmosClient(cosmos.Endpoint, cosmos.Key, clientOptions);
            try
            {
                Database db = await _client.CreateDatabaseIfNotExistsAsync(cosmos.Database, cancellationToken: ct);
                _container = await db.CreateContainerIfNotExistsAsync(options.Container, "/docId", cancellationToken: ct);
            }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                logger.LogWarning("Doküman kapsayıcısı oluşturulamadı ({Status}); var olduğu varsayılıyor.", ex.StatusCode);
                _container = _client.GetContainer(cosmos.Database, options.Container);
            }
            logger.LogInformation("Doküman deposu bağlandı: {Database}/{Container}", cosmos.Database, options.Container);
            return _container;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public void Dispose() => _client?.Dispose();
}
