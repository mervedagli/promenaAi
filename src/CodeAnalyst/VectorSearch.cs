using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Azure.Core;
using Azure.Identity;
using CodeMap;
using Microsoft.Azure.Cosmos;

namespace CodeAnalyst;

/// <summary>Anlamca arama ayarları (appsettings "Embedding"). Adres ve anahtar "OpenAI" bölümüyle ortaktır.</summary>
public sealed class EmbeddingOptions
{
    /// <summary>Soru yazılırken ve modele giderken anlam araması yapılsın mı. Daraltmadan bağımsızdır.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Metot vektörleri bu makineden güncellensin mi (onaylı soruların vektörleri her zaman güncellenir). Repoları otomatik eşitleyen sunucuda (RepoSync) kendiliğinden açıktır;
    /// kodu farklı sürümde olan başka bir bilgisayar ortak vektörleri bozmasın diye diğerlerinde kapalıdır.
    /// </summary>
    public bool SyncIndex { get; set; }

    public string Deployment { get; set; } = "text-embedding-3-large";

    /// <summary>Kapsayıcının vektör ayarıyla aynı olmalı; değişirse yeni kapsayıcı gerekir.</summary>
    public int Dimensions { get; set; } = 1536;

    public string Container { get; set; } = "embeddings";

    /// <summary>Soruya en yakın kaç metot daraltmaya katılır ve puandaki ağırlığı.</summary>
    public int TopMethods { get; set; } = 60;
    public double Weight { get; set; } = 3;

    /// <summary>Anahtar → Türkçe metin dosyası ("repo/yol"): koddaki mesaj anahtarlarının ekrandaki karşılığı.</summary>
    public string ResourceFile { get; set; } = "";

    /// <summary>Tek güncellemede gönderilecek en fazla (tahmini) token; aşılırsa hiçbir şey gönderilmez.</summary>
    public int MaxSyncTokens { get; set; } = 12_000_000;
}

public sealed class VectorDocument
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    /// <summary>"method", "question" veya "answer" (bölümleme anahtarı).</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    /// <summary>Metot kimliği veya onaylı kaydın kimliği.</summary>
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("scopes")] public string[] Scopes { get; set; } = [];
    /// <summary>Vektörün üretildiği metnin özeti: değişmediyse yeniden hesaplanmaz.</summary>
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("vector")] public float[] Vector { get; set; } = [];
}

/// <summary>
/// Metotların ve onaylı soruların vektörlerini Cosmos'ta tutar, soruya anlamca yakın olanları bulur. Cevap üreten modeli
/// kullanmaz. Hata olursa boş sonuç döner; daraltma kelime ve kod haritasıyla çalışmaya devam eder.
/// </summary>
public sealed partial class VectorSearchService(
    EmbeddingOptions options, OpenAiOptions openAi, CatalogOptions cosmos, IHttpClientFactory httpFactory, CodeMapService codeMap,
    CodeTools tools, ScopeService scopes, CatalogService catalog, ILogger<VectorSearchService> logger) : IDisposable
{
    private const string Method = "method";
    private const string Question = "question";
    private const string Answer = "answer";
    private const int MaxTextChars = 6_000;
    private const int BatchSize = 64;

    private static readonly DefaultAzureCredential Credential = new();
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, float[]> _questionVectors = new();
    private CosmosClient? _client;
    private Container? _container;

    public bool IsConfigured => cosmos.IsConfigured && !string.IsNullOrWhiteSpace(openAi.Endpoint);

    /// <returns>Seçili tipin kodunda soruya en yakın metotlar: kimlik → benzerlik, en yakından uzağa.</returns>
    public Task<List<(string Key, double Score)>> FindMethodsAsync(string question, string? scopeId, CancellationToken ct) =>
        SearchAsync(Method, question, scopeId, options.TopMethods, ct);

    /// <returns>Seçili tipte onaylı kayıtlar: kimlik → yazılan sorunun, kaydın sorusuna ve cevabına benzerliği.</returns>
    public async Task<Dictionary<string, (double Question, double Answer)>> FindAnswersAsync(string question, string? scopeId, CancellationToken ct)
    {
        var questions = (await SearchAsync(Question, question, scopeId, 30, ct)).ToDictionary(x => x.Key, x => x.Score);
        var answers = (await SearchAsync(Answer, question, scopeId, 30, ct)).ToDictionary(x => x.Key, x => x.Score);
        return questions.Keys.Union(answers.Keys).ToDictionary(k => k, k => (questions.GetValueOrDefault(k), answers.GetValueOrDefault(k)));
    }

    private sealed record Hit([property: JsonPropertyName("key")] string Key, [property: JsonPropertyName("score")] double Score);

    private async Task<List<(string Key, double Score)>> SearchAsync(string kind, string question, string? scopeId, int top, CancellationToken ct)
    {
        if (!options.Enabled || !IsConfigured || string.IsNullOrEmpty(scopeId)) return [];
        try
        {
            if (!_questionVectors.TryGetValue(question, out var vector))
            {
                vector = (await EmbedAsync([question], ct)).Vectors[0];
                if (_questionVectors.Count > 500) _questionVectors.Clear();
                _questionVectors[question] = vector;
            }
            var query = new QueryDefinition(
                    "SELECT TOP @top c.key, VectorDistance(c.vector, @v) AS score FROM c " +
                    "WHERE ARRAY_CONTAINS(c.scopes, @scope) ORDER BY VectorDistance(c.vector, @v)")
                .WithParameter("@top", top).WithParameter("@v", vector).WithParameter("@scope", scopeId);
            return (await ReadAllAsync<Hit>(query, kind, ct)).Select(h => (h.Key, h.Score)).ToList();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Vektör araması yapılamadı; kelime aramasıyla devam ediliyor");
            return [];
        }
    }

    // ---------------- Güncelleme ----------------

    /// <summary>Yeni / değişen metot ve onaylı soruların vektörlerini yazar, artık olmayanları siler.</summary>
    /// <param name="includeMethods">false: yalnızca onaylı sorular (koda bağlı değildir, her makineden güncellenebilir).</param>
    public async Task SyncAsync(bool includeMethods, CancellationToken ct)
    {
        var current = codeMap.Current;
        if (current == null || !IsConfigured) return;
        var wanted = includeMethods ? MethodTexts(current.Value.Map) : [];
        // Boş kapsam (repo eksik, harita yarım) tüm vektörlerin silinmesine yol açmasın.
        if (includeMethods && wanted.Count == 0) return;
        foreach (var e in await catalog.ListAsync(null, null, ct))
        {
            Add(wanted, Question, e.Id, [e.ScopeId], e.Question);
            // Cevabın analist bölümü de aranır: sorusunda geçmeyen ama cevabında anlatılan konu böyle bulunur.
            var tech = e.Answer.IndexOf(AnalystAgent.TechnicalSectionHeading, StringComparison.Ordinal);
            Add(wanted, Answer, e.Id, [e.ScopeId], tech >= 0 ? e.Answer[..tech] : e.Answer);
        }

        var existing = new Dictionary<string, (string Kind, string Hash)>();
        foreach (var kind in includeMethods ? new[] { Method, Question, Answer } : [Question, Answer])
            foreach (var d in await ReadAllAsync<VectorDocument>(new QueryDefinition("SELECT c.id, c.hash FROM c"), kind, ct))
                existing[d.Id] = (kind, d.Hash);

        var changed = wanted.Values.Where(w => !existing.TryGetValue(w.Doc.Id, out var e) || e.Hash != w.Doc.Hash).ToList();
        var removed = existing.Where(e => !wanted.ContainsKey(e.Key)).ToList();
        var estimate = changed.Sum(c => (long)c.Text.Length) / 3;
        logger.LogInformation("Vektör güncellemesi: {Total} kayıt, {Changed} yeni/değişen (en fazla ~{Tokens} token), {Removed} silinecek",
            wanted.Count, changed.Count, estimate, removed.Count);
        if (estimate > options.MaxSyncTokens)
        {
            logger.LogWarning("Vektör güncellemesi yapılmadı: tahmini token Embedding:MaxSyncTokens sınırını aşıyor");
            return;
        }

        var container = await GetContainerAsync(ct);
        long used = 0;
        var done = 0;
        await Parallel.ForEachAsync(changed.Chunk(BatchSize), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (batch, token) =>
            {
                var (vectors, tokens) = await EmbedAsync(batch.Select(b => b.Text).ToList(), token);
                Interlocked.Add(ref used, tokens);
                await Parallel.ForEachAsync(Enumerable.Range(0, batch.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token }, async (i, t) =>
                    {
                        var doc = batch[i].Doc;
                        doc.Vector = vectors[i];
                        await container.UpsertItemAsync(doc, new PartitionKey(doc.Kind),
                            new ItemRequestOptions { EnableContentResponseOnWrite = false }, t);
                    });
                var n = Interlocked.Add(ref done, batch.Length);
                if (n / 1000 != (n - batch.Length) / 1000) logger.LogInformation("Vektör güncellemesi: {Done}/{All}", n, changed.Count);
            });
        foreach (var (id, e) in removed)
            try { await container.DeleteItemAsync<VectorDocument>(id, new PartitionKey(e.Kind), cancellationToken: ct); }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
        logger.LogInformation("Vektör güncellemesi bitti: {Changed} yazıldı, {Removed} silindi, {Tokens} token", changed.Count, removed.Count, used);
    }

    private Dictionary<string, (VectorDocument Doc, string Text)> MethodTexts(CodeMapData map)
    {
        var fileScopes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var s in scopes.Scopes)
            foreach (var f in scopes.Build(s.Id, (string?)null).Files)
            {
                if (!fileScopes.TryGetValue(f, out var list)) fileScopes[f] = list = [];
                list.Add(s.Id);
            }
        var messages = LoadMessages();
        var result = new Dictionary<string, (VectorDocument, string)>(StringComparer.Ordinal);
        foreach (var m in map.Methods)
        {
            if (m.EndLine - m.StartLine < 3 || !fileScopes.TryGetValue($"{m.Repo}|{m.File}", out var ids)
                || PackNarrower.IsNoise($"{m.Type}.{m.Name}")) continue;
            var lines = tools.ReadLines(m.Repo, m.File);
            if (lines == null || m.StartLine > lines.Length) continue;
            var start = Math.Max(1, m.StartLine);
            var body = string.Join('\n', lines[(start - 1)..Math.Min(lines.Length, m.EndLine)].Select(l => l.Trim()).Where(l => l.Length > 1));
            var shown = KeyRegex().Matches(body).Select(k => messages.GetValueOrDefault(k.Groups[1].Value))
                .OfType<string>().Distinct().Take(25);
            var text = $"{m.Type}.{m.Name}\n{SplitRegex().Replace(m.Name, " ")}\nEkran mesajları: {string.Join(" | ", shown)}\n{body}";
            Add(result, Method, m.Id, ids.Order(StringComparer.Ordinal).ToArray(), text);
        }
        return result;
    }

    private void Add(Dictionary<string, (VectorDocument, string)> target, string kind, string key, string[] scopeIds, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length > MaxTextChars) text = text[..MaxTextChars];
        var doc = new VectorDocument
        {
            Id = Sha($"{kind}|{key}"), Kind = kind, Key = key, Scopes = scopeIds,
            Hash = Sha($"{options.Deployment}|{options.Dimensions}|{string.Join(',', scopeIds)}|{text}"),
        };
        target[doc.Id] = (doc, text);
    }

    private Dictionary<string, string> LoadMessages()
    {
        var slash = options.ResourceFile.IndexOf('/');
        var lines = slash < 0 ? null : tools.ReadLines(options.ResourceFile[..slash], options.ResourceFile[(slash + 1)..]);
        var result = ParseMessages(lines ?? []);
        if (result.Count == 0) logger.LogWarning("Türkçe mesaj dosyası okunamadı (Embedding:ResourceFile); vektörlere ekran metni eklenmeyecek");
        return result;
    }

    /// <summary>Çeviri dosyası satırları → anahtar: Türkçe metin.</summary>
    internal static Dictionary<string, string> ParseMessages(string[] lines)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
            if (MessageRegex().Match(line) is { Success: true } m) result[m.Groups[1].Value] = m.Groups[2].Value;
        return result;
    }

    private static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..40];

    [GeneratedRegex("\"([A-Za-z][A-Za-z0-9_]{3,})\"")] private static partial Regex KeyRegex();
    [GeneratedRegex("^\\s*\"([^\"]+)\"\\s*:\\s*\"(.*)\"\\s*,?\\s*$")] private static partial Regex MessageRegex();
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")] private static partial Regex SplitRegex();

    // ---------------- Embedding modeli ----------------

    private async Task<(List<float[]> Vectors, long Tokens)> EmbedAsync(List<string> texts, CancellationToken ct)
    {
        var url = new Uri(new Uri(openAi.ResponsesUrl), "embeddings");   // …/openai/v1/responses → …/openai/v1/embeddings
        var payload = JsonSerializer.Serialize(new { model = options.Deployment, input = texts, dimensions = options.Dimensions });
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            if (!string.IsNullOrWhiteSpace(openAi.ApiKey)) request.Headers.Add("api-key", openAi.ApiKey);
            else
            {
                var token = await Credential.GetTokenAsync(new TokenRequestContext(["https://cognitiveservices.azure.com/.default"]), ct);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            }
            using var response = await httpFactory.CreateClient("openai").SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var vectors = new float[texts.Count][];
                foreach (var d in json.RootElement.GetProperty("data").EnumerateArray())
                    vectors[d.GetProperty("index").GetInt32()] = d.GetProperty("embedding").EnumerateArray().Select(x => x.GetSingle()).ToArray();
                return (vectors.ToList(), json.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt64());
            }
            if (attempt >= 6 || response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500)
                throw new InvalidOperationException($"Embedding isteği başarısız ({(int)response.StatusCode}).");
            await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
        }
    }

    // ---------------- Cosmos ----------------

    private async Task<List<T>> ReadAllAsync<T>(QueryDefinition query, string kind, CancellationToken ct)
    {
        var container = await GetContainerAsync(ct);
        using var it = container.GetItemQueryIterator<T>(query, requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(kind) });
        var result = new List<T>();
        while (it.HasMoreResults) result.AddRange(await it.ReadNextAsync(ct));
        return result;
    }

    private async Task<Container> GetContainerAsync(CancellationToken ct)
    {
        if (_container != null) return _container;
        await _initLock.WaitAsync(ct);
        try
        {
            if (_container != null) return _container;
            var clientOptions = new CosmosClientOptions
            {
                ApplicationName = "CodeAnalyst", UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(),
                MaxRetryAttemptsOnRateLimitedRequests = 30, MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromMinutes(2),
            };
            _client ??= string.IsNullOrWhiteSpace(cosmos.Key)
                ? new CosmosClient(cosmos.Endpoint, new DefaultAzureCredential(), clientOptions)
                : new CosmosClient(cosmos.Endpoint, cosmos.Key, clientOptions);
            var properties = new ContainerProperties(options.Container, "/kind")
            {
                VectorEmbeddingPolicy = new VectorEmbeddingPolicy(new Collection<Embedding>
                {
                    new() { Path = "/vector", DataType = VectorDataType.Float32, DistanceFunction = DistanceFunction.Cosine, Dimensions = options.Dimensions },
                }),
            };
            properties.IndexingPolicy.IncludedPaths.Add(new IncludedPath { Path = "/*" });
            properties.IndexingPolicy.ExcludedPaths.Add(new ExcludedPath { Path = "/vector/*" });
            properties.IndexingPolicy.VectorIndexes.Add(new VectorIndexPath { Path = "/vector", Type = VectorIndexType.QuantizedFlat });
            try
            {
                _container = await _client.GetDatabase(cosmos.Database).CreateContainerIfNotExistsAsync(properties, cancellationToken: ct);
            }
            catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                logger.LogWarning("Vektör kapsayıcısı oluşturulamadı ({Status}); var olduğu varsayılıyor.", ex.StatusCode);
                _container = _client.GetContainer(cosmos.Database, options.Container);
            }
            return _container;
        }
        finally { _initLock.Release(); }
    }

    public void Dispose() => _client?.Dispose();
}

/// <summary>Vektörlerin güncellenmesi gerektiğini bildirir: kod güncellendi veya kataloğa soru eklendi / silindi.</summary>
public sealed class VectorSyncTrigger
{
    private readonly Channel<bool> _requests = Channel.CreateUnbounded<bool>();

    /// <summary>Repolar ve kod haritası yenilendi.</summary>
    public void CodeUpdated() => _requests.Writer.TryWrite(true);

    /// <summary>Onaylı sorular değişti (koda bakılmaz).</summary>
    public void QuestionsChanged() => _requests.Writer.TryWrite(false);

    /// <returns>Kod da güncellendiyse true. Birikmiş istekler tek güncellemede birleşir.</returns>
    internal async Task<bool> WaitAsync(CancellationToken ct)
    {
        var code = await _requests.Reader.ReadAsync(ct);
        while (_requests.Reader.TryRead(out var more)) code |= more;
        return code;
    }
}

/// <summary>
/// Vektörleri yalnızca gerektiğinde günceller: kod güncellenince (<see cref="RepoSyncService"/>) ve kataloğa soru eklenip
/// silinince. Düzenli aralıkla bakmaz; açılışta bir kez, uygulama kapalıyken kaçırılmış değişiklik var mı diye kontrol eder.
/// Yalnızca değişenler embedding modeline gönderilir.
/// </summary>
public sealed class VectorIndexer(VectorSearchService vectors, VectorSyncTrigger trigger, EmbeddingOptions options, RepoSyncOptions repoSync,
    CodeMapService codeMap, ILogger<VectorIndexer> logger) : BackgroundService
{
    /// <summary>Geçici hata (ağ, sınır aşımı) bir sonraki kod güncellemesine kadar eski vektör bırakmasın.</summary>
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!vectors.IsConfigured || !options.Enabled && !options.SyncIndex) return;
        try
        {
            while (codeMap.Current == null) await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            var ownsCode = options.SyncIndex || repoSync.Enabled;
            var code = true;
            while (true)
            {
                await SyncWithRetryAsync(code && ownsCode, stoppingToken);
                code = await trigger.WaitAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task SyncWithRetryAsync(bool includeMethods, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { await vectors.SyncAsync(includeMethods, ct); return; }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (attempt == RetryDelays.Length)
                {
                    logger.LogError(ex, "Vektörler güncellenemedi; bir sonraki kod güncellemesinde veya açılışta yeniden denenecek");
                    return;
                }
                logger.LogWarning(ex, "Vektörler güncellenemedi; {Minutes} dakika sonra yeniden denenecek", RetryDelays[attempt].TotalMinutes);
            }
            await Task.Delay(RetryDelays[attempt], ct);
        }
    }
}
