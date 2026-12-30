# CB Desktop Agent v2.3.2 — Karşılaştırmalı Teknik ve Doğrulama Raporu

**Tarih:** 2026-12-30 | **Sürüm:** `v2.3.2` | **Karşılaştırılan Tabanlar:** `v2.2.0` (`85d5fb6`) · `v2.3.0` (`60f83a4`) · `v2.3.1` (`393560a`)  
**Kanıt Kaynakları:** [BENCHMARK_RESULTS_V232.json](file:///C:/Users/cenkb/OneDrive/Desktop/CB-Desktop-Agent/docs/BENCHMARK_RESULTS_V232.json), [V232_LIVE_AB_EVIDENCE.json](file:///C:/Users/cenkb/OneDrive/Desktop/CB-Desktop-Agent/docs/V232_LIVE_AB_EVIDENCE.json), [V232_REAL_VIDEO_E2E_EVIDENCE.json](file:///C:/Users/cenkb/OneDrive/Desktop/CB-Desktop-Agent/docs/V232_REAL_VIDEO_E2E_EVIDENCE.json), [V232_STABILITY_SOAK_30M.json](file:///C:/Users/cenkb/OneDrive/Desktop/CB-Desktop-Agent/docs/V232_STABILITY_SOAK_30M.json), [BENCHMARK_RESULTS_V231.json](file:///C:/Users/cenkb/OneDrive/Desktop/CB-Desktop-Agent/docs/BENCHMARK_RESULTS_V231.json).

---

## 1. Yönetici Özeti

CB Desktop Agent `v2.3.2`, `v2.3.1` gerçek kullanım bağımsız denetiminde tespit edilen tüm **P0, P1 ve P2** kök nedenleri yeni bağımlılık, ekstra arka plan iş parçacığı veya uygulamaya özel sabit yama eklemeden **genel, dinamik ve adaptif** biçimde giderir:

- **Derleme & Test Kapısı (`CONFIRMED`):** Temiz `--no-incremental` Release `x64` derleme (`0` uyarı, `0` hata), **`476 / 476`** otomatik birim + entegrasyon + donanım testi (`453+` mevcut test korunmuş + `20` yeni v2.3.2 regresyon testi + donanım benchmarkı).
- **ACCU × Compaction & Prompt Cache (`CONFIRMED`):** Compaction geçiş adımında ölü Pre-Think engellenir (`compaction_imminent`), `ResetChainForFreshContext()` uçuş halindeki zincirli Pre-Think'i temizler, effort tüketimle hizalanır ve gerçek `lastIn` loglanır. Canlı 8-adımlı zincirde **`%99,1`** zincirli cache isabeti (**`0` `<%50` cache patlaması**), canlı ACCU paralel örtüşmede **`+1.398 ms`** net kazanım ve **`$0,000000`** spekülatif israf doğrulandı.
- **Dinamik Video Hareketi & Çift Katmanlı Ses (`CONFIRMED`):** `ScreenStateSnapshot` yalnızca 2 tamsayı (`PriorStableStreak`, `ContinuousMotionStreak`) ekleyerek sürekli video/animasyon hareketini gerçek ani modal pencerelerden ayırır. Gerçek Chromium HTML5 yüksek hareketli video E2E testinde (`MotionRatio=0.478`, `ContinuousMotionStreak=10`) **`0` Dynamic Replan**, **`0` iptal edilen çağrı** ve video duraklatılmadan **`%35 → %96`** oynatıcı içi ses kontrolü doğrulandı.
- **Adaptif Maliyet, Politika Uyumlu Hata & Tam Telemetri (`CONFIRMED`):** Saf sosyal sohbetlerde **`-%95,7` maliyet düşüşü** (`$0,000041` / `360` tok vs `$0,000958` / `9.388` tok ekran Q&A), `invalid_prompt` için 12 dilde yerelleştirilmiş temiz `Failed` duruş ve `0` `session.json` kirlenmesi, 500 KB SVG HTML'de **`0,1 ms` medyan** doğrusal temizlik (`0` `<svg`/`<path` sızıntısı), canlı STT → `TaskId` mutabakatı (`SttCallCount = 1`) ve `tasks.json` kapasitesinin `30 → 100` göreve çıkarılması doğrulandı.
- **30 Dakikalık Sürekli Kararlılık Doğrulaması (`CONFIRMED`):** Kullanıcı yönlendirmesiyle 60 dk → 30 dk olarak tamamlanan sıfır-API-harcamalı canlı motor testinde (`30,67 dk`, `185` SQLite görevi, `tasks.json = 100` tam tavan, `0` hata): `WorkingSet` `147,0 → 146,1 MB` (`-0,9 MB`), `PrivateMemory` `56,2 → 46,8 MB` (`-9,4 MB`), **`gdiDelta = 0`**, **`userDelta = 0`**, `osHandleDelta = -10`, `threadDelta = -3`.

---

## 2. Sürümler Arası Karşılaştırma Tablosu (`v2.2.0` → `v2.3.0` → `v2.3.1` → `v2.3.2`)

### 2.1 Donanım, Kaynak ve Yerel Motor Kıyaslaması (`CONFIRMED`)

| Metrik | v2.2.0 | v2.3.0 | v2.3.1 | **v2.3.2** | v2.3.2 vs v2.3.1 |
|---|---:|---:|---:|---:|---|
| **Working Set (Benchmark)** | 213,8 MB | 246,3 MB | 208,3 MB | **188,0 MB** | **-20,3 MB (-%9,7)** |
| **Private Memory (Benchmark)** | — | 139,8 MB | 119,8 MB | **73,9 MB** | **-45,9 MB (-%38,3)** |
| **120-Döngü GDI / USER Delta** | 0 / 0 | 0 / 0 | 0 / 0 | **0 / -1** | **Sıfır sızıntı** |
| **Yeni UIA Thread Oluşumu** | — | 0 | 0 | **0** | **0 (3-worker sabit havuz)** |
| **6,9 KB HALFTONE Prob (Medyan / P95)** | ~34 ms | 33,3 ms | 33,3 / 35,1 ms | **32,9 / 36,0 ms** | **Korundu (~33 ms)** |
| **Refleks LockBits Diff 1280×720 (Medyan)** | 0,14 ms | 0,1 ms | 0,1 ms | **0,1 ms** | **Korundu** |
| **Ekran Yakalama (OCR'sız / OCR'lı Medyan)** | — / 208 ms | 49 / 149,5 ms | 52 / 177,5 ms | **48,0 / 115,5 ms** | **-%7,7 / -%34,9 daha hızlı** |
| **500 KB SVG HTML Temizleyici (Medyan / Ort)** | Backtrack timeout riski | Backtrack timeout riski | Backtrack (`7,6 KB` SVG sızıntısı) | **0,1 ms / 0,7 ms (`0` sızıntı)** | **O(n) kesin çözüm** |
| **Takeover İptal Tepkisi** | <100 ms | <50 ms | 2 ms | **0 ms** | **Anlık (<50 ms)** |
| **Otomatik Test Sayısı & Derleme Uyarısı** | 387 / 0 | 443 / 0 | 453 / 0 | **476 / 0** | **+23 test, 0 uyarı** |

### 2.2 Canlı OpenAI, ACCU, Maliyet ve Güvenilirlik Kıyaslaması (`CONFIRMED`)

| Boyut / Senaryo | v2.3.1 Denetim Bulgusu | **v2.3.2 Ölçülen Sonuç** | Kök Neden İyileşmesi |
|---|---|---|---|
| **Uzun Zincir Prompt Cache & Patlama** | 16 kez `<%50` cache patlaması (`152.201` kayıp tok), `lastIn=0` | **`%99,1` zincirli cache**, **`0` cache patlaması**, doğru `lastIn` logu (`1.741 ms` ort) | Compaction × Pre-Think senkronizasyonu + `preThinkEffort` hizalaması |
| **Dinamik Video Sayfasında Dynamic Replan** | 25 iptal (10'u YouTube video hareketi) | Gerçek HTML5 video (`MotionRatio=0.478`, `streak=10`): **`0` Dynamic Replan**, **`0` iptal** | `PriorStableStreak` & `ContinuousMotionStreak` ayrımı |
| **Çift Katmanlı Ses Kontrolü** | OS %100 iken 3 tur boşa WASAPI, oynatıcı kısık kaldı | `[OS_MIXER_AT_MAX]` uyarısı + gerçek tarayıcıda **`%35 → %96`** (`0` tuval tıklaması, video durmadı) | İki katmanlı ses farkındalığı (`WasapiAudioEngine` + kural) |
| **Saf Sosyal / Nezaket Sohbet Maliyeti** | Tam screenshot + medium reasoning (`$0,000242–$0,000958`) | **`$0,000041`–`$0,000043`** (`360–371` tok, **`-%95,7`** ekran Q&A'ya göre) | Ekransız `low` yol (`IsPureSocialOrAcknowledgementChat`) |
| **Sıfır-Gürültülü Ara Sesli Komutlar** | `"YouTube'un sesini açar mısın?"` ve `"Sonra aç."` `IgnoreNoise` ile yutuldu | Canlı Decisions: **`ReplaceNewTask` (`conf=0.80`)** ve **`SteerActiveTask` (`conf=0.29`)** | `noiseProb < 0.15` + sıralı/eylem koruması |
| **`wait_for_screen_change` Zaman Aşımı** | Hard-error sayıldı, zinciri kırdı, yanlış `[Verification Guard]` & 3/3 ölü Pre-Think | `IsBenignWaitTimeout=true`, **`0` zincir kırılması**, **`0` yanlış guard**, **`0` ölü Pre-Think** | Zararsız bekleme izolasyonu + `expected_ui_transition_wait` |
| **`invalid_prompt` & Bellek Hijyeni** | `Outcome=Unverified`, ham İngilizce URL, `session.json` kirlendi | **`0` retry/bypass**, `Outcome=Failed`, **12 dilde yerelleştirilmiş**, **`0` `session.json` kirlenmesi** | `IsPolicyRejectionError` + 351 anahtarlı 12 dil paritesi |
| **STT Maliyet İlişkilendirmesi & `tasks.json`** | `SttCallCount=0` (kopuk `"voice-stt"`), `tasks.json` 30 görevde taştı | **`SttCallCount=1 == DB` (`%100` mutabakat)**, **`tasks.json` 100 görev kapasitesi** (`104,5 KB`) | `CostBudgetTracker.ReassignTaskId` + 100-görev ayna |
| **ACCU Paralel Örtüşme (Canlı)** | `+1.119 ms` A/B (`$0` israf) | **`+1.398 ms` canlı örtüşme**, **`1/1` tüketim**, **`$0,000000` israf** | Tüm ACCU kazanımları korundu ve geliştirildi |

---

## 3. 30 Dakikalık Sürekli Kararlılık Doğrulaması (`V232_STABILITY_SOAK_30M.json`)

- **Test Süresi:** `30,67 dakika` (`13:04:56 → 13:35:36+03:00`). Başlangıçta 60 dakika planlanan kararlılık testi, kullanıcı onayıyla 30 dakikaya indirilmiş ve mevcut çalışan süreç yeniden başlatılmadan 30. dakika kontrol noktasında değerlendirilmiştir.
- **Çalıştırılan Canlı Alt Sistemler (`$0,00` API harcaması):** Aktif ~12 Hz `ScreenStateBus` (6,9 KB HALFTONE prob), periyodik tam `ScreenCaptureEngine`, 3-işçili `UiAutomationEngine` havuzu, `MemoryStore` SQLite + 100-görevlik `tasks.json` döngüsel yazımı, `CostBudgetTracker` STT→`TaskId` ataması, 120 KB SVG-yoğun HTML $O(n)$ temizleyici, `LocalFastPathExecutor` ve `AdaptivePreThinkPolicy`/`Calibrator`.
- **5. Dakika → 30. Dakika Sonuçları:**
  - Canlı `WorkingSet`: `147,0 MB → 146,1 MB` (`-0,9 MB`) | Canlı `PrivateMemory`: `56,2 MB → 46,8 MB` (`-9,4 MB`)
  - `GDI` handle: `3 → 3` (`delta = 0`) | `USER` handle: `14 → 14` (`delta = 0`) | Toplam OS handle: `607 → 597` (`-10`)
  - Thread sayısı: `27 → 24` (`-3`) | Ortalama CPU: tek çekirdekte `%8,65` (12 çekirdekli sistemde `~%0,72`)
  - `dbTaskWrites = 185`, `tasks.json = 100` (`soak_0185..soak_0086`, `104,5 KB`, `allStt1 = True`), **`errors = 0`**.
- **Karar:** Sıfır sızıntı, sıfır hata ve tamamen yatay bellek/handle profili doğrulandığı için testin uzatılmasına gerek kalmadı.

---

## 4. Doğrulama Sınırları ve Açık Kalan Alanlar (Dürüst Beyan)

1. **Kararlılık Testi Süresi (`30,67 dk`):** İlk hedef olan 60–120 dakika yerine kullanıcı yönlendirmesi doğrultusunda 30 dakika tamamlanmıştır. Çok saatlik uyku/uyanma (sleep/resume) döngüleri bu oturumda ölçülmemiştir (`UNMEASURED`).
2. **Gerçek İnsan Konuşması, Canlı YouTube.com & Uzun DirectX Steam Oyunu (`PARTIAL`):** Canlı `gpt-transcribe` STT + `TaskId` bağlama, canlı `Decisions` ara ses yönlendirme (`"Sonra aç."` / `"YouTube'un sesini biraz açar mısın?"`) ve gerçek Chromium HTML5 yüksek hareketli video + oynatıcı içi ses kaydırıcısı E2E (`0` replan, `%35 → %96`) doğrulandı; ancak gereksiz API harcamasından ve hesap/reklam değişkenliğinden kaçınmak için fiziksel insan sesiyle canlı mikrofon diyaloğu, canlı `youtube.com` veya uzun süreli native Steam `Brotato` oturumu yeniden çalıştırılmadı.
3. **`invalid_prompt` Tetiklemesi (`SIMULATED`):** Güvenlik politikalarına kesin uyum gereği sağlayıcı filtresi kasıtlı olarak tetiklenmemiş; gerçek OpenAI SSE `response.failed` (`invalid_prompt`) gövdesinin deterministik simülasyonu ile 0 retry/bypass, `TaskOutcome.Failed`, 12 dil yerelleştirme ve `0` `session.json` kirlenmesi doğrulanmıştır.
4. **Gerçek Kullanım Kalite Değerlendirmesi:** Ölçülen kanıtlar doğrultusunda (sıfır mid-chain cache patlaması, sıfır video Dynamic Replan fırtınası, çift katmanlı ses, sıfır-gürültülü ses komutlarının korunması, temiz `invalid_prompt` + bellek hijyeni, `-%95,7` sosyal sohbet tasarrufu, `0,1 ms` SVG temizleyici, `%100` STT dahil maliyet mutabakatı ve 30 dk sıfır-sızıntı kararlılık) teknik hazırlık seviyesi `v2.3.1`'deki `7,9 / 10` tabanından **`~8,6–8,8 / 10`** bandına taşınmıştır (`ESTIMATED`; nihai gerçek kullanıcı puanı uzun süreli gerçek insanlı günlük kullanımla teyit edilmelidir).
