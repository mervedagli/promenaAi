# Bir sorunun yolculuğu: PromenaAI teknik akışı

Bu doküman, analist "Sor" düğmesine bastığı andan cevabın ekranda görünmesine ve onaylanıp kataloğa girmesine kadar
sistemin ne yaptığını adım adım anlatır. Her adımda **hangi durumda ne olduğu** örneklerle verilmiştir.

> Kısaltmalar: **BFF** = ProSource.BFF (orta katman), **Sourcing** = alttaki servis, **katalog** = Kayıtlı Sorular
> (onaylı cevaplar, Cosmos DB), **paket** = modele model çalışmadan önce program tarafından hazırlanan kod parçaları.

---

## İçindekiler

1. [Akışın tamamı tek bakışta](#1-akışın-tamamı-tek-bakışta)
2. [Arka planda hazır duran şeyler](#2-arka-planda-hazır-duran-şeyler-model-kullanılmaz)
3. [Ekrandaki seçimler](#3-ekrandaki-seçimler)
4. [Adım 1 – Seçim kontrolü](#4-adım-1--seçim-kontrolü-model-yok)
5. [Adım 2 – Önce katalog](#5-adım-2--önce-katalog-model-yok)
6. [Adım 3 – Sunucu kontrolleri ve iş (job)](#6-adım-3--sunucu-kontrolleri-ve-iş-job)
7. [Adım 4 – Başlangıç kod paketi](#7-adım-4--başlangıç-kod-paketi-model-yok)
8. [Adım 5 – Onaylı analiz araması ve paket kararı](#8-adım-5--onaylı-analiz-araması-ve-paket-kararı-model-yok)
9. [Adım 6 – Modele giden ilk istek](#9-adım-6--modele-giden-ilk-istek)
10. [Adım 7 – 1. aşama: inceleme döngüsü](#10-adım-7--1-aşama-inceleme-döngüsü)
11. [Adım 8 – 2. aşama: doğrulama](#11-adım-8--2-aşama-doğrulama-yalnızca-dengeli-mod)
12. [Adım 9 – Ekrana gösterim, kullanım ve kota](#12-adım-9--ekrana-gösterim-kullanım-ve-kota)
13. [Adım 10 – Onayla ve Kaydet: döngünün kapanması](#13-adım-10--onayla-ve-kaydet-döngünün-kapanması)
14. [Uçtan uca örnek senaryolar](#14-uçtan-uca-örnek-senaryolar)
15. [Ayarlar](#15-ayarlar-appsettingsjson)
16. [Maliyet açısından özet](#16-maliyet-açısından-özet)

---

## 1. Akışın tamamı tek bakışta

```
Analist "Sor"a basar
│
├─ Adım 1  Seçim kontrolü ─────────── soru başka tip/konuyu soruyor ──► Uyarı, model çağrılmaz
│
├─ Adım 2  Katalog ───┬─ birebir aynı onaylı soru ───────────────────► Onaylı cevap açılır (0 token)
│                     ├─ çok benzer (≥%75) ve kodu değişmemiş ───────► Onaylı cevap açılır (0 token)
│                     ├─ benzer kayıtlar var (anlamca ≥%60) ─────────► Öneri listesi; "Hiçbiri değil, modele sor"
│                     └─ eşleşme yok ─────────────────────────────────► devam
│
├─ Adım 3  Sunucu: seçim, uzunluk, aylık kota kontrolü → arka planda iş başlar, ekran canlı izler
│
├─ Adım 4  Başlangıç kod paketi (konuya göre akış / kavram / ekran kodu)
│
├─ Adım 5  Onaylı analiz araması ──┬─ analiz yok ───────────────────► Tam paket
│                                  ├─ zayıf benzerlik (%35–50) ─────► Tam paket + analiz soruya eklenir
│                                  ├─ güçlü benzerlik (≥%50) ───────► DAR paket, analiz paketin başında
│                                  └─ güçlü ama tam paket son 25 dk'da gitmiş ► Tam paket (önbellekten ucuz)
│
├─ Adım 6-7  1. aşama: model paketi/analizi okur, gerekirse araçla kod okur → TASLAK cevap
│
├─ Hızlı mod ───────────────────────────────────────────────────────► Taslak "doğrulanmamış" olarak gösterilir
│
└─ Dengeli mod → Adım 8  2. aşama: aynı konuşmada koda karşı doğrulama → SON cevap
        │
        └─ Adım 9  Cevap + token dökümü ekranda → Adım 10  Analist onaylarsa kataloğa girer
                                                         (sonraki sorularda Adım 2 ve Adım 5'in kaynağı olur)
```

---

## 2. Arka planda hazır duran şeyler (model kullanılmaz)

Soru sorulmadan önce sistemin elinde hazır duran dört kaynak vardır:

| Kaynak | Ne içerir | Ne zaman güncellenir | Kod |
|---|---|---|---|
| **Repolar** | ProSourceCore, Sourcing, promena_frontend kopyaları | Haftalık (RepoSync) veya "Şimdi güncelle" | `RepoSync.cs` |
| **Kod haritası (CodeMap)** | Her metodun yeri (dosya, başlangıç–bitiş satırı), kim kimi çağırıyor, BFF'den Sourcing'e giden HTTP çağrıları, ekranlardaki API çağrıları | Repolar güncellenince | CodeMap projesi, `CodeMapService.cs` |
| **Vektör indeksi** | Metotların, onaylı soruların ve onaylı cevapların anlam vektörleri | Kod güncellenince (yalnızca değişen metotlar) ve kataloğa kayıt eklenip silinince | `VectorSearch.cs` |
| **Katalog** | Analistin onayladığı cevaplar ve dayandıkları kodun parmak izleri | "Onayla ve Kaydet" ile | `Catalog.cs` |

### 2.1 Vektör indeksi (embedding) nasıl çalışır

- **Model:** Foundry'deki `text-embedding-3-large`, 1536 boyut. Adres Responses API adresinden türetilir
  (`…/openai/v1/responses` → `…/openai/v1/embeddings`). Cevap üreten GPT modeli kullanılmaz.
- **Saklama:** Cosmos DB `embeddings` kapsayıcısı. Her kaydın `kind` alanı vardır:

  | kind | Vektöre çevrilen metin |
  |---|---|
  | `method` | Metot adı + kodu; adlar kelimelere bölünür (`ValidateStartPrice` → "Validate Start Price"); koddaki mesaj anahtarlarının Türkçe karşılıkları eklenir (en fazla 6.000 karakter) |
  | `question` | Onaylı kaydın sorusu |
  | `answer` | Onaylı kaydın cevabı |

- Her kayıtta hangi ihale tiplerine ait olduğunu gösteren `scopes` listesi vardır; aramalar yalnızca seçili tipte yapılır.
- **Arama:** Yazılan soru da aynı modelle vektöre çevrilir, Cosmos'un vektör sorgusuyla en yakınlar bulunur:

  ```sql
  SELECT TOP @top c.key, VectorDistance(c.vector, @v) AS score
  FROM c WHERE ARRAY_CONTAINS(c.scopes, @scope) ORDER BY VectorDistance(c.vector, @v)
  ```

- **Güncelleme:** Her vektörün yanında metninin özeti (`hash`) tutulur; yalnızca değişen metinler yeniden vektöre çevrilir.
  Metot vektörleri yalnızca RepoSync açık sunucudan yazılır (eski kod sürümündeki bir geliştirici makinesi ortak indeksi
  bozmasın diye).

### 2.2 "Kod değişmedi mi?" kontrolü

Onaylı her cevabın **Teknik dayanaklar** bölümündeki dosya ve satırlar kayda `sources` olarak yazılır; her kaynağın
içeriğinin SHA-256 parmak izi saklanır. `SourceTracker` bugünkü kodun parmak izini hesaplayıp karşılaştırır:

- Hepsi aynıysa kayıt **güncel** sayılır.
- Biri değiştiyse kayıt **"kod değişti"** olarak işaretlenir; otomatik açılmaz, analiz olarak modele verilmez.

Kaynak bir metotsa metodun haritadaki güncel yerine bakılır; dosyanın başka yeri değişip satırlar kaysa da sonuç bozulmaz.

---

## 3. Ekrandaki seçimler

| Seçim | Etkisi |
|---|---|
| **Süreç türü ve tipi** (ör. E-İhale → İngiliz – Grup Toplamlı) | Hangi sınıfların ve ekran dosyalarının "kapsam" olduğu; katalog ve vektör aramalarının bölümü |
| **Konu** (ağaçtan en fazla 3 yaprak) | Başlangıç paketinin içeriği; önbellek anahtarı; katalogda hangi kayıtlara bakılacağı |
| **İnceleme modu** | Hızlı: düşük düşünme, en fazla 6 araç turu, doğrulama yok. Dengeli: orta düşünme, en fazla 12 araç turu, doğrulama var |
| **Yanıt uzunluğu** | Kısa / Detaylı / Otomatik (evet-hayır sorusu kurallarla anlaşılır) |

Konu türleri ve kodu nasıl buldukları:

| Konu türü | Kod nasıl bulunur | Örnek |
|---|---|---|
| **Akış** | Giriş noktası (controller metodu) bulunur, çağrı ağacı aşağı izlenir | Teklif verme kuralları, Sonuçlandırma |
| **Kavram** | Kavramın kod adlarının geçtiği metotlar toplanır (hangi akışta olursa olsun) | Rezerv fiyat, Baz fiyat, Dönüştürme |
| **Ekran** | Sayfanın verisini hazırlayan zincir | Teklif analizi, Süreç raporu |

---

## 4. Adım 1 – Seçim kontrolü (model yok)

Ekran `POST /api/ask/check` çağırır (`ScopeGuard.cs`). Sorudaki ifadeler seçimle karşılaştırılır:

- Soru **başka bir ihale tipini** açıkça soruyorsa (ör. tip "Japon Usulü" seçili, soruda "grup toplamlı" geçiyor) →
  uyarı, soru gönderilmez; tek tıkla tipi değiştirme önerilir.
- Soru **seçilmemiş bir konunun** ayırt edici ifadesini içeriyorsa (ör. konu "Baz fiyat", soruda "rezerv") → uyarı,
  ilgili konuyu ekleme önerilir.

**Örnek:** Konu "Rekabet gösterimleri", soru "Ağırlıklandırma tedarikçiye gösterilir mi?" → "Sorunuz Ağırlıklandırma
konusuyla ilgili görünüyor" uyarısı. Token harcanmaz.

---

## 5. Adım 2 – Önce katalog (model yok)

Ekran `POST /api/catalog/match` çağırır. Aynı ihale tipinde, seçili konudaki (ve konusu belirtilmemiş) onaylı kayıtlara
bakılır. Dört olası sonuç vardır:

| Sonuç | Koşul | Ekranda | Token |
|---|---|---|---|
| **exact** | Soru metni (sadeleştirilmiş haliyle) birebir aynı | Onaylı cevap açılır | 0 |
| **best** | Kelime benzerliği (soru + onaylı cevap metni) **≥ %75** (`Catalog:AutoOpenThreshold`) **ve** kodu değişmemiş | Onaylı cevap açılır, "Bu değil, modele sor" düğmesiyle | 0 |
| **similar** | Anlam benzerliği **≥ %60** (`Catalog:SuggestThreshold`) olan kayıtlar (en fazla 3) | "Bu soruya benzer onaylı kurallar var" listesi + "Hiçbiri değil, modele sor" | 0 (analist modele sorarsa model çalışır) |
| **yok** | Hiçbiri | Doğrudan Adım 3 | – |

**Neden "best" kelimeyle, "similar" anlamla?** Anlam araması "Baz fiyat var mı?" ile "Rezerv fiyat var mı?" sorularını
çok benzer bulabilir; model çağrılmadan **yanlış cevabı açmamak** için otomatik açma kararı daha katı olan kelime
eşleşmesiyle verilir. Öneri listesinde ise yanılmanın bedeli düşüktür (analist kendisi seçer), bu yüzden anlam araması
kullanılır.

**Örnekler:**

- Kayıtlı soru: "Rezerv fiyat tedarikçiye gösterilir mi?" — Yeni soru: "rezerv fiyat tedarikçiye gösterilir mi" →
  **exact**, model çalışmaz.
- Yeni soru: "Rezerv fiyatı tedarikçi görebiliyor mu?" → kelime benzerliği %75'in altında kalabilir, anlamca çok yakın →
  **similar** listesinde çıkar.
- Kayıtlı cevabın dayandığı kod geçen hafta değişti → otomatik açılmaz; listede "kod değişti" rozetiyle görünür.

> Not: Yalnızca **onaylanıp kaydedilmiş** cevaplar burada bulunur. Bir soruyu iki kez sorup ilkini kaydetmediyseniz
> ikincisi yine modele gider.

---

## 6. Adım 3 – Sunucu kontrolleri ve iş (job)

`POST /api/ask` (`Program.cs`) şunları sırayla kontrol eder; herhangi biri başarısızsa model çağrılmaz:

1. Soru boş mu, süreç tipi seçili mi?
2. Soru uzunluk sınırını aşıyor mu?
3. Seçim kontrolü (Adım 1'in sunucu tarafı; ekran atlanmış olsa bile).
4. Kullanıcının **aylık token hakkı** bitti mi? (`QuotaService`)

Geçerse arka planda bir **iş (AskJob)** başlatılır ve ekran olayları canlı (SSE) izler:

| Olay | Anlamı |
|---|---|
| `job` | İş kimliği (sayfa yenilense de iş devam eder, ekran yeniden bağlanır) |
| `phase`, `step` | "1. aşama…", "Başlangıç kod paketi hazırlandı…" gibi ilerleme satırları |
| `answer` / `answer-unverified` | Son cevap / doğrulanmamış cevap |
| `usage` | Token dökümü |
| `stopped` | Analist "Durdur"a bastı |
| `error`, `service-error` | Hata / model servisine erişilemedi ("Tekrar dene") |

**Durdur:** `POST /api/ask/{id}/stop` işi iptal eder; o anki model isteği kesilir, cevap gösterilmez, soru kutuda kalır.
Tamamlanmış turların token'ı kotaya yazılır.

---

## 7. Adım 4 – Başlangıç kod paketi (model yok)

`EvidenceBuilder.BuildStarterPack` seçili konuya göre kodu dosyalardan keser. Model çalışmadan önce hazırdır; amacı modelin
kodu parça parça aramak için tur harcamamasıdır.

| Konu türü | Pakete girenler |
|---|---|
| Akış | Akış ağacı (giriş → BFF → Sourcing), akıştaki kontrol metotları (Validate/Check…), giriş zinciri (kontrol başarısızsa işlem duruyor mu?), yer kalırsa yardımcılar, **ekran kodu** |
| Kavram | Kavramın geçtiği metotlar: kısa olanlar bütün, uzun olanlardan yalnızca kavramın geçtiği satırlar ve çevresi; kavramın bu tipteki izi (kaç metotta geçiyor) |
| Ekran | Ekranın verisini hazırlayan zincir (daha derin) |

**Ekran kodu** (`ScreenEvidence.cs`): akışı başlatan ekranlardan API'yi çağıran fonksiyonun tamamı, onu tetikleyen
buton/olay (onClick…) ve durum/uyarı koşulları (`disabled={…}`, `status === Published`, toast/uyarı satırları) ±5 satır.

Birden çok konu seçildiyse ortak kod pakete bir kez girer; toplam boyut tek konunun sınırını aşmaz. Sınırlar: metot başına
en fazla 420 satır, paket en fazla 200.000 karakter (kavram konularında konuya göre, ör. 50–60 bin karakter).

**Örnek paket parçası** (modele giden metin):

```
### Sourcing/Sourcing.Service/Auction/JapaneseAuctionService.cs (satır 212-268) — akıştaki kontrol metodu ValidateBid
```
```
   212	    private bool ValidateBid(BidDto bid, AuctionSetting setting)
   213	    {
   ...
```

---

## 8. Adım 5 – Onaylı analiz araması ve paket kararı (model yok)

Burası yeni yapının kalbidir (`RelatedAnswerService`, `PackNarrower`).

### 8.1 Benzer onaylı analizler nasıl bulunur

Aynı ihale tipindeki katalog kayıtlarından yalnızca şunlar aday olur:

- **Doğrulanmış** (Dengeli modda doğrulamadan geçmiş) ve **dayanakları kayıtlı** kayıtlar,
- dayandığı **kodun tamamı onaydan beri değişmemiş** olanlar.

Her aday için iki benzerlik hesaplanır, yüksek olanı alınır:

1. **Kelime benzerliği:** sorudaki ayırt edici kelime kökleri (her kayıtta geçen "teklif", "grup toplamlı" gibi kelimeler
   düşük ağırlıklı).
2. **Anlam benzerliği:** vektör araması; yazılan sorunun kaydın **sorusuna** ve **cevabına** yakınlığı 0–1 ölçeğine çevrilir.

Benzerliği **≥ 0,35** (`Narrowing:RelatedThreshold`) olan en fazla **3** kayıt (`MaxRelatedAnswers`) seçilir.
Aynı anda soruya anlamca en yakın **60 metot** da bulunur (pakette gövdesi olmayanlar modele "yakın metotlar" listesi
olarak, yalnızca ad ve yer bilgisiyle verilir).

### 8.2 Paket kararı: dört durum

| Durum | Paket | Analiz nereye konur | Neden |
|---|---|---|---|
| **A. Analiz yok** | **Tam paket** | – | Model her şeyi koddan çıkaracak |
| **B. Zayıf analiz** (benzerlik 0,35–0,5) | **Tam paket** | Sorunun altına | Analiz yardımcı olur ama soruyu tam karşılamayabilir; tam paketin önbelleği bozulmasın |
| **C. Güçlü analiz** (≥ 0,5, `StrongAnalysisScore`) | **Dar paket** (≈ 28.000 karakter, `TargetCharsWithAnalysis`) | Paketin başına | Soru büyük ölçüde analizden cevaplanacak; tam paket gereksiz |
| **D. Güçlü analiz ama aynı tip+konuda tam paket son 25 dakikada gönderilmiş** | **Tam paket** | Sorunun altına | Tam paket önbellekte; önbellekten okumak (Sol'da yirmide bir fiyat) dar paketten ucuz |

C durumu, genel daraltma ayarı (`Narrowing:Enabled`) kapalı olsa da `Narrowing:NarrowWithAnalysis` (varsayılan açık)
sayesinde çalışır. Ayrıca soru konunun tamamını istiyorsa ("tüm kurallar…") ya da daraltma paketi küçültmüyorsa tam paket
gider.

**Dar paket nasıl kurulur:** Tam paketteki metotlar puanlanır — benzer analizlerin dayanakları, sorudaki kelimelerin kodda
geçmesi (Türkçe mesaj metinleri ve sözlük dahil), anlamca yakınlık, ilgili metotların çağırdıkları. En yüksek puanlıların
gövdesi, onları çağıranların kısa "kontrol iskeleti" ve koddaki Türkçe mesajların listesi pakete girer; kalan metotlar yalnızca
**adı ve yeriyle bir dizinde** listelenir. Model eksik gördüğünü dizinden `read_method` ile açar.

**Örnek:**

- Katalogda onaylı: "İngiliz – Grup Toplamlı ihalede rezerv fiyat tedarikçiye gösterilir mi?"
- Yeni soru: "Grup toplamlı ihalede rezerv fiyatın altında teklif verilirse tedarikçi uyarı görür mü?"
- Benzerlik 0,62 → **C durumu**: dar paket + analiz başta. Model rezerv fiyatın gösterimini analizden okur, yalnızca
  "altında teklif → uyarı" kısmı için koda bakar.

### 8.3 Analiz modele nasıl verilir

```
# Onaylı analizler (ÖNCE BUNLARI OKU)
Bunlar benzer sorulara verilmiş, koda karşı doğrulanmış ve bir analistin onayladığı cevaplardır. Program, dayandıkları
kodun onaydan beri DEĞİŞMEDİĞİNİ kontrol etti. Çalışma sırası:
1. Önce analizleri oku ve sorunun hangi kısmını cevapladıklarını belirle.
2. Analizin açıkça söylediği kuralı doğru kabul et; aynı kodu yeniden okuma. ...
3. Koda yalnızca şu durumlarda bak: analiz sorunun bir kısmını cevaplamıyor; başka bir koşul/rol/ayar için yazılmış; ...
4. Analiz, gördüğün kodla çelişirse kod geçerlidir. ...

## Analiz: <onaylı soru>
<onaylı cevap (Doğrulama notları çıkarılmış)>
Güncel kod yerleri: <dayanak> → <depo/dosya:başlangıç-bitiş>; ...
```

Toplam en fazla 24.000 karakter, analiz başına 12.000 karakter; uzun analizde kural metninden ve teknik dayanaklardan
orantılı kesilir.

---

## 9. Adım 6 – Modele giden ilk istek

Model: Foundry üzerinde GPT, **Responses API** (`…/openai/v1/responses`), `HttpClient` ile doğrudan çağrılır
(`AnalystAgent.Gpt.cs`).

İsteğin yapısı (sabit kısımlar önde, değişen kısım sonda — önbellek için):

```json
{
  "model": "<deployment>",
  "instructions": "<sistem talimatı: araç kullanma kuralları, doğruluk kuralları, cevap biçimi>",
  "input": [
    { "role": "user", "content": [
        { "type": "input_text", "text": "## Analistin seçtiği kapsam ...\n<BAŞLANGIÇ PAKETİ (A/B/D: tam, C: analiz + dar paket)>" },
        { "type": "input_text", "text": "## Soru\n<soru>\n<kısa cevap notu (varsa)>\n<tur bütçesi notu>\n<analizler (B/D)>\n<yakın metotlar>" }
    ]}
  ],
  "tools": [ { "type": "function", "name": "read_method", ... }, ... ],
  "reasoning": { "effort": "low | medium" },
  "text": { "verbosity": "low | high" },
  "store": false,
  "include": ["reasoning.encrypted_content"],
  "prompt_cache_key": "promena-<ihale tipi>-<konu>",
  "parallel_tool_calls": true,
  "max_output_tokens": 64000
}
```

| Alan | Neden |
|---|---|
| `store: false` | Şirket kodu OpenAI tarafında saklanmaz. Bu yüzden her turda konuşmanın tamamı yeniden gönderilir |
| `include: reasoning.encrypted_content` | Modelin şifreli düşüncesi geri alınıp sonraki turda geri verilir (aksi halde model her turda düşünmeye baştan başlar) |
| `prompt_cache_key` | Aynı tip + konudaki istekler aynı önbelleğe düşer; tekrar gönderilen başlangıç kısmı indirimli (Sol'da yirmide bir) fiyatla okunur |
| `reasoning.effort` | Hızlı: low, Dengeli: medium |
| `text.verbosity` | Kısa cevap: low, Detaylı: high (desteklenmiyorsa istek bu alan olmadan tekrarlanır) |

**Ek talimatlar soruya eklenir:**

- **Kısa cevap + evet/hayır sorusu:** ilk satır **Evet / Hayır / Ayara bağlı / Kısmen**. "Hayır" ya özelliğin kodunda o
  durumun dışlandığını gösteren satırla ya da yapılmış bir aramayla desteklenir; ilgisiz kod dayanak gösterilmez.
- **Kısa cevap + açık uçlu soru** ("hangi kullanıcılar…"): hüküm kelimesi yok, doğrudan 3–5 cümle.
- **Tur bütçesi:** "en fazla N araç adımın var; bağımsız okumaları aynı adımda iste; 'yok' diyeceksen önce en az bir kez ara."

---

## 10. Adım 7 – 1. aşama: inceleme döngüsü

Model ya cevabı yazar ya da araç ister. Araç isterse sunucu aracı çalıştırır, sonucu konuşmaya ekler ve modeli yeniden
çağırır. Bu, tur hakkı bitene kadar sürer (Hızlı 6, Dengeli 12).

**Araçlar:**

| Araç | Ne yapar | Sınır |
|---|---|---|
| `map_find` | Adı verilen sınıf/metodu haritada bulur | – |
| `map_trace` | Bir giriş noktasından çağrı ağacı (BFF → Sourcing HTTP dahil) | – |
| `map_callers` | Bir metodu kim çağırıyor | – |
| `read_method` | Bir metodun tamamı | – |
| `read_file` | Dosyadan satır aralığı | en fazla 250 satır |
| `search_code` | Metin araması (önce kapsam dosyalarında, bulunamazsa tüm repolarda) | – |
| `find_files`, `list_directory` | Dosya bulma | – |

Her araç sonucu en fazla 10.000 karakterdir; konuşmada zaten bulunan bir kodu tekrar okuma isteği çalıştırılmaz
("zaten konuşmada var: dosya:satır" denir).

**Bir tur örneği** (modelin isteği ve sunucunun cevabı):

```json
{ "type": "function_call", "call_id": "call_7f2", "name": "read_method",
  "arguments": "{\"method\":\"JapaneseAuctionService.ValidateBid\"}" }
```
```json
{ "type": "function_call_output", "call_id": "call_7f2",
  "output": "Dosya: Sourcing/.../JapaneseAuctionService.cs (toplam 900 satır, gösterilen 212-268)\n   212\t..." }
```

**Analizin etkisi:** C durumunda model genellikle **hiç araç kullanmadan** ya da 1–2 okumayla cevabı yazar; A durumunda
4–8 tur sürebilir.

Tur hakkı bitince model "araç hakkın doldu, elindekiyle son cevabı yaz" mesajı alır. Doğrulayamadığı iddiayı cevaba
yazmaz (gerekirse Teknik dayanaklar'ın sonunda tek satır).

Döngünün sonunda modelin son mesajı **taslak cevaptır**. Ekranda gösterilmez (Dengeli modda).

**Hızlı mod burada biter:** taslak `answer-unverified` olarak, "doğrulanmadı" uyarısıyla gösterilir.

---

## 11. Adım 8 – 2. aşama: doğrulama (yalnızca Dengeli mod)

Doğrulama ayrı bir istek değil, **aynı konuşmanın devamıdır**: model başlangıç paketini, okuduğu kodu ve kendi taslağını
zaten konuşmada görür. Sunucu konuşmanın sonuna yeni bir kullanıcı mesajı ekler.

### 11.1 Ek kanıt paketi (model yok)

`EvidenceBuilder.BuildSupplement` taslağı okur ve dayandığı kodu toplar:

| Taslakta geçen | Pakete eklenen |
|---|---|
| `dosya.cs:212` | O satırı içeren metodun tamamı (JS'de ±25 satır) |
| Ters tırnaklı metot adı | Metodun gövdesi |
| `/api/...` adresi | Akış ağacı, akıştaki kontrol metotları, ekran kodu |

Sonra **zaten bilinen kod çıkarılır**:

- Konuşmada bulunan kod (başlangıç paketi + araç sonuçları; başlıklarındaki `dosya (satır a-b)` bilgisinden çıkarılır).
- **Yeni:** onaylı analiz kullanıldıysa, analizlerin dayandığı kod yerleri (onaydan beri değişmedi ve zaten doğrulandı).
- **Yeni:** onaylı analiz kullanıldıysa veya paket daraltıldıysa konunun tüm akışı ve kontrolleri geri getirilmez;
  yalnızca taslağın analiz dışında kalan iddialarının kodu gelir.

```
ek paket = taslağın dayandığı kod − konuşmada olan kod − onaylı analizlerin dayandığı kod
```

**Örnek:** Taslak 12 dayanak gösteriyor, 10'u onaylı analizden geliyor → ek pakete yalnızca kalan 2 dayanağın metotları girer.
(Bu değişiklikten önce model kod okumadığı için 12'sinin de metodu ekleniyordu ve paket ≈ 40 bin token tutuyordu.)

### 11.2 Doğrulama mesajı

```
# Doğrulama görevi
Şimdi bir gözden geçirici gibi davran: yukarıdaki cevabını TASLAK kabul et ve koda karşı satır satır doğrula.
... Bu doğrulamada ARAÇ KULLANMA ...

## Kontrol listesi (hepsini uygula)
1. Kaynaksız iddia kalmasın (onaylı analizin açıkça söylediği kural desteklenmiş sayılır; kodla çelişirse kod geçerli)
2. Koşulları harfiyen kontrol et (kimin verisi, > mi >= mi, VE/VEYA)
3. Katmanların hepsi: ekran, BFF giriş, BFF kuralları, Sourcing
4. Hata dallarını satır satır tara
5. Örnek hesapları yeniden yap
6. Kapsam: başka ihale tipine ait koda dayanan iddiayı çıkar
7. Sonucun nasıl kullanıldığını doğrula ("kaydedilir", "reddedilir"…)
8. Analist dili (kod terimi kalmasın)
9. Cevabı değiştiren istisnalar ("Dikkat": en fazla 4 madde)

<EK KANIT PAKETİ>
```

Model araç kullanamaz (`maxTurns = 0`); tek istekte son cevabı yazar.

### 11.3 Sonuç kontrolü (model yok)

| Durum | Ekranda |
|---|---|
| İstek hata verdi | Taslak, "doğrulama tamamlanamadı" uyarısıyla |
| Döngü başarısız | Taslak, "doğrulama adımından geçemedi" uyarısıyla |
| Yeni metin tam cevap değil (Teknik dayanaklar bölümü yok veya taslağın %30'undan / 800 karakterden kısa) | Taslak, "doğrulanmadı" uyarısıyla |
| Aksi halde | **Doğrulanmış son cevap** |

---

## 12. Adım 9 – Ekrana gösterim, kullanım ve kota

**Cevabın biçimi:**

- **Analist bölümü:** sade Türkçe, kod terimi yok; kurallar [1], [2] numaralı; gerekirse "Dikkat" (en fazla 4 madde).
  "Doğrulanamayan noktalar" başlığı açılmaz. İhale yönü "aşağı yönlü / yukarı yönlü ihale" olarak yazılır.
- **Teknik dayanaklar** (ekranda kapalı): `[1] depo/dosya.cs:satır – Sınıf.Metot – açıklama`; varsa en sonda tek satır
  `Doğrulanamayan: …`; doğrulamada yapılan düzeltmeler "Doğrulama notları" altında.

**Token dökümü** (`usage` olayı), aşama başına:

| Sütun | Anlamı |
|---|---|
| Gönderilen girdi | O aşamada modele giden toplam girdi |
| Önbellekten | Bunun önbellekten okunan kısmı (Sol'da yirmide bir fiyat) |
| Tam fiyat / yazma | Önbellekte olmayan kısım |
| Faturalanan karşılığı | tam fiyat + önbellek × (önbellek fiyatı ÷ girdi fiyatı; Sol'da 0,05) |
| Çıktı | Cevap + düşünme (Sol'da girdiden 5 kat pahalı) |
| Maliyet | Faturalanan karşılığı × girdi fiyatı + çıktı × çıktı fiyatı (dolar) |

**Fiyatlar** `appsettings.json` → `Pricing` bölümündedir (milyon token başına dolar; varsayılan GPT-6.2 Sol: girdi 2, önbellekten 0,10, çıktı 10). Model değişirse yalnızca buradan güncellenir.

**Kota:** Aynı veri `quota.Track` ile kullanıcının aylık toplamına (Cosmos) yazılır; ayın ölçülen dolar maliyeti de (`costUsd`) yanına eklenir ve Kullanıcılar sayfasında gösterilir. Hak bitince Adım 3'te model çağrılmaz.

**Onaylı sorular:** Cevap onaylanırken token sayıları kayda eklenir (`usage`: girdi, önbellekten, çıktı, istek, süre); dolar tutarını sunucu kendi fiyatlarıyla hesaplar. Kayıtlı sorular listesinde maliyet rozeti, ayrıntıda token ve maliyet satırı görünür. Bu alan eklenmeden önce onaylanan kayıtlarda yoktur.

**Kazanç ve doğruluk beyanı:** Onay penceresinde dört soru zorunludur ve kayda `benefit` olarak yazılır:

| Alan | Değerler |
|---|---|
| `savedMinutes` | Bu bilgiyi programsız öğrenmek ne kadar sürerdi (15 dk · 30 dk · 1 sa · 2 sa · yarım gün · 1 gün · diğer; en fazla 2.400 dk) |
| `savedFor` | `developer` · `analyst` · `both` |
| `accuracy` | `100` tam doğru · `75` küçük düzeltme · `50` kısmen |
| `purpose` | `test` · `analysis` · `support` · `bug` · `info` |
| `verifiedBy`, `workItem` | İsteğe bağlı: nasıl doğrulandı (`self` · `developer` · `test`), iş kaydı no |

Program ayrıca `editRatio` (onaylarken metnin kelime bazında ne kadar değiştiği, 0–1) ve `approvedByEmail` kaydeder. "Kimin zamanı" ve "amaç" bir sonraki onayda tarayıcı hafızasından hazır gelir; cevap düzenlendiyse doğruluk "küçük düzeltme" önerilir.

**Tekrar kullanım:** Her gösterim `catalog-usage` kapsayıcısına (bölümleme `/month`) yazılır; aynı kişi + kayıt + gün tek kayıttır, kaydı onaylayanın kendi gösterimi sayılmaz.

| Durum | Ne zaman |
|---|---|
| `match` / `used` | Soru sorarken katalogdan gelen cevap; kullanıcı modele sormadan devam etti (kazanca eklenir, gösterim anındaki `savedMinutes` saklanır) |
| `match` / `not-this` | "Bu değil, modele sor" veya başka bir öneriyi açtı (eşleşme yanlış soruya gitti) |
| `match` / `reask` | "Yeniden incele" (cevaba güvenmedi; kaydın güven oranını düşürür) |
| `view` | Kayıtlı sorular sayfasından açıp okudu (kazanca eklenmez) |

Kayıtlı sorular ayrıntısında beyan, tekrar kullanım, yeniden incelenme, güven oranı (en az 3 sinyal varsa) ve görüntülenme sayısı görünür.

**Raporlar sayfası** (`/reports`, `Quota:Admins` listesindekiler ve Kullanıcılar sayfasında "Rapor" yetkisi verilenler): seçilen dönem (bu ay, geçen ay, son 3 ay, bu yıl, tümü, özel) için `GET /api/admin/report?from=yyyy-MM&to=yyyy-MM`.

| Gösterge | Kaynak |
|---|---|
| Kazanılan süre (yazılımcı / analist) | Onaylarda beyan edilen süre (güncel ve önceki sürümler, kendi beyanlarıyla) + her tekrar kullanımda gösterim anındaki beyan. "İkisi" hem yazılımcıya hem analiste yazılır |
| Dolar karşılığı | Kazanılan saat × saat maliyeti. Saat maliyetleri sayfadan girilir (`catalog-usage` kapsayıcısında `__settings__` bölümü, `report-rates`) |
| Model maliyeti | Kota kayıtları: modele sorulan tüm sorular (onaylanmayanlar dahil). Maliyet kaydından önceki kullanım ortalama fiyatla tahmin edilir ve ayrıca belirtilir |
| Yatırım getirisi | Dolar karşılığı ÷ model maliyeti |
| Doğruluk | Beyan ortalaması; yanında onaylarken metnin ortalama değişme oranı |
| Kırılımlar | İhale tipi, konu, amaç, kişi; en çok tekrar kullanılan 10 cevap; güveni %70'in altındaki cevaplar (en az 3 sinyal) |

Excel'e aktarma noktalı virgüllü CSV (Türkçe Excel'de doğrudan açılır); Yazdır / PDF menüyü ve düğmeleri gizleyip tabloları açık basar.

**Soru sorma ve onay yetkisi:** Kullanıcılar sayfasında iki mod vardır (`users` kapsayıcısında `__yetkiler__` kaydı): **Herkes** (varsayılan) veya **Yalnızca yetki verilen kişiler**. İkinci modda yalnızca `Quota:Admins` listesindekiler ve tabloda "Soru" / "Onay" işaretlenenler yetkilidir (kullanıcı kaydında `canAsk`, `canApprove`).

| Yetki | Korunan uç noktalar | Yetkisiz kullanıcı ekranda |
|---|---|---|
| Soru (`canAsk`) | `POST /api/ask`, `POST /api/docs/ask` (403) | "Sor" yalnızca kayıtlı sorularda arar; bulunamazsa model çalışmaz. "Modele sor" / "Yeniden incele" kapalıdır |
| Onay (`canApprove`) | `POST /api/catalog`, kayıt ve sürüm silme (403) | Onay formu yerine açıklama; Kayıtlı sorularda silme düğmeleri gizli |

Kayıtlı sorulardan silinen bir sorunun onayları ve tekrar kullanım kayıtları rapora dahil edilmez (kullanım kayıtları silinmez, rapor hazırlanırken atlanır). Silinen soru modele giden "Onaylı analizler" bölümüne ve öneri listesine de girmez.

**Rapor görme** (`canViewReports`) moddan bağımsızdır: Raporlar sayfasını (`GET /api/admin/report`) yalnızca yöneticiler ve tabloda "Rapor" işaretlenenler görür; saat maliyetlerini yalnızca yöneticiler değiştirir.

Yetkiler okunamazsa (Cosmos erişilemezse) soru ve onay istekleri engellenmez, hata loglanır; rapor görme yalnızca yöneticilere kalır. Ekran yetkiyi `GET /api/permissions` ile alır; asıl kontrol sunucudadır.

---

## 13. Adım 10 – Onayla ve Kaydet: döngünün kapanması

1. Analist cevabı kontrol eder, gerekirse düzenler, **"Onayla ve Kaydet"**.
2. Kayıt kataloğa yazılır: soru, cevap, mod, doğrulanmış mı, onaylayan, **dayanaklar ve parmak izleri**.
3. Vektör indeksi güncellenir (kaydın sorusu ve cevabı vektöre çevrilir).
4. `CatalogFreshnessSweeper` düzenli aralıklarla kayıtların kodunu kontrol eder; kod değişince kayda tarih yazar.

Bundan sonra bu kayıt iki yerde kullanılır:

- **Adım 2:** aynı / çok benzer soru gelince doğrudan açılır (0 token).
- **Adım 5:** benzer ama farklı soru gelince modele "onaylı analiz" olarak verilir (daha az tur, dar paket, küçük ek paket).

Kod değişince kayıt her iki yerde de devre dışı kalır; analist "Yeniden incele" ile yeni cevabı onaylayabilir.

---

## 14. Uçtan uca örnek senaryolar

> Token değerleri **örnek** büyüklüklerdir; gerçek değerler konuya, paket boyutuna ve modelin davranışına göre değişir.

### Senaryo 1 – Konuda ilk kez sorulan soru (analiz yok), Dengeli

Soru: "İngiliz – Grup Toplamlı ihalede tedarikçi son teklifini silebilir mi?" — Konu: Teklif verme kuralları

1. Seçim uyumlu; katalogda eşleşme yok.
2. Başlangıç paketi: SendBid / DeleteSupplierLastBid akışı, kontroller, ekran kodu (≈ 55 bin token).
3. Onaylı analiz yok → **A: tam paket**.
4. 1. aşama: model 3 tur okuma yapar (enum, bir ayar sabiti, bir yardımcı metot) → taslak.
5. 2. aşama: ek paket taslağın andığı ama okunmamış 2 metot (≈ 4 bin token) → doğrulanmış cevap.
6. Analist onaylar → kataloğa girer.

Yaklaşık: 1. aşama 4 istek, 2. aşama 1 istek; girdinin büyük kısmı ilk istekten sonra önbellekten.

### Senaryo 2 – Benzer soru, güçlü onaylı analiz var, Dengeli

Soru: "Grup toplamlı ihalede tedarikçi son teklifini sildikten sonra yeniden teklif verebilir mi?"

1. Katalogda kelime benzerliği %75'in altında → otomatik açılmaz; anlamca benzer → **similar** listesi. Analist
   "Hiçbiri değil, modele sor" der.
2. Onaylı analiz araması: Senaryo 1'in kaydı, benzerlik 0,64 → **C: dar paket** (≈ 7 bin token) + analiz başta.
3. 1. aşama: model silme kuralını analizden alır, yalnızca "yeniden teklif" kısmı için 1 okuma yapar → taslak.
4. 2. aşama: taslağın dayanaklarının çoğu analizden → ek pakete yalnızca yeni okunan kısım dışındaki 1 metot girer.

Senaryo 1'e göre belirgin olarak daha az girdi ve daha az tur.

### Senaryo 3 – Aynı soru tekrar soruldu

Soru: Senaryo 1'in sorusu, aynen.

1. Katalogda **exact** → onaylı cevap açılır. **Model çağrılmaz, 0 token.**

(Senaryo 1'in cevabı onaylanmamış olsaydı soru yeniden modele gider ve Senaryo 1 gibi işlerdi.)

### Senaryo 4 – Kod değişti

RepoSync sonrası DeleteSupplierLastBid metodu değişti.

1. Senaryo 1'in kaydı "kod değişti" olarak işaretlenir.
2. Aynı soru gelince **exact** bulunur ama ekran "Bu cevabın dayandığı kod değişti; yeniden incelemeniz önerilir" der.
3. Benzer sorularda bu kayıt **onaylı analiz olarak verilmez** → A durumu, tam paket.

### Senaryo 5 – Hızlı mod, kısa cevap, evet/hayır

Soru: "Japon usulü ihale başka bir ihale tipine dönüştürülebilir mi?" — Konu: Dönüştürme

1. Kısa cevap + kapalı soru talimatı eklenir.
2. Paket: `ParentRefType` / dönüştürme uygun tip listesi metotları.
3. Model dönüştürme kodunda Japon tipinin geçip geçmediğine bakar; bulamazsa en az bir arama yapar.
4. Cevap: "**Hayır.** Japon usulü ihaleyi başka bir ihale tipine dönüştüren bir işlem bulunmuyor. [1]" — doğrulanmamış
   uyarısıyla (Hızlı modda doğrulama yok).

---

## 15. Ayarlar (`appsettings.json`)

| Ayar | Varsayılan | Etkisi |
|---|---|---|
| `Catalog:AutoOpenThreshold` | 0,75 | Bu kelime benzerliğinin üstündeki güncel kayıt model çağrılmadan açılır |
| `Catalog:SuggestThreshold` | 0,6 | Öneri listesine girecek en düşük anlam benzerliği |
| `Embedding:Enabled` | true | Anlam araması (benzer analizler, yakın metotlar) |
| `Embedding:Deployment` / `Dimensions` | text-embedding-3-large / 1536 | Embedding modeli |
| `Embedding:TopMethods` | 60 | Soruya en yakın kaç metot bulunur |
| `Narrowing:Enabled` | **false** | Analiz olmasa da paketi soruya göre daraltma (riskli; kapalı tutulması önerilir) |
| `Narrowing:NarrowWithAnalysis` | **true** | Güçlü onaylı analiz varsa paketi daralt |
| `Narrowing:RelatedThreshold` | 0,35 | Onaylı analiz olarak verilecek en düşük benzerlik |
| `Narrowing:StrongAnalysisScore` | 0,5 | "Güçlü analiz" eşiği (dar paket) |
| `Narrowing:TargetCharsWithAnalysis` | 28.000 | Güçlü analiz varken dar paket boyutu (karakter) |
| `Narrowing:MaxRelatedAnswers` | 3 | En fazla kaç analiz verilir |
| `Narrowing:WarmCacheMinutes` | 25 | Tam paket bu süre içinde gönderildiyse daraltılmaz (önbellek ucuz) |
| Modlar (`fast`, `balanced`) | – | Düşünme seviyesi, tur sınırı, doğrulama |

---

## 16. Maliyet açısından özet

| Kalem | Ne zaman büyür | Yeni yapıda ne yapıldı |
|---|---|---|
| Başlangıç paketi | Önbellek tutmadığında (ilk soru, uzun ara, yeni sürüm) | Güçlü analiz varsa dar paket |
| Araç turları | Model kodu aramak zorunda kaldığında | Onaylı analiz önce okunur; çoğu zaman 0–1 tur |
| Ek kanıt paketi | Taslak, konuşmada olmayan çok sayıda koda dayandığında | Onaylı analizin dayandığı kod eklenmez |
| Çıktı (cevap + düşünme) | Dengeli modda cevap doğrulamada yeniden yazıldığı için ≈ iki kat | Değişmedi |
| Aynı soru | – | Onaylıysa katalogdan, 0 token |

Bir cevabın maliyetini, Teknik dayanaklar altındaki **Token ve süre ayrıntısı** bölümünden aşama aşama okuyabilirsiniz.
