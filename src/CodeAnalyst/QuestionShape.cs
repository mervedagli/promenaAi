using System.Globalization;
using System.Text.RegularExpressions;

namespace CodeAnalyst;

/// <summary>
/// Sorunun biçimini kurallarla belirler (model kullanılmaz). Kapalı uçlu (evet/hayır) sorular — "Brezilya ihalede baz
/// fiyat var mı?", "Rezerv fiyat tedarikçiye gösterilir mi?" — kısa cevap ister; modele bu yönde ek talimat verilir.
/// Soruda "nasıl", "neden", "hangi", "açıkla" gibi açık uçlu bir ifade varsa soru açık uçlu sayılır (uzun cevap normaldir).
/// </summary>
public static partial class QuestionShape
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    // Türkçe soru eki ayrı yazılır: mı / mi / mu / mü ve çekimli halleri (mısın, midir, müdür, mıyız…).
    [GeneratedRegex(@"(^|\s)m[ıiuü](s[ıiuü]n([ıiuü]z)?|d[ıiuü]r|y[ıiuü]m|y[ıiuü]z|l[ıiuü])?(?=\s|[?.!,;:]|$)")]
    private static partial Regex YesNoParticle();

    // Bitişik yazılmış soru eki. Kelime sonundaki "mi/mı" çok sık (sistemi, kalemi), bu yüzden yalnızca güvenli durumlar:
    // a) fiil + ek: "gösterilirmi", "yapılıyormu", "verilebilirmi", "olurmu", "gerekirmi" (geniş zaman / -yor / -abilir)
    // b) sık kalıplar: "varmı", "yokmu", "mümkünmü", "zorunlumu", "doğrumu", "aynımı"
    // c) sorunun son kelimesi ek ile bitiyor ve ardından "?" geliyor: "…tedarikçiye açıkmı?"
    [GeneratedRegex(@"\b(?!yirmi\b)\w*(yor|[ıiuü]r|[ae]r|[ae]bil[ıi]r|[ıiuü]l[ıiuü]r)m[ıiuü](d[ıiuü]r|s[ıiuü]n([ıiuü]z)?)?\b|" +
                    @"\b(var|yok|mümkün|zorunlu|gerekli|doğru|aynı|açık|kapalı|aktif|pasif|geçerli|uygun)m[ıiuü]\b|" +
                    @"\w{3,}m[ıiuü]\s*\?+\s*$")]
    private static partial Regex AttachedParticle();

    // Açık uçlu soru ifadeleri: bunlardan biri varsa soru detay ister.
    [GeneratedRegex(@"(^|[\s,(])(nasıl|neden|niçin|niye|hangi|ne zaman|nerede|nereden|nereye|kaç(?=\s|ı|a|$)|ne kadar|kim(?=\s|in|e\b|$)|nedir|ne demek|ne olur|neler|" +
                    @"açıkla|anlat|listele|örnek|fark|adım adım|sırasıyla|hesapla|detay|ayrıntı)")]
    private static partial Regex OpenMarker();

    /// <summary>Soru evet/hayır türünde mi?</summary>
    public static bool IsClosed(string question)
    {
        var q = question.Trim().ToLower(Tr);
        return q.Length > 0 && (YesNoParticle().IsMatch(q) || AttachedParticle().IsMatch(q)) && !OpenMarker().IsMatch(q);
    }

    /// <summary>
    /// Kısa cevap istenecek mi: analist "short" / "long" seçtiyse o, "auto" (varsayılan) ise soru biçimine göre.
    /// </summary>
    public static bool WantsShortAnswer(string question, string? answerLength) => answerLength?.ToLowerInvariant() switch
    {
        "short" => true,
        "long" => false,
        _ => IsClosed(question),
    };

    /// <summary>
    /// Kısa cevapta soru metnine eklenen talimat. Kapalı uçlu (evet/hayır) soruda cevap Evet / Hayır gibi bir hükümle
    /// başlar; açık uçlu soruda ("hangi kullanıcılar listelenir?") hüküm kelimesi istenmez, doğrudan cevap verilir.
    /// (Açık uçlu soruya da hüküm istenirse model sorunun bir kısmını doğrulayamadığında "Kısmen." ile başlıyor.)
    /// </summary>
    public static string ShortAnswerNoteFor(string question) => IsClosed(question) ? ClosedShortNote : OpenShortNote;

    /// <summary>Analist "Detaylı" seçti mi?</summary>
    public static bool WantsLongAnswer(string? answerLength) => string.Equals(answerLength, "long", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// "Detaylı" seçildiğinde soru metnine eklenen talimat: rakamlı örnekler ve karşılaştırma tabloları. Sistem talimatı tablo
    /// istemediği için eklenir; ayrıca "her cümle soruyu cevaplamalı" kuralı örnekleri gereksiz saydırmasın.
    /// </summary>
    public const string LongAnswerNote = """


        ## Cevap uzunluğu: DETAYLI CEVAP
        Analist ayrıntılı cevap istedi. Sistem talimatındaki cevap biçimine ek olarak:
        - Sorunun cevabındaki hesap, sınır veya karşılaştırma içeren HER kural için rakamlı örnek ver: kabul edilen ve reddedilen
          birer durum. Örnekte ayarları, girilen değeri, hesabı ve kullanıcının gördüğü sonucu yaz; hesabı koddaki formülle yap.
        - Rakam içermeyen kurallarda (yetki, durum, görünürlük gibi), anlamayı kolaylaştırıyorsa kısa bir senaryo yaz.
        - Üç veya daha fazla durum, ayar, rol ya da ihale tipi aynı ölçütlerle karşılaştırılıyorsa Markdown tablosu kullan. Birden
          çok rakamlı örneği de tabloda topla (ör. sütunlar: ayar, önceki teklif, yeni teklif, sonuç). Hücreler kısa olsun;
          tek bir durum için tablo yapma.
        - Kuralı açıklayan örnek ve tablo, sorulan soruyu doğrudan cevaplayan içerik sayılır. Tablo ve örneklerde de kod bilgisi
          yazma; dayandıkları kuralın köşeli parantezli numarasını koy.
        - Detaylı, konuyu genişletmek demek değildir: sorulmayan işlemleri anlatma, aynı kuralı başka sözlerle tekrarlama,
          örnek çıkarmak için kodda görmediğin bir kural uydurma.
        """;

    private const string ClosedShortNote = """


        ## Cevap uzunluğu: KISA CEVAP
        Bu soru evet/hayır türünde (kapalı uçlu). Sistem talimatındaki cevap biçimini şöyle kısalt:
        - Analist bölümünün ilk satırı kalın, net cevap olsun: **Evet.** / **Hayır.** / **Duruma bağlı.** / **Ayara bağlı.** / **Kısmen.**
          Hüküm sorunun sorduğu noktaya verilir; her teklife uygulanan ilgisiz kontroller (en iyi teklifi geçme, min–maks
          aralığı vb.) hükmü değiştirmez. Sorulan noktanın kendi sonucu soruda belirtilmeyen bir koşula göre değişiyorsa
          "Duruma bağlı" (koşul bir ihale ayarıysa "Ayara bağlı") yaz ve koşulu ilk cümlede söyle.
          "Kısmen" yalnızca sorunun bir kısmı için evet, bir kısmı için hayırsa kullanılır; doğrulayamadığın bir ayrıntı için kullanma.
        - Ardından en fazla 2-3 cümle (yaklaşık 80 kelime) gerekçe yaz; gerekiyorsa tek bir kısa örnek ver.
        - Başlık, uzun özet ve birden çok örnek senaryo YAZMA. "Doğrulanamayan noktalar" başlığı açma.
        - "Dikkat" başlığı kısa cevapta da aynı ölçütlerle yazılır (en fazla 4 madde) ama her madde tek cümle olsun.
          Bu maddeler yukarıdaki cümle / kelime sınırına dahil değildir. Ölçütlere uyan durum yoksa başlığı hiç açma.
        - Köşeli parantezli numaralar ve Teknik dayanaklar bölümü yine olsun ama en fazla 3-4 madde.
        - "Hayır" yalnızca, özelliğin bulunduğu kodda bu durumun dışarıda bırakıldığını gösteren satırı gördüysen yazılır
          (ör. özellik yalnızca başka ihale tiplerine uygulanıyor) ya da özelliği araçla aradın ve kodda hiç bulamadın.
          İkinci durumda gerekçe cümlesi "… yapan bir işlem bulunmuyor" olur. Yakın ama başka bir şeyi yapan kodu
          (ör. bir güncelleme ekranının ihale tipini değiştirmemesi) "Hayır"ın dayanağı gibi gösterme.
        - "Evet" için gerekli kodu gördüğün anda araştırmayı bırak ve cevabı yaz. "Hayır" demeden önce
          ise özelliği en az bir kez araçla ara (ilgili kelimelerle search_code / map_find).
        """;

    private const string OpenShortNote = """


        ## Cevap uzunluğu: KISA CEVAP
        Analist kısa cevap istedi. Soru evet/hayır türünde DEĞİL; cevaba Evet / Hayır / Kısmen / Ayara bağlı gibi bir
        hüküm kelimesiyle BAŞLAMA, sorulan şeyi doğrudan cevapla. Sistem talimatındaki cevap biçimini şöyle kısalt:
        - Analist bölümü en fazla 3-5 cümle (yaklaşık 120 kelime) olsun; birden çok şey soruluyorsa (ör. hangi kurallar,
          hangi kullanıcılar) her birini kısa bir madde olarak yaz.
        - Başlık, uzun özet ve birden çok örnek senaryo YAZMA. "Doğrulanamayan noktalar" başlığı açma.
        - "Dikkat" başlığı kısa cevapta da aynı ölçütlerle yazılır (en fazla 4 madde) ama her madde tek cümle olsun.
          Bu maddeler yukarıdaki cümle / kelime sınırına dahil değildir. Ölçütlere uyan durum yoksa başlığı hiç açma.
        - Köşeli parantezli numaralar ve Teknik dayanaklar bölümü yine olsun ama en fazla 3-4 madde.
        - Kısa cevap daha az araştırma demek değildir: sorulan her şeyin kodunu bulana kadar oku, ama gereksiz okuma yapma.
        """;
}
