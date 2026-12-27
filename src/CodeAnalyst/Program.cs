using System.Text.Json;
using Anthropic;
using Anthropic.Foundry;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using CodeAnalyst;

var builder = WebApplication.CreateBuilder(args);

// Makineye özel ayarlar (repo yolları, Foundry kaynak adı, Cosmos adresi): Git'e gönderilmez.
// Örnek: appsettings.Local.example.json. Gizli anahtarlar burada değil, user-secrets'ta tutulur.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

var repos = builder.Configuration.GetSection("Repos").Get<List<RepoConfig>>() ?? [];
var foundry = builder.Configuration.GetSection("Foundry").Get<FoundryOptions>() ?? new FoundryOptions();
var agentOptions = builder.Configuration.GetSection("Agent").Get<AgentOptions>() ?? new AgentOptions();

// Cevap modları (Hızlı / Dengeli). Ayar dosyasında yoksa varsayılanlar kullanılır.
var answerModes = builder.Configuration.GetSection("AnswerModes").Get<List<AnswerModeOptions>>() is { Count: > 0 } configuredModes
    ? configuredModes
    : AnswerModeOptions.Defaults(agentOptions);
var openAi = builder.Configuration.GetSection("OpenAI").Get<OpenAiOptions>() ?? new OpenAiOptions();
openAi.ApiKey ??= Environment.GetEnvironmentVariable("OPENAI_FOUNDRY_API_KEY");
// Bu dalda (gpt-modlar) soru cevaplayan bütün modlar GPT'dir: bağlantı ayarı yoksa uygulama açıklamalı bir hatayla durur.
if (!openAi.Enabled && answerModes.Any(m => m.IsOpenAi))
    throw new InvalidOperationException("OpenAI:Endpoint ve OpenAI:Deployment ayarları boş. Bu dalda Hızlı / Dengeli modları GPT ile " +
        "çalışır; appsettings.Local.json (sunucuda appsettings.Production.json) dosyasına OpenAI bölümünü ekleyin (örnek: appsettings.Local.example.json) ve anahtarı " +
        "user-secrets'a (OpenAI:ApiKey) veya OPENAI_FOUNDRY_API_KEY ortam değişkenine koyun.");
var defaultMode = answerModes.FirstOrDefault(m => m.Default) ?? answerModes[0];
AnswerModeOptions ResolveMode(string? id, bool fastMode) =>
    answerModes.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
    ?? (fastMode ? answerModes.FirstOrDefault(m => !m.Verifies) : null)
    ?? defaultMode;

// Konu kimlikleri: yeni ekran TopicIds dizisi, eski istekler tek TopicId gönderir.
static string[] TopicIdsOf(string? topicId, string[]? topicIds) =>
    (topicIds is { Length: > 0 } ? topicIds : string.IsNullOrEmpty(topicId) ? [] : [topicId])
    .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToArray();

// Onay penceresindeki kazanç beyanı: değerler sabit listelerden olmalı. Beyan gönderilmediyse (eski ekran) boş kalır.
static (AnswerBenefit? Benefit, string? Error) BenefitOf(AnswerBenefitRequest? b)
{
    if (b == null) return (null, null);
    if (b.SavedMinutes is < 1 or > BenefitCodes.MaxMinutes)
        return (null, $"Kazanılan süre 1 ile {BenefitCodes.MaxMinutes} dakika arasında olmalı.");
    if (!BenefitCodes.SavedFor.Contains(b.SavedFor)) return (null, "Kazanılan sürenin kime ait olduğu seçilmeli.");
    if (!BenefitCodes.Accuracy.Contains(b.Accuracy)) return (null, "Cevabın doğruluğu seçilmeli.");
    if (!BenefitCodes.Purpose.Contains(b.Purpose)) return (null, "Kullanım amacı seçilmeli.");
    if (!string.IsNullOrEmpty(b.VerifiedBy) && !BenefitCodes.VerifiedBy.Contains(b.VerifiedBy)) return (null, "Doğrulama şekli geçersiz.");
    var workItem = b.WorkItem?.Trim();
    if (workItem is { Length: > 100 }) return (null, "İş kaydı en fazla 100 karakter olabilir.");
    return (new AnswerBenefit
    {
        SavedMinutes = b.SavedMinutes, SavedFor = b.SavedFor!, Accuracy = b.Accuracy, Purpose = b.Purpose!,
        VerifiedBy = string.IsNullOrEmpty(b.VerifiedBy) ? null : b.VerifiedBy,
        WorkItem = string.IsNullOrEmpty(workItem) ? null : workItem,
    }, null);
}

// Kullanım sayımında kişi: giriş açıksa e-posta (ad yedek), kapalıysa tek bir yerel kullanıcı.
static (string User, string? UserName) ReuseUser(HttpContext http, bool authEnabled) => authEnabled
    ? (AuthSetup.Email(http.User) ?? AuthSetup.DisplayName(http.User) ?? "bilinmiyor", AuthSetup.DisplayName(http.User))
    : ("yerel", null);

// Onaylanan cevabın token ve maliyeti: sayılar ekrandan gelir, tutar sunucudaki fiyatlarla hesaplanır.
static CatalogUsage? UsageOf(AnswerUsageRequest? u, PricingOptions pricing)
{
    if (u == null || u.InputTokens < 0 || u.CachedTokens < 0 || u.OutputTokens < 0 || u.InputTokens + u.OutputTokens == 0) return null;
    const long max = 100_000_000;
    var input = Math.Min(u.InputTokens, max);
    var cached = Math.Min(u.CachedTokens, input);
    var output = Math.Min(u.OutputTokens, max);
    return new CatalogUsage
    {
        InputTokens = input, CachedTokens = cached, OutputTokens = output,
        Requests = Math.Clamp(u.Requests, 0, 10_000), Seconds = Math.Clamp(Math.Round(u.Seconds), 0, 86_400),
        CostUsd = Math.Round(pricing.Cost(input - cached, cached, output), 6), Model = pricing.Model,
    };
}

// Adres parametresi: "a,b,c" → [a, b, c].
static string[] SplitIds(string? value) =>
    string.IsNullOrWhiteSpace(value) ? [] : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

static ScopeMismatch? CheckSelection(AskRequest req, ScopeService scopes, ScopeGuard guard)
{
    var scope = scopes.FindScope(req.ScopeId);
    return guard.Check(req.Question ?? "", scope, scopes.ResolveTopics(scope, TopicIdsOf(req.TopicId, req.TopicIds)));
}

// API anahtarı ayar dosyasında değil, ortam değişkeninde / gizli bilgi deposunda tutulur.
foundry.ApiKey ??= Environment.GetEnvironmentVariable("ANTHROPIC_FOUNDRY_API_KEY");

if (string.IsNullOrWhiteSpace(foundry.ResourceName))
    throw new InvalidOperationException("Foundry:ResourceName ayarı boş. appsettings.Local.json (sunucuda appsettings.Production.json) dosyasını doldurun (örnek: appsettings.Local.example.json).");

var repoSync = builder.Configuration.GetSection("RepoSync").Get<RepoSyncOptions>() ?? new RepoSyncOptions();
var syncBaseDir = Path.GetFullPath(repoSync.BaseDir, builder.Environment.ContentRootPath);

foreach (var repo in repos)
{
    if (repoSync.Enabled && !string.IsNullOrWhiteSpace(repo.RemoteUrl))
    {
        // Otomatik eşitleme: repo uygulamaya ait klon klasöründen okunur (ilk açılışta arka planda klonlanır).
        repo.Path = Path.Combine(syncBaseDir, repo.Name);
        continue;
    }

    // Göreli yollar proje klasörüne (src/CodeAnalyst) göre çözülür; CodeMap da aynı kuralı kullanır.
    repo.Path = Path.GetFullPath(repo.Path, builder.Environment.ContentRootPath);
    if (!Directory.Exists(repo.Path))
        throw new InvalidOperationException(
            $"'{repo.Name}' deposu bulunamadı: {repo.Path}. Yolu appsettings.Local.json (sunucuda appsettings.Production.json) dosyasında düzeltin " +
            "(örnek: appsettings.Local.example.json) ya da RepoSync ile RemoteUrl tanımlayın.");
}

builder.Services.AddSingleton(repoSync);
builder.Services.AddSingleton(repos);
builder.Services.AddSingleton<RepoSyncStatus>();
builder.Services.AddSingleton<RepoSyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RepoSyncService>());

builder.Services.AddSingleton(foundry);
builder.Services.AddSingleton(agentOptions);
builder.Services.AddSingleton(new CodeTools(repos));
builder.Services.AddSingleton(builder.Configuration.GetSection("CodeMap").Get<CodeMapOptions>() ?? new CodeMapOptions());
builder.Services.AddSingleton<CodeMapService>();
builder.Services.AddSingleton<EvidenceBuilder>();
builder.Services.AddSingleton<SourceTracker>();
builder.Services.AddHostedService<CatalogFreshnessSweeper>();
// Katalog anahtarı ayar dosyasında değil; user-secrets ("Catalog:Key") veya ortam değişkeninden gelir.
var catalogOptionsForQuota = builder.Configuration.GetSection("Catalog").Get<CatalogOptions>() ?? new CatalogOptions();
builder.Services.AddSingleton(catalogOptionsForQuota);
builder.Services.AddSingleton<CatalogService>();
builder.Services.AddSingleton<CatalogReuseService>();
builder.Services.AddSingleton<ReportService>();
// Kullanıcı başına aylık token hakkı (giriş yapan kullanıcılar "users" kapsayıcısına kaydedilir).
builder.Services.AddSingleton(builder.Configuration.GetSection("Quota").Get<QuotaOptions>() ?? new QuotaOptions());
builder.Services.AddSingleton<QuotaService>();
// Soru metni üst sınırı (karakter). Ekran sayaç gösterir; sunucu daha uzun soruyu model çağırmadan reddeder.
var maxQuestionChars = Math.Max(100, builder.Configuration.GetValue("MaxQuestionChars", 2000));
var scopeDefinitions = builder.Configuration.GetSection("Scopes").Get<List<ScopeDefinition>>() ?? [];
var topicDefinitions = builder.Configuration.GetSection("Topics").Get<List<TopicDefinition>>() ?? [];
builder.Services.AddSingleton(sp => new ScopeService(
    sp.GetRequiredService<CodeMapService>(), scopeDefinitions, topicDefinitions, sp.GetRequiredService<ILogger<ScopeService>>()));
builder.Services.AddSingleton(new ScopeGuard(scopeDefinitions,
    builder.Configuration.GetSection("ScopeGroups").Get<List<ScopeAliasGroup>>() ?? [], topicDefinitions));
builder.Services.AddSingleton<AnthropicClient>(_ =>
{
    IAnthropicFoundryCredentials credentials = string.IsNullOrWhiteSpace(foundry.ApiKey)
        ? new AnthropicFoundryIdentityTokenCredentials(new DefaultAzureCredential(), foundry.ResourceName)   // Microsoft Entra ID
        : new AnthropicFoundryApiKeyCredentials(foundry.ApiKey, foundry.ResourceName);
    return new AnthropicFoundryClient(credentials);
});
builder.Services.AddSingleton(openAi);
// Model fiyatları: token dökümündeki, kullanıcılardaki ve kayıtlı sorulardaki dolar maliyeti bununla hesaplanır.
var pricing = builder.Configuration.GetSection("Pricing").Get<PricingOptions>() ?? new PricingOptions();
builder.Services.AddSingleton(pricing);
builder.Services.AddHttpClient("openai", c => c.Timeout = TimeSpan.FromMinutes(Math.Max(1, openAi.TimeoutMinutes)));
// Paketi soruya göre daraltma + benzer onaylı cevapları bağlam olarak verme (varsayılan kapalı: "Narrowing:Enabled").
builder.Services.AddSingleton(builder.Configuration.GetSection("Narrowing").Get<NarrowingOptions>() ?? new NarrowingOptions());
builder.Services.AddSingleton(sp => new PackNarrower(sp.GetRequiredService<NarrowingOptions>(), sp.GetRequiredService<EvidenceBuilder>(),
    sp.GetRequiredService<CodeMapService>(), sp.GetRequiredService<CodeTools>(), topicDefinitions, sp.GetRequiredService<EmbeddingOptions>()));
builder.Services.AddSingleton(builder.Configuration.GetSection("Embedding").Get<EmbeddingOptions>() ?? new EmbeddingOptions());
builder.Services.AddSingleton<VectorSearchService>();
builder.Services.AddSingleton<VectorSyncTrigger>();
builder.Services.AddHostedService<VectorIndexer>();
builder.Services.AddSingleton<RelatedAnswerService>();
builder.Services.AddSingleton<AnalystAgent>();
builder.Services.AddSingleton<AskJobStore>();
// Analiz dokümanları (/docs): Cosmos bağlantısı katalogla ortak, kapsayıcı ayrı.
builder.Services.AddSingleton(builder.Configuration.GetSection("Documents").Get<DocumentOptions>() ?? new DocumentOptions());
builder.Services.AddSingleton<DocumentStore>();
builder.Services.AddSingleton<DocumentAgent>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AskJobStore>());

// Giriş: "Ldap" ayarı doluysa e-posta + şifre (Active Directory), "AzureAd" doluysa Microsoft Entra ID; ikisi de boşsa kapalı.
var authSettings = builder.AddPromenaAuth();

var app = builder.Build();

if (!authSettings.Enabled)
    app.Logger.LogWarning("Giriş KAPALI: Ldap:Server veya AzureAd:TenantId / AzureAd:ClientId ayarlanmamış. Uygulamayı adresi bilen herkes kullanabilir.");
else
    app.Logger.LogInformation("Giriş açık: {Mode}", authSettings.Mode == "ldap" ? "e-posta + şifre (Active Directory / LDAP)" : "Microsoft Entra ID");
if (authSettings.Mode == "ldap" && !app.Services.GetRequiredService<LdapOptions>().UseSsl)
    app.Logger.LogWarning("LDAP bağlantısı ŞİFRESİZ (Ldap:UseSsl=false): şifreler ağda açık gider. Yalnızca test içindir.");

// Giriş, ana sayfa ve statik dosyalardan önce: giriş yapmayan kullanıcı yalnızca giriş ekranını görür.
app.UsePromenaAuth(authSettings);

// Sayfalar: Dokümanlar linki ayara göre sunucuda çıkarılır (DocumentEndpoints.Page).
// "/" karşılama (Ana Sayfa), "/ask" soru sorma ekranı. Eski "/?question=..." ve "/sor" bağlantıları "/ask"a yönlenir.
app.MapGet("/", (IWebHostEnvironment env, HttpContext http) => http.Request.QueryString.HasValue
    ? Results.Redirect("/ask" + http.Request.QueryString.Value)
    : DocumentEndpoints.Page(env, http, "home.html"));
app.MapGet("/home.html", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "home.html"));
app.MapGet("/ask", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "index.html"));
// Eski Türkçe adres (/sor) kaydedilmiş olabilir: soru parametreleriyle birlikte yeni adrese yönlendir.
app.MapGet("/sor", (HttpContext http) => Results.Redirect("/ask" + http.Request.QueryString.Value));
app.MapGet("/index.html", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "index.html"));
app.MapGet("/kilavuz", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "kilavuz.html"));
app.MapGet("/kilavuz.html", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "kilavuz.html"));
app.MapGet("/rules.html", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "rules.html"));
app.MapGet("/users.html", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "users.html"));

app.UseDefaultFiles();
// Ekran dosyaları tarayıcıda önbelleğe alınmasın: güncelleme sonrası eski sayfa görünmesin.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

app.MapGet("/api/repos", (CodeTools tools) =>
    tools.Repos.Select(r => new { r.Name, r.Description }));

// Kod haritası: model çağırmadan (token harcamadan) akış görüntüleme.
app.MapGet("/api/map/find", (string q, CodeMapService map) => Results.Text(map.Find(q)));
app.MapGet("/api/map/trace", (string target, int? depth, CodeMapService map) => Results.Text(map.Trace(target, depth ?? 4)));
app.MapGet("/api/map/callers", (string target, int? depth, CodeMapService map) => Results.Text(map.Callers(target, depth ?? 4)));

// Soru-cevap: ilerleme adımları ve cevap Server-Sent Events (SSE) ile akıtılır.
// Repoların otomatik eşitleme durumu ve elle tetikleme.
app.MapGet("/api/sync-status", (RepoSyncStatus status) => Results.Json(status.Snapshot()));
app.MapPost("/api/sync-now", (RepoSyncOptions opts, RepoSyncService sync) =>
{
    if (!opts.Enabled) return Results.Json(new { error = "Otomatik güncelleme kapalı (RepoSync:Enabled)." }, statusCode: 400);
    sync.TriggerNow();
    return Results.Json(new { started = true });
});

// Ekrandaki ihale tipi, konu ve cevap modu listeleri.
app.MapGet("/api/scopes", (ScopeService scopes) => new
{
    scopes = scopes.Scopes.Select(s => new { s.Id, s.Label, s.Family }),
    // Ağaç sırasıyla; path: ekran yolu (ortak konuda ilk ailenin yolu). Ekran ağacı parents + side ile kurar.
    topics = scopes.Topics.Select(t => new { t.Id, t.Label, concept = t.IsConcept, t.Families, t.Parents, t.Side, t.ScopeIds, t.Aliases,
        path = scopes.Tree.Path(t, scopes.Scopes.FirstOrDefault(s => t.Families.Contains(s.Family))) }),
    maxTopics = ScopeService.MaxTopics,
    maxQuestionChars,
    modes = answerModes.Select(m => new { m.Id, m.Label, m.Description, m.Verifies, isDefault = m == defaultMode }),
});

// Model çağırmadan kapsamın ne içerdiğini görmek için (kontrol amaçlı).
app.MapGet("/api/scope-preview", (string? scope, string? topic, ScopeService scopes) =>
{
    var s = scopes.Build(scope, SplitIds(topic));
    return Results.Text($"{s.ContextText}\nKapsamdaki dosya sayısı: {s.Files.Count}\n\n" +
                        string.Join("\n", s.Files.OrderBy(f => f).Take(300)));
});

// Model çağırmadan: soru seçimle uyuşuyor mu ve modele hangi program notlarıyla gidecek (kontrol amaçlı).
app.MapGet("/api/question-notes", (string? scope, string? topic, string? q, ScopeService scopes, ScopeGuard guard) =>
{
    var scopeDef = scopes.FindScope(scope);
    var selected = scopes.ResolveTopics(scopeDef, SplitIds(topic));
    var mismatch = guard.Check(q ?? "", scopeDef, selected);
    var notes = guard.QuestionNotes(q ?? "", scopeDef, selected);
    return Results.Text(
        $"Tip: {scopeDef?.Label ?? "-"}\nKonular: {string.Join(", ", selected.Select(t => t.Label))}\nSoru: {q}\n\n" +
        (mismatch != null ? $"UYUŞMAZLIK ({mismatch.Kind}): {mismatch.Message}\n" : "Uyuşmazlık yok.\n") +
        (notes.Count > 0 ? "\nModele eklenecek notlar:\n" + string.Join("\n", notes) : "\nModele eklenecek not yok."));
});

// Model çağırmadan, verilen bir taslaktan kanıt paketinin nasıl oluşacağını görmek için (kontrol amaçlı).
// Model çağırmadan 1. aşamanın başlangıç paketini görmek için (kontrol amaçlı).
app.MapGet("/api/starter-preview", (string? scope, string? topic, EvidenceBuilder evidence, ScopeService scopes) =>
    Results.Text(evidence.BuildStarterPack(scopes.Build(scope, SplitIds(topic))) ?? "Konu seçilmediği için başlangıç paketi yok."));

// Daraltmanın ölçümü (model kullanılmaz): hangi metotların gövdesi / yalnızca adı gidiyor. Force: güven kuralları atlanır;
// ExcludeId: sorunun kendi onaylı kaydı yok sayılır (kayıt hiç yokmuş gibi ölçmek için).
app.MapPost("/api/narrowing/preview", async (NarrowingPreviewRequest req, EvidenceBuilder evidence, ScopeService scopes,
    PackNarrower narrower, RelatedAnswerService relatedAnswers, VectorSearchService vectors, EmbeddingOptions embedding, CancellationToken ct) =>
{
    var scope = scopes.Build(req.ScopeId, req.TopicIds);
    var related = req.NoRelated ? [] : await relatedAnswers.FindAsync(req.Question, req.ScopeId, ct, req.ExcludeId);
    var semantic = req.SemanticWeight == 0 ? [] : await vectors.FindMethodsAsync(req.Question, req.ScopeId, ct);
    var fullPack = evidence.BuildStarterPack(scope);
    var r = narrower.Narrow(req.Question, scope, fullPack, related, semantic,
        req.SemanticWeight ?? embedding.Weight, req.Force);
    return Results.Json(new
    {
        r.Narrowed, r.Reason, r.Coverage, r.FullChars, packChars = r.Pack?.Length ?? 0, r.SelectedIds, r.IndexedIds, r.SkeletonIds,
        related = related.Select(x => new { x.Entry.Id, x.Entry.Question, score = Math.Round(x.Score, 2) }),
        semantic = semantic.Select(x => new { x.Key, score = Math.Round(x.Score, 3) }),
        nearby = narrower.RenderNearby(semantic, fullPack),
        relatedChars = relatedAnswers.Render(related).Length, pack = req.IncludePack ? (r.Narrowed ? relatedAnswers.Render(related) : "") + r.Pack : null,
    });
});

app.MapPost("/api/evidence-preview", (EvidencePreviewRequest req, EvidenceBuilder evidence, ScopeService scopes) =>
    Results.Text(evidence.Build(req.Draft, scopes.Build(req.ScopeId, TopicIdsOf(req.TopicId, req.TopicIds)))));

// Soru yazılırken: soru evet/hayır türünde mi (Otomatik seçiliyken kısa cevap verilecek mi; kurallarla, model kullanılmaz).
app.MapPost("/api/question/shape", (AskRequest req) => Results.Json(new { shortAnswer = QuestionShape.IsClosed(req.Question ?? "") }));

// Soru yazılırken: sorudaki ifadelere göre önerilen konular (model kullanılmaz).
app.MapPost("/api/topics/suggest", (AskRequest req, ScopeService scopes, ScopeGuard guard) =>
    Results.Json(guard.SuggestTopics(req.Question ?? "", scopes.FindScope(req.ScopeId)).Select(t => new { t.Id, t.Label })));

// Model çağrılmadan önce: soru seçili ihale tipi ve konularla uyuşuyor mu? (model kullanılmaz)
app.MapPost("/api/ask/check", (AskRequest req, ScopeService scopes, ScopeGuard guard) =>
{
    var mismatch = CheckSelection(req, scopes, guard);
    // shortAnswer: soru evet/hayır türünde; model kısa ve net cevap verecek (kurallarla tespit).
    return Results.Json(new { ok = mismatch == null, mismatch, shortAnswer = QuestionShape.IsClosed(req.Question ?? "") });
});

// ---------------- Kural kataloğu ----------------

app.MapGet("/api/catalog/status", (CatalogService catalog) => new { configured = catalog.IsConfigured });

// Bir ihale tipi / konu için onaylı kurallar ve bugünkü koda göre güncel olup olmadıkları.
app.MapGet("/api/catalog", async (string? scope, string? topic, CatalogService catalog, SourceTracker tracker, ScopeService scopes,
    ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured) return Results.Json(new { error = "Katalog yapılandırılmadı." }, statusCode: 503);
    try
    {
        var topicIds = scopes.Tree.WithDescendants(SplitIds(topic));
        var entries = (await catalog.ListAsync(string.IsNullOrEmpty(scope) ? null : scope, null, ct))
            .Where(e => topicIds.Count == 0 || e.AllTopicIds.Any(topicIds.Contains));
        return Results.Json(entries.Select(e =>
        {
            var f = tracker.Check(e);
            return new { e.Id, e.ScopeId, e.TopicId, topicIds = e.AllTopicIds, version = e.CurrentVersion, codeChangedAt = f.ChangedAt, e.Question, e.ApprovedBy, e.ApprovedAt, e.IsVerified, e.Mode, f.UpToDate, f.Changes, costUsd = e.Usage?.CostUsd };
        }));
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Katalog listelenemedi");
        return Results.Json(new { error = "Kataloğa erişilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// "Onaylı kurallar" sayfası: arama, filtre, sıralama ve sayfalama (model kullanılmaz).
app.MapGet("/api/catalog/browse", async ([AsParameters] CatalogBrowseQuery query, CatalogService catalog, SourceTracker tracker, ScopeService scopes,
    ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured) return Results.Json(new { error = "Katalog yapılandırılmadı." }, statusCode: 503);
    try
    {
        // İhale tipi seçiliyse yalnızca o bölüm okunur; değilse tüm katalog.
        var entries = await catalog.ListAsync(string.IsNullOrEmpty(query.Scope) ? null : query.Scope, null, ct);
        return Results.Json(CatalogBrowser.Browse(entries.Select(e => (e, tracker.Check(e))), query,
            string.IsNullOrEmpty(query.Topic) ? null : scopes.Tree.WithDescendants([query.Topic])));
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Katalog listelenemedi");
        return Results.Json(new { error = "Kataloğa erişilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// Onaylı kurallar sayfası (giriş açıksa girişe tabidir).
app.MapGet("/rules", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "rules.html"));

app.MapGet("/api/catalog/{scopeId}/{id}", async (string scopeId, string id, CatalogService catalog, SourceTracker tracker,
    CatalogReuseService reuse, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured) return Results.Json(new { error = "Katalog yapılandırılmadı." }, statusCode: 503);
    try
    {
        var entry = await catalog.GetAsync(scopeId, id, ct);
        if (entry == null) return Results.NotFound();
        var f = tracker.Check(entry);
        // Kullanım sayıları okunamazsa kayıt yine gösterilir.
        ReuseStats? stats = null;
        try { stats = await reuse.StatsAsync(entry.ScopeId, entry.Id, ct); }
        catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
        {
            logger.LogWarning(ex, "Kullanım sayıları okunamadı ({Scope}/{Id})", entry.ScopeId, entry.Id);
        }
        return Results.Json(new { entry, f.UpToDate, f.Changes, codeChangedAt = f.ChangedAt,
            reuse = stats == null ? null : new { stats.Used, stats.NotThis, stats.Reask, stats.Views, stats.Trust } });
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Katalog kaydı okunamadı");
        return Results.Json(new { error = "Kataloğa erişilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// Onaylı kural silme (kurallar sayfası, onay penceresinden sonra). Giriş açıksa giriş yapmış herkes silebilir;
// kimin neyi sildiği loga yazılır. Geri alınamaz.
// - Soru: tüm sürümleriyle birlikte silinir.
app.MapDelete("/api/catalog/{scopeId}/{id}", async (string scopeId, string id, CatalogService catalog, VectorSyncTrigger vectorSync, HttpContext http,
    QuotaService quota, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured) return Results.Json(new { error = "Katalog yapılandırılmadı." }, statusCode: 503);
    if (!(await PermissionsOf(quota, http, logger)).CanApprove) return Results.Json(new { error = PermissionMessages.NoApprove }, statusCode: 403);
    try
    {
        var user = authSettings.Enabled ? AuthSetup.DisplayName(http.User) : "(giriş kapalı)";
        var deleted = await catalog.DeleteQuestionAsync(scopeId, id, user, ct);
        if (deleted == null) return Results.NotFound(new { error = "Kural bulunamadı (silinmiş olabilir)." });
        logger.LogWarning("Onaylı kural silindi: {Scope}/{Id}, {Count} sürüm | Silen: {User}", scopeId, id, deleted, user);
        vectorSync.QuestionsChanged();
        return Results.Json(new { deleted });
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Kural silinemedi");
        return Results.Json(new { error = "Kural silinemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// - Önceki bir sürüm: yalnızca o sürüm silinir; güncel sürüm ve diğerleri kalır.
app.MapDelete("/api/catalog/{scopeId}/{id}/versions/{version:int}", async (string scopeId, string id, int version,
    CatalogService catalog, QuotaService quota, HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured) return Results.Json(new { error = "Katalog yapılandırılmadı." }, statusCode: 503);
    if (!(await PermissionsOf(quota, http, logger)).CanApprove) return Results.Json(new { error = PermissionMessages.NoApprove }, statusCode: 403);
    try
    {
        var user = authSettings.Enabled ? AuthSetup.DisplayName(http.User) : "(giriş kapalı)";
        if (!await catalog.DeleteVersionAsync(scopeId, id, version, user, ct))
            return Results.NotFound(new { error = "Sürüm bulunamadı (silinmiş olabilir). Güncel sürüm yalnızca soruyla birlikte silinebilir." });
        logger.LogWarning("Onaylı kural sürümü silindi: {Scope}/{Id} sürüm {Version} | Silen: {User}", scopeId, id, version, user);
        return Results.Json(new { deleted = 1 });
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Kural sürümü silinemedi");
        return Results.Json(new { error = "Sürüm silinemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// Denetim kayıtları (silmeler): kim, ne zaman, ne silindi. Silinen içeriğin tam kopyası için full=true.
app.MapGet("/api/audit", async (string? scope, int? limit, bool? full, CatalogService catalog, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured) return Results.Json(new { error = "Katalog yapılandırılmadı." }, statusCode: 503);
    try
    {
        var records = await catalog.ListAuditAsync(scope, limit ?? 50, ct);
        return full == true
            ? Results.Json(records)
            : Results.Json(records.Select(r => new { r.Id, r.ScopeId, r.Action, r.At, r.User, r.EntryId, r.Version, r.Question, r.Detail }));
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Denetim kayıtları okunamadı");
        return Results.Json(new { error = "Denetim kayıtlarına erişilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// Analistin onayladığı cevabı kataloğa kaydeder. Dayanaklar (metotlar ve parmak izleri) sunucuda hesaplanır.
app.MapPost("/api/catalog", async (SaveCatalogRequest req, CatalogService catalog, SourceTracker tracker, VectorSyncTrigger vectorSync,
    PricingOptions pricing, QuotaService quota, HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured) return Results.Json(new { error = "Katalog yapılandırılmadı." }, statusCode: 503);
    if (!(await PermissionsOf(quota, http, logger)).CanApprove) return Results.Json(new { error = PermissionMessages.NoApprove }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.Question) || string.IsNullOrWhiteSpace(req.Answer))
        return Results.BadRequest(new { error = "Soru ve cevap boş olamaz." });

    // Giriş açıksa onaylayan, giriş yapan hesaptır (ekrandan gelen ad dikkate alınmaz; başkası adına onay verilemez).
    var approvedBy = authSettings.Enabled ? AuthSetup.DisplayName(http.User) : req.ApprovedBy;
    if (string.IsNullOrWhiteSpace(approvedBy))
        return Results.BadRequest(new { error = "Onaylayan kişinin adı zorunludur." });
    var (benefit, benefitError) = BenefitOf(req.Benefit);
    if (benefitError != null) return Results.BadRequest(new { error = benefitError });
    var originalAnswer = !string.IsNullOrWhiteSpace(req.OriginalAnswer) && req.OriginalAnswer != req.Answer ? req.OriginalAnswer : null;

    var entry = new CatalogEntry
    {
        ScopeId = string.IsNullOrEmpty(req.ScopeId) ? CatalogService.NoScope : req.ScopeId,
        TopicId = TopicIdsOf(req.TopicId, req.TopicIds).FirstOrDefault(),
        TopicIds = TopicIdsOf(req.TopicId, req.TopicIds) is { Length: > 1 } many ? many.ToList() : null,
        Question = req.Question.Trim(),
        Answer = req.Answer,
        Note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim(),
        ApprovedBy = approvedBy.Trim(),
        ApprovedAt = DateTime.UtcNow,
        Mode = string.IsNullOrWhiteSpace(req.Mode) ? null : ResolveMode(req.Mode, false).Id,
        Verified = req.Verified ?? true,
        // Onaylayan cevabı düzenlediyse modelin ilk metni de saklanır (kimin neyi değiştirdiği görülebilsin).
        OriginalAnswer = originalAnswer,
        Sources = tracker.ExtractSources(req.Answer, req.ScopeId),
        Usage = UsageOf(req.Usage, pricing),
        Benefit = benefit,
        EditRatio = originalAnswer == null ? 0 : BenefitCodes.EditRatio(originalAnswer, req.Answer),
        ApprovedByEmail = authSettings.Enabled ? AuthSetup.Email(http.User) : null,
    };

    try
    {
        // Aynı soru daha önce onaylandıysa yeni sürüm olarak kaydedilir; önceki cevap geçmişte kalır.
        var saved = await catalog.SaveVersionAsync(entry, ct);
        vectorSync.QuestionsChanged();   // yeni soru anlam aramasına hemen girsin (arka planda)
        logger.LogInformation("Kataloğa kaydedildi: {Id} sürüm {Version} ({Scope}/{Topic}), {Sources} dayanak",
            saved.Id, saved.CurrentVersion, saved.ScopeId, saved.TopicId, saved.Sources.Count);
        return Results.Json(new { saved.Id, saved.ScopeId, version = saved.CurrentVersion, sources = saved.Sources.Count });
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Kataloğa kaydedilemedi");
        return Results.Json(new { error = "Kataloğa kaydedilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// Katalogda metin araması (soru, cevap, not, onaylayan). Model kullanılmaz. Seçili ihale tipi / konu varsa
// onların içinde, yoksa tüm katalogda aranır. Aranan kelimelerin hepsi geçmelidir.
app.MapGet("/api/catalog/search", async (string q, string? scope, string? topic, CatalogService catalog,
    SourceTracker tracker, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured) return Results.Json(new { error = "Katalog yapılandırılmadı." }, statusCode: 503);
    var terms = QuestionMatcher.SearchTerms(q ?? "");
    if (terms.Count == 0) return Results.Json(Array.Empty<object>());
    try
    {
        var entries = await catalog.ListAsync(string.IsNullOrEmpty(scope) ? null : scope, topic, ct);
        var results = entries
            .Select(e => (Entry: e, Text: $"{e.Question}\n{e.Answer}\n{e.Note}\n{e.ApprovedBy}"))
            .Where(x => QuestionMatcher.ContainsAllTerms(x.Text, terms))
            // Sorusunda geçenler önce gelir.
            .OrderByDescending(x => QuestionMatcher.ContainsAllTerms(x.Entry.Question, terms))
            .ThenByDescending(x => x.Entry.ApprovedAt)
            .Take(50)
            .Select(x =>
            {
                var f = tracker.Check(x.Entry);
                return new
                {
                    x.Entry.Id, x.Entry.ScopeId, x.Entry.TopicId, x.Entry.Question, x.Entry.ApprovedBy, x.Entry.ApprovedAt,
                    x.Entry.IsVerified, x.Entry.Mode,
                    f.UpToDate, f.Changes,
                    snippet = QuestionMatcher.ContainsAllTerms(x.Entry.Question, terms)
                        ? null
                        : QuestionMatcher.Snippet($"{x.Entry.Answer}\n{x.Entry.Note}", terms),
                };
            });
        return Results.Json(results);
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Katalogda arama yapılamadı");
        return Results.Json(new { error = "Kataloğa erişilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// "Sor" düğmesine basıldığında, modeli çağırmadan ÖNCE katalogda aynı veya benzer onaylı soru aranır.
// Aynı ihale tipi içinde aranır; konu seçildiyse o konudakiler ve konusu belirtilmemiş kayıtlar dahil edilir.
// - exact: birebir aynı soru → doğrudan açılır.
// - best: kelime benzerliği (soru + onaylı cevap metni) Catalog:AutoOpenThreshold üstünde ve kodu değişmemiş en iyi kayıt → doğrudan açılır.
// - similar: anlam benzerliği Catalog:SuggestThreshold ve üstündeki diğer kayıtlar → öneri listesi.
// Onaylı cevabın gösterimi (tekrar kullanım sayımı). kind: "match" (soru sorarken katalogdan geldi) veya "view"
// (kayıtlı sorulardan açıp okudu). Aynı kişi + kayıt + gün bir kez sayılır; onaylayanın kendi gösterimi sayılmaz.
// Sayım başarısız olursa ekran etkilenmez (hata loglanır).
app.MapPost("/api/catalog/usage", async (ReuseRequest req, CatalogService catalog, SourceTracker tracker, CatalogReuseService reuse,
    HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!reuse.IsConfigured) return Results.Json(new { skipped = "katalog kapalı" });
    if (req.Kind is not (ReuseRecord.KindMatch or ReuseRecord.KindView)) return Results.BadRequest(new { error = "Geçersiz tür." });
    var (user, userName) = ReuseUser(http, authSettings.Enabled);
    try
    {
        var entry = await catalog.GetAsync(req.ScopeId, req.Id, ct);
        if (entry == null) return Results.NotFound();
        var record = await reuse.RecordAsync(entry, req.Kind, tracker.Check(entry).UpToDate, user, userName, ct);
        return record == null
            ? Results.Json(new { skipped = "kendi onayladığı kayıt" })
            : Results.Json(new { record.Id, record.Month, record.Status });
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogWarning(ex, "Kullanım kaydedilemedi ({Scope}/{Id})", req.ScopeId, req.Id);
        return Results.Json(new { skipped = "kaydedilemedi" });
    }
});

// Katalog cevabından sonra kullanıcı modele sordu: "not-this" (Bu değil / başka öneri) veya "reask" (Yeniden incele).
app.MapPost("/api/catalog/usage/{month}/{id}/reject", async (string month, string id, ReuseRejectRequest req, CatalogReuseService reuse,
    HttpContext http, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!reuse.IsConfigured) return Results.Json(new { ok = false });
    try
    {
        return Results.Json(new { ok = await reuse.RejectAsync(month, id, req.Status, ReuseUser(http, authSettings.Enabled).User, ct) });
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogWarning(ex, "Kullanım durumu güncellenemedi ({Month}/{Id})", month, id);
        return Results.Json(new { ok = false });
    }
});

app.MapPost("/api/catalog/match", async (CatalogMatchRequest req, CatalogService catalog, CatalogOptions catalogOptions,
    RelatedAnswerService relatedAnswers, SourceTracker tracker, ScopeService scopes, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!catalog.IsConfigured || string.IsNullOrWhiteSpace(req.Question))
        return Results.Json(new { exact = (object?)null, best = (object?)null, similar = Array.Empty<object>() });
    try
    {
        var scopeId = string.IsNullOrEmpty(req.ScopeId) ? CatalogService.NoScope : req.ScopeId;
        var entries = (await catalog.ListAsync(scopeId, null, ct))
            .Where(e => e.MatchesTopics(scopes.Tree.Branch(TopicIdsOf(req.TopicId, req.TopicIds))))
            .ToList();

        object Summary(CatalogEntry e, double score, CatalogFreshness f) => new
        {
            e.Id, e.ScopeId, e.TopicId, e.Question, e.ApprovedBy, e.ApprovedAt, e.IsVerified, e.Mode,
            f.UpToDate, score = Math.Round(score, 2),
        };

        var exact = entries.FirstOrDefault(e => QuestionMatcher.IsSame(e.Question, req.Question));
        var others = entries.Where(e => e != exact).ToList();

        // Doğrudan açma kararı kelime eşleşmesiyle verilir: anlam araması "baz fiyat var mı" ile "rezerv fiyat var mı" gibi
        // tek kelimesi farklı soruları aynı sanabilir ve model çağrılmadan yanlış cevap açılırdı.
        var byWords = others.Select(e => (Entry: e, Score: QuestionMatcher.Score(req.Question, e.Question, e.Answer)))
            .OrderByDescending(x => x.Score).ToList();
        var top = byWords.FirstOrDefault();
        var best = exact == null && top.Entry != null && top.Score >= catalogOptions.AutoOpenThreshold
            && tracker.Check(top.Entry) is { UpToDate: true } fresh ? Summary(top.Entry, top.Score, fresh) : null;

        // Öneri listesi anlam aramasıyla kurulur (yazılan sorunun onaylı SORULARA benzerliği). Kelime eşleşmesi yalnızca
        // anlam araması kapalıysa veya çalışmadıysa kullanılır.
        var meanings = await relatedAnswers.MeaningsAsync(req.Question, scopeId, ct);
        var candidates = (meanings.Count == 0 ? byWords : others.Select(e => (Entry: e, Score: meanings.GetValueOrDefault(e.Id))))
            .Where(x => x.Score >= catalogOptions.SuggestThreshold && (best == null || x.Entry != top.Entry))
            .OrderByDescending(x => x.Score).ToList();
        var similar = candidates
            .Where(x => x.Score >= candidates[0].Score - catalogOptions.SuggestGap)
            .Take(3)
            .Select(x => Summary(x.Entry, x.Score, tracker.Check(x.Entry)))
            .ToList();

        return Results.Json(new { exact = exact == null ? null : Summary(exact, 1, tracker.Check(exact)), best, similar });
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        // Katalog erişilemiyorsa soru yine de sorulabilsin: eşleşme yok gibi davran.
        logger.LogError(ex, "Katalog eşleştirmesi yapılamadı");
        return Results.Json(new { exact = (object?)null, best = (object?)null, similar = Array.Empty<object>(), error = "Kataloğa erişilemedi." });
    }
});

// Model ve Cosmos kullanmadan: bir cevaptan hangi dayanakların çıkarılacağını gösterir (kontrol amaçlı).
app.MapPost("/api/catalog/sources-preview", (SourcesPreviewRequest req, SourceTracker tracker) =>
    tracker.ExtractSources(req.Answer, req.ScopeId).Select(s => new { s.Kind, s.Label, s.Repo, s.Path, s.StartLine, s.EndLine }));

// Soru-cevap. İnceleme tarayıcı bağlantısından bağımsız arka planda çalışır (AskJobStore); ilerleme adımları ve
// cevap Server-Sent Events (SSE) ile akıtılır. Bağlantı koparsa tarayıcı GET /api/ask/{id}/stream ile kaldığı
// yerden devam eder; sayfa yenilenirse aynı adresle tüm olaylar baştan gelir.
app.MapPost("/api/ask", async (AskRequest request, AnalystAgent agent, ScopeService scopes, ScopeGuard guard, AskJobStore jobs,
    QuotaService quota, HttpContext http, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(request.Question))
    {
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    // Süreç türü ve tip seçilmeden soru sorulamaz (ekran da "Sor"u kapalı tutar).
    if (string.IsNullOrWhiteSpace(request.ScopeId) || scopes.Scopes.All(s => s.Id != request.ScopeId))
    {
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        await http.Response.WriteAsJsonAsync(new { error = "Önce süreç türünü ve tipini seçin." });
        return;
    }

    if (!(await PermissionsOf(quota, http, logger)).CanAsk)
    {
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        await http.Response.WriteAsJsonAsync(new { error = PermissionMessages.NoAsk });
        return;
    }

    if (request.Question.Trim().Length > maxQuestionChars)
    {
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        await http.Response.WriteAsJsonAsync(new { error = $"Soru en fazla {maxQuestionChars:N0} karakter olabilir. Soruyu kısaltın veya ayrı sorulara bölün." });
        return;
    }

    // Soru seçimle uyuşmuyorsa model çağrılmaz (ekran bunu önceden /api/ask/check ile de sorar).
    if (CheckSelection(request, scopes, guard) is { } mismatch)
    {
        http.Response.StatusCode = StatusCodes.Status409Conflict;
        await http.Response.WriteAsJsonAsync(new { error = mismatch.Message, mismatch });
        return;
    }

    // Aylık token hakkı bitmişse model çağrılmaz.
    var quotaUser = quota.UserKey(http, authSettings);
    if (await quota.CheckAsync(quotaUser, http.RequestAborted) is { Exhausted: true } exhausted)
    {
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await http.Response.WriteAsJsonAsync(new { error = QuotaService.ExhaustedMessage(exhausted), quota = exhausted });
        return;
    }

    var job = jobs.Create();
    var question = request.Question.Trim();
    var mode = ResolveMode(request.Mode, request.FastMode);
    var scope = scopes.Build(request.ScopeId, TopicIdsOf(request.TopicId, request.TopicIds));
    logger.LogInformation("İnceleme başladı {Id} | Mod: {Mode}", job.Id, mode.Id);

    _ = Task.Run(async () =>
    {
        try
        {
            await agent.RunAsync(question, scope, mode, quota.Track(job, quotaUser), job.Cancellation.Token,
                request.AnswerLength);
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            job.Add(job.StoppedByUser
                ? new AgentEvent("stopped", "Sorgu durduruldu.")
                : new AgentEvent("error", "İnceleme durduruldu: sayfa uzun süre kapalı kaldı. Soruyu yeniden sorabilirsiniz."));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Soru yanıtlanırken hata oluştu ({Id})", job.Id);
            // Model servisine erişilemediyse / süre aşıldıysa ekran buna özel uyarı ve "Tekrar dene" gösterir.
            job.Add(ServiceErrors.Classify(ex) is { } kind
                ? new AgentEvent("service-error", kind)
                : new AgentEvent("error", "Soru yanıtlanırken bir hata oluştu. Ayrıntılar sunucu loglarında."));
        }
        finally
        {
            job.Complete();
        }
    });

    await AskJobStore.StreamAsync(job, 0, http);
});

// Kopan bağlantıyı sürdürmek veya sayfa yenilenince cevabı geri getirmek için: "after" sırasından itibaren olaylar.
// İncelemenin bitip bitmediği (sayfa yenilenince biten inceleme geri getirilmez, süren inceleme şeritte izlenir).
app.MapGet("/api/ask/{id}/status", (string id, AskJobStore jobs) =>
    jobs.Get(id) is { } job ? Results.Json(new { completed = job.Completed }) : Results.NotFound());

// Kullanıcı "Durdur"a bastı: süren inceleme ve o anki model isteği kesilir. Biten inceleme etkilenmez.
app.MapPost("/api/ask/{id}/stop", (string id, AskJobStore jobs) =>
    jobs.Get(id) is { } job ? Results.Json(new { stopped = job.Stop() }) : Results.NotFound());

app.MapGet("/api/ask/{id}/stream", async (string id, int? after, AskJobStore jobs, HttpContext http) =>
{
    var job = jobs.Get(id);
    if (job == null)
    {
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        await http.Response.WriteAsJsonAsync(new { error = "İnceleme bulunamadı (süresi dolmuş veya sunucu yeniden başlamış olabilir)." });
        return;
    }
    await AskJobStore.StreamAsync(job, after ?? 0, http);
});

// Giriş yapan kullanıcıyı kaydeder ve bu ayki token hakkını döndürür (ekrandaki "Kalan kullanımlarım").
app.MapGet("/api/quota", async (QuotaService quota, HttpContext http, ILogger<Program> logger) =>
{
    var user = quota.UserKey(http, authSettings);
    if (user == null) return Results.Json(new { enabled = false });
    try
    {
        await quota.RegisterAsync(user, authSettings.Enabled ? AuthSetup.DisplayName(http.User) : null, http.RequestAborted);
        return Results.Json(await quota.GetStatusAsync(user, http.RequestAborted));
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Kota okunamadı");
        return Results.Json(new { enabled = false });
    }
});

// ---- Kullanıcılar ve token hakları (yönetici) ----
// Sayfa herkese açılır ama veriler yalnızca yöneticiye (Quota:Admins; giriş kapalıysa herkes) döner.
app.MapGet("/users", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "users.html"));
app.MapGet("/reports", (IWebHostEnvironment env, HttpContext http) => DocumentEndpoints.Page(env, http, "reports.html"));

// Yönetim raporu (yalnızca yöneticiler): from/to "yyyy-MM" (ikisi dahil; boşsa bu ay).
// Görme: yöneticiler ve "Rapor" yetkisi verilenler. Saat maliyetlerini yalnızca yöneticiler değiştirir.
app.MapGet("/api/admin/report", async (string? from, string? to, ReportService reports, QuotaService quota, HttpContext http, ILogger<Program> logger) =>
{
    if (!(await PermissionsOf(quota, http, logger)).CanViewReports)
        return Results.Json(new { error = "Raporları görme yetkiniz yok. Yetki için yöneticinize başvurun." }, statusCode: StatusCodes.Status403Forbidden);
    if (!catalogOptionsForQuota.IsConfigured)
        return Results.Json(new { error = "Raporlar için Cosmos (Catalog:Endpoint) yapılandırılmalı." }, statusCode: 503);
    try
    {
        var rates = await reports.GetRatesAsync(http.RequestAborted);
        var report = await reports.BuildAsync(from ?? ReportService.CurrentMonth(), to ?? ReportService.CurrentMonth(), http.RequestAborted);
        return Results.Json(new { rates, report, currentMonth = ReportService.CurrentMonth(), canEditRates = quota.IsAdmin(http, authSettings) });
    }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Rapor hazırlanamadı");
        return Results.Json(new { error = "Rapor hazırlanamadı. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
});

// Kazancın dolar karşılığı için saat maliyetleri (yazılımcı / analist, dolar).
app.MapPut("/api/admin/report/rates", (ReportRatesRequest req, ReportService reports, QuotaService quota, HttpContext http, ILogger<Program> logger) =>
    AdminCall(quota, http, logger, async () =>
    {
        if (req.DeveloperHourlyUsd is < 0 or > 1000 || req.AnalystHourlyUsd is < 0 or > 1000)
            return Results.BadRequest(new { error = "Saat maliyeti 0 ile 1.000 dolar arasında olmalı." });
        var saved = await reports.SetRatesAsync(Math.Round(req.DeveloperHourlyUsd, 2), Math.Round(req.AnalystHourlyUsd, 2), AdminName(http), http.RequestAborted);
        logger.LogInformation("Rapor saat maliyetleri değişti: yazılımcı {Dev} $, analist {Analyst} $ ({By})",
            saved.DeveloperHourlyUsd, saved.AnalystHourlyUsd, saved.ChangedBy);
        return Results.Json(saved);
    }));

app.MapGet("/api/admin/access", (QuotaService quota, HttpContext http) =>
    Results.Json(new { isAdmin = quota.IsAdmin(http, authSettings) }));

// Giriş yapan kullanıcının soru sorma / onay yetkisi. Kayıtlara erişilemezse engellenmez (hata loglanır), kota gibi.
async Task<UserPermissions> PermissionsOf(QuotaService quota, HttpContext http, ILogger logger)
{
    if (!catalogOptionsForQuota.IsConfigured)
        return new UserPermissions(true, true, false, quota.IsAdmin(http, authSettings), quota.IsAdmin(http, authSettings));
    try { return await quota.GetPermissionsAsync(http, authSettings, http.RequestAborted); }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        // Soru ve onay engellenmez; rapor görme yalnızca yöneticiye kalır.
        logger.LogError(ex, "Yetkiler okunamadı; istek engellenmedi");
        return new UserPermissions(true, true, false, quota.IsAdmin(http, authSettings), quota.IsAdmin(http, authSettings));
    }
}

// Ekran: soru sorma ve onay düğmelerini yetkiye göre gösterir (asıl kontrol uç noktalarda).
app.MapGet("/api/permissions", async (QuotaService quota, HttpContext http, ILogger<Program> logger) =>
    Results.Json(await PermissionsOf(quota, http, logger)));

string AdminName(HttpContext http) => authSettings.Enabled
    ? AuthSetup.DisplayName(http.User) ?? AuthSetup.Email(http.User) ?? "bilinmiyor"
    : "yerel (giriş kapalı)";

const long MaxMonthlyTokens = 1_000_000_000;

async Task<IResult> AdminCall(QuotaService quota, HttpContext http, ILogger logger, Func<Task<IResult>> action)
{
    if (!quota.IsAdmin(http, authSettings))
        return Results.Json(new { error = "Bu sayfa yalnızca yöneticiler içindir." }, statusCode: StatusCodes.Status403Forbidden);
    if (!catalogOptionsForQuota.IsConfigured)
        return Results.Json(new { error = "Kullanıcı kayıtları için Cosmos (Catalog:Endpoint) yapılandırılmalı." }, statusCode: 503);
    try { return await action(); }
    catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
    {
        logger.LogError(ex, "Kullanıcı kayıtlarına erişilemedi");
        return Results.Json(new { error = "Kullanıcı kayıtlarına erişilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
    }
}

app.MapGet("/api/admin/users", (QuotaService quota, QuotaOptions quotaOptions, PricingOptions pricing, HttpContext http, ILogger<Program> logger) =>
    AdminCall(quota, http, logger, async () =>
    {
        var settings = await quota.GetSettingsAsync(http.RequestAborted);
        var users = await quota.ListAsync(http.RequestAborted);
        return Results.Json(new
        {
            enforced = quotaOptions.Enabled,
            month = QuotaService.CurrentMonth(),
            resetsAt = QuotaService.NextReset(),
            defaultLimit = settings.MonthlyTokens,
            configDefault = quotaOptions.MonthlyTokens,
            defaultChangedBy = settings.ChangedBy,
            defaultChangedAt = settings.ChangedAt,
            pricing = AnalystAgent.PricingReport(pricing),
            permissions = await quota.GetPermissionSettingsAsync(http.RequestAborted),
            admins = quotaOptions.Admins.Select(a => a.Trim().ToLowerInvariant()),
            users = users.OrderByDescending(u => u.Status.Used).ThenBy(u => u.User.Email).Select(u => new
            {
                email = u.User.Email,
                name = u.User.Name,
                firstSeenAt = u.User.FirstSeenAt,
                lastSeenAt = u.User.LastSeenAt,
                limit = u.Status.Limit,
                limitSource = u.Status.LimitSource,
                ownLimit = u.User.MonthlyLimit,
                used = u.Status.Used,
                remaining = u.Status.Remaining,
                questions = u.Status.Questions,
                // Bu ayın ölçülen maliyeti ve karşılık geldiği token (maliyet kaydından önceki kullanım bunun dışında).
                costUsd = u.User.Months.GetValueOrDefault(QuotaService.CurrentMonth())?.CostUsd ?? 0,
                costTokens = u.User.Months.GetValueOrDefault(QuotaService.CurrentMonth())?.CostTokens ?? 0,
                canAsk = u.User.CanAsk == true,
                canApprove = u.User.CanApprove == true,
                canViewReports = u.User.CanViewReports == true,
                permissionsChangedBy = u.User.PermissionsChangedBy,
                permissionsChangedAt = u.User.PermissionsChangedAt,
                limitChangedBy = u.User.LimitChangedBy,
                limitChangedAt = u.User.LimitChangedAt,
            }),
        });
    }));

app.MapPut("/api/admin/quota/default", (AdminDefaultLimitRequest req, QuotaService quota, HttpContext http, ILogger<Program> logger) =>
    AdminCall(quota, http, logger, async () =>
    {
        if (req.MonthlyTokens is < 0 or > MaxMonthlyTokens)
            return Results.BadRequest(new { error = $"Hak 0 ile {MaxMonthlyTokens:N0} token arasında olmalı." });
        var saved = await quota.SetDefaultLimitAsync(req.MonthlyTokens, AdminName(http), http.RequestAborted);
        return Results.Json(new { defaultLimit = saved.MonthlyTokens, defaultChangedBy = saved.ChangedBy, defaultChangedAt = saved.ChangedAt });
    }));

app.MapPut("/api/admin/users/limit", (AdminUserLimitRequest req, QuotaService quota, HttpContext http, ILogger<Program> logger) =>
    AdminCall(quota, http, logger, async () =>
    {
        var emails = (req.Emails ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).ToList();
        if (emails.Count == 0) return Results.BadRequest(new { error = "En az bir kullanıcı seçin." });
        if (emails.Count > 1000) return Results.BadRequest(new { error = "Tek seferde en fazla 1.000 kullanıcı güncellenebilir." });
        var invalid = emails.Where(e => e.Length > 254 || e.Count(c => c == '@') != 1 || e.StartsWith('@') || e.EndsWith('@')).ToList();
        if (invalid.Count > 0) return Results.BadRequest(new { error = $"Geçersiz e-posta: {string.Join(", ", invalid.Take(3))}" });
        if (req.MonthlyTokens is < 0 or > MaxMonthlyTokens)
            return Results.BadRequest(new { error = $"Hak 0 ile {MaxMonthlyTokens:N0} token arasında olmalı." });
        var updated = await quota.SetUserLimitsAsync(emails, req.MonthlyTokens, AdminName(http), http.RequestAborted);
        return Results.Json(new { updated });
    }));

// Soru sorma / onay yetkisi modu: false = herkes, true = yalnızca yöneticiler ve yetki verilenler.
app.MapPut("/api/admin/permissions/mode", (AdminPermissionModeRequest req, QuotaService quota, HttpContext http, ILogger<Program> logger) =>
    AdminCall(quota, http, logger, async () =>
        Results.Json(await quota.SetRestrictedAsync(req.Restricted, AdminName(http), http.RequestAborted))));

// Kişi bazında yetki (null olan değişmez).
app.MapPut("/api/admin/users/permissions", (AdminUserPermissionsRequest req, QuotaService quota, HttpContext http, ILogger<Program> logger) =>
    AdminCall(quota, http, logger, async () =>
    {
        var emails = (req.Emails ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).ToList();
        if (emails.Count == 0) return Results.BadRequest(new { error = "En az bir kullanıcı seçin." });
        if (emails.Count > 1000) return Results.BadRequest(new { error = "Tek seferde en fazla 1.000 kullanıcı güncellenebilir." });
        if (req.CanAsk == null && req.CanApprove == null && req.CanViewReports == null)
            return Results.BadRequest(new { error = "Değiştirilecek yetki seçilmedi." });
        var updated = await quota.SetUserPermissionsAsync(emails, req.CanAsk, req.CanApprove, req.CanViewReports, AdminName(http), http.RequestAborted);
        return Results.Json(new { updated });
    }));

app.MapDocumentEndpoints(authSettings);

app.Run();

// FastMode eski ekranlarla uyumluluk için duruyor; yeni ekran Mode ("fast" / "balanced") gönderir. Derin mod kaldırıldı; eski "deep" istekleri varsayılan moda düşer.
// TopicIds: ekranda birden çok konu seçilebilir. TopicId tek konulu eski istekler için duruyor.
public sealed record AskRequest(string Question, string? ScopeId = null, string? TopicId = null, bool FastMode = false, string? Mode = null,
    string[]? TopicIds = null, string? AnswerLength = null);
public sealed record NarrowingPreviewRequest(string Question, string? ScopeId = null, string[]? TopicIds = null, string? ExcludeId = null,
    bool Force = false, bool NoRelated = false, bool IncludePack = false, double? SemanticWeight = null);
public sealed record EvidencePreviewRequest(string Draft, string? ScopeId = null, string? TopicId = null, string[]? TopicIds = null);
public sealed record SaveCatalogRequest(string Question, string Answer, string? ApprovedBy, string? ScopeId = null, string? TopicId = null,
    string? Note = null, string? Mode = null, bool? Verified = null, string? OriginalAnswer = null, string[]? TopicIds = null,
    AnswerUsageRequest? Usage = null, AnswerBenefitRequest? Benefit = null);
/// <summary>Onay penceresindeki kazanç beyanı (değerler <see cref="BenefitCodes"/> listelerinden).</summary>
public sealed record AnswerBenefitRequest(int SavedMinutes, string? SavedFor, int Accuracy, string? Purpose, string? VerifiedBy = null,
    string? WorkItem = null);
public sealed record ReuseRequest(string ScopeId, string Id, string Kind);
public sealed record ReportRatesRequest(double DeveloperHourlyUsd, double AnalystHourlyUsd);
public sealed record ReuseRejectRequest(string Status);
/// <summary>Ekranın token dökümünden gelen sayılar (maliyet sunucuda bunlardan hesaplanır).</summary>
public sealed record AnswerUsageRequest(long InputTokens, long CachedTokens, long OutputTokens, int Requests, double Seconds);
public sealed record SourcesPreviewRequest(string Answer, string? ScopeId = null);
public sealed record CatalogMatchRequest(string Question, string? ScopeId = null, string? TopicId = null, string[]? TopicIds = null);

/// <summary>Kullanıcılar sayfası: herkese uygulanan varsayılan aylık hak.</summary>
record AdminDefaultLimitRequest(long MonthlyTokens);

/// <summary>Kullanıcılar sayfası: seçili kullanıcılara kişiye özel hak (null: kişiye özel hakkı kaldır, varsayılana dön).</summary>
record AdminUserLimitRequest(List<string>? Emails, long? MonthlyTokens);
record AdminPermissionModeRequest(bool Restricted);
record AdminUserPermissionsRequest(List<string>? Emails, bool? CanAsk, bool? CanApprove, bool? CanViewReports);

/// <summary>Yetkisiz soru sorma / onay isteklerine dönen mesajlar.</summary>
static class PermissionMessages
{
    public const string NoAsk = "Modele soru sorma yetkiniz yok. Kayıtlı sorulardaki onaylı cevapları görebilirsiniz; yetki için yöneticinize başvurun.";
    public const string NoApprove = "Cevap onaylama ve kayıtlı soruları değiştirme yetkiniz yok. Yetki için yöneticinize başvurun.";
}
