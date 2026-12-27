namespace CodeAnalyst;

/// <summary>Analiz edilecek bir kod deposu.</summary>
public sealed class RepoConfig
{
    /// <summary>Modelin araçlarda kullanacağı kısa ad (ör. "ProSourceCore").</summary>
    public string Name { get; set; } = "";

    /// <summary>Deponun diskteki tam yolu.</summary>
    public string Path { get; set; } = "";

    /// <summary>Deponun ne içerdiğini anlatan kısa açıklama (modele yol gösterir).</summary>
    public string Description { get; set; } = "";

    /// <summary>
    /// Uzak repo adresi (ör. Azure DevOps: https://dev.azure.com/kurum/proje/_git/ProSourceCore).
    /// RepoSync açıksa uygulama bu repoyu kendi klasörüne klonlar ve düzenli olarak günceller.
    /// </summary>
    public string? RemoteUrl { get; set; }

    /// <summary>İzlenecek dal; boşsa RepoSync:Branch kullanılır.</summary>
    public string? Branch { get; set; }
}

/// <summary>
/// Repoların otomatik güncellenmesi. Açıkken uygulama repoları kendine ait ayrı bir klasöre klonlar
/// (geliştiricinin çalışma klasörüne dokunmaz), belirli aralıklarla son hali çeker ve kod değiştiyse
/// kod haritasını yeniden üretir.
/// </summary>
public sealed class RepoSyncOptions
{
    public bool Enabled { get; set; }

    /// <summary>Uygulamaya ait klon klasörü (göreli ise proje klasörüne göre). Git'e gönderilmez.</summary>
    public string BaseDir { get; set; } = "../../repos";

    /// <summary>Varsayılan dal (repo bazında Repos[i].Branch ile değiştirilebilir).</summary>
    public string Branch { get; set; } = "development";

    /// <summary>Kaç dakikada bir güncelleme kontrolü yapılacağı (Schedule verilmemişse).</summary>
    public int IntervalMinutes { get; set; } = 15;

    /// <summary>
    /// Haftalık takvim (ör. "Monday 06:00"): verilirse IntervalMinutes yerine haftada bir, o gün ve saatte
    /// (sunucunun yerel saatiyle) güncellenir. Uygulama o saatte kapalıysa açıldığında kaçırılan güncelleme yapılır.
    /// Gün İngilizce (Monday…Sunday) veya Türkçe (Pazartesi…Pazar) yazılabilir.
    /// </summary>
    public string? Schedule { get; set; }

    /// <summary>CodeMap projesinin klasörü (göreli ise proje klasörüne göre).</summary>
    public string CodeMapToolProject { get; set; } = "../CodeMap";

    /// <summary>
    /// İsteğe bağlı Azure DevOps kişisel erişim anahtarı (PAT, yalnızca "Code: Read" yetkisi yeterli).
    /// Sunucuda Git Credential Manager kullanılamadığında gerekir. appsettings'e YAZILMAZ;
    /// user-secrets ("RepoSync:Pat") veya ortam değişkeni (RepoSync__Pat) ile verilir.
    /// Adrese gömülmez; git'e yalnızca o komut için HTTP başlığı olarak (ortam değişkeniyle) iletilir.
    /// </summary>
    public string? Pat { get; set; }
}

/// <summary>Microsoft Foundry üzerindeki Claude bağlantı ayarları.</summary>
public sealed class FoundryOptions
{
    /// <summary>Foundry kaynak adı (https://{ResourceName}.services.ai.azure.com).</summary>
    public string ResourceName { get; set; } = "";

    /// <summary>Foundry'deki model dağıtımının (deployment) adı.</summary>
    public string Deployment { get; set; } = "claude-opus-5-5";

    /// <summary>
    /// API anahtarı. Dosyaya yazılmaz; ANTHROPIC_FOUNDRY_API_KEY ortam değişkeninden
    /// veya Azure Key Vault gibi bir gizli bilgi kaynağından gelir. Boş bırakılırsa
    /// Microsoft Entra ID (DefaultAzureCredential) kullanılır.
    /// </summary>
    public string? ApiKey { get; set; }
}

/// <summary>
/// Microsoft Foundry üzerindeki GPT (OpenAI Responses API) bağlantısı. Yalnızca "Provider": "openai" olan cevap
/// modlarında kullanılır. Endpoint boşsa bu modlar ekranda gösterilmez.
/// </summary>
public sealed class OpenAiOptions
{
    /// <summary>
    /// Responses API adresi, ör. https://kaynak-adi.services.ai.azure.com/openai/v1/responses
    /// (sonunda /responses olmasa da olur).
    /// </summary>
    public string Endpoint { get; set; } = "";

    /// <summary>Foundry'deki GPT dağıtımının (deployment) adı, ör. gpt-6.2-sol.</summary>
    public string Deployment { get; set; } = "";

    /// <summary>
    /// API anahtarı. Dosyaya yazılmaz; user-secrets ("OpenAI:ApiKey") veya OPENAI_FOUNDRY_API_KEY ortam değişkeninden
    /// gelir. Boşsa Microsoft Entra ID (DefaultAzureCredential) kullanılır.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>Tek istek için zaman aşımı (dakika).</summary>
    public int TimeoutMinutes { get; set; } = 10;

    public bool Enabled => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Deployment);

    public string ResponsesUrl => Endpoint.TrimEnd('/').EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
        ? Endpoint.TrimEnd('/')
        : Endpoint.TrimEnd('/') + "/responses";
}

public sealed class AgentOptions
{
    /// <summary>Bir soru için izin verilen en fazla araç turu.</summary>
    public int MaxToolTurns { get; set; } = 40;

    /// <summary>Taslak cevap, ikinci bir aşamada koda karşı doğrulansın mı.</summary>
    public bool VerifyAnswers { get; set; } = true;

    /// <summary>
    /// Doğrulama aşamasında izin verilen en fazla araç turu. Doğrulayıcı kanıt paketiyle çalıştığı için
    /// yalnızca pakette olmayan yerler için birkaç ek okuma yapması beklenir.
    /// </summary>
    public int VerifyMaxToolTurns { get; set; } = 8;

    /// <summary>
    /// Sorular arasında ortak kalan kısımların (sistem talimatı, araçlar, ihale tipi + konu başlangıç paketi)
    /// önbellek süresi: "1h" veya "5m". 1 saatte önbelleğe yazma 2 kat, 5 dakikada 1,25 kat ücretlidir; aynı ihale
    /// tipi ve konuda bir saat içinde ikinci soru sorulduğunda 1 saat daha ucuza gelir.
    /// </summary>
    public string SharedCacheTtl { get; set; } = "1h";
}

/// <summary>
/// Ekrandaki cevap modu (Hızlı / Dengeli). Süre ile titizlik arasındaki dengeyi belirler.
/// Liste appsettings.json içindeki "AnswerModes" bölümünden gelir; ekrandaki sıra da oradaki sıradır.
/// </summary>
public sealed class AnswerModeOptions
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";

    /// <summary>Ekranda seçeneğin altında görünen kısa açıklama.</summary>
    public string Description { get; set; } = "";

    /// <summary>Modelin düşünme seviyesi: low, medium, high, xhigh, max. Düşük seviye daha hızlıdır.</summary>
    public string Effort { get; set; } = "high";

    /// <summary>1. aşamada izin verilen en fazla araç turu (her tur modele ayrı bir gidiş-dönüştür).</summary>
    public int MaxToolTurns { get; set; } = 40;

    /// <summary>
    /// Doğrulama aşaması: "none" (yok), "single" (kanıt paketiyle tek çağrı, ek okuma yok),
    /// "tools" (kanıt paketi + en fazla VerifyMaxToolTurns ek okuma).
    /// </summary>
    public string Verify { get; set; } = "tools";

    public int VerifyMaxToolTurns { get; set; } = 8;

    /// <summary>
    /// İsteğe bağlı: bu mod için farklı bir Foundry model dağıtımı (ör. daha hızlı bir model).
    /// Boşsa Foundry:Deployment kullanılır.
    /// </summary>
    public string? Deployment { get; set; }

    /// <summary>
    /// Modeli sağlayan servis: "anthropic" (varsayılan, Claude) veya "openai" (GPT, Foundry Responses API;
    /// bağlantı "OpenAI" bölümünden). Karşılaştırma testleri için; ajan akışı (paketler, araçlar, doğrulama) aynıdır.
    /// </summary>
    public string Provider { get; set; } = "anthropic";

    public bool IsOpenAi => string.Equals(Provider, "openai", StringComparison.OrdinalIgnoreCase);

    /// <summary>Ekranda varsayılan seçili mod.</summary>
    public bool Default { get; set; }

    public bool Verifies => Verify is "single" or "tools";

    /// <summary>Ayar dosyasında mod tanımlanmamışsa kullanılan varsayılanlar.</summary>
    public static List<AnswerModeOptions> Defaults(AgentOptions agent) =>
    [
        new() { Id = "fast", Label = "Hızlı", Description = "1–2 dk. Doğrulama yok; kısa inceleme.", Effort = "low", MaxToolTurns = 10, Verify = "none" },
        new() { Id = "balanced", Label = "Dengeli", Description = "3–4 dk. Kanıt paketiyle tek adımda doğrulanır.", Effort = "medium", MaxToolTurns = 20, Verify = "single", Default = true },
    ];
}

/// <summary>Kural kataloğunun saklandığı Azure Cosmos DB (NoSQL) ayarları.</summary>
public sealed class CatalogOptions
{
    /// <summary>Cosmos hesabının adresi (ör. https://hesap-adi.documents.azure.com:443/). Boşsa katalog kapalıdır.</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>
    /// Cosmos anahtarı. Dosyaya yazılmaz; user-secrets ("Catalog:Key") veya Key Vault'tan gelir.
    /// Boşsa Microsoft Entra ID (DefaultAzureCredential) kullanılır.
    /// </summary>
    public string? Key { get; set; }

    public string Database { get; set; } = "codeanalyst";
    public string Container { get; set; } = "rules";

    /// <summary>
    /// Denetim kayıtları (ör. kural silme: kim, ne zaman, silinen içeriğin tam kopyası). Aynı veritabanında,
    /// bölümleme anahtarı "/scopeId". Silinen kural gerekirse buradaki kopyadan geri getirilebilir.
    /// </summary>
    public string AuditContainer { get; set; } = "audit";

    /// <summary>
    /// Onaylı cevapların kullanım kayıtları (tekrar kullanım, görüntüleme, "yeniden incele"). Aynı veritabanında,
    /// bölümleme anahtarı "/month" ("2026-12"): rapor sayfası ay ay okur.
    /// </summary>
    public string UsageContainer { get; set; } = "catalog-usage";

    /// <summary>
    /// "Sor"a basıldığında, bu benzerliğin (0-1) üstündeki ve kodu değişmemiş onaylı kural model çağrılmadan
    /// doğrudan açılır. 1'den büyük bir değer otomatik açmayı kapatır (yalnızca öneri listesi gösterilir).
    /// </summary>
    public double AutoOpenThreshold { get; set; } = 0.75;

    /// <summary>
    /// Benzerliği (0-1) bunun altında olan onaylı kurallar önerilmez: ne soru yazılırken ne "Sor"a basınca.
    /// Modele bağlam olarak verilen onaylı cevapları etkilemez (o eşik: Narrowing:RelatedThreshold).
    /// </summary>
    public double SuggestThreshold { get; set; } = 0.6;

    /// <summary>En iyi önerinin bu kadar (0-1) gerisinde kalan kayıtlar önerilmez: yanındaki zayıf eşleşmeler çoğunlukla ilgisizdir.</summary>
    public double SuggestGap { get; set; } = 0.1;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Endpoint);
}

/// <summary>Ekrandaki "ihale tipi" seçimi. Kod haritasından kapsam (ilgili dosyalar) hesaplanır.</summary>
public sealed class ScopeDefinition
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>Koddaki karşılığı (modele bağlam olarak verilir).</summary>
    public string CodeName { get; set; } = "";
    /// <summary>Kapsamın çekirdek sınıflarını seçen düzenli ifade (sınıf adı üzerinde).</summary>
    public string TypePattern { get; set; } = "";
    /// <summary>Kapsama dahil edilecek ekran dosyalarını seçen düzenli ifade (dosya yolu üzerinde).</summary>
    public string FrontendPattern { get; set; } = "";

    /// <summary>
    /// Sınıf adlarında bu ihale tipini gösteren anahtar kelime (ör. "AggregatedAuction", "Dutch").
    /// Konu kalıplarındaki "{Keyword}" bununla değiştirilir (ör. Generate{Keyword}ReportProcess).
    /// </summary>
    public string? Keyword { get; set; }

    /// <summary>Süreç ailesi: "auction" (ihaleler), "rfq" (Hızlı / Gelişmiş RFQ), "rfi". Konu listesi buna göre süzülür.</summary>
    public string Family { get; set; } = "auction";

    /// <summary>
    /// Konu giriş noktalarının (controller metotları) seçildiği sınıf kalıbı. Boşsa <see cref="TypePattern"/>.
    /// Ör. Gelişmiş RFQ arka uçta Hızlı RFQ servislerini paylaşır (TypePattern ikisini de kapsar), ama ekran
    /// giriş noktaları yalnızca AdvancedRfq* controller'larıdır.
    /// </summary>
    public string? EndpointTypePattern { get; set; }

    /// <summary>
    /// Soruda bu tipi gösteren ifadeler (ör. "grup toplamlı"). Model çağrılmadan önce soru başka bir tipi
    /// soruyorsa analist uyarılır. Büyük/küçük harf ve Türkçe karakter farkı gözetilmez.
    /// </summary>
    public string[] Aliases { get; set; } = [];
}

/// <summary>
/// Birden çok tipi birlikte gösteren genel ifade (ör. "rfq" → Hızlı ve Gelişmiş RFQ, "ingiliz" → dört İngiliz tipi).
/// Soruda yalnızca genel ifade geçiyorsa seçili tip bu gruptaysa soru kabul edilir.
/// </summary>
public sealed class ScopeAliasGroup
{
    public string[] Aliases { get; set; } = [];
    public string[] ScopeIds { get; set; } = [];
}

/// <summary>Ekrandaki "konu" seçimi. Akışın giriş noktalarını (controller metotları) bulmak için kullanılır.</summary>
public sealed class TopicDefinition
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>Giriş noktası olan controller metotlarının adını seçen düzenli ifade (isteğe bağlı).</summary>
    public string? ActionPattern { get; set; }

    /// <summary>
    /// API adresi olmayan giriş noktaları için sınıf adı kalıbı (isteğe bağlı), ör. "^Generate{Keyword}ReportProcess$".
    /// "{Keyword}" seçili ihale tipinin anahtar kelimesiyle değiştirilir.
    /// </summary>
    public string? EntryTypePattern { get; set; }

    /// <summary>Başlangıç sınıflarındaki giriş metodu kalıbı (varsayılan: Run / Execute / Process / Handle).</summary>
    public string? EntryMethodPattern { get; set; }

    /// <summary>Odak klasörü: "repo/dosya/yolu" üzerinde düzenli ifade (ör. "^ProSourceCore/Promena\.Schedule/"). Aramalar önce burada yapılır.</summary>
    public string? FocusPathPattern { get; set; }

    /// <summary>Modele verilen kısa açıklama: bu konuda koda nereden bakılmalı.</summary>
    public string? Description { get; set; }

    /// <summary>Konunun geçerli olduğu süreç aileleri (<see cref="ScopeDefinition.Family"/>). Boşsa tüm aileler.</summary>
    public string[] Families { get; set; } = [];

    /// <summary>
    /// Soruda bu konuyu açıkça gösteren ifadeler (ör. "rezerv"). Soru yalnızca seçilmemiş konuların ifadelerini
    /// içeriyorsa model çağrılmadan analist uyarılır. Yalnızca ayırt edici ifadeler yazılmalı.
    /// </summary>
    public string[] Aliases { get; set; } = [];

    // ---------------- Ağaçtaki yeri ----------------

    /// <summary>
    /// Üst dal(lar). Boşsa konu kök daldır. Tüm ailelerde ortak konuda (ör. süreç raporu) her aile için bir üst dal
    /// yazılır; seçili tipin ailesine uyan kullanılır.
    /// </summary>
    public string[] Parents { get; set; } = [];

    /// <summary>Kök dalın tarafı: "Alıcı", "Tedarikçi" veya "Ekransız". Alt dallar üst dalınkini alır.</summary>
    public string? Side { get; set; }

    /// <summary>
    /// Konunun ekranda göründüğü tipler (<see cref="ScopeDefinition.Id"/>). Boşsa ailedeki tüm tipler. Listede olmayan
    /// tipte dal menüde çıkmaz ve önerilmez; ama eski onaylı cevaplar yeniden sorulabilsin diye konu yine de çözülür.
    /// </summary>
    public string[] ScopeIds { get; set; } = [];

    public bool VisibleIn(ScopeDefinition? scope) =>
        AppliesTo(scope) && (ScopeIds.Length == 0 || scope == null || ScopeIds.Contains(scope.Id, StringComparer.Ordinal));

    // ---------------- Metot karşılıkları ----------------

    /// <summary>
    /// Dalın metot karşılıkları, önem sırasıyla (tam eşleşen düzenli ifadeler): "Metot" seçili tipin controller'larında,
    /// "Sinif.Metot" tipten bağımsız aranır (tiplere ortak controller'lar, dönüşümde hedef tipin Create metodu);
    /// "{Tip}BidController\.Metot" seçili tipin yalnızca o controller'ında;
    /// "aggregated:…" öneki girişi yalnızca o tipte geçerli kılar.
    /// Üst dalda hiçbir giriş kalıbı yoksa alt dalların metotları sırayla kullanılır.
    /// </summary>
    public string[] Entries { get; set; } = [];

    /// <summary>
    /// Akıştaki kontrollerden yalnızca adında ya da gövdesinde bu ifade geçenler pakete girer (ör. teklif göndermenin
    /// "Baz fiyat kontrolü" dalı). Giriş zinciri (işlemin iskeleti) her zaman kalır; diğer kontrollerin yeri listelenir.
    /// </summary>
    public string? CheckPattern { get; set; }

    /// <summary>Adında bu ifade geçen kontroller pakete girmez (ayrı dalı olan kontrolleri "Genel akış"tan çıkarır).</summary>
    public string? CheckExcludePattern { get; set; }

    /// <summary>
    /// Doluysa akış paketi, kontrol metotları yerine akışta gövdesinde bu ifade geçen metotlardan oluşur; kapsam
    /// dosyalarıyla sınırlanmaz (ör. dönüşümde kaynak ihaleden kopyalayan dallar: "ParentRef(Type|Id)").
    /// </summary>
    public string? FlowFilterPattern { get; set; }

    public bool AppliesTo(ScopeDefinition? scope) =>
        Families.Length == 0 || scope == null || Families.Contains(scope.Family, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Kavram konusu (ör. baz fiyat, ağırlıklandırma): koddaki adlarını seçen düzenli ifade (ör. "BasePrice").
    /// Doluysa konu bir akışa (giriş noktasına) değil kavrama göre seçilir: başlangıç paketi, seçili ihale tipinin
    /// kodunda bu adların geçtiği metotlardan oluşur. Kavram birden çok akışı kestiği için (oluşturma, teklif verme,
    /// raporlar) model aramaya daha az adım harcar.
    /// </summary>
    public string? SymbolPattern { get; set; }

    /// <summary>
    /// Kavram konusunda, seçili tipin dosyalarına ek olarak aranacak dosyalar ("repo/dosya/yolu" üzerinde düzenli ifade).
    /// Kavram başka süreç türünün kodunda işleniyorsa kullanılır (ör. RFQ'dan ihaleye dönüştürme ihale controller'larında).
    /// </summary>
    public string? ConceptPathPattern { get; set; }

    /// <summary>
    /// true ise giriş adresleri (<see cref="ActionPattern"/>) seçili tipin sınıflarıyla sınırlanmaz; yalnızca
    /// <see cref="FocusPathPattern"/> ile süzülür. Tiplere ortak controller'lar için (ör. ProSource.API orta katmanı,
    /// RFI'dan açılan Hızlı RFQ oluşturma).
    /// </summary>
    public bool AnyEndpointType { get; set; }

    /// <summary>Kavram konusunda dışarıda bırakılacak metotlar ("Sinif.Metot" üzerinde düzenli ifade). Boşsa log / test / mock metotları.</summary>
    public string? ExcludePattern { get; set; }

    /// <summary>Kavram konusunun başlangıç paketi üst sınırı (karakter; yaklaşık 4 karakter = 1 token).</summary>
    public int MaxPackChars { get; set; } = 60_000;

    /// <summary>Konunun kendi giriş kalıbı var mı (yoksa üst dal, alt dalların metotlarını kullanır).</summary>
    public bool HasOwnEntry => IsConcept || Entries.Length > 0 || !string.IsNullOrWhiteSpace(ActionPattern)
                               || !string.IsNullOrWhiteSpace(EntryTypePattern) || !string.IsNullOrWhiteSpace(FocusPathPattern);

    public bool IsConcept => !string.IsNullOrWhiteSpace(SymbolPattern);

    /// <summary>
    /// Akış konusunun başlangıç paketinde neye odaklanılacağı:
    /// - boş (varsayılan): akıştaki kontrol metotları + giriş zinciri + yardımcılar (teklif verme gibi işlem akışları).
    /// - "validations": kontrol metotları sınır olmadan ve hepsinin yerini gösteren bir dizinle, artı giriş zinciri
    ///   (kontroller başarısız olunca işlemin devam edip etmediği orada belirlenir). Yardımcılar yer kalırsa eklenir.
    /// - "screen": kontrol metotları yerine ekranın verisini hazırlayan giriş zinciri, daha derin
    ///   (ör. teklif analizi / yönetim ekranı, grafikler). Görüntüleme ekranlarının akışı ilgisiz kontrollere de uğrar.
    /// </summary>
    public string? PackFocus { get; set; }

    public bool ValidationsOnly => string.Equals(PackFocus, "validations", StringComparison.OrdinalIgnoreCase);
    public bool ScreenOnly => string.Equals(PackFocus, "screen", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Modelin liste fiyatları ("Pricing"), milyon token başına ABD doları. Token dökümündeki maliyet, kullanıcı başına
/// harcama ve kayıtlı sorulardaki maliyet bunlarla hesaplanır. Varsayılanlar GPT-6.2 Sol (Global Standard) içindir;
/// model veya bölge değişirse buradan güncellenir.
/// </summary>
public sealed class PricingOptions
{
    public string Model { get; set; } = "gpt-6.2-sol";
    public double InputUsdPerMillion { get; set; } = 2.00;
    public double CachedInputUsdPerMillion { get; set; } = 0.10;
    public double OutputUsdPerMillion { get; set; } = 10.00;

    /// <summary>Önbelleğe yazma çarpanları (yalnızca Claude yolunda raporlanır; GPT'de yazma ayrıca ücretlenmez).</summary>
    public double CacheWriteMultiplier { get; set; } = 1.25;
    public double CacheWrite1hMultiplier { get; set; } = 2.0;

    /// <summary>Önbellekten okunan girdinin tam fiyata oranı (Sol: 0,10 / 2,00 = 0,05).</summary>
    public double CachedRatio => InputUsdPerMillion > 0 ? CachedInputUsdPerMillion / InputUsdPerMillion : 0;

    /// <summary>Önbelleksiz girdi, önbellekten girdi ve çıktı token'larının dolar karşılığı.</summary>
    public double Cost(long uncachedInput, long cachedInput, long output) =>
        (uncachedInput * InputUsdPerMillion + cachedInput * CachedInputUsdPerMillion + output * OutputUsdPerMillion) / 1_000_000d;
}

