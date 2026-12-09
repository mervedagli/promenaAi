using System.Net;
using System.Net.Sockets;

namespace CodeAnalyst;

/// <summary>
/// Model servisi (Foundry: GPT / Claude) hatalarını analistin anlayacağı iki türe ayırır:
/// - "timeout": istek süre sınırını aştı (HTTP zaman aşımı, 408 / 504).
/// - "unavailable": servise ulaşılamadı veya servis geçici olarak hizmet veremiyor (bağlantı hatası, 429, 5xx,
///   yetki / dağıtım bulunamadı gibi analistin düzeltemeyeceği durumlar).
/// Diğer hatalar (ör. 400, uygulama hatası) için null döner; onlar genel hata mesajıyla gösterilir.
/// </summary>
public static class ServiceErrors
{
    public const string Timeout = "timeout";
    public const string Unavailable = "unavailable";

    public static string? Classify(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            switch (e)
            {
                case TimeoutException:
                case TaskCanceledException { InnerException: TimeoutException }:
                    return Timeout;
                case HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout }:
                    return Timeout;
                case HttpRequestException { StatusCode: HttpStatusCode.BadRequest }:
                    return null;   // istek hatası: servis erişilebilir, sorun istekte
                case HttpRequestException:
                case SocketException:
                    return Unavailable;
            }

            // Anthropic SDK'nın kendi hata türleri (Claude): adlarına göre. Yalnızca SDK'nın türlerine bakılır;
            // uygulamanın kendi hataları (ör. FileNotFoundException) servis hatası sayılmaz.
            if (e.GetType().Namespace?.StartsWith("Anthropic", StringComparison.Ordinal) != true) continue;
            var name = e.GetType().Name;
            if (name.Contains("Timeout", StringComparison.OrdinalIgnoreCase)) return Timeout;
            if (name.Contains("Connection", StringComparison.OrdinalIgnoreCase) || name.Contains("RateLimit", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Overloaded", StringComparison.OrdinalIgnoreCase) || name.Contains("InternalServer", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ServiceUnavailable", StringComparison.OrdinalIgnoreCase) || name.Contains("Authentication", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Permission", StringComparison.OrdinalIgnoreCase) || name.Contains("NotFound", StringComparison.OrdinalIgnoreCase))
                return Unavailable;
        }
        return null;
    }
}
