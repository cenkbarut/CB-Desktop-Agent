# CB Desktop Agent v1.0 — Operasyonel İyileştirme Planı (v1.1)

Tarih: 2026-12-26 | Geliştirici: Cenk Barut  
Durum: **Uygulandı ve Doğrulandı**

---

## 1. Canlı Loglardan Doğrulanan 4 Kök Sorun

| # | Yaşanan Sorun | Canlı Log Kanıtı | Kök Neden |
| :--- | :--- | :--- | :--- |
| 1 | **Multitasking kilitleniyor; görev sürerken yeni söylenenler algılanmıyor** | `20:36:58–20:37:29` arası 31 sn boyunca hiçbir yeni ses işlenmedi | `HandleSttUtteranceAsync` içindeki `_sttGate` kilidi, 350 ms'lik STT sonrası bırakılmayıp tüm 32 sn'lik `SubmitCommandAsync` boyunca tutuldu; ara sesler sessizce düştü. |
| 2 | **Kullanıcı net komut vermeden gürültü/mırıldanmayla işlem başlatması** | `17:35:16` `"Tam kroma."` -> Decisions `conf=0.19` olmasına rağmen `chrome.exe` açılıp `(561,848)` tıklandı | `Decisions API` düşük güven (`< 0.65`) veya anlamsız parça durumunda işlemi durdurma (`ignore_noise`) kapısı yoktu. |
| 3 | **Hedef dışı uydurma (Chrome profili yerine Google'da aratıp rastgele siteye girme)** | `17:35:27` & `17:36:58` `"Cenk Barut'a tıkla"` -> STT `"Cenk Boru"` duydu -> Luna profili açtıktan sonra `Ctrl+L` ile Google'da `"Cenk Boru"` aratıp `Cenk Demir Ticaret` sitesine tıkladı | (a) STT ipucunda hafıza/ekran özel isimleri (`Cenk Barut`) yoktu. (b) Luna'da **"kullanıcı açıkça arama istemedikçe `Ctrl+L` / Google araması uydurma"** kuralı yoktu; hedefi zaten tıklayınca durmadı. |
| 4 | **Canlı yönlendirme yalnızca döngü modunda aktifti & basit sohbetler Decisions'a takılıyordu** | `"Alo"` (+826 ms), `"Dinliyor musun?"` (+273 ms), `"Hâlâ altta var"` (+391 ms) | Sohbet/soru hızlı eşleşmesi dardı ve ara yönlendirme (`_midLoopSteeringQueue`) sadece `_isContinuousLoopActive == true` iken çalışıyordu. |

---

## 2. Decisions API (`/v1/decisions`, `gpt-6-luna`) Stratejisi — Kaldırılmıyor, Doğru Yerde Güçlendiriliyor

`Decisions API` **kesinlikle kaldırılmayacak**. Tam tersine en yüksek değer ürettiği **4 kritik karar kapısında** kullanılacak:

1. **Gürültü / Anlamsız Ses / Emir Doğrulama Kapısı (`is_clear_actionable_command`):**
   - Gelen kısa veya belirsiz transkript gerçekten bilinçli bir kullanıcı komutu mu yoksa arka plan sesi / yarım kalmış kelime mi?
   - `probability < 0.65` veya `confidence < 0.65` ise **ASLA fare/klavye hareketi başlatılmaz** (`ignore` veya 1 cümlelik *"Tam anlayamadım, ne yapmamı istersin?"* sorusu).
2. **Aktif Görev Sırasında Multitasking Sınıflandırması (4+1 Yön):**
   - Görev çalışırken kullanıcı konuştuğunda Decisions API (~200 ms, \$0.00003) tek çağrıda şu 5 karardan birini verir:
     - `stop_only`: Aktif görevi anında durdur.
     - `steer_active_task`: Aktif görevi kapatmadan bir sonraki adıma canlı yönlendirme enjekte et (*"hâlâ altta var"*, *"soldaki Cenk Barut profili"*, *"onu değil"*).
     - `parallel_chat`: Masaüstü görevi **kesintisiz devam ederken** paralel sohbet/soru yanıtla (*"dinliyor musun?"*, *"saat kaç?"*, *"hafızanda ne var?"*).
     - `replace_new_task`: Eski görevi bırakıp yeni komuta geç (*"bunu bırak YouTube'a gir"*).
     - `ignore_noise`: Arka plan sesi/mırıldanma -> mevcut göreve dokunma.
3. **Belirsiz Komut Model Seçimi (Path E):** Gerçekten Luna Medium mu, Terra Medium mu yoksa sadece sohbet mi olduğu belirsiz komutlar.
4. **Risk, Üst Modele Geçiş ve Hafıza Kayıt Kararı.**

*Yalnızca %100 kesin yerel/sohbet ifadeleri (`"dur"`, `"sesi yükselt"`, `"alo"`, `"dinliyor musun"`, `"ekranda ne var"`) Decisions beklemeden doğrudan yürütülerek gecikme düşürülür.*

---

## 3. Uygulanacak 5 Teknik Değişiklik

### 3.1. Gerçek Kesintisiz Multitasking (`AgentOrchestrator.cs`)
- `_sttGate` kilidi **yalnızca ~350 ms'lik `TranscribePcm24kAsync` çağrısını** korur ve metin döner dönmez hemen serbest bırakılır.
- Yeni metin geldiğinde:
  - Aktif görev **yoksa** -> normal yönlendirme + gürültü/güven kapısı.
  - Aktif görev **varsa** -> önce anlık `ParseStopOrCompoundCommand` kontrolü (`< 1 ms`), ardından **Decisions API Multitasking Sınıflandırıcısı** ile `steer_active_task` / `parallel_chat` / `replace_new_task` / `ignore_noise` yürütülür.
- Canlı yönlendirme (`_midLoopSteeringQueue`) yalnızca döngü modunda değil, **tüm aktif masaüstü görevlerinde** geçerli olur.

### 3.2. Dinamik Ekran + Hafıza Destekli `gpt-transcribe` Doğruluğu (`TranscribeClient.cs` + `AgentOrchestrator.cs`)
- Her ses çözümlemesi öncesinde 0 ms maliyetle yerel **Dinamik Kelime İpucu** üretilir:
  - Hafızadaki kullanıcı özel isimleri ve tercihleri (ör. `Cenk Barut` + `MemoryStore` kayıtları).
  - Aktif pencere başlığı + UI Automation'dan gelen görünür buton/profil/sekme isimleri (ör. Chrome profil adları).
  - Temel Türkçe/İngilizce komut sözlüğü.
- Böylece `"Cenk Barut"` asla `"Cenk Boru"` olarak bozulmaz; ekrandaki gerçek profil/buton isimleri birebir doğru duyulur.

### 3.3. Sıfır Uydurma & Sıkı Hedef Kilidi (`AgentOrchestrator.cs` + `AdaptiveModelRouter.cs`)
- **Ben Demeden İş Yapma Yasağı:** Decisions güven eşiği (`>= 0.65`) altında hiçbir masaüstü eylemi başlatılmaz; tek/yarım belirsiz kelimeler (`"Tam kroma."`, `"Şey..."`) yoksayılır veya nazikçe teyit istenir.
- **Arama / Site Uydurma Yasağı (Luna & Terra Sistem Talimatı):**
  - Kullanıcı **"`X`'e tıkla"** veya **"`X` profilini aç"** dediğinde yalnızca ekrandaki `X` öğesine tıkla; hedef açıldığında **hemen `mark_task_complete` ile dur**.
  - Kullanıcı açıkça *"Google'da ara / internetten ara / şu siteye git"* demedikçe **ASLA `Ctrl+L` ile adres çubuğuna metin yazıp Google araması yapma veya rastgele siteye girme!**
  - İstenen `X` öğesi ekranda yoksa uydurma tıklama/arama yapma; *"Ekranda 'X' öğesini göremiyorum"* diyerek dürüstçe bildir.
  - Yalnızca talimat yolunu fiziki olarak tıkayan engelleri (cookie banner, tarayıcı izin penceresi, reklam kapatma, pencere odağı) otomatik aş.

### 3.4. Genişletilmiş Hızlı Sohbet/Yerel Tanıma (`AdaptiveModelRouter.cs` + `LocalFastPathExecutor.cs`)
- `"Alo"`, `"dinliyor musun"`, `"oradasın mı"`, `"şu an ne görüyorsun"`, `"ekranda ne görüyorsun"` -> Decisions beklemeden doğrudan hızlı sohbet/ekran Q&A (`-250..800 ms`).
- `"Chrome'u tamamen kapat"`, `"tüm Chrome pencerelerini kapat"` gibi kesin komutlar için temiz hızlı yol / UIA odaklama.

### 3.5. Doğrulama Testleri ve Yeniden Yayın
- Yeni birim + entegrasyon testleri:
  1. `_sttGate` serbest bırakma / görev sürerken paralel ses işleme (multitasking) testi.
  2. Düşük güven (`< 0.65`) gürültü transkriptinin masaüstü eylemi başlatmaması testi.
  3. Aktif görev sırasında `steer_active_task` ve `parallel_chat` yönlendirme testi.
  4. Dinamik ekran+hafıza kelime ipucu üretimi (`Cenk Barut`) testi.
  5. Canlı OpenAI `gpt-transcribe` + `/v1/decisions` + 2 adımlı `/v1/responses` doğrulaması.
- Tüm testler geçtikten sonra `CBDesktopAgent.exe` ve `CBDesktopAgent_Setup.exe` yeniden paketlenecektir.

---

# CB Desktop Agent v1.2 — Sistemik Mimari, Hız ve F/P Operasyon Patchi

Tarih: 2026-12-27 | Geliştirici: Cenk Barut  
Durum: **Uygulandı ve Doğrulandı**

## Canlı Oturum Bulgularına Dayalı 6 Genel İyileştirme Paketi (P1–P6)

1. **P1 — Süreç Duyarlı Güvenlik & Kesin 3. Taraf / Ödeme Onayı (`ActionSafetyPolicy.cs`, `ComputerUseEngine.cs`):**
   - VS Code, Notepad, Word, Excel, Obsidian vb. yerel editör/IDE uygulamalarında dosya adında `Gmail`, `Chat`, `YouTube`, `WhatsApp`, `Telegram` geçse dahi `sensitiveField` / `possible submit` yanlış pozitif blokajı kaldırıldı.
   - Görev kapsamındaki yerel dosya oluşturma/okuma/ekleme/güncelleme işlemleri onay sormadan akıcı çalışır.
   - Gmail/e-posta gönderimi (taslak serbest), WhatsApp/Telegram/Instagram/sosyal medya/ChatGPT-3. taraf platform gönderimleri, ödeme/kart/checkout/transfer, kalıcı silme (`Shift+Delete`) ve sistem güvenlik değişiklikleri her zaman açık kullanıcı onayı ister.
2. **P2 — Kusursuz Odak (Focus) & Batch Sürekliliği (`ComputerUseEngine.cs`, `ScreenCaptureEngine.cs`, `UiAutomationEngine.cs`):**
   - `LastExternalWindowHandle` görev çubuğu ve Başlat menüsüyle kirlenmez.
   - Overlay geçici olarak odaktaysa hedef pencereye otomatik `TryFocus` yapılır (deadlock biter).
   - Aynı batch içindeki meşru pencere geçişlerinde (`open_app`, `focus_window`, `Alt+Tab`, `Win`, `Ctrl+O`/`Ctrl+S`, görev çubuğu/pencere tıklaması) `expected` güvenle güncellenir; `OPEN WINDOWS` bağlamı ile kör `Alt+Tab` sonlanır.
3. **P3 — Doğru Tam Ekran Diff, Akıllı `open_app`, Notepad WinUI & Tek Geçiş UIA (`ScreenCaptureEngine.cs`, `ComputerUseEngine.cs`, `NativeInputEngine.cs`):**
   - 64-bit dHash ekranın hem sol hem sağ yarısını kapsar; `HasChanged` tıklama turlarında önce tüm ekran farkını, ardından 48×48 yerel bölge + seyrek ızgara farkını doğrular.
   - `open_app` ortam değişkenlerini/klasör kısayollarını (`%USERPROFILE%`, `Desktop\...`, `Documents\...`, `Downloads\...`) genişletir, açık uygulamaya anında odaklanır, App Paths ve bilinen kurulum yollarını (`VS Code`, `Telegram`, vb.) çözer.
   - Notepad WinUI `Ctrl+F`/`Ctrl+H` kutuları standart Unicode/clipboard girişine düşer; `click` UIA taraması tek geçişe indirildi.
4. **P4 — Görev İçi Çalışma Belleği (`TASK_SCRATCHPAD`), Akıllı Compaction & Ping-Pong Döngü Kırıcı (`AgentOrchestrator.cs`, `ResponsesClient.cs`):**
   - `progress_note` çalışma belleği ve dosya kilometre taşları compaction sıfırlamasında (12 adım veya 24k token) yeni zincire taşınarak çok adımlı görevlerde amneziyi bitirir.
   - `A → B → A → B` ping-pong döngü kırıcı ve sürekli olmayan görevlerde 35 adım yumuşak kontrol noktası eklendi.
5. **P5 — Genel Güvenli Yerel Dosya & Pano Araçları (`ComputerUseEngine.cs`, `ResponsesClient.cs`, `ActionSafetyPolicy.cs`):**
   - Kullanıcı profili sınırları içinde (`list_directory`, `read_text_file`, `write_text_file`, `read_clipboard`); tehlikeli çalıştırılabilir uzantılar, sistem dizinleri ve gizli anahtar/DPAPI dosyaları kesin engelli.
6. **P6 — Delta-Prompt Token Ekonomisi & Gerçek Terra Kapısı (`AgentOrchestrator.cs`):**
   - Zincirli turlarda zaten gönderilmiş sabit bağlam (sohbet geçmişi, hafıza, yollar, önceki adımlar, değişmeyen UIA) tekrar gönderilmez ve saf yerel dosya adımlarından sonra değişmeyen ekran görüntüsü tekrar eklenmez (~%55–60 daha az yeni input token).
   - Yerel politika/yol/odak uyarıları gereksiz `gpt-6.1-terra` eskalasyonunu tetiklemez.

---

# CB Desktop Agent v1.2.1 — Doğrulama, Medya/WASAPI Dayanıklılığı, Canlı Adım Zinciri & Kompakt Overlay

Tarih: 2026-12-27 | Geliştirici: Cenk Barut  
Durum: **Uygulandı ve Doğrulandı**

1. **Q1 — Doğrulama & Tamamlama Motoru (`AgentOrchestrator.cs`):** OS/UIA'dan kesin `Success=true` dönen deterministik işlemler (`ui_invoke`, `media_state`, `volume_*`, dosya araçları vb.) küçük piksel değişiminde `verificationPending` kilitlemez; öncesinde başarılı adımlar yapılmışken `mark_task_complete` özeti `"Sonuç doğrulanamadı."` ile ezilmez.
2. **Q2 — Çoklu-Oturum Medya & Doğal Hızlı Yol (`ComputerUseEngine.cs`, `LocalFastPathExecutor.cs`):** `media_state(pause)` Windows SMTC üzerindeki aktif `Playing` tüm oturumları tek seferde duraklatır; `"şu arka plandaki çalan müziği keser misin tamamen"` gibi doğal komutlar \$0 yerel hızlı yolda çalışır.
3. **Q3 — WASAPI Ses Dayanıklılığı (`WasapiAudioEngine.cs`):** `Role.Console`/`Multimedia` önceliğiyle Windows Communications ducking/Bluetooth HFP arka plan ses kesilmesi önlendi; cihaz kopması/değişimi sonrası otomatik kurtarma eklendi.
4. **Q4 — Çok Dilli Canlı Adım-Adım Zincir (`AgentOrchestrator.cs`, `OverlayWindow.xaml/.cs`):** `StepProgressUpdated` olayı ile 3 satırlık kompakt zincir (`✓` / `▸`) kullanıcının dilinde \$0 ek çağrıyla gösterilir ve bitince kapanır.
5. **Q5 — Ultra-Kompakt Engellemeyen Overlay (`OverlayWindow.xaml/.cs`, `DarkTechTheme.xaml`):** `52×52` küre, `316px` kart, kart içine tam sığan ikon-öncelikli mikro kontrol çubuğu, tek tık küreye küçült (`—`), `Enter`/`Esc` ile otomatik kapanan metin kutusu ve çoklu monitör/DPI kenetlenmesi.

---

# CB Desktop Agent v1.2.2 — İlerleme-Duyarlı Akış, Türkçe Yönlendirme & Kırpılmış Başlık/Yükleme Düzeltmeleri

Tarih: 2026-12-27 | Geliştirici: Cenk Barut  
Durum: **Uygulandı ve Doğrulandı**

1. **İlerleme-Duyarlı Kontrol Noktası (`AgentOrchestrator.cs`):** Sabit 35 adım kesintisi kaldırıldı; aktif ilerleyen çok sayfalı görevler kesintisiz yürür, duraklama yalnızca ardışık 10 ilerlemesiz adımda (stagnation) veya 90 adım güvenlik tavanında tetiklenir.
2. **Türkçe Fiil Ekleri & Onay Devamlılığı (`AdaptiveModelRouter.cs`, `AgentOrchestrator.cs`):** `tıkla\w*`, `doldur\w*`, `tüm testler\w*`, `dur diyene kadar` doğrudan masaüstü yoluna yönlenir; `"evet başla"` / `"izin veriyorum"` onayları önceki masaüstü isteğini ve `continuousLoop` niyetini devralır.
3. **Kırpılmış Pencere Başlığı Eşleşmesi (`UiAutomationEngine.cs`):** `focus_window` sorgusundaki `…` / `...` kırpmaları ve `[proc]` etiketleri temizlenerek ilk denemede pencere odaklanır.
4. **Hassas Ping-Pong İmzası & Token Tasarrufu (`AgentOrchestrator.cs`, `ComputerUseEngine.cs`):** `type_text` metni ve satır aralığı imzaya eklendi (ardışık PNG/TXT dosya yüklemeleri sahte döngü sayılmaz); `list_directory` 25 en güncel girişle sınırlandırıldı.

---

# CB Desktop Agent v1.2.3 — Dinamik Dayanıklılık, Kesinti Hafızası, HTML5 Drag & Kenar Koruması

Tarih: 2026-12-28 | Geliştirici: Cenk Barut  
Durum: **Uygulandı ve Doğrulandı**

1. **Dinamik Bölüm Tamamlama Disiplini (`AgentOrchestrator.cs`):** Herhangi bir çok maddeli sayfa/form/panelde geçiş butonuna (`Next` / `Save & Next` / `İleri`) basmadan önce tüm bölümün kaydırılarak taranması ve tamamlanabilir tüm maddelerin bitirilmesi kuralı (statik cache'li, \$0 ek maliyet).
2. **Kesinti / Takeover Hafıza Koruması (`AgentOrchestrator.cs`, `MemoryStore.cs`):** Gezilen benzersiz ekranlar ve `progress_note` özetleri Takeover/iptal/döngü/stagnation kesintilerinde `tasks.json`, `summary.md` ve `session.json` içine kaydedilir; takip rapor soruları geçmiş tüm ilerlemeyi hatırlar.
3. **HTML5 & Modern UI Drag-and-Drop Motoru (`NativeInputEngine.cs`):** 8 px `dragstart` başlangıç hareketi + mesafeye göre 10–18 kademeli akıcı adım + hedef üstü 70 ms yerleşim ile web ve masaüstü sürükle-bırak güvenilirliği artırıldı.
4. **Akıllı Koordinat Kenar Koruması (`NativeInputEngine.cs`, `ComputerUseEngine.cs`):** `scroll`/`move`/`drag` sınır dışı koordinatları güvenle clamp edilir; `click` <=16 px kenar yuvarlamalarını tolere ederken absürt koordinatları reddeder.
5. **Sekme Değişimine Dayanıklı `focus_window` (`UiAutomationEngine.cs`):** Bileşik pencere başlık segmentleri (`| ...`) ve uygulama son ekleri (`- Brave`, `- Chrome`, `- Edge`, `- Visual Studio Code` vb.) üzerinden akıllı fallback.
6. **Çalışma Alanı Silme Politikası & Doğru Değişim Logu (`ActionSafetyPolicy.cs`, `ComputerUseEngine.cs`):** `Shift+Delete`, Dosya Gezgini, e-posta, mesajlaşma ve sosyal medya silmeleri %100 katı koruma altında tutulurken, sıradan web/editör çalışma alanlarındaki metin/öğe silme yanlış kapsam engeline takılmaz; `wait_for_screen_change` gerçek değişim kaynağını loglar.

---

# CB Desktop Agent v1.2.4 — Tepkime Süresi ve Gecikme Optimizasyonu (`reasoning = medium` Korunur)

Tarih: 2026-12-28 | Geliştirici: Cenk Barut  
Durum: **Uygulandı ve Doğrulandı**

1. **Çifte Bekleme Kaldırma + Hızlı Erken Uyanma (`ComputerUseEngine.cs`, `AgentOrchestrator.cs`):** `wait` erken uyanma eşiği `900 ms → 350 ms` indirildi (`160 ms` ilk kontrol); `wait`/`wait_for_screen_change` ile biten batch'lerde ekstra `160 ms` uykusu `0 ms` yapıldı ve taze snapshot (<140 ms) yeniden yakalama yapmadan kullanılır; normal tık/klavye beklemesi `95 ms / 45 ms` çekildi.
2. **Batch & Wait Hijyeni (`AgentOrchestrator.cs`):** Aynı ekranda görünen ardışık alanları tek turda batch'leme ve yerel yazma/tıklama/scroll sonrası gereksiz `wait` kullanmama kuralı (statik cache'li, \$0 ek maliyet).
3. **Paralel Algı + Akıllı OCR + Hafif Rutin JPEG (`ScreenCaptureEngine.cs`, `AgentOrchestrator.cs`):** Ekran yakalama ile `OPEN WINDOWS` paralel çalışır; zengin UIA pencerelerinde gereksiz `~140 ms` OCR atlanır (seyrek UIA/Canvas/oyunlarda korunur); rutin turlarda hızlı `Bilinear` + hafif JPEG kullanılır.
4. **HTTP/2 Keep-Alive + Sıkıştırmalı Akış & Hızlı Yönlendirme (`ResponsesClient.cs`, `App.xaml.cs`, `AdaptiveModelRouter.cs`):** `SocketsHttpHandler` ile HTTP/2 çoklu bağlantı, keep-alive ve `gzip`/`brotli` sıkıştırma etkinleştirildi; açık düzenleme/güncelleme/sıralama fiilleri doğrudan `Luna Medium`'a yönlenir.

---

# CB Desktop Agent v1.2.5 — Hafif Olay-Güdümlü Gözcü, Bayat-Plan Koruması, Akıllı UIA & Canlı Test Düzeltmeleri

Tarih: 2026-12-28 | Geliştirici: Cenk Barut  
Durum: **Uygulandı ve Doğrulandı**

1. **Hafif Olay-Güdümlü Gözcü (`ScreenCaptureEngine.cs`):** `Acting`/`Thinking` sırasında 15 FPS boş JPEG/OCR yerine hafif başlık+dHash gözcüsü (`ScreenEpoch`, ~4 FPS) ile arka plan CPU tüketimi %60–80 azaltıldı.
2. **Eylem Öncesi Bayat-Plan Koruması (`ComputerUseEngine.cs`):** Model düşünürken aynı pencerede sayfa/sekme değiştiyse ilk görsel aksiyon öncesi tıklamadan iptal edilip taze ekranla devam edilir (`(1)` → `(2)` okunmamış sayaçları yanlış iptal tetiklemez).
3. **Etkileşim-Öncelikli & Durum-Farkında UIA (`UiAutomationEngine.cs`, `AgentOrchestrator.cs`):** `TabItem` sekmeleri ve `[selected]`/`[checked]`/`[expanded]` durumları öncelikli ve tekilleştirilmiş olarak (36 öğe) modele sunulur.
4. **Asenkron Log I/O + Canlı Sesli Test Düzeltmeleri + Yeni `$0` Hızlı Yollar (`AgentOrchestrator.cs`, `AdaptiveModelRouter.cs`, `ActionSafetyPolicy.cs`, `LocalFastPathExecutor.cs`):** Sınırlı arka plan `diagnostics.log` kuyruğu, negasyon+takip komutu ayrıştırması, salt okuma soru yönlendirmesi (`PathB` + `OK=True`), `<0.45` düşük güvenli STT steering filtresi, sosyal medyada yalnızca boş yanıt kutusu açma ayrımı ve yeni `<20 ms` / `\$0` kısayollar (`Alt+Left/Right`, `F5`, `Ctrl+T`, `Win+Left/Right`).

---

# CB Desktop Agent v1.3.0 — Hibrit Yerel Canlı Göz & Refleks Motoru, Gerçek Tuş Klavyesi & Kısa Görsel Zincir

Tarih: 2026-12-28 | Geliştirici: Cenk Barut  
Durum: **Uygulandı ve Doğrulandı**

1. **Akıllı Gerçek-Tuş Klavye Motoru (`NativeInputEngine.cs`, `ComputerUseEngine.cs`):** ASCII/noktalama karakterleri (`VkKeyScanEx` + gerçek `Shift`) ile sıfır karakter/noktalama kaybı, Türkçe/Unicode `KEYEVENTF_UNICODE` koruması, `type_text(mode='keystrokes')` ve yapıştırma reddedildiğinde otomatik fiziksel tuş fallback'i.
2. **Canlı Olay & Film Şeridi Aracı (`capture_temporal_events` — `ScreenCaptureEngine.cs`, `ResponsesClient.cs`, `AgentOrchestrator.cs`):** ROI-odaklı ~20 FPS yerel izleme (`\$0`), `LockBits` hızlı piksel farkı, numaralı Storyboard görseli + 1:1 kronolojik `click=(x,y)` listesi ve isteğe bağlı `click_first_x/y` tetikleme.
3. **Yerel Görsel Refleks Aracı (`watch_and_click_change` — `ComputerUseEngine.cs`, `ScreenCaptureEngine.cs`):** `mode='fixed'` (renk/durum refleksi ~45–110 ms) ve `mode='centroid'` (önceki tık bölgesini dışlayan yeni hedef/pop-up merkezi ~80–180 ms), aktif pencere & `Takeover` kilidiyle %100 güvenli; Turbo modunda `MouseSpeedMode.Instant`.
4. **Kısa Görsel Zincir (`AgentOrchestrator.cs`):** Sürekli/Turbo döngülerde 5 adımda (normalde 8 adım / 18k token) compaction ile biriken ekran görüntüsü şişmesi (`-350..500 ms`) giderildi.
5. **Türkçe Sohbet/Yorum Ayrımı (`AdaptiveModelRouter.cs`):** 1. tekil geçmiş/gelecek ve övgü cümleleri (`helal olsun`, `açacağım`, `geçemedik`) doğrudan hafif sohbete yönlenir; `başla\w*` açık emirleri doğrudan masaüstü yoluna geçer.
