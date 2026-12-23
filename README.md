# Promena Rehberi (pilot)

> Kod içindeki proje adları (`CodeAnalyst`, `CodeMap`) ve klasör adları değişmedi; yalnızca ürünün görünen adı Promena Rehberi'dir.

Analistlerin iş kurallarıyla ilgili sorularını, üç reponun (promena_frontend, ProSourceCore, Sourcing)
kaynak kodunu inceleyerek cevaplayan uygulama. Cevaplar Microsoft Foundry üzerindeki Claude modeliyle üretilir;
analiste sade dille ve örneklerle anlatılır, kod referansları ekranda kapalı bir "Teknik dayanaklar" bölümünde durur.

## Nasıl çalışır?

1. Analist ihale tipini, konuyu ve cevap modunu (Hızlı / Dengeli) seçip soruyu yazar. Aynı soru ya da
   çok benzer bir soru kural kataloğunda onaylıysa cevap **model çağrılmadan** gelir.
2. Değilse Claude, kod haritası ve salt okunur araçlarla kodu inceler (dosya yazamaz, komut çalıştıramaz).
3. Taslak cevap, program tarafından hazırlanan kanıt paketiyle ayrıca doğrulanır (Hızlı modda atlanır).
4. Analist cevabı kontrol edip onaylarsa cevap kataloğa kaydedilir (her modda; doğrulanmamışsa öyle işaretlenir);
   dayandığı kod değişirse "kod değişti" olarak işaretlenir.

## Giriş: e-posta ve domain şifresi (Active Directory)

`Ldap:Server` ayarı doluysa giriş ekranında **e-posta + şifre** kutuları çıkar. Şifre, bilgisayara girilen domain
şifresidir ve doğrudan şirket içi Active Directory'de (LDAP) doğrulanır (`LdapAuth.cs`).

- Bağlantı şifrelidir (LDAPS, 636). Şifre hiçbir yere kaydedilmez ve loglanmaz; ayrı bir servis hesabı gerekmez
  (kullanıcı kendi bilgisiyle bağlanır, adı / e-postası / grupları kendi yetkisiyle okunur).
- Aynı e-postayla 15 dakikada 5 hatalı denemeden sonra uygulama o hesap için 15 dakika AD'ye hiç sormaz; böylece AD'nin
  hesap kilitleme kuralı uygulama üzerinden tetiklenmez. Aynı adresten gelen denemeler de sınırlandırılır.
- `AllowedEmailDomains`: yalnızca bu uzantılardaki e-postalar. `AllowedGroupDns`: isteğe bağlı, yalnızca bu grupların
  üyeleri (iç içe gruplar dahil).
- Giriş kutusuna e-posta (`ad@sirket.com`), kullanıcı adı (`ad`) veya `DOMAIN\ad` yazılabilir.
- Kullanıcı adı biçimi: önce e-posta (UPN), olmazsa `Domain\kullanıcı` denenir. Şirketinizde UPN e-postadan farklıysa
  (ör. UPN `ad@sirket.local`, e-posta `ad@sirket.com`) `BindFormats` ile verilir: `["{user}@sirket.local", "{domain}\{user}"]`.
- E-postanın @ öncesi kullanıcı adından farklıysa (ör. `ad.soyad@` / `adsoyad`) iki yol var: kullanıcı ekrana kullanıcı
  adını yazar, ya da BT'nin vereceği salt okunur bir servis hesabı `Ldap:ServiceUser` olarak tanımlanır (şifresi
  user-secrets'a: `Ldap:ServicePassword`); uygulama önce kullanıcıyı e-postasından bulur.
- **Uygulama domain denetleyicisine ağdan erişebilmelidir.** Şirket ağındaki / VPN'deki bir bilgisayarda sorun yoktur;
  Azure'a yayına alınırsa Azure ile şirket ağı arasında bağlantı (VPN / ExpressRoute) gerekir.
- LDAPS için domain denetleyicisinin sertifikası çalıştırılan makinede güvenilir olmalıdır (domain bilgisayarlarında
  kurumsal sertifika zaten güvenilirdir).

Gerekli bilgiler (BT ekibinden): domain denetleyicisi adı ve LDAPS (636) açık mı, NetBIOS domain adı, kök DN
(ör. `DC=promena,DC=local`), kullanıcıların UPN'i e-postayla aynı mı, isteğe bağlı izinli grubun DN'i.

## Giriş: Microsoft Entra ID

Uygulamaya yalnızca şirket hesabıyla girilir. Kullanıcı giriş ekranında **"Microsoft hesabıyla giriş yap"** düğmesine
basar, şifresini Microsoft'un giriş sayfasında girer (şirketin MFA ve şifre kuralları geçerlidir) ve uygulamaya döner.
Şifre bu uygulamaya hiç gelmez. Başka şirketlerin (tenant) hesapları reddedilir.

- Giriş yapmamış kullanıcı her sayfada giriş ekranına (`/login`) yönlenir; API'ler `401` döner.
- Sağ üstte giriş yapan kişinin adı ve **Çıkış** bağlantısı görünür. Oturum 10 saat sürer (kullanıldıkça uzar).
- Kataloğa onaylarken **onaylayan, giriş yapan hesaptır**; ad elle yazılmaz, başkası adına onay verilemez.
- `AzureAd:TenantId` ve `AzureAd:ClientId` boşsa giriş **kapalıdır** ve uygulama girişsiz çalışır (açılışta uyarı loglanır).

### Kurulum (bir kez, Azure Portal'da)

1. **Microsoft Entra ID → App registrations → New registration**
   - Name: `Promena Rehberi`
   - Supported account types: **Accounts in this organizational directory only (Single tenant)**
   - Redirect URI: platform **Web**, adres `https://localhost:7248/signin-oidc`
2. Oluşan kayıtta **Authentication** sayfası:
   - **Implicit grant and hybrid flows** altında **ID tokens** kutusunu işaretleyin.
   - Yayına alınınca sunucu adresini de ekleyin: `https://<uygulama-adresi>/signin-oidc`.
3. **Overview** sayfasındaki **Directory (tenant) ID** ve **Application (client) ID** değerlerini
   `appsettings.Local.json` (yerelde) veya Azure uygulama ayarlarına (`AzureAd__TenantId`, `AzureAd__ClientId`) yazın.
   Gizli anahtar (client secret) **gerekmez**.
4. **Yalnızca belirli kişiler girebilsin (önerilen):** **Enterprise applications → Promena Rehberi → Properties →
   Assignment required? = Yes**, ardından **Users and groups** sayfasından analist grubunu ekleyin. Atanmamış kişiler
   Microsoft'un giriş sayfasında reddedilir; kod değişikliği gerekmez.
   - Alternatif: kayıtta **Token configuration → Add groups claim → Security groups** açılıp grup nesne kimlikleri
     `AzureAd:AllowedGroupIds` listesine yazılır. Grupta olmayan kullanıcı "erişim yetkiniz yok" mesajı görür.

Yerelde Visual Studio'da **https** profiliyle çalıştırın (`https://localhost:7248`). `http` adresinde tarayıcı giriş
çerezlerini kabul etmediği için giriş tamamlanmaz.

## Bağlantı kopması ve sayfa yenileme

İnceleme sunucuda tarayıcı bağlantısından bağımsız çalışır (`AskJobs.cs`):
- Bağlantı koparsa (Wi‑Fi, VPN, proxy) ekran aynı incelemeye kendiliğinden yeniden bağlanır ve kaldığı yerden devam eder.
- Sayfa yenilenirse son inceleme (süren ya da biten) geri gelir. Biten incelemeler 60 dakika saklanır.
- Olay gelmezken sunucu 15 saniyede bir boş bir satır gönderir; ağ cihazları ve Azure bağlantıyı "boşta" sayıp kesmez.
- Hiçbir sayfanın bağlı olmadığı inceleme 5 dakika sonra durdurulur (boşuna model maliyeti oluşmaz).
- Doğrulama yapılan modlarda (Dengeli, Derin) cevap, doğrulama bitmeden ekranda gösterilmez; bekleme süresince adım
  listesi ilerlemeyi gösterir. Doğrulama hata verirse ya da tamamlanamazsa taslak, uyarıyla "doğrulanmamış" cevap olarak
  gösterilir. Hızlı modda doğrulama olmadığı için cevap doğrudan "doğrulanmamış" olarak gelir.
- Hata mesajı gelmiş cevabı silmez; ayrı bir uyarı olarak gösterilir.
- Süren incelemeler bellekte tutulur: sunucu yeniden başlarsa kaybolur (ekran bunu bildirir).

Kopan bir incelemeye bağlanmak için: `GET /api/ask/{id}/stream?after={sıra}`.

## Cevap modları

Katalogda cevap yoksa modelin ne kadar titiz (ve ne kadar uzun) çalışacağını analist seçer. Seçim tarayıcıda hatırlanır.

| Mod | Düşünme | 1. aşama araç turu | Doğrulama | Hedef süre |
|---|---|---|---|---|
| **Hızlı** | low | 6 | yok (cevap "doğrulanmamış" işaretlenir) | 1–2 dk |
| **Dengeli** (varsayılan) | medium | 12 | kanıt paketiyle tek çağrı, ek okuma yok | 3–4 dk |

Süreler hedeftir; gerçek süre sorunun karmaşıklığına ve modele bağlıdır. Her cevabın altında mod, süre ve token özeti
görünür; ayarları bu değerlere bakarak `appsettings.json` → `AnswerModes` bölümünden değiştirebilirsiniz:

- `Effort`: `low`, `medium`, `high`, `xhigh`, `max`. Düşük seviye daha hızlıdır.
- `MaxToolTurns`: 1. aşamadaki en fazla araç turu (her tur modele ayrı bir gidiş-dönüştür).
- `Verify`: `none`, `single` veya `tools`; `VerifyMaxToolTurns` yalnızca `tools` ile kullanılır.
- `Deployment` (isteğe bağlı): bu mod için Foundry'de farklı bir model dağıtımı (ör. Hızlı mod için daha hızlı bir model).
- `Default`: ekranda varsayılan seçili mod.

### Girdi token'ını azaltma

Ekrandaki "gönderilen girdi" tek bir isteğin boyutu değil, sorunun tüm turlarının toplamıdır: her tur konuşmanın
tamamını (o ana kadar okunan bütün kodu) yeniden gönderir. Bu yüzden asıl belirleyici tur sayısı ve araç çıktılarının
büyüklüğüdür. Uygulamada:

- **Araç çıktısı üst sınırı 10.000 karakterdir** (önceden 20.000). Büyük bir okuma sonraki her turda yeniden gider.
- **Tekrar okuma engellenir.** `read_file` / `read_method` ile istenen satırlar konuşmada zaten varsa (başlangıç paketi,
  önceki bir okuma veya ek kanıt paketi) kod tekrar gönderilmez; modele "bu kod zaten konuşmada var" notu döner.
- **Tur sınırları düşürüldü** (Hızlı 6, Dengeli 12) ve modele sorunun başında araç bütçesi söylenir.
- **Ölçüm:** cevabın altındaki "Okumalar ve turlar" bölümü en büyük araç çıktılarını, engellenen tekrar okumaları ve
  tur tur gönderilen girdiyi gösterir; aynı bilgiler uygulama loguna da yazılır. `ModelCompare` aracının
  `cevaplar.md` tablosunda araç çağrısı, araç çıktısı ve engellenen tekrar sütunları vardır.

## Yalnızca GPT (gpt-modlar dalı)

Bu dalda soru cevaplayan bütün modlar **GPT** ile çalışır. Akış Claude'la aynıdır (başlangıç paketi, araçlar, ek kanıt
paketi, doğrulama); yalnızca model çağrısı Foundry'deki OpenAI Responses API'sine gider. Modlar:

| Mod | Düşünme (`reasoning.effort`) | 1. aşama araç turu | Doğrulama |
|---|---|---|---|
| **Hızlı** | low | 6 | yok (cevap "doğrulanmamış" işaretlenir) |
| **Dengeli** (varsayılan) | medium | 12 | kanıt paketiyle tek çağrı, ek okuma yok |

Ayarlar Claude modlarıyla aynıdır; `appsettings.json` → `AnswerModes` içindeki `"Provider": "openai"` modu GPT'ye
yönlendirir. GPT'de `xhigh` / `max` yoktur, bunlar `high` olarak gönderilir. Doküman soruları (Dokümanlar sayfası)
Claude ile çalışmaya devam eder; bu yüzden `Foundry` ayarları da gerekir.

**Dokümanlar bölümü şu an kapalı.** `appsettings.json` → `Documents:Enabled` varsayılan olarak `false`: menüde
"Dokümanlar" linki görünmez, `/docs` ana sayfaya yönlenir ve doküman API'leri tanımlanmaz (yalnızca
`/api/docs/status` açık kalır). Kod yerinde duruyor; açmak için `"Enabled": true` yapmak yeterli.

1. `appsettings.Local.json` içine:
   ```json
   "OpenAI": {
     "Endpoint": "https://<foundry-kaynak-adi>.services.ai.azure.com/openai/v1/responses",
     "Deployment": "<gpt-dagitim-adi>"
   }
   ```
2. Anahtar (repoya girmez; boş bırakılırsa Microsoft Entra ID kullanılır):
   ```
   dotnet user-secrets set "OpenAI:ApiKey" "<anahtar>" --project src/CodeAnalyst
   ```
3. Üç modu aynı sorularla ölçmek için, uygulama çalışırken ayrı bir terminalde:
   ```
   dotnet run --project src/ModelCompare -- --url http://localhost:5062 --scope aggregated
   ```
   Varsayılan modlar `fast,balanced,deep`; sorular `src/ModelCompare/sorular.txt` dosyasında. Sonuçlar
   `sonuclar/<tarih>/` klasörüne yazılır (git'e gönderilmez). Maliyet GPT fiyatlarıyla hesaplanır.

`OpenAI` bölümü boşsa uygulama açılmaz ve hangi ayarın eksik olduğunu söyler.

## Yeni bir bilgisayarda kurulum

### 1. Gerekenler

- **.NET 10 SDK** (`dotnet --list-sdks` ile kontrol edin; 10.0.x). Kök klasördeki `global.json` derlemeyi 10.0 SDK'ya sabitler;
  bilgisayarda daha yeni SDK'lar (ör. 11) kurulu olsa da Visual Studio ve `dotnet` 10.0 ile derler.
- Üç repo yerel olarak klonlanmış olmalı: `promena_frontend`, `ProSourceCore`, `Sourcing`.
- Azure'da: Claude modeli dağıtılmış bir **Microsoft Foundry** kaynağı ve (katalog için) bir **Cosmos DB for NoSQL** hesabı.
  Bilgisayarın ağından bu iki kaynağa erişim olmalı (Cosmos'ta "Selected networks" açıksa bu bilgisayarın IP'si eklenmeli).

### 2. Klasör düzeni

Varsayılan olarak repolar `kod-analist` klasörünün **yanında** aranır:

```
Projeler/
├── kod-analist/
├── promena_frontend/
├── ProSourceCore/
└── Sourcing/
```

Repolarınız başka yerdeyse 3. adımdaki dosyada yollarını yazmanız yeterli.

### 3. Makineye özel ayarlar

`src/CodeAnalyst/appsettings.Local.example.json` dosyasını aynı klasöre **`appsettings.Local.json`** adıyla kopyalayıp doldurun:

- `Foundry:ResourceName` ve `Foundry:Deployment`
- `Catalog:Endpoint` (boş bırakılırsa katalog kapalı çalışır)
- `Repos` (yalnızca repolar `kod-analist`'in yanında değilse; sıra `appsettings.json` ile aynı olmalı)

Bu dosya Git'e gönderilmez. Hem uygulama hem kod haritası programı bu dosyayı okur.

### 4. Anahtarlar (user-secrets)

Anahtarlar hiçbir dosyaya yazılmaz; .NET user-secrets deposunda (proje klasörünün dışında) tutulur.
**Komut geçmişine düşmemesi için** anahtarı komut satırına yazmak yerine `dotnet user-secrets` dosyasını bir
editörle açıp yapıştırmanız önerilir:

```bash
cd src/CodeAnalyst
dotnet user-secrets set "Foundry:ApiKey" "<yer-tutucu>"
dotnet user-secrets set "Catalog:Key" "<yer-tutucu>"
```

Ardından secrets dosyasını açıp yer tutucuları gerçek anahtarlarla değiştirin
(macOS/Linux: `~/.microsoft/usersecrets/<UserSecretsId>/secrets.json`,
Windows: `%APPDATA%\Microsoft\UserSecrets\<UserSecretsId>\secrets.json`; `UserSecretsId` değeri `CodeAnalyst.csproj` içindedir).

`Foundry:ApiKey` boş bırakılırsa Microsoft Entra ID (`DefaultAzureCredential`, ör. `az login`) kullanılır.

### 5. Kod haritasını üretin ve çalıştırın

```bash
cd src/CodeMap
dotnet run -- build          # ~20 sn; repolar güncellendikçe tekrar çalıştırın
cd ../CodeAnalyst
dotnet run
```

Tarayıcıda `http://localhost:5062` adresini açın.

## Repoların otomatik güncellenmesi (RepoSync)

Açıldığında uygulama, Azure DevOps'taki repoları **kendine ait ayrı bir klasöre** (`kod-analist/repos/`, Git'e
gönderilmez) klonlar ve belirli aralıklarla izlenen dalın son halini çeker. Kod değiştiyse kod haritasını kendisi
yeniden üretir; böylece kural kataloğundaki "güncel / kod değişti" durumu da kendiliğinden güncellenir. Ekranın üstünde
hangi dalın hangi commit'inin kullanıldığı ve son kontrol zamanı görünür; "Şimdi güncelle" düğmesiyle beklemeden güncellenir.

- **Salt okunurdur: hiçbir dala commit atmaz, push yapmaz.** Uygulama yalnızca okuma amaçlı git komutlarını
  çalıştırabilir (klonlama, çekme, sürüm okuma); klonlarda push adresi geçersiz bir değere ayarlanarak push teknik
  olarak da engellenir.
- **Sizin çalışma klasörünüze dokunmaz.** Uygulama her zaman uzak daldaki (ör. `development`) kodu görür, sizin
  yerel olarak üzerinde çalıştığınız değişiklikleri görmez.
- Git, bilgisayardaki kayıtlı kimlik bilgisini kullanır (Windows/macOS'ta Git Credential Manager). Bu bilgisayarda
  `git clone` ile Azure DevOps'tan repo çekebiliyorsanız ek ayar gerekmez. Adrese PAT gömmeyin.
- Sunucuda (IIS, Windows hizmeti) kayıtlı kimlik bilgisi olmadığından **PAT** verin ("Code: Read" yetkisi yeterli):
  geliştirme bilgisayarında `dotnet user-secrets set "RepoSync:Pat" "<pat>"`, sunucuda `RepoSync__Pat` ortam değişkeni.
  PAT, git'e yalnızca komut süresince HTTP başlığı olarak verilir; adreste, klonun `.git/config` dosyasında veya
  loglarda görünmez. PAT'in süresi dolduğunda eşitleme durur; yenisini aynı yere yazmanız yeterli.
- İlk açılışta klonlama repoların boyutuna göre birkaç dakika sürebilir; bu sırada ekranda "repolar hazırlanıyor" görünür.

Açmak için `appsettings.Local.json` içinde (örnek: `appsettings.Local.example.json`, "SEÇENEK B"):

```json
"RepoSync": { "Enabled": true, "Branch": "development", "Schedule": "Monday 06:00" },
"Repos": [
  { "Name": "promena_frontend", "RemoteUrl": "https://dev.azure.com/<kurum>/<proje>/_git/promena_frontend" },
  { "Name": "ProSourceCore",    "RemoteUrl": "https://dev.azure.com/<kurum>/<proje>/_git/ProSourceCore" },
  { "Name": "Sourcing",         "RemoteUrl": "https://dev.azure.com/<kurum>/<proje>/_git/Sourcing" }
]
```
- `Schedule: "Monday 06:00"` ile repolar haftada bir, o gün ve saatte (sunucu saatiyle) güncellenir; gün Türkçe de
  yazılabilir ("Pazartesi 06:00"). Uygulama o saatte kapalıysa açılınca kaçırılan güncelleme yapılır. `Schedule`
  verilmezse `IntervalMinutes` (varsayılan 15) dakikada bir kontrol edilir. "Şimdi güncelle" her zaman çalışır.

Durumu model çağırmadan görmek için: `GET /api/sync-status`.

## Sunucuda yayına alma (IIS)

**Ortam:** IIS'te `ASPNETCORE_ENVIRONMENT` tanımlı değilse uygulama **Production** ortamında çalışır
(`launchSettings.json` yayına girmez). Production'da `appsettings.json` + `appsettings.Production.json` okunur;
user-secrets okunmaz. Açılış logunda `Hosting environment: Production` görünür. İstenirse `web.config` içinde
`<environmentVariable name="ASPNETCORE_ENVIRONMENT" value="Production" />` ile açıkça verilir.

**Sunucuya kurulacaklar**
- .NET 10 Hosting Bundle
- .NET 10 SDK ve Git (PATH'te): RepoSync repoları `git` ile çeker, kod haritasını `dotnet run --project <CodeMap>` ile üretir.
- `src/CodeMap` klasörü yayına girmez; sunucuya ayrıca kopyalanır.

**Ayar dosyası:** `src/CodeAnalyst/appsettings.Production.example.json` dosyasını yayınlanan klasöre
`appsettings.Production.json` adıyla kopyalayıp doldurun (Git'e gönderilmez). Yollar **tam yol** olmalı
(`RepoSync:BaseDir`, `RepoSync:CodeMapToolProject`, `CodeMap:Path`). Sunucuda `appsettings.Local.json`
bulundurmayın: en son okunduğu için Production dosyasını ve ortam değişkenlerini ezer.

**Anahtarlar** dosyaya değil, sitenin ortam değişkenlerine (IIS Yöneticisi > site > Configuration Editor >
`system.webServer/aspNetCore` > `environmentVariables`) yazılır. Boş kalırsa uygulama Azure kimliğine
(`DefaultAzureCredential`) geçer; şirket içi sunucuda bu çalışmaz.

| Değişken | Ne için |
|---|---|
| `OPENAI_FOUNDRY_API_KEY` | GPT ve embedding çağrıları |
| `Catalog__Key` | Cosmos (katalog, kullanıcılar, kota, kod vektörleri, dokümanlar) |
| `RepoSync__Pat` | Azure DevOps PAT ("Code: Read") |
| `Ldap__ServicePassword` | Yalnızca servis hesabı kullanılıyorsa |

**Active Directory:** `Ldap` bölümünü doldurun (bkz. "Giriş: e-posta ve domain şifresi"). Sunucudan domain
denetleyicisine 636 açık olmalı (`Test-NetConnection <dc> -Port 636`); sunucu domain'e bağlıysa kurumsal CA
sertifikası zaten güvenilirdir. Erişimi bir AD grubuyla sınırlamak için grubun DN'i `AllowedGroupDns`'e yazılır.
IIS'te sitede **Anonymous Authentication açık, Windows Authentication kapalı** olmalı (girişi uygulama yapar).

**Uygulama havuzu:** arka planda çalışan işler (repo eşitleme, soru işleri, vektör güncelleme) ve bellekte
tutulan durum (devam eden sorular, hatalı giriş sayacı) nedeniyle:

| Ayar | Değer |
|---|---|
| .NET CLR version | No Managed Code |
| Start Mode | AlwaysRunning (site: Preload Enabled = True) |
| Idle Time-out | 0 |
| Regular Time Interval (geri dönüşüm) | 0 veya gece bir saat |
| Disable Overlapped Recycle | True |
| Maximum Worker Processes | 1 |
| Load User Profile | True (oturum çerezi anahtarları kalıcı olsun) |

**Diğer:** site HTTPS olmalı (giriş ekranından şifre gönderilir). Soru ilerlemesi `text/event-stream` ile akar;
akış takılırsa site için dinamik sıkıştırmayı kapatın. Önünde ters proxy / yük dengeleyici varsa hatalı giriş
sayacı herkesi aynı adresten gelmiş sayar; bu durumda ek ayar gerekir. Kod vektörlerini RepoSync açık olan sunucu
günceller; geliştirme bilgisayarlarında RepoSync'i kapalı tutun.

**Yayından sonra:** `GET /api/sync-status` ile repoların ve haritanın hazır olduğunu, AD hesabıyla girişi (grupta
olan ve olmayan hesapla), kısa bir soruda token dökümünün geldiğini ve uygulama havuzu yeniden başlatıldıktan sonra
oturumun düşmediğini kontrol edin.

## Kod haritası (CodeMap)

`src/CodeMap`, model kullanmadan (API anahtarı ve token gerektirmeden) üç reponun çağrı haritasını çıkarır:
ekran → BFF adresi → BFF metotları → (HTTP) Sourcing adresi → servis metotları. Ayrıca MediatR
(`_mediator.Send(new XRequest())` → handler) ve arayüz → uygulayan sınıf bağlantılarını kurar.

Repo listesi `src/CodeAnalyst/appsettings.json` (ve varsa `appsettings.Local.json`) içindeki `Repos` bölümünden okunur.
Harita `data/codemap.json` dosyasına yazılır (Git'e gönderilmez; her bilgisayarda yeniden üretilir).

```bash
cd src/CodeMap
dotnet run -- build                                                    # haritayı üret (~20 sn)
dotnet run -- trace "/api/AggregatedAuctionSupplier/SendBid" --derinlik 4   # akışı aşağı doğru izle
dotnet run -- callers "AggregatedAuctionSupplierController.ValidateBidSettings"  # kim çağırıyor (ekrana kadar)
dotnet run -- find "AggregatedAuction"                                 # adres / metot / tip ara
dotnet run -- stats                                                    # özet
```

`--tumu` ekleyerek gizlenen altyapı çağrılarını (hata mesajı ekleme vb.) da görebilirsiniz.
Kod değiştikten sonra (ör. `git pull` sonrası) `build` komutunu tekrar çalıştırın.

**Bilinen sınırlar** (derleme yapılmadan, sözdizimi ağacıyla çalıştığı için):
- `var x = Hesapla()` gibi tipi yazılmamış yerel değişkenler üzerinden yapılan çağrılar çözülemeyebilir.
- Extension metotlar ve lambda içindeki dolaylı çağrılar kısmen kaçabilir.
- Bir arayüzün birden fazla uygulaması varsa hepsi "olası hedef" olarak listelenir.
- Ekran tarafında yalnızca `/api/...` adresleri (düz metin veya aynı dosyadaki sabit) bulunur.
- İhale tipine göre çalışma anında seçilen adreslerde (ör. `GetAuctionActionUrl`) her tip ayrı hedef olarak listelenir.

## İhale tipi ve konu seçimi

Ekranda iki seçim var (liste `appsettings.json` içindeki `Scopes` ve `Topics` bölümlerinden gelir):

- **İhale tipi:** Seçilen tipin çekirdek sınıfları (ör. `AggregatedAuction*`), türedikleri taban sınıflar,
  çağırdıkları metotlar ve ilgili ekranlar kod haritasından hesaplanır. Aramalar önce bu kapsamda yapılır;
  bulunamazsa otomatik olarak tüm repolarda aranır. Diğer ihale tiplerine ait sınıflar kapsam dışında kalır.
- **Konu:** Ekran yerleşimine göre bir ağaçtan seçilir (Alıcı / Tedarikçi / Ekransız; en fazla üç konu). Yalnızca
  en alttaki konular seçilir, üst dallar menüyü açar; birden çok konuda ortak kod pakete bir kez girer. Seçili tipte olmayan dal görünmez. Akışın giriş noktaları (ör. teklif vermede `POST /api/AggregatedAuctionSupplier/SendBid`) bulunur
  ve modele "buradan başla" diye verilir.

Kapsamı model çağırmadan görmek için: `GET /api/scope-preview?scope=aggregated&topic=send-bid`

Konu tanımı (`Topics`) şu alanları alabilir; hepsi isteğe bağlıdır:

| Alan | Anlamı |
|---|---|
| `Parents`, `Side` | Ağaçtaki yeri: üst dalın kimliği; kök dalda taraf (`Alıcı`, `Tedarikçi`, `Ekransız`) |
| `ScopeIds` | Dalın göründüğü tipler; boşsa ailedeki hepsi. Gizli dal eski onaylı kayıtlar için yine çözülür |
| `Entries` | Dalın metot karşılıkları, önem sırasıyla (paket ilk beşinin akışını açar): `Metot` seçili tipin controller'larında, `Sinif\.Metot` tipten bağımsız, `{Tip}BidController\.Metot` seçili tipin yalnızca o controller'ında; `aggregated:…` öneki girişi yalnızca o tipte geçerli kılar. Hiçbir giriş kalıbı olmayan üst dal alt dallarınkini kullanır |
| `CheckPattern`, `CheckExcludePattern` | Teklif göndermenin alt dalları: akıştaki kontrollerden hangilerinin pakete gireceği (giriş zinciri hep kalır) |
| `FlowFilterPattern` | Akıştan yalnızca bu ifadenin geçtiği metotlar (ör. dönüşümde `ParentRef(Type\|Id)`) |
| `ActionPattern` | Giriş noktası olan controller metotları (seçili ihale tipinin controller'larında aranır), ör. `^SendBid$` |
| `EntryTypePattern` | API adresi olmayan giriş noktaları için sınıf kalıbı; `{Keyword}` ihale tipinin `Keyword` değeriyle değiştirilir, ör. `^Generate{Keyword}ReportProcess$` |
| `EntryMethodPattern` | Bu sınıflardaki giriş metodu (varsayılan `Run/Execute/Process/Handle`) |
| `FocusPathPattern` | Odak klasörü (`repo/yol` üzerinde); aramalar önce burada yapılır, ör. `^ProSourceCore/Promena\.Schedule/` |
| `Description` | Modele, bu konuda koda nereden bakılacağını anlatan kısa açıklama |

Konu kimlikleri onaylı kayıtlarda saklanır: var olan bir `Id` değiştirilmemeli. Bir kayıt, aynı daldaki (üst veya alt)
konu seçildiğinde de önerilir.

Örnekler: **Süreç raporu** BFF'deki `GetAuctionReport` ve Schedule'daki `Generate…ReportProcess.Run` noktalarından başlar,
aramayı `Promena.Schedule`'a odaklar. **Orta katman** aramayı `ProSource.API`'ye odaklar; ihale tipi seçiliyse o tipe ait
ProSource.API adreslerini giriş noktası yapar.

## Başlangıç kod paketi (1. aşama)

Konu seçildiğinde akışın giriş noktası bellidir. Program, model başlamadan bu noktadan itibaren akış ağacını,
akıştaki kontrol metotlarını (ekran, BFF, Sourcing) ve yer kalırsa bunların yardımcı metotlarını keser ve
soruyla birlikte modele verir. Model kodu parça parça aramak/okumak yerine bu paketle başlar; yalnızca pakette
olmayan yerleri (ör. enum ve ayar sabitleri) okur. Konu seçilmezse paket oluşmaz.

Paketi model çağırmadan görmek için: `GET /api/starter-preview?scope=aggregated&topic=send-bid`

## Doğrulama aşaması ve kanıt paketi

Taslak cevap hazırlandıktan sonra program, **model kullanmadan** bir kanıt paketi hazırlar: taslaktaki
`dosya:satır` referansları, adı geçen metotların gövdeleri, akış ağacı ve akıştaki kontrol metotları
(ekran, BFF, Sourcing). Ayrı bir doğrulayıcı bu paketle çalışır. Dengeli modda ek okuma yapmadan tek çağrıda doğrular; Hızlı modda bu aşama atlanır. Kanıt paketini görmek için: `POST /api/evidence-preview` (`{ "draft": "...", "scopeId": "...", "topicId": "..." }`).

## Kural kataloğu (Azure Cosmos DB)

Analistin onayladığı cevaplar Cosmos DB'ye kaydedilir. Aynı ihale tipi / konu seçildiğinde onaylı kurallar listelenir
ve tıklanınca **model çağrılmadan** açılır.

**"Sor"a basıldığında önce katalog:** Soru, aynı ihale tipindeki onaylı kayıtlarla model kullanmadan karşılaştırılır.
Kendiliğinden açma kararı kelime eşleşmesiyle (soru metni ve onaylı cevabın analist bölümü; Türkçe ekler için kelime kökü
yaklaşığı), öneri listesi anlam aramasıyla (yazılan sorunun onaylı sorulara vektör benzerliği) verilir. Anlam araması kapalıysa
veya çalışmadıysa öneriler de kelime eşleşmesiyle gelir.
- Birebir aynı soru → onaylı cevap doğrudan açılır.
- Benzerliği `Catalog:AutoOpenThreshold` (varsayılan 0,75) üstünde ve kodu değişmemiş kayıt → doğrudan açılır; üstte
  eşleşen soru, benzerlik oranı, diğer benzer kurallar ve "Bu değil, modele sor" düğmesi görünür.
- Benzerliği `Catalog:SuggestThreshold` (varsayılan 0,60) ve üstündeki, en iyisinin `Catalog:SuggestGap` (0,10) gerisinde
  kalmayan diğer kayıtlar → öneri listesi (en fazla üç). Diğerleri ne soru
  yazılırken ne "Sor"a basınca önerilir.

Hızlı modda üretilip onaylanan cevaplar katalogda **"doğrulanmamış"** olarak görünür.

- Her kayıt: soru, ihale tipi, konu, cevap, not, onaylayan, tarih, cevabın üretildiği mod, doğrulanıp doğrulanmadığı
  ve cevabın dayandığı metotlar.
- **Kod değişikliği takibi:** Dayanaklar metot düzeyinde izlenir (içeriğin SHA-256 parmak izi). Dosyanın başka bir yerine
  kod eklenip satırlar kaysa bile kayıt "değişti" görünmez; yalnızca kuralın dayandığı metot gerçekten değişirse
  **"kod değişti"** olarak işaretlenir ve hangi metodun değiştiği gösterilir. Bu kontrol model kullanmaz.
  Güncel sonuç için kod haritasını (`CodeMap build`) repolar güncellendikten sonra yeniden üretin.

### Onaylı kurallar sayfası (`/rules`)

Ana ekranın üst menüsünden (**Onaylı kurallar**) ya da katalog panelindeki **Tümünü gör** bağlantısından açılır.
Model kullanmaz (`GET /api/catalog/browse`, `CatalogBrowse.cs`).

- Arama: soru, cevap, not ve onaylayan adında; cevapta bulunan eşleşmeler alıntıyla gösterilir.
- Filtreler: ihale tipi, konu, durum (güncel / kod değişti), doğrulama, onaylayan; sıralama (en yeni / en eski / soru A-Z).
- Üstteki sayılar (toplam, güncel, kod değişti, doğrulanmamış) tıklanınca filtre olur. Sayfalama: 10 / 20 / 50 / 100.
- Kurala tıklayınca cevap, not ve (varsa) değişen metotlar açılır. **Ana ekranda yeniden incele** soruyu, ihale tipini ve
  konuyu ana ekrana hazır doldurur. **Bağlantıyı kopyala** o kuralı açık gösteren bağlantı verir.
- Filtreler adres çubuğunda tutulur (ör. `/rules?scope=aggregated&status=changed`); bağlantı paylaşılabilir.

### Kurulum

1. Azure Portal'da **Azure Cosmos DB for NoSQL** hesabı oluşturun (pilot için "Serverless" kapasite modu yeterli).
2. `src/CodeAnalyst/appsettings.json` → `Catalog:Endpoint` alanına hesabın adresini yazın
   (ör. `https://hesap-adi.documents.azure.com:443/`).
3. Kimlik doğrulama (ikisinden biri):
   - **Anahtar:** Portal → Keys → PRIMARY KEY değerini kopyalayıp dosyaya değil user-secrets'a kaydedin:
     `dotnet user-secrets set "Catalog:Key" "<anahtar>"`. Veritabanı (`codeanalyst`) ve kapsayıcı (`rules`,
     bölümleme anahtarı `/scopeId`) ilk kullanımda otomatik oluşturulur. Adlar `Catalog:Database` ve
     `Catalog:Container` ayarlarından değiştirilebilir.
   - **Microsoft Entra ID:** Anahtar boş bırakılırsa `DefaultAzureCredential` kullanılır. Bu durumda veritabanını ve
     kapsayıcıyı Portal'dan önceden oluşturun ve kullanıcıya "Cosmos DB Built-in Data Contributor" rolünü verin.

Katalog yapılandırılmamışsa uygulama katalogsuz çalışmaya devam eder.

Kontrol amaçlı (model ve Cosmos kullanmadan): `POST /api/catalog/sources-preview` (`{ "answer": "...", "scopeId": "aggregated" }`)
bir cevaptan hangi dayanakların izleneceğini gösterir.


### Cevabı onaylamadan önce düzenleme
Onay formundaki **✏️ Cevabı düzenle** ile cevabın analist bölümü düzenlenebilir (Markdown; "Önizle" ile görünüm
kontrol edilir). "Teknik dayanaklar" bölümü değiştirilmez, çünkü kod değişikliği takibi oradaki referansları kullanır.
Düzenlenmiş cevap kaydedildiğinde katalogda düzenlenmiş hali gösterilir; modelin ilk metni `originalAnswer` alanında
saklanır ve kuralda "Onaylarken düzenlendi" notu görünür.

## Sınırlar ve bilinen konular

- Pilot sürümde giriş/yetkilendirme yok; yalnızca iç ağda çalıştırın.
- Her soru bağımsızdır. Önceki soru bağlamı (sohbet geçmişi) tutulmuyor.
- Repolar otomatik güncellenmiyor. Güncel cevap için repolarda düzenli `git pull` yapılmalı.
- Bir soru en fazla 40 araç adımında tamamlanır (`Agent:MaxToolTurns`).
- Model nadiren de olsa yanlış çıkarım yapabilir. Kaynak referansları bu yüzden var: kritik kararlar öncesi kontrol edin.
