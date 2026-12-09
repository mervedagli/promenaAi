using Microsoft.Azure.Cosmos;

namespace CodeAnalyst;

/// <summary>
/// Onaylı kuralların dayandığı kodu düzenli aralıklarla kontrol eder (model kullanmaz) ve kod değişikliği tarihini
/// kayda yazar: değişiklik ilk görüldüğünde <see cref="CatalogEntry.CodeChangedAt"/> değişen dosyanın güncellenme
/// tarihiyle (tahmin) doldurulur ve sonra sabit kalır; kod eski haline dönerse alan silinir. Böylece repolar yeniden
/// indirilip dosya tarihleri değişse bile ekrandaki tarih kaymaz. Yalnızca bu alan güncellenir (patch).
/// </summary>
/// Tarih yalnızca repoları otomatik eşitleyen (RepoSync açık) sunucuda yazılır/silinir: kodu farklı sürümde olan başka
/// bir bilgisayar (ör. geliştirici makinesi) ortak katalogdaki tarihleri bozmasın. Geçersiz tarih (onaydan önce)
/// her yerde temizlenir.
public sealed class CatalogFreshnessSweeper(CatalogService catalog, SourceTracker tracker, CodeMapService codeMap,
    RepoSyncOptions repoSync, ILogger<CatalogFreshnessSweeper> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!catalog.IsConfigured) return;
        try
        {
            // Kod haritası hazır olmadan kontrol anlamsız (tüm metotlar "bulunamadı" görünür).
            while (codeMap.Current == null) await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do { await SweepAsync(stoppingToken); }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            int set = 0, cleared = 0;
            foreach (var entry in await catalog.ListAsync(null, null, ct))
            {
                if (entry.CodeChangedAt is { } old && old <= entry.ApprovedAt)
                {
                    await catalog.SetCodeChangedAtAsync(entry.ScopeId, entry.Id, null, ct);   // değişiklik onaydan önce olamaz
                    cleared++;
                    continue;
                }
                if (!repoSync.Enabled) continue;
                var f = tracker.Check(entry);
                if (!f.UpToDate && entry.CodeChangedAt == null && f.ChangedAt is { } at)
                {
                    await catalog.SetCodeChangedAtAsync(entry.ScopeId, entry.Id, at, ct);
                    set++;
                }
                else if (f.UpToDate && entry.CodeChangedAt != null)
                {
                    await catalog.SetCodeChangedAtAsync(entry.ScopeId, entry.Id, null, ct);
                    cleared++;
                }
            }
            if (set + cleared > 0)
                logger.LogInformation("Kod değişikliği tarihleri güncellendi: {Set} yeni, {Cleared} temizlendi", set, cleared);
        }
        catch (Exception ex) when (ex is CosmosException or InvalidOperationException or Azure.Identity.AuthenticationFailedException)
        {
            logger.LogWarning(ex, "Kod değişikliği taraması yapılamadı; bir sonraki turda yeniden denenecek");
        }
    }
}
