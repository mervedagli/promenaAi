using System.Security.Claims;
using Microsoft.Azure.Cosmos;

namespace CodeAnalyst;

public sealed record DocumentAskRequest(List<string> DocIds, string Question, List<DocumentTurn>? History = null);

/// <summary>Analiz dokümanları sayfası (/docs) ve API'leri. Doküman yükleme ve listeleme model kullanmaz.</summary>
public static partial class DocumentEndpoints
{
    [System.Text.RegularExpressions.GeneratedRegex(@"[ \t]*<a\b[^>]*\bid=""docsNavLink""[^>]*>.*?</a>\r?\n?",
        System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex DocsNavLinkRegex();

    /// <summary>
    /// Ekran sayfasını (index / rules / users) sunar. Dokümanlar bölümü kapalıysa menüdeki "Dokümanlar" linki
    /// sunucuda HTML'den çıkarılır: tarayıcı önbelleğine ya da JavaScript'e bağlı kalmadan hiç görünmez.
    /// Sayfa önbelleğe alınmaz (güncelleme sonrası eski sayfa görünmesin).
    /// </summary>
    public static IResult Page(IWebHostEnvironment env, HttpContext http, string file)
    {
        http.Response.Headers.CacheControl = "no-cache";
        var html = File.ReadAllText(Path.Combine(env.WebRootPath, file));
        if (!http.RequestServices.GetRequiredService<DocumentOptions>().Enabled)
            html = DocsNavLinkRegex().Replace(html, "");
        return Results.Content(html, "text/html; charset=utf-8");
    }

    public static void MapDocumentEndpoints(this WebApplication app, AuthSettings auth)
    {
        // Durum bilgisi her zaman açık: ekranlar menüdeki "Dokümanlar" linkini buna göre gösterir.
        app.MapGet("/api/docs/status", (DocumentStore store, DocumentOptions options) => new
        {
            enabled = options.Enabled,
            configured = store.IsConfigured,
            maxContextTokens = options.MaxContextTokens,
            maxUploadMb = options.MaxUploadMb,
            extensions = DocumentExtractor.SupportedExtensions,
        });

        // Bölüm kapalıysa sayfa ana sayfaya yönlenir, doküman API'leri tanımlanmaz (Documents:Enabled).
        if (!app.Services.GetRequiredService<DocumentOptions>().Enabled)
        {
            app.MapGet("/docs", () => Results.Redirect("/"));
            return;
        }

        app.MapGet("/docs", (IWebHostEnvironment env, HttpContext http) =>
        {
            // Güncelleme sonrası eski sayfa görünmesin (statik dosyalardaki gibi).
            http.Response.Headers.CacheControl = "no-cache";
            return Results.File(Path.Combine(env.WebRootPath, "docs.html"), "text/html; charset=utf-8");
        });

        app.MapGet("/api/docs", async (string? scope, string? topic, DocumentStore store, HttpContext http,
            ILogger<DocumentStore> logger, CancellationToken ct) =>
        {
            if (!store.IsConfigured) return NotConfigured();
            try
            {
                var docs = await store.ListAsync(scope, topic, ct);
                return Results.Json(docs.Select(d => new
                {
                    d.DocId, d.Title, d.FileName, d.Format, d.ScopeId, d.TopicId, d.UploadedBy, d.UploadedAt,
                    d.SectionCount, d.PageCount, d.TokenEstimate, d.HasFile, d.FileSize,
                    canDelete = CanDelete(auth, http.User, d),
                }));
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                logger.LogError(ex, "Dokümanlar listelenemedi");
                return StoreError();
            }
        });

        // İçindekiler: bölüm kimlikleri ve başlıkları (metin olmadan).
        app.MapGet("/api/docs/{docId}", async (string docId, DocumentStore store, HttpContext http,
            ILogger<DocumentStore> logger, CancellationToken ct) =>
        {
            if (!store.IsConfigured) return NotConfigured();
            try
            {
                var doc = await store.GetAsync(docId, ct);
                if (doc == null) return Results.NotFound(new { error = "Doküman bulunamadı." });
                var sections = await store.GetSectionsAsync(docId, ct);
                return Results.Json(new
                {
                    doc, canDelete = CanDelete(auth, http.User, doc),
                    sections = sections.Select(s => new { s.SectionId, s.Heading, s.Level, chars = s.Text.Length }),
                });
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                logger.LogError(ex, "Doküman okunamadı");
                return StoreError();
            }
        });

        // Cevaptaki bir kaynağa tıklanınca o bölümün metni.
        app.MapGet("/api/docs/{docId}/sections/{sectionId}", async (string docId, string sectionId, DocumentStore store,
            ILogger<DocumentStore> logger, CancellationToken ct) =>
        {
            if (!store.IsConfigured) return NotConfigured();
            try
            {
                var doc = await store.GetAsync(docId, ct);
                if (doc == null) return Results.NotFound(new { error = "Doküman bulunamadı." });
                var section = (await store.GetSectionsAsync(docId, ct)).FirstOrDefault(s => s.SectionId == sectionId);
                if (section == null) return Results.NotFound(new { error = $"Dokümanda §{sectionId} bölümü yok." });
                return Results.Json(new { title = doc.Title, section.SectionId, section.Heading, section.Text });
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                logger.LogError(ex, "Doküman bölümü okunamadı");
                return StoreError();
            }
        });

        // Yüklenen orijinal dosyayı indirir (model kullanılmaz).
        app.MapGet("/api/docs/{docId}/file", async (string docId, DocumentStore store, ILogger<DocumentStore> logger, CancellationToken ct) =>
        {
            if (!store.IsConfigured) return NotConfigured();
            try
            {
                var doc = await store.GetAsync(docId, ct);
                if (doc == null) return Results.NotFound(new { error = "Doküman bulunamadı." });
                var bytes = doc.HasFile ? await store.GetFileAsync(docId, ct) : null;
                if (bytes == null)
                    return Results.NotFound(new { error = "Bu dokümanın orijinal dosyası saklanmamış (indirme özelliğinden önce yüklenmiş). Silip yeniden yükleyebilirsiniz." });
                return Results.File(bytes, doc.ContentType ?? ContentTypeFor(doc.FileName), doc.FileName);
            }
            catch (Exception ex) when (IsStoreError(ex) || ex is FormatException)
            {
                logger.LogError(ex, "Doküman dosyası okunamadı");
                return StoreError();
            }
        });

        // Yükleme: metin çıkarılır, bölümlere ayrılır; orijinal dosya ve metin kaydedilir (model kullanılmaz).
        app.MapPost("/api/docs", async (HttpRequest request, DocumentStore store, DocumentOptions options, ScopeService scopes,
            ILogger<DocumentStore> logger, CancellationToken ct) =>
        {
            if (!store.IsConfigured) return NotConfigured();
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "Dosya gönderilmedi." });

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0) return Results.BadRequest(new { error = "Dosya seçilmedi." });
            if (file.Length > options.MaxUploadMb * 1024L * 1024L)
                return Results.BadRequest(new { error = $"Dosya çok büyük (en fazla {options.MaxUploadMb} MB)." });

            var scopeId = form["scopeId"].ToString();
            var topicId = form["topicId"].ToString();
            if (scopes.Scopes.All(s => s.Id != scopeId)) return Results.BadRequest(new { error = "İhale tipi seçin." });
            if (scopes.Topics.All(t => t.Id != topicId)) return Results.BadRequest(new { error = "Konu seçin." });

            // Orijinal dosya da saklanır (indirilebilsin diye); metin aynı baytlardan çıkarılır.
            byte[] bytes;
            await using (var upload = file.OpenReadStream())
            using (var buffer = new MemoryStream())
            {
                await upload.CopyToAsync(buffer, ct);
                bytes = buffer.ToArray();
            }

            ExtractedDocument extracted;
            try
            {
                extracted = await Task.Run(() => DocumentExtractor.Extract(file.FileName, new MemoryStream(bytes)), ct);
            }
            catch (DocumentExtractException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var tokens = DocumentStore.EstimateTokens(extracted.CharCount);
            if (tokens > options.MaxContextTokens)
                return Results.BadRequest(new
                {
                    error = $"Doküman çok büyük (yaklaşık {tokens:N0} token; sınır {options.MaxContextTokens:N0}). " +
                            "Dokümanı bölümlere ayırıp ayrı ayrı yükleyin.",
                });

            var title = form["title"].ToString().Trim();
            if (title.Length == 0) title = extracted.TitleHint ?? Path.GetFileNameWithoutExtension(file.FileName);
            var user = request.HttpContext.User;
            var doc = new DocumentRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = title.Length > 200 ? title[..200] : title,
                FileName = Path.GetFileName(file.FileName),
                Format = extracted.Format,
                ScopeId = scopeId,
                TopicId = topicId,
                UploadedBy = auth.Enabled ? AuthSetup.DisplayName(user) ?? "" : "",
                UploadedByEmail = auth.Enabled ? AuthSetup.Email(user) : null,
                SectionCount = extracted.Sections.Count,
                PageCount = extracted.PageCount,
                CharCount = extracted.CharCount,
                TokenEstimate = tokens,
                ContentType = ContentTypeFor(file.FileName),
            };
            doc.DocId = doc.Id;

            try
            {
                var saved = await store.SaveAsync(doc, extracted, bytes, ct);
                logger.LogInformation("Doküman yüklendi: {Id} '{Title}' ({Format}, {Sections} bölüm, ≈{Tokens} token)",
                    saved.DocId, saved.Title, saved.Format, saved.SectionCount, saved.TokenEstimate);
                return Results.Json(new { saved.DocId, saved.Title, saved.SectionCount, saved.TokenEstimate });
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                logger.LogError(ex, "Doküman kaydedilemedi");
                return Results.Json(new { error = "Doküman kaydedilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
            }
        });

        app.MapDelete("/api/docs/{docId}", async (string docId, DocumentStore store, HttpContext http,
            ILogger<DocumentStore> logger, CancellationToken ct) =>
        {
            if (!store.IsConfigured) return NotConfigured();
            try
            {
                var doc = await store.GetAsync(docId, ct);
                if (doc == null) return Results.NotFound(new { error = "Doküman bulunamadı." });
                if (!CanDelete(auth, http.User, doc))
                    return Results.Json(new { error = "Bu dokümanı yalnızca yükleyen kişi silebilir." }, statusCode: 403);
                await store.DeleteAsync(docId, ct);
                logger.LogInformation("Doküman silindi: {Id} '{Title}'", doc.DocId, doc.Title);
                return Results.Json(new { deleted = true });
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                logger.LogError(ex, "Doküman silinemedi");
                return StoreError();
            }
        });

        // Soru: seçili dokümanlar modele verilir. İş arka planda çalışır (AskJobStore); bağlantı koparsa tarayıcı
        // GET /api/ask/{id}/stream ile kaldığı yerden devam eder.
        app.MapPost("/api/docs/ask", async (DocumentAskRequest req, DocumentStore store, DocumentOptions options,
            DocumentAgent agent, ScopeService scopes, AskJobStore jobs, QuotaService quota, HttpContext http, ILogger<DocumentAgent> logger) =>
        {
            async Task Fail(int status, string error)
            {
                http.Response.StatusCode = status;
                await http.Response.WriteAsJsonAsync(new { error });
            }

            if (!store.IsConfigured) { await Fail(503, "Doküman deposu yapılandırılmadı (Catalog:Endpoint)."); return; }
            if (string.IsNullOrWhiteSpace(req.Question)) { await Fail(400, "Soru boş olamaz."); return; }
            // Soru sorma yetkisi (kayıtlara erişilemezse engellenmez).
            try
            {
                if (!(await quota.GetPermissionsAsync(http, auth, http.RequestAborted)).CanAsk) { await Fail(403, PermissionMessages.NoAsk); return; }
            }
            catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
            {
                logger.LogError(ex, "Yetkiler okunamadı; istek engellenmedi");
            }
            var ids = (req.DocIds ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
            if (ids.Count == 0) { await Fail(400, "En az bir doküman seçin."); return; }
            if (ids.Count > 10) { await Fail(400, "En fazla 10 doküman seçilebilir."); return; }

            List<LoadedDocument> docs = [];
            try
            {
                // Sabit sıra (doküman kimliğine göre): aynı seçim her soruda aynı doküman bloğunu üretir, önbellek tutar.
                var n = 0;
                foreach (var id in ids.Order(StringComparer.Ordinal))
                {
                    var doc = await store.GetAsync(id, http.RequestAborted);
                    if (doc == null) { await Fail(404, "Seçili dokümanlardan biri bulunamadı (silinmiş olabilir). Listeyi yenileyin."); return; }
                    var sections = await store.GetSectionsAsync(id, http.RequestAborted);
                    docs.Add(new LoadedDocument($"D{++n}", doc, sections,
                        scopes.Scopes.FirstOrDefault(s => s.Id == doc.ScopeId)?.Label ?? doc.ScopeId,
                        scopes.Topics.FirstOrDefault(t => t.Id == doc.TopicId)?.Label ?? doc.TopicId));
                }
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                logger.LogError(ex, "Dokümanlar okunamadı");
                await Fail(502, "Dokümanlara erişilemedi. Ayrıntılar sunucu loglarında.");
                return;
            }

            var total = docs.Sum(d => d.Record.TokenEstimate);
            if (total > options.MaxContextTokens)
            {
                await Fail(400, $"Seçili dokümanlar birlikte çok büyük (yaklaşık {total:N0} token; sınır {options.MaxContextTokens:N0}). Daha az doküman seçin.");
                return;
            }

            // Aylık token hakkı bitmişse model çağrılmaz (soru sorma ekranıyla ortak hak).
            var quotaUser = quota.UserKey(http, auth);
            if (await quota.CheckAsync(quotaUser, http.RequestAborted) is { Exhausted: true } exhausted)
            {
                http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await http.Response.WriteAsJsonAsync(new { error = QuotaService.ExhaustedMessage(exhausted), quota = exhausted });
                return;
            }

            var job = jobs.Create();
            var question = req.Question.Trim();
            var history = (req.History ?? []).Where(h => !string.IsNullOrWhiteSpace(h.Question) && !string.IsNullOrWhiteSpace(h.Answer)).ToList();
            logger.LogInformation("Doküman sorusu başladı {Id} | {Count} doküman", job.Id, docs.Count);

            _ = Task.Run(async () =>
            {
                try
                {
                    await agent.RunAsync(docs, question, history, quota.Track(job, quotaUser), job.Cancellation.Token);
                }
                catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
                {
                    job.Add(new AgentEvent("error", "Soru durduruldu: sayfa uzun süre kapalı kaldı. Yeniden sorabilirsiniz."));
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Doküman sorusu yanıtlanırken hata oluştu ({Id})", job.Id);
                    job.Add(new AgentEvent("error", "Soru yanıtlanırken bir hata oluştu. Ayrıntılar sunucu loglarında."));
                }
                finally
                {
                    job.Complete();
                }
            });

            await AskJobStore.StreamAsync(job, 0, http);
        });
    }

    /// <summary>Giriş kapalıyken herkes silebilir; açıkken yalnızca yükleyen (yetki modeli ileride eklenecek).</summary>
    private static bool CanDelete(AuthSettings auth, ClaimsPrincipal user, DocumentRecord doc)
    {
        if (!auth.Enabled) return true;
        var email = AuthSetup.Email(user);
        if (!string.IsNullOrEmpty(doc.UploadedByEmail))
            return string.Equals(email, doc.UploadedByEmail, StringComparison.OrdinalIgnoreCase);
        return !string.IsNullOrEmpty(doc.UploadedBy) && doc.UploadedBy == AuthSetup.DisplayName(user);
    }

    private static string ContentTypeFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".pdf" => "application/pdf",
        ".md" => "text/markdown; charset=utf-8",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };

    private static bool IsStoreError(Exception ex) =>
        ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException;

    private static IResult NotConfigured() =>
        Results.Json(new { error = "Doküman deposu yapılandırılmadı (Catalog:Endpoint)." }, statusCode: 503);

    private static IResult StoreError() =>
        Results.Json(new { error = "Dokümanlara erişilemedi. Ayrıntılar sunucu loglarında." }, statusCode: 502);
}
