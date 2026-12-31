import argparse
import datetime
import os

parser = argparse.ArgumentParser(description="Generate CB Desktop Agent localized distribution documentation.")
parser.add_argument("--version", default="2.3.4", help="Target release version (e.g. 2.3.4)")
args = parser.parse_args()
VERSION = args.version
BUILD_DATE = datetime.date.today().isoformat()
BUILD_NUMBER = f"{VERSION}.{BUILD_DATE.replace('-', '')}"

dist_dir = os.path.join("dist", f"CB Desktop Agent v{VERSION}")
os.makedirs(dist_dir, exist_ok=True)

files = {
    "VERSION.txt": f"""CB Desktop Agent
Version: {VERSION}
Build Number: {BUILD_NUMBER}
Build Date: {BUILD_DATE}
Target Platform: Windows 10 (19041+) & Windows 11 x64
Runtime: .NET 10.0 (Self-Contained win-x64)
Developer: Cenk Barut
""",

    "CHANGELOG.txt": """CB Desktop Agent — Changelog
Developed by Cenk Barut

[v2.3.4]
- Güncel ekran ve odak denetimleri, sesli görev kesme, çok kaynaklı araştırma ve dosya teslim kanıtı geliştirildi.
- Sessiz kaldırma kullanıcı verilerini korur.

[v2.3.3] — 2026-12-30
Veri Bütünlüğü, Şeffaf İptal Maliyet Muhasebesi, Güvenli UAC/UIPI Sınıflandırması ve Otomatik Devam, GoalContract & Kanıt Tabanlı Doğrulama, 3D/Pointer-Lock Adaptasyonu ve Responsive Panel:
- Veri Bütünlüğü & steps_json %100 Kurtarma (P0.1): AgentOrchestrator içindeki FormatPersistedStepLine C# aşırı yükleme hatası (1.310/1.310 adımın '… [truncated]' olarak bozulması) tek parametreli açık aşırı yük + açık lambda + kompakt aksiyon imzasıyla kökünden giderildi (derleme zamanı korumalı); geçmiş bozuk kayıtları veri uydurmadan dürüstçe işaretleyen AuditAndRepairCorruptedStepHistory eklendi; FirstResponseMs artık ilk fiziksel aksiyonda da doğru ölçülüyor.
- İptal Edilen API Çağrıları İçin Ayrıştırılmış Maliyet Muhasebesi (P1.3): HTTP gönderildikten sonra iptal edilen /v1/responses çağrıları artık muhafazakâr tahmini maliyetle ayrı sütunda (is_estimated_cancelled=1, /v1/responses#cancelled) kaydedilir, günlük/aylık bütçe kontrolüne dahil edilir, client_request_id ile çift muhasebe engellenir, sonradan doğrulanan çağrılar yerinde mutabakatla güncellenir ve hem Ayarlar bütçe panelinde hem Overlay tooltip'inde Kesinleşmiş / Tahmini İptal / Tahmini Toplam olarak açıkça ayrıştırılır.
- Windows UAC / Secure Desktop vs. Yönetici Uygulaması Ayrımı & Güvenli Otomatik Devam (P0.2): ElevationService artık consent.exe / Secure Desktop / SYSTEM (0x4000) onay pencerelerini standart High-IL yönetici uygulamalarından ayırır; UAC için asla yanlış 'Enable Elevated Execution Mode' önerisi ve ham İngilizce sızıntı üretmez (12 dilde 359 anahtar %100 parite). Manuel Windows onayı sonrası pencere/süreç/yetki yeniden doğrulanır; güvenli koşullar sağlandığında tekrar sormadan otomatik devam edilir (AutoResumeAfterOsApproval varsayılan açık, Ayarlar'dan yönetilebilir), onay/ret/iptal ayrıştırılır ve eski hata durumları yeni erişilebilir pencerelere taşınmaz.
- Niyet Algılama, Eşsesli 'Çevir', Sıfır-Gürültülü Komut Koruması & Adaptif Hafıza (P1.1, P2.1): 'Çevir kamerayı' gibi kamera komutları artık ParallelChat'e kaçmadan 0 ms'de SteerActiveTask'e giderken gerçek dil çevirisi ('Bunu İngilizceye çevir') ParallelChat'te kalır; 'Excel'i boş ver, alternatif bul' masaüstü yürütmeye gider; noise=0,00 net Türkçe/İngilizce komutlar ('Steam'in ekranına döner misin?', 'Tekrardan favori alır mısın?', 'Geri çıkar mısın?') asla IgnoreNoise olarak yutulmaz; 'Hayır, hayır' acil itirazı hatalı eylemi anında keser; aktif talimatlar sabit 5/8 sınırından çıkarılıp öncelik/konu/bütçe tabanlı adaptif hafızaya geçirildi; ParallelChat canlı görev notlarını görür; öfkeli tepkiler game_playbook'a yazılmaz; live-steering geçmişi ana görevleri silmez.
- GoalContract, Adaptif Otonom Devam, Kanıt Tabanlı Doğrulama & Niyet Kilidi (P0.4, P1.4): Dinamik GoalContract çok parçalı teslimatları (format, konum, formül, grafik, kaynak, adet) korur ve takip/yönlendirmede yalnızca değişen maddeyi günceller. Erken Partial engeli sabit sayı yerine ilerleme/engel/risk/maliyet tabanlı adaptif devam kararıyla çalışır (0-ilerleme döngü kesicili). Kanıt kapısı dosya varlığını tek başına yeterli saymaz — boyut, %PDF-/PK başlık bütünlüğü ve ekrandaki/dosyadaki #ERROR!/#REF!/#### kusurlarını doğrular. Lisanssız/salt-okunur uygulamalar erken tespit edilir; arama metni silme isteğinde kütüphane öğesini Gizle/Kaldır aksiyonları engellenir.
- 3D/Pointer-Lock Giriş Adaptasyonu, ACCU Koordinasyonu & Taşmasız Panel (P0.3, P1.2, UI): Çok sinyalli Win32 pointer-lock tespiti, yanlış koordinatlı mutlak click(x,y) reddini (asla sessiz atışa dönüştürmeden), koordinatsız crosshair tıklamasını ve kapalı döngü görsel fare hassasiyet kalibrasyonunu getirir. ACCU gerçek batch süre sapması (_nonHoldBatchBiasRatio), steering-fırtınası bekleme, adaptif leadDelay ve cache-korumalı canlı yönlendirme ile paralelliği ve %99,61 zincirli önbellek isabetini korur. Overlay durum çubuğu Grid yıldız-sütun düzeniyle uzun pencere/sayfa başlıklarında 0 taşma, üç nokta kısaltma ve tam başlık tooltip'i sağlar (12 dil & RTL uyumlu).

[v2.3.2] — 2026-12-30
ACCU × Compaction Senkronizasyonu, Ortam Video Hareketi Ayrımı, Uyumlu Hata/Bellek Hijyeni, Çift Katmanlı Ses ve Tam Maliyet Mutabakatı:
- ACCU × Compaction Yaşam Döngüsü Senkronizasyonu & Doğru Telemetri: Compaction eşiğine ulaşılan geçiş adımında eski zincire bağlı ölü Pre-Think başlatılmaz (`compaction_imminent`), `ResetChainForFreshContext()` uçuş halindeki eski Pre-Think'i iptal edip temizler, `activeChainEffort` tüketilen planla birebir hizalanır (0 `low↔medium` salınımı, 0 mid-chain cache patlaması) ve compaction loglarında sıfırlama öncesi gerçek `lastIn` token sayısı raporlanır. Canlı 8-adımlı zincirde %99,1 kesintisiz prompt cache isabeti ve +1.398 ms net paralel örtüşme ($0 israf) doğrulandı.
- Ortam Video Hareketi vs. Ani Modal Ayrımı (`ScreenStateBus` & `Dynamic Replan`): Mevcut 6,9 KB HALFTONE probuna yalnızca 2 tamsayı (`PriorStableStreak`, `ContinuousMotionStreak`, 0 yeni thread, 0 ek bellek) eklenerek oynayan video/animasyon akışları gerçek ani modal pencerelerden ayrıldı. Gerçek tarayıcı HTML5 yüksek hareketli video (`MotionRatio=0.478`, `ContinuousMotionStreak=10`) E2E testinde 0 yanlış Dynamic Replan ve 0 iptal edilen çağrı doğrulandı; durağan ekranda ani modal (<50 ms) ve pencere/başlık değişimi iptalleri %100 korundu.
- Zararsız Bekleme Zaman Aşımı İzolasyonu & Ölü Pre-Think Önleme: `wait_for_screen_change` zaman aşımı (`IsBenignWaitTimeout=true`) artık hard-error sayılmaz, çalışan sticky cache zincirini kırmaz ve yanlış `[Verification Guard]` bloku üretmez; oyun-dışı `click + wait_for_screen_change` UI geçişlerinde ölü Pre-Think atlanırken satranç ve gerçek zamanlı oyun örtüşmesi tamamen korunur.
- Politika Uyumlu `invalid_prompt` Yönetimi, 12 Dil Yerelleştirme & O(n) HTML/SVG Temizleyici: `invalid_prompt` / `content_filter` reddi asla filtre aşma/tekrar denemesi yapmadan görevi temizce `TaskOutcome.Failed` olarak durdurur, 12 dilde yerelleştirilmiş `msg_policy_prompt_rejected` mesajını gösterir ve `session.json` bellek kirlenmesini tamamen engeller. Doğrusal zamanlı `StripHtmlTagBlocksLinear` 500 KB iç içe/kapanmamış SVG+base64 HTML'i 0,1 ms medyanda temizler (`<svg`/`<path` = 0); `StepsExecuted` kaydı 600 karakterle sınırlanır.
- Çift Katmanlı Ses Kontrolü, Sıfır-Gürültülü Sesli Komutlar & Dürüst Başarı Sınıflandırması: `WasapiAudioEngine.AdjustAppVolume` OS mikseri zaten %100'deyken `[OS_MIXER_AT_MAX]` uyarısı dönerek ajanın video tuvaline tıklamadan oynatıcının kendi ses kaydırıcısını yükseltmesini sağlar (gerçek tarayıcı E2E: %35 → %96, video duraklamadı). `AdaptiveModelRouter` sıfır gürültülü net sesli komutları (`"YouTube'un sesini açar mısın?"`) ve sıralı devam isteklerini (`"Sonra aç."`, `conf=0.29 → SteerActiveTask`) artık `IgnoreNoise` olarak yutmaz. `IsContinuousLoopRequested` geçmiş zamanlı sohbeti (`"bayağı oynadın"`) oyun döngüsü sanmaz; kurtarılabilir web-403 sonrası doğru yanıtlanan sorular `Completed` işaretlenir.
- Adaptif Düşük Maliyetli Sosyal Sohbet, STT → Görev İlişkilendirmesi & 100 Görevlik `tasks.json`: Ekransız kısa nezaket/onay sohbetleri (`"Teşekkürler."`, `"İyi bari."`) ekran görüntüsü ve masaüstü araç şeması göndermeden `low` muhakeme ile yanıtlanır (-%95,7 maliyet: $0,000041 vs $0,000958); tüm ekran soruları tam görüş + tam muhakemeyi korur. Sesli STT çağrıları `CostBudgetTracker.ReassignTaskId` ile doğan `TaskId`'ye bağlanarak `SttCallCount` ve toplam maliyet %100 mutabakatla raporlanır; `tasks.json` kapasitesi 30 → 100 göreve çıkarıldı (SQLite ana kaynak olarak korundu).

[v2.3.1] — 2026-12-30
ACCU Gerçek Kullanım Optimizasyonu, Sabit Zincirli Prompt Cache (%85–%99), Adaptif Maliyet Yönetimi ve Sistemsel Sertleştirme:
- ACCU Asenkron Ön-Düşünme Yeniden Tasarımı: EWMA tabanlı AdaptiveExecutionCalibrator ile gerçek Windows yürütme ve model gecikme kalibrasyonu; navigate_url/open_app/dialog-açan kısayolların eski ekrandan spekülatif plan üretmesi engellenerek öz-çelişki giderildi; kalıcı >%35 devre kesici yerine kayan pencere + kontrollü yeniden etkinleştirme (AdaptivePreThinkTracker) ve bayat planların beklemeden anında iptali eklendi. Gerçek kullanımda +5.514 ms (+6.633 ms canlı A/B dahil) net paralel örtüşme ve $0,000000 atılan spekülatif israf doğrulandı.
- Sabit Zincirli Muhakeme Profili & Prompt Cache Toparlanması: Zincir ortasındaki medium↔low salınımı ve Turbo 5-adım cache yıkımı kaldırıldı (14/16 adım akıllı token-bazlı compaction). Kontrollü OpenAI A/B testinde zincirli cache isabeti %73,82 → %98,97 (+25,15 puan, -%54,8 maliyet); gerçek masaüstü görevlerinde ortalama ~%85,4+ toplam cache isabeti sağlandı.
- ScreenStateBus & Dinamik Yeniden Planlama Düzeltmesi: Kendi CBDesktopAgent katmanından odak çıkışı ve başlangıç/başlık-öneki tiklerinde üretilen sahte MotionRatio=1.0 hatası giderildi; 1. adım gereksiz iptalleri sıfırlandı ve Lichess satrançta tur-ortası iptaller 8 → 1 (-%87,5) düştü.
- Veri Bütünlüğü, Dürüst Sonuç & Oyun/Refleks İyileştirmeleri: E-tablo hücre adresi ezme koruması (ShouldBlockSpreadsheetCellAddressOverwrite), Google Sheets 20 satır + formül + TRY + grafik + XLSX akışında tek görevde -%56 süre / -%60,4 maliyet ve 0 veri bozulması; Visual Memory akıllı tetik-sonrası temporal algılama, Aim Trainer sonuç-paneli durdurucu (0 Dashboard taşması), 2048 odak kurtarma, Türkçe yumuşama/kısıtlı-komut/0 ms yönlendirme ve %100 usage_budget.db ↔ tasks.json mutabakatı eklendi.

[v2.3.0] — 2026-12-30
ACCU Gerçek Zamanlı Motor, Genel Amaçlı Adaptif Asenkron Ön-Düşünme, Sıfır-Donma Çekirdeği, Zero-Trust Güvenlik ve Donanım Ekran Yakalama (Faz 1–6):
- ACCU 4-Katmanlı Adaptif Motor & Genel Amaçlı Asenkron Ön-Düşünme: AdaptivePreThinkPolicy 7 faktörlü fayda modeliyle (kalan süre, bağımlılık, ekran kararlılığı, bayat iptal israf freni >%35, maliyet/kazanç, güvenlik/yan etki ve geçmiş başarı) yalnızca oyunlarda değil tarayıcı, belge, tablo, dosya ve masaüstü iş akışlarında da güvenli asenkron ön-planlamayı dinamik etkinleştirir; 6 noktalı bayat-plan koruyucusu (TaskId, ExecutionEpoch, ScreenEpoch, pencere, takeover, steering), tek-yazıcı fiziksel giriş sahipliği (_desktopActionGate), <50 ms Dinamik Yeniden Planlama (ScreenStateBus) ve ExpectedEffect koşullu adım doğrulamasıyla doğrulanmamış hiçbir aksiyon uygulanmaz.
- Sıfır-Donma Çekirdeği & Zero-Trust Güvenlik (P0): UiAutomationEngine kalıcı 3-işçili sınırlı MTA havuzu + taşma/açlık fail-fast (<1 ms) + 12/12 metotta sınırlı 15 sn HWND bekleme koruması ve UI iş parçacığı için TryFocusFastNoBlock; ResponsesClient adaptif 25 sn/45 sn SSE satır izleyici + byte-özdeş statik araç şeması (canlı OpenAI normal<->turbo geçişinde %99,96 prompt cache koruması); DecisionsClient tek paylaşımlı 2500 ms bütçe; TranscribeClient 400/404 oturum önbelleği + Retry-After + gizli bilgi maskeleme; IDE terminali yıkıcı komut onayı, genişletilmiş LOLBin ve uzantısız hassas dosya (.ssh/id_rsa vb.) engeli, .gemini/.claude/.cursor/.vscode/.pypirc/ConsoleHost_history blokajı, OpenAiBaseUrl api.openai.com izin listesi, MemoryStore UNTRUSTED_STORED_MEMORY prompt-injection yalıtımı, ElevationService Medium-IL & SeImpersonatePrivilege sertleştirmesi.
- ScreenStateBus, LockBits Doğrudan OCR, WGC 3. Katman & Sıfır Handle Sızıntısı (P1): Kilitsiz ScreenStateBus (boşta 2 Hz / aktif ~12 Hz / yüksek ~26 Hz, 6,9 KB HALFTONE prob ortalama 33,3 ms); PNG gidiş-dönüşsüz LockBits -> SoftwareBitmap doğrudan OCR (208 ms -> 149,5 ms, -%28); 3. katman WinRT Windows.Graphics.Capture (WgcFrameCapture, 350 ms zaman aşımı, WARP yedeği); 120 döngülük yoğun yakalama/OCR stres testinde gdiDelta=0, userDelta=0, uiaThreadsCreated=0; wait/wait_for_screen_change/ani modal izlemede 0 tam JPEG kodlaması; 5 MB/2 arşiv diagnostics.log döndürme; SQLite synchronous=NORMAL + indeks + 90 gün/500 satır saklama; 0 ms / $0 Çıktı Kalite Kapısı (EvaluateFinalOutputQuality) ve piksel-bağımsız semantik app_skill hafızası.
- Ses, Çift-VAD Kilidi Düzeltmesi & RealtimeClient Dayanıklılığı (P1.5): WasapiAudioEngine'de kilit içi atomik _micDesiredRunning/_micDesiredEpoch (100 döngülük Stop<->Kurtarma gizlilik yarışında 0 sızıntı), tüm olay çağrıları kilit dışında, 48->24 kHz boxcar anti-aliasing yeniden örnekleyici, Realtime sessizlik kuyruğu 600 ms (>500 ms server_vad tavanı — Çift-VAD kilidi giderildi), AdaptiveVoiceDetector yankı eşiği 0.48, RealtimeClient güvenli çift-Dispose + 2 MB çerçeve tavanı + 15 sn keep-alive.
- Bağımsız Doğrulama: 443/443 otomatik birim + yerel Windows entegrasyon + stres testi (0 hata, 0 uyarı) ve canlı OpenAI API A/B doğrulaması (18 Luna + 1 Transcribe çağrısı, toplam $0,004113, %89,06 genel önbellek isabeti, %99,96 normal<->turbo önbellek koruması, canlı genel amaçlı asenkron ön-düşünme tüketimi ve Red-Team prompt injection reddi).

[v2.2.0] — 2026-12-29
Sistem Sertleştirme, Handle Tabanlı NTFS Güvenliği, Adaptif 64×36 HALFTONE Ekran Probu, UIA/Refleks Optimizasyonu ve 350 Anahtarlı 12-Dil Tam Eşitlik:
- Handle Tabanlı NTFS Dosya Güvenliği & Hard-Link / Junction Koruması: Dosya/klasör okuma, yazma, kopyalama ve çalıştırma doğrulamaları Win32 CreateFileW(FILE_FLAG_OPEN_REPARSE_POINT) + GetFileInformationByHandle (nNumberOfLinks > 1 hard-link, dizin ve symlink/junction engeli) + GetFinalPathNameByHandleW ile tek tutamaç üzerinden doğrulanır; OneDrive cloud placeholder ve WindowsApps AppExecLink izinli reparse etiketleriyle korunur, Başlat Menüsü .lnk hedefleri gizli argümanlara karşı IShellLinkW ile doğrulanır ve ActionSafetyPolicy regex'leri 1 sn zaman aşımı + güvenli sarmalayıcıyla korunur.
- UIPI / Bütünlük Düzeyi, Standart Oturuma Dönüş & Karma DPI: ElevationService hedef sürecin TokenIntegrityLevel RID + TokenUIAccess değerlerini karşılaştırır, AppContainer/UWP ile High/SYSTEM-IL ayrımını yapar ve Standart Kullanıcıya Dön işlemi gerçek Win32 DuplicateTokenEx + CreateProcessWithTokenW ile Medium Integrity oturumu başlatır. Tarayıcı sekme/araç çubuğu/görev çubuğu koruma bantları ve UIA sekme şeridi kontrolleri 1.0x–3.0x DPI ölçeğine ve negatif çoklu monitör koordinatlarına uyumludur.
- Adaptif 64×36 HALFTONE RGB Ekran Probu, Derin Hızlı UIA & Tek-Geçişli Refleks: Arka plan izleme probu tam 4K bitmap (25 MB/tick) yerine 6,9 KB'lık 64×36 alan-ortalamalı HALFTONE RGB yüzeye geçirilerek küçük butonları, Windows bildirimlerini ve eşit parlaklıktaki saf renk geçişlerini (kırmızı->yeşil) %100 yakalar (yanıp sönen imleçte %0 yanlış tetikleme, -%35,8 daha hızlı). UiAutomationEngine CacheRequest + seviye bazlı FindAll(TreeScope.Children) BFS (derinlik 10/14, IsHungAppWindow, tarayıcı Document budaması) ile 2 kat daha fazla arayüz öğesini %18–24 daha düşük gecikmeyle okur. Tek-geçişli AnalyzeDominantDiffClusterTiered refleks yedek taramasını 2,6x hızlandırır (%100 hedef doğruluğu, %0 yanlış tetikleme).
- Pano-Bağımsız Hızlı Yazma, Ses Dayanıklılığı, API Kurtarma & 12-Dil Tam Eşitlik (350 Anahtar): NativeInputEngine otomatik pano kullanmadan adaptif SendInput toplu gönderimi (flushThreshold=48/96 + 3 ms hassas aralık), satır içi Enter/Tab, CapsLock telafisi ve MapVirtualKeyEx ile uzun metinlerde hızlandı; WASAPI gerçek üstel kopma kurtarması (1s->2s->4s->8s) ve hedef odaklı IMMNotificationClient izleyici eklendi; Realtime FIFO/hata kurtarma, ResponsesClient response.failed zincir kurtarma, TranscribeClient 429/5xx tekrar + model-duyarlı maliyet, compaction RECENT_READ_DATA_EXCERPTS ve 12 dilde 350 anahtarlık tam arayüz yerelleştirmesi (387/387 test, 0 uyarı) tamamlandı.

[v2.1.0] — 2026-12-29
Gerçek 12-Dil Dinamik Akış (Sıfır Türkçe Sızıntı), Uygulama Bazlı WASAPI Ses & Refleks/Araştırma Hassasiyeti (L1–L3 + D1–D9):
- Dinamik Tur Dili Kilidi & 12 Dilde 259 Anahtarlı Tam Yerelleştirme (L1–L3): Arayüz Türkçe olsa bile İngilizce, Almanca, Japonca, Arapça vb. konuşulduğunda (<0.1 ms / $0 DetectLanguageFromUtterance) yanıtlar, canlı adım zinciri (FormatLiveStepLabel), hızlı yol bildirimleri, progress_note ve özetler %100 o turun dilinde üretilir (TURN_LANGUAGE_LOCK); 12 dil dosyasının tamamı 109 -> 259 anahtara çıkarılıp SettingsWindow'un tüm iç kontrolleri ve SetupWizard adım başlıkları eksiksiz yerelleştirildi; Decisions API tamamen dil-nötr yapıldı.
- Uygulama Bazlı WASAPI Ses Kontrolü & YouTube Video Tıklama Kaldırma (D1): 'Arka plandaki YouTube'un sesini kıs', 'YouTube sesini fullle', 'Mute Spotify' gibi komutlar artık pencere değiştirmeden ve videoyu duraklatmadan doğrudan Windows WASAPI ISimpleAudioVolume üzerinden <20 ms / $0 sürede çalışır; hatalı YouTube video ortasına tıklama kuralı kaldırıldı.
- Refleks & Görsel Hassasiyet Düzeltmeleri (D2, D3, D4, D8): Aim Trainer watch_and_click_change motoruna +8 hedef tamamlama tamponu (maks 45) ve 24 ms oturma eklendi; Reaction Time'da 0 ms anlık yeşil ekran koruması ve tek-deneme disiplini getirildi; tarayıcı yazma testlerinde (m5bilisim, 10FastFingers) pasif wait_for_screen_change tavanı 2.500 ms ile sınırlanıp yalnızca ekranda görünen satırları yazma kuralı eklendi (Satranç 15 sn / yerel oyun 10 sn korundu); Visual Memory çoklu parlama kareleri için ExtractDistinctDiffClusters (16x16 BFS, 9 eşzamanlı hedef) eklendi.
- Derin Web Araştırması & 81-Şehir/Menü Temizleyici (D5): fetch_web_page HTML ayıklayıcı <select>/<option> açılır listelerini ve tekrar eden menü gürültüsünü temizler, ana sayfalardan gerçek haber detay linklerini (TOP_ARTICLE_URLS) çıkarır ve tarayıcıyı google.com'da bırakmak yerine gerçek kaynak siteyi görünür açıp derin okuma yapar.
- Konuşma Sınırı, Görev İçi Hassasiyet & Laptop Hoparlör Yankı Zırhı (D6, D7, D9): Yönlü fiilli cümlelerde ('onlara bak bakayım aşağı doğru') yanlış yarım-cümle yutması düzeltildi; 'Steam aç', 'Tam en aşağı in', 'Aşağı kaydır, aşağı', 'durduyaka' ve 'Tam vazgeçtim, durur musun?' için <1 ms / $0 hızlı yol/durdurma eklendi; 'ikinci defa yap demedim' itirazı 0 ms'de durdurur, 'niye duruyorsun?' dürtmesi doğal 'Hemen devam ediyorum' ile beklemeyi keser; boşta yüksek sesli video izlerken hoparlör yankı tavanı 0.055 (görev sırasında 0.030, kulaklıkta ~0) ve çok düşük güvenli 1-2 kelimelik hoparlör sızıntısı filtresi eklendi.

[v2.0.1] — 2026-12-29
12 Dil Tam Eşitlik, Sesli Onay Kilitlenme Düzeltmesi, Bağlantı/Cihaz Dayanıklılığı & Sessiz Komut Kısayolu (P1–P5):
- Sesli Aksiyon Onayı Kilitlenme Düzeltmesi & 30 sn Otomatik Zaman Aşımı (P1): ActionSafetyPolicy onay kartı beklerken sesli/yazılı 'Evet / Onayla / Ja / Oui / Sí / Да / نعم / 确认 / はい' demek artık görevi iptal etmek yerine onaylayıp harici pencere odağını geri yükleyerek aksiyonu sürdürür; 'Hayır / Nein / いいえ' temizce reddeder; kendini kapatma ve PC güç onay kartları 30 sn sonra otomatik kapanıp temizlenir.
- 12 Dilde Sıfır Türkçe Sızıntı & Tam Yerelleştirme (P2): 12 dil dosyasının tamamı (TR, EN, DE, FR, ES, IT, PT, RU, HY, AR [RTL], ZH, JA) 64 -> 109 anahtara çıkarıldı; çalışma zamanı mesajları, ağ hataları, güvenlik onay açıklamaları, 12 Ayarlar sekmesi, Geçmiş penceresi (RTL dahil), overlay sağ-tık menüsü, tüm araç ipuçları ve dinamik sürüm rozetleri %100 yerelleştirildi; bilinmeyen dil kodları temiz İngilizceye düşer; auto STT modunda Türkçe önyargılı ipucu kaldırıldı; Çince/Japonca boşluksuz cümleler için anlamsal kelime sayacı ve CJK bigram/LIKE hafıza araması eklendi; 12 dilde <1 ms Dur/Kapan/PC Güç/Takeover/Oyun ve <10 ms $0 yerel hızlı yollar (+ Brave/Firefox desteği) eklendi.
- Ses/Pano/Bağlantı & Görev Dayanıklılığı (P3–P4): Ayarlar'dan canlı mikrofon değişimi (forceRestart), USB/Bluetooth mikrofon kopmasında varsayılan aktif cihaza düşme + üstel kurtarma (1s→2s→4s→8s) ve gerçek donanım durumunu gösteren 'STT ✓ / STT ⚠' rozeti eklendi; görev ortası SSE akış kesintisinde/bayat zincirde hedef ve TASK_SCRATCHPAD korunarak 2 kez otomatik kurtarma (CONNECTION_RECOVERED) eklendi; virgüllü negasyon+takip ('Hayır bunu açma, YouTube'u aç.', 'Silme, kopyala.') ve görev bitimi sonrası sarkan kısa koçluk parçacığı ('daha hızlı', 'sola') filtresi eklendi; yoğun Chromium/Electron uygulamaları için Ctrl+V pano oturma süresi 65 ms -> 150 ms iyileştirildi.
- Sessiz Kullanıcı Kısayolu & Temiz Yönetici/Standart Geçişi (P5): Windows genelinde Takeover tetiklemeden yazılı komut kutusunu açıp odaklayan 'Ctrl + Alt + Space' kısayolu eklendi; Yönetici <-> Standart geçişinde '--standard-session' tek-örnek handoff ve tam kaynak temizliği (ShutdownCleanlyAsync) sağlandı.

[v2.0.0] — 2026-12-29
Sıfır Tekrar-Tıklama & Kök Güvenilirlik Güncellemesi (M1–M7):
- Güvenli Kendi Kapanma & Onaylı PC Güç Akışı (M1): Devrik Türkçe ('Of, kapat kendini.', 'Kapat kendini diyorum') dahil tüm kendi kapanma ifadeleri %100 tanınır ve asla açık tarayıcı/uygulama kapatmaz; 'bilgisayarı/bilgisiyarı kapat' ve 'yeniden başlat' komutları kör Win+R/Win+X/Ctrl+Alt+Del yerine 2 adımlı açık onay kartıyla çalışır.
- 1px Karanlık-Mod İkon Doğrulama, Çift-Toggle Kalkanı & Tarayıcı/Görev Çubuğu Koruması (M2): HasChanged tıklanan 48x48 piksel bölgede 1px hassasiyetle karanlık mod ikon geçişlerini (Sesli Oku, Kopyala, Sessiz, Oynat/Durdur) yakalar; koordinat bazlı çift-toggle kalkanı TargetName değişse bile aynı düğmeye körü körüne tekrar basmayı engeller (sayfa değişiminde otomatik sıfırlanır); görev dışı tarayıcı Uzantılar/Ayarlar araç çubuğu ve ekran altı Windows Görev Çubuğu tıklamaları bloklanır; ChatGPT/web sohbetlerde tek adımda Kopyala ikonu ve Sesli Oku vs. Sesli Mod ayrımı zorunlu kılındı.
- Görev İçi Sitem Durdurma, Zıt Yön Değişimi & '<oyun>dan çık' Ayırıcısı (M3): Görev ortasında 'Ya niye bir daha basıyorsun?' / 'Yanlış bastın' gibi itirazlar artık 'Anlaşıldı, hemen uyguluyorum' diye yankılanıp tıklamaya devam etmez — hatalı döngüyü 0 ms'de durdurup doğal yanıt verir; 'Şimdi en aşağı iner misin?' gibi zıt yön emirleri ve 'bratatodan çık / minecrafttan çık' komutları eski görevi temiz iptal edip ReplaceNewTask olarak çalışır; 'Neyi gecikmeli yapıyorsun?' soruları 0 ms ParallelChat olur; çelişkili direktifler üst üste yığılmaz.
- Sıfır-Hata Odaklı LocalFastPath & Konuşma Sınırı Düzeltmesi (M4): Yerel hızlı yol kaydırma/kısayol öncesi odak oturmasını (120 ms'ye kadar) bekler ve odak yarışında otomatik kurtarma/devir yaparak ham 'Foreground target changed' hatasını bitirir; 'Şimdi en aşağı iner misin?', 'En üste çıkar mısın?', 'Biraz yukarı kaydır kanka' $0 yerel hızlı yolda SPA-uyumlu çalışır; IsIncomplete artık 'kanka/abi/bak' ile biten tam komutları yutmaz.
- Zehirli game_playbook Temizliği, Yerinde SQLite Güncelleme & FTS İzolasyonu (M5): Başlatıcılar (Steam/Epic), tarayıcı dışı-oyun sekmeleri (ChatGPT/ders/haber), çıkış/şikâyet cümleleri ve ham piksel koordinatları asla oyun hafızasına yazılmaz; kayıtlar artık sonsuz kopya satır üretmeden yerinde güncellenir, başlangıçta eski zehirli kayıtlar (bratatodan çık, Steam vb.) otomatik temizlenir ve game_playbook genel sohbet FTS aramasına sızmaz.
- Sessiz COM HRESULT Kurtarma, Dostça Ağ Hataları & 3D/2D Oyun Hassasiyeti (M6–M7): UIA COM HRESULT hataları sessizce koordinat tıklamasına düşer; ham DNS/soket hataları anlaşılır Türkçe/İngilizce mesajlara çevrilir; oyun/uygulama içi menü-envanter kapatma izni ana pencere kapatma güvenliğini zayıflatmadan açıldı; hold_keys/hotkey çift tuşları (S+S -> S) tekilleştirilir; 3D kamera oyunlarında (Minecraft vb.) ani modal eşiği %56 yapılarak yürürken sahte kesilmeler giderildi (2D oyunlarda %35 korundu) ve 'yona' gibi yazım sürçmeleri tanınır.

[v1.9.1] — 2026-12-29
Evrensel Dinamik Oyun Taktiği, Aksiyon<->Karar Oto-Vitesi, 2 sn Menü Bekleme Tavanı, Ani Modal Kesicisi ve 4-Kategorili Otomatik Oyun Öğrenme Belleği:
- Evrensel Dinamik Taktik & Aksiyon<->Karar Oto-Vitesi: Tüm oyunlarda robotik/sabit döngü yasağı (konum, düşman yoğunluğu, kaynak/can, kazanma hedefi ve kullanıcı talimatlarına göre dinamik hamle); ekran akarken hızlı 'low' vitesi + her 3 turda 1 'medium' taktik yenileme; Level-Up/Perk/Mağaza/Menü gibi durağan karar anlarında otomatik 'medium' vitesiyle en mantıklı seçim.
- Ani Modal / Game Over Kesicisi (<50 ms) & 2 sn Menü Bekleme Tavanı: Uzun hold_keys/makro akarken ekran aniden >=%35 değişirse (Level-Up/Perk/Game Over) kalan hareketler anında kesilir; sıra-tabanlı rakip bekleme hariç tıklama sonrası wait_for_screen_change 2000 ms ile sınırlanarak çalışmayan menü tıklamalarındaki 10 sn donma bitirildi.
- Otomatik 4-Kategorili game_playbook Öğrenme Belleği (Arka Planda 0 ms / $0): Her oyun için [KULLANICI], [KONTROL], [TAKTİK] (maç sonu dersleri dahil) ve [KAÇIN] kategorilerinde en fazla 3 madde / toplam <=680 karakter sınırı ile arka planda asenkron SQLite kaydı ve sonraki açılışta 1. turda otomatik yükleme.

[v1.9.0] — 2026-12-29
Sıfır Fare Takılması, Anlık Kalıcı Canlı Koçluk, Oyun-Bağımsız Adaptif Oyun Motoru, Tek-Satır Canlı Sohbet Akışı ve Akıcı Sesli Komut Güncellemesi:
- Sıfır Fare Donması & Takılması Motoru (U1): WH_MOUSE_LL kancasından Windows genelinde fare donduran WindowFromPoint() çağrısı tamamen kaldırılıp ~10 ns kilitsiz overlay dikdörtgen kontrolüne geçildi; hassas olmayan oyun/canvas tıklamalarında 80-600 ms COM RPC donması yapan senkron ControlAt() atlanır (Gmail/WhatsApp/ödeme/Gezgin/Ayarlar %100 sıkı korunur); MoveMouseAsync Windows 15.6 ms timer sıçraması yerine pürüzsüz Stopwatch mikro-adımına geçirildi.
- Kalıcı Canlı Koçluk Belleği (ACTIVE_USER_DIRECTIVES) & Anlık Bulut Kesme (U2): Görev sırasında verilen son 5 kullanıcı taktiği asla silinmez ve Compaction sonrası bile her turun en üstünde sabitlenir; yeni yönlendirme geldiğinde devam eden bayat bulut düşünmesi (_turnCts) anında iptal edilip taze ekranla 0 tur kaybıyla uygulanır; açık oyun koçlukları Decisions API'ye uğramadan 0 ms'de işlenir ve doğal Türkçe onay verir.
- Oyun-Bağımsız Adaptif Oyun Öğrenme Motoru & Canlı Tek-Satır Sohbet Akışı (U3 & U6): İsim listesine bağlı olmadan ekran hareket fiziğinden gerçek zamanlı (Steam, PC veya tarayıcı WebGL/Canvas — TerraFront, AoE, Vampire Survivors, Minecraft vb.) oyunları otomatik algılar; çoklu makro tıklamalar (3-6 hamle/tur) + Overlapped Pre-Think boru hattını tarayıcı oyunlarına da açar; sıfır boşa keşif turuyla ilk turda oynarken SQLite game_playbook hafızasına çalışan kontrolleri ve kullanıcı taktiklerini kaydeder ($0); sohbet kutusunda yaptığı adımları '✓ ... · ▸ ...' şeklinde tek satırda yan yana canlı gösterir ($0 ek maliyet).
- Animasyon-Stabilitesi Farkında wait_for_screen_change & Akıcı Sesli Komut (U4 & U5): Aynı turda hamle sonrası wait_for_screen_change kendi taş animasyonu bitip ekran 220 ms durulunca (maks 680 ms) taze referans alır (satrançta 420 ms kendi animasyonunda sahte uyanma ve boşa +2.8 sn ikinci tur biter); görev çalışırken VAD sessizlik bitişi 360 ms'ye hızlandırıldı, oyun sesinde echo-gate tavanı 0.030'a yumuşatıldı ve Türkçe yarım-cümle birleştirici genişletildi.

[v1.8.2] — 2026-12-28
Hızlı Strateji / Satranç Temposu & Tek-Turda Hamle+Bekleme Motoru:
- Hızlı Strateji Muhakemesi (Medium): Satranç ve sıra-tabanlı tahta/mantık oyunlarında 10-21 sn bekleme yapan reasoning='high' yerine keskin detail='high' görüş + 10-adım hafıza + 4 maddelik blunder kontrolü korunarak hızlı gpt-6-luna (reasoning='medium', ~3-4 sn/hamle) profiline geçildi (asla 'low'a düşmez, $0 Terra).
- Akıllı Tek-Turda Hamle + Rakip Bekleme (wait_for_screen_change): Aynı turda [click(kaynak), click(hedef), wait_for_screen_change] birlikte gönderildiğinde wait_for_screen_change kendi hamlemizden sonra taze post-hamle referans karesi alıp doğrudan rakibin hamlesinde uyanır — her hamle arasındaki boşa +3 sn bekleme bulut turu tamamen kalktı (hamle süresi 14-24 sn -> ~3.5-4.5 sn).

[v1.8.1] — 2026-12-28
Sıfır-Terra Strateji F/P Güncellemesi:
- Tüm strateji, tahta ve mantık oyunlarında (satranç, dama, go, sudoku, mayın tarlası vb.) otomatik gpt-6.1-terra yükseltmesi kapatıldı ($0 Terra maliyeti).
- Strateji ve tahta oyunlarının tamamı keskin detail='high' görüş, 10 adımlık hafıza zinciri, 100px koordinat cetvelli crop ve 4 maddelik blunder/sıra disipliniyle birlikte istisnasız ekonomik gpt-6-luna (reasoning='high', ~$0.03-0.05/maç) üzerinde çalışır; Terra yalnızca gerçek masaüstü/arayüz engellerinde geçici olarak devreye girer.

[v1.8.0] — 2026-12-28
Evrensel Strateji/Tahta Oyun Motoru, Koordinat Cetvelli Yakınlaştırma, Sıfır Sahte Takeover, Sıra-Farkında Stale Guard ve Akıllı Web Araştırma Önbelleği:
- Evrensel Strateji / Tahta / Mantık Motoru & Koordinat Cetveli (T1): Satranç (Lichess, Chess.com), dama, go, sudoku, mayın tarlası ve mantık/tahta oyunlarında otomatik detail='high' keskin görüş, 5 yerine 10 adımlık uzun stratejik zincir, varsayılan gpt-6-luna (reasoning='high', ~$0.03-0.05/maç) taktik muhakemesi ve 'gerçek rakip / kazan / yen' gibi rekabetçi komutlarda (veya tekrarlı hatada) bütçe dahilinde gpt-6.1-terra (medium) maç içi kilidi eklendi. request_regional_zoom(show_grid=true) ile yalnızca bellek içi kırpma görseline 100px koordinat cetveli çizilerek +-2px tıklama isabeti sağlandı; 4 maddelik tehdit/blunder kontrolü ve renk/sıra disiplini eklendi.
- Sıra-Durumu Farkında Stale Guard & 24px Hassas Tekrar Koruması (T2): 'Rakip bekleniyor' <-> 'Sıra sizde' / 'Your turn' <-> 'Waiting for opponent' sekme başlığı değişimleri aynı oyun içinde sahte iptal üretmezken bekleme anında uyanır; tekrarlı aksiyon imzası 24px yuvarlama kovasıyla 2-5px sapmalı yasa dışı hamle döngülerini anında yakalar.
- Sıfır Sahte Takeover & Anlık $0 Kontrol Devri (T3): UserTakeoverMonitor artık CB Desktop Agent'ın kendi overlay/metin kutusuna yazı yazarken veya tıklarken sahte Takeover tetiklemez; laptop touchpad ufak temasları için fare hareket eşiği 18px -> 36px yükseltildi (tıklama ve harici klavye hâlâ anında durdurur). 'bana sal', 'sal bana', 'bırak bana', 'ben oynayayım', 'kontrolü bana ver' ifadeleri <1 ms / $0 ile anında kontrolü devreder; 'satranç açar mısın' ve 'lichess aç' <5 ms / $0 hızlı yola eklendi.
- Akıllı Web Araştırma & Temiz Oyun Kapatma (T4-T5): fetch_web_page arama motoru URL'lerini (google.com/search vb.) boşa indirmeden navigate_url'ye yönlendirir ve oturumda HTTP 401/403/429 dönen siteleri (Reuters, AP vb.) 15 dk önbelleğe alarak tekrarlı 401/403 israfını keser; çok sekmeli doğrulama araştırmalarında ('güncel mi?') sekme geçişi engellenmez; close_window tam ekran oyunların (Unity/SDL/DirectX) kapanma süresini 1100ms'ye kadar bekleyerek sahte hata üretmez.

[v1.7.1] — 2026-12-28
Adaptif Bağlam Penceresi, Uzun Belge/Rapor Hafızası ve Sayfalamalı Derin Web Okuma Güncellemesi:
- Adaptif Konuşma Bağlamı (ComputeAdaptiveConversationBudget): Normal/hızlı görevlerde 12 tur / 6.500 karakter (önceki 6 tur / 2.600 karakter), uzun rapor, belge, inceleme, araştırma veya geçmişi hatırlatma komutlarında otomatik 16 tur / 16.000 karakter bağlam aktarılır; yalnızca metin genişlediği için prompt cache ve ~1-2 kuruşluk maliyet/hız profili korunur.
- Zengin Oturum, Hafıza ve TASK_SCRATCHPAD Kapasitesi: session.json tur saklama 1.400 -> 3.500 karakter, son uzun asistan raporu/taslağı 2.400 -> 8.000 karakter, kompakt SQLite FTS5 hafıza özeti 950 -> 2.500 karakter (8-14 isabet), TASK_SCRATCHPAD notları 8x420 -> 20x700 karakter (14.000 karakter görev içi hafıza) ve uzun belge/araştırma compaction eşiği 8 adım/18k token -> 10 adım/24k token seviyesine yükseltildi (gerçek zamanlı oyun/turbo modda 5 adım hızlı zincir korundu).
- Sayfalamalı Web Okuma & Uzun Belge/Pano Kapasitesi: fetch_web_page tek seferde 5.500 -> 12.000 karakter (768 KB indirme tavanı) okur ve yeni offset parametresiyle çok uzun makaleleri/dokümanları devamından kayıpsız sayfalar; read_text_file 140/250 satır & 8.000 karakter -> 220/400 satır & 14.000 karakter (4 MB dosya tavanı); read_clipboard 6.000 -> 12.000 karaktere yükseltildi.

[v1.7.0] — 2026-12-28
Derli Toplu Nihai Rapor Kalkanı, Derin Web Okuyucu (fetch_web_page), Gerçek Zamanlı Oyun & 3D Donanım Girdi Motoru ve Dayanıklılık Güncellemesi:
- Derli Toplu Nihai Rapor & Zengin Bağlam Hafızası (S1): mark_task_complete artık araştırma/haber/fiyat/inceleme görevlerinde 'tarandı ve toplandı / kontrol edildi' gibi içi boş 1 satırlık özet veremez (EMPTY_SUMMARY_GUARD otomatik geri çevirip tüm doğrulanmış bulguları, rakamları, tarihleri ve kaynak adlarını madde madde sunmayı zorlar); session.json oturum kaydı 1400 karaktere ve bağlam penceresi 2600 karaktere çıkarılarak görev bulgularının sonraki turlarda unutulması kalıcı olarak giderildi.
- Derin & Hızlı Web Araştırma Motoru (S2 — fetch_web_page): Yeni salt-okuma fetch_web_page(url) aracı herkese açık http/https sayfalarının HTML/script/reklam/çerez katmanlarını soyup temiz makale/tablo metnini ~300-500 ms ve $0 görsel token ile okur (DNS + IP seviyesi SSRF koruması ve UNTRUSTED_WEB_PAGE_DATA prompt-injection yalıtımıyla güvenli); 'kripto piyasasında ne var ne yok' gibi canlı bilgi soruları artık araçsız chat_only tuzağına düşmez; Google AI Overview ile yetinmeyip en az 2 birincil kaynağı derinlemesine okuma kuralı eklendi.
- Gerçek Zamanlı PC Oyunu & 3D Uygulama Motoru (S3 — hold_keys, mouse_delta, mouse_hold + Çakışmalı Ön-Düşünme): 20 ms robotik tuş tıklaması yerine gerçek donanım scancode ile çoklu tuş basılı tutma (hold_keys: W+D çapraz kaçış, Ctrl+W+Space koş-zıpla), 3D/FPS/Minecraft kamera döndürme (mouse_delta göreli fare hareketi) ve blok kırma/saldırı için mouse_hold eklendi; tam ekran oyunlarda F11 serbest bırakıldı; uzun oyun hareketi sürerken sıradaki kareyi paralel ön-analize gönderen güvenli Overlapped Pre-Think boru hattıyla turlar arası donma boşluğu ~3,2 sn'den ~0,5-0,8 sn bandına indirildi ($0 ek çağrı, Takeover/'dur' anında <35 ms tam iptal).
- 5 Gizli Sistem Hatasının Kapatılması (S4): Decisions API'ye 2,5 sn kesin zaman aşımı eklendi (14,6 sn donma bitti); kullanıcının bizzat yazdığı mid-task komutlar (InputOrigin.Text) asla IgnoreNoise diye düşürülmez; Steam (Registry + Program Files x86), Epic, Minecraft, Firefox, VLC ve genel Windows Başlat Menüsü .lnk uygulama çözümleyici eklendi; tırnaklı/birimli JSON tam sayıları ('750ms', '180') hatasız ayrıştırılır; pencere kapatma sonrası odak geçişi temizlendi.

[v1.6.0] — 2026-12-28
Nihai Mimari Olgunluk: Seçenek A Hibrit Yönlendirme (Boşta 0 ms Decisions), Dinamik Başlık Normalizasyonu, Kesintisiz rapid_click, Sabit Koordinat Uzayı ve Akıcı Tek-Sekmeli Tarayıcı Araştırması:
- Evrensel Dinamik Başlık Normalizasyonu & Kesintisiz rapid_click (R1): Pre-Action Stale Guard ve rapid_click artık canlı sayaçlı sekme başlıklarında ('55 cookies' <-> '11,088 cookies', zamanlayıcılar, fiyat/yüzde tickerları, Chrome '- Yüksek bellek kullanımı - 809 MB') sahte iptal üretmezken gerçek sayfa/sekme/bölüm geçişlerini %100 yakalar. rapid_click(continuous=true) modu eklendi: 'hiç durmadan / dur diyene kadar seri tıkla' komutlarında ~45-50 CPS ve $0 yerel maliyetle, 2,5 sn bulut duraklaması olmadan kullanıcı durdurana veya fareye dokunana kadar akar.
- Sabit Tek Koordinat Uzayı Garantisi (R2): Görev içi 1280px <-> 960px çözünürlük değişimi kaldırıldı; tüm tam ekran kareler, UIA click=(x,y) ve TASK_SCRATCHPAD koordinatları baştan sona birebir aynı 1:1 uzayda kalarak 1,5x/2,0x koordinat kayması tamamen önlendi.
- Seçenek A Hibrit Yönlendirme & Akıllı negation-guard (R3): Yazılı komutların %100'ü ve 4+ kelimelik sesli komutlar artık kör/metin-tabanlı Decisions API'ye hiç uğramadan (-300..1000 ms kazanç) doğrudan ekran görüntüsü + araçlarla Luna Medium'a gider; 'bu testi yapar mısın?', 'evet hadi hızlıca' gibi talepler araçsız chat_only tuzağına düşmeden 1. turda doğrudan uygulanır. Decisions yalnızca 1-3 kelimelik belirsiz sesli mikrofon gürültüsü süzgeci ve görev ortası serbest araya girmeler için emniyet kemeri olarak kalır. Asistanın kendi mesajına yönelik geri bildirimler ('bana birdaha böyle sorular yazma') artık sahte 'Durdurdum. Yasaklanan işlemi yapmayacağım.' engeline takılmaz (gerçek silme/gönderme/yorum yasakları %100 korunur).
- Akıcı, Tek-Sekmeli & Engel Aşan Tarayıcı Araştırma Motoru (R4): navigate_url artık 'Yeni Sekme / New Tab / Adsız' başlığında erken dönmez, gerçek hedef sayfa yüklenene kadar bekler; araştırmalarda yalnızca ilk aramada new_tab=true açıp sonraki sorgularda aynı araştırma sekmesini (new_tab=false) yeniden kullanır; browser_tabs(switch) sekme değişimi sonrası odak/oturma ve copy sonrası pano oturması eklendi; arama sonucu link tıklamasında kısa erken-çıkışlı yükleme oturmasıyla Stale Guard tur kayıpları giderildi; verimli haber/site okuma adımları sonuçsuz arama sayacını sıfırlar ve çerez/modal engelleri kapatılıp tam içerik okunur.
- Doğru Başarı Kaydı & Pasiflik Yasağı (R5): live-steering kayıtları [OK] işlenir; hatasız adımlarla doğrulanmış yanıt verilen veya Seçenek A üzerinden doğrudan yanıtlanan sohbet turları sahte [FAIL] sayılmaz; sohbet ve masaüstü talimatları asistanın 'Başlat'a sen tıkla / ekran görüntüsü gönder' demesini kesin olarak yasaklar.

[v1.5.0] — 2026-12-28
Akıcı Tarayıcı Araştırma Motoru, Sıfır-Boşluk Sekans/Tıklama Motoru, Tam İtaat, Akıl Yürütme Koruması ve Hız/STT İyileştirmeleri:
- Akıcı & Sekme Koruyan Tarayıcı Navigasyon Motoru (Q1 — navigate_url & temiz UIA sekme şeridi): Yeni navigate_url(url, new_tab) aracı Ctrl+T/Ctrl+L yarışını tamamen ortadan kaldırarak atomik pano yapıştırma + Enter ile URL/arama sorgularını tek hamlede açar (tehlikeli javascript:/file:/shell: şemaları güvenlik politikasıyla engellenir); UIA sekme taraması artık sayfa içi DOM sekmelerini ('İngilizce', 'Türkçe', 'Desktop', 'Mobile') dışlayarak yalnızca gerçek üst tarayıcı sekme şeridini listeler; browser_tabs(mode='switch', tab_index=N) ile 1-tabanlı kesin sekme geçişi eklendi; web araştırmalarında kullanıcı sekmeleri new_tab=true ile korunur ve 90 adımlık sonsuz arama döngüsünü önleyen 12/18 adım arama bütçesi eklendi.
- 0 ms Boşluksuz Sekans & Çift-Sayım Korumalı Görsel Yakalama (Q2 — click_sequence_before_watch): Sequence Memory gibi ardışık görsel testlerde önceki turun cevabını tıklayıp 0 ms bulut beklemesi olmadan anında yeni seviyenin yanıp sönmelerini kaydeder; mekansal+zaman kilidi (ShouldRecordTemporalFlashEvent) sönen karenin beyazdan griye dönüşümünü sahte 2. flaş saymasını kesin olarak önler.
- Yerel Yüksek-Hızlı Tıklama Motoru & Stroop/Görsel Akıl Yürütme Koruması (Q3 — rapid_click): Yeni rapid_click aracı Click Speed / CPS gibi tekrarlı tıklama testlerini $0 maliyetle ~45-50 CPS yerel hızda, Takeover ve sonuç ekranı/pencere değişiminde anında durarak yürütür; Color Match (Stroop), Verbal Memory, quiz ve anket ekranlarında (veya tekrar eden eylem imzasında) reasoning.effort='medium' korunarak hız uğruna zekâ/doğruluk kaybı engellenir; Adım 2+ rutin karelerde 960px hızlı yakalama ve akıllı 2600ms UIA önbelleğiyle gecikme düşürülür.
- Kullanıcı İtaati & Yerel $0 İmleç Çekme (Q4): 'İmleci boş yere götür / fareyi kenara çek' gibi açık kullanıcı komutlarında ajan artık kendi genel kuralına takılıp reddetmez; <10 ms ve $0 maliyetle yerel olarak imleci güvenli kenara (empty_margin) taşır ve YouTube ses kısma/açma için doğrudan ArrowDown/ArrowUp uygular.
- Anlık $0 Durdurma, Doğal Türkçe Hızlı Yollar ve Paralel Durum Sohbeti (Q5): 'Tamam, yeterli diyorum. Yeterli, yapmana gerek yok.', 'Neyse dur bekle.' ve 'Neyse dur dur dur...' anında <1 ms / $0 durdurulur; 'İmreci çek bakayım bir, boş yere', 'İmleci boş bir yere götür sadece', 'Bir de bir yeni sekme açar mısın?', 'Bir videuyu durdur', 'Bir aşağı in bakayım', 'Bi yukarı çık' <5 ms / $0 yerel hızlı yolda çalışır; görev sırasında sorulan 'Bulamadın mı?', 'Bitti mi?', 'Ne durumdasın?' soruları çalışan görevi bozmadan anlık ParallelChat yanıtı verir; 'Şu an hangi tarayıcıdayız?', 'Biz bu anketi doldurabiliyor muyuz?', 'Hızlı mı yazdım sence?' soruları 0 Decisions turuyla hafif sohbete gider.
- Canlı UIA Bağlamlı Dinamik STT İpuçları (Q6): Ekranda görünen gerçek düğme ve sekme başlıkları $0 yerel maliyetle gpt-transcribe ipucuna eklenerek 'Save score' -> 'Sayı skor' gibi yanlış duyumlar azaltıldı.

[v1.4.0] — 2026-12-28
Nihai Kararlılık, Görev Kilidi + Engel Temizleme, Deterministik Sekme Motoru ve Güçlendirilmiş Refleks Çekirdeği:
- Görev Kilidi ve Yol-Üstü Engel Temizleme (P1): Görev sırasında Windows bildirim/takvim/Başlat flyout'u (ShellExperienceHost vb.) ön plana çıkarsa bulut turu harcamadan <80 ms içinde ESC + odak kurtarma ile kapatılır; görev dışı tarayıcı sekme şeridi tıklamaları engellenir; yol-üstü pop-up/çerez/reklam/modal engelleri temizlenirken 3. taraf gönderim, ödeme, kalıcı silme ve güvenlik onay sınırları %100 korunur.
- Deterministik Tarayıcı Sekme Motoru (P2 — browser_tabs & middle_click): UIA ile tüm açık tarayıcı sekmelerini okur; 'X ve Y hariç hepsini kapat' (mode='keep_only') komutlarında Türkçe/STT yazım farklarını ('Kanal D' <-> 'kanalda') eşleştirip TÜM korunacak sekmelerin varlığını doğrulamadan tek bir sekme bile kapatmaz, ardından yalnızca istenmeyen sekmeleri sağdan sola güvenli biçimde kapatır. Çoklu sekme koruma komutlarında 'Diğer sekmeleri kapat' menü tuzağı kesin olarak engellenir.
- Anlık Görsel Olay & Storyboard Kök Düzeltmesi (P3): capture_temporal_events artık boş/placeholder (0,0) click_first değerlerini asla tıklamaz (yanlışlıkla 1. sekmeye sıçrama kalıcı olarak bitti), Storyboard görsellerinin boyutunu tam-ekran koordinat eşlemesine yansıtmaz (koordinat sapması kalıcı olarak bitti), pencere/sekme kaymasında kaydı anında iptal eder ve sessizlikte erken çıkar.
- Güçlendirilmiş Refleks Motoru (P4 — watch_and_click_change): Atomik click_first_x/y, Pre-Click Frame Diff + gürültüden etkilenmeyen Baskın Küme Merkezi (AnalyzeDominantDiffCluster) ile 16 ms'de doğan hedefleri (Aim Trainer) 'Remaining N' sayacından sapmadan ~50-110 ms/hedef hızda tek turda yakalar ve sonuç ekranı geçişinde (>%30 değişim) güvenle durur; Turbo modda dahi Adım 1 akıl yürütme 'medium' korunur.
- Hafıza İzolasyonu, Çift Compaction & Halüsinasyon/Döngü Korumaları (P5): Eski ham piksel tıklama tariflerinin promptu zehirlemesi durduruldu; gerçek stepsSinceCompaction sayacı ile arka arkaya çift sıfırlama (8.+9. adım) ve session.json iç içe '[Compacted summary]:' birikimi giderildi; başarısız adımın hemen ardından gelen halüsinasyon mark_task_complete çağrısı VERIFICATION_GUARD ile engellenir ve başarısız yöntem kara listesiyle alternatif yola hızlı geçiş sağlanır.
- Ses Yönlendirme & Doğal Türkçe $0 Hızlı Yol (P6): Düşük güvenli (<0.55) mid-task ReplaceNewTask gürültüleri artık çalışan görevi öldürmez; 'Görev başarısız / kapatmadı / yapmadı' gibi eleştiriler yeni görev sanılmaz; 'Bir geri gel bakayım', 'Bir sayfa yenile', 'Bir tane yeni sekme açar mısın?', 'Kapattığım sekmeyi geri aç', 'Sonraki/önceki sekmeye geç' komutları <5 ms ve $0 yerel hızlı yolda çalışır.

[v1.3.0] — 2026-12-28
Hibrit Yerel Canlı Göz & Refleks Motoru, Gerçek Fiziksel Tuş Klavyesi ve Kısa Görsel Zincir:
- Akıllı Gerçek-Tuş Klavye Motoru (M1): ASCII harf, rakam ve noktalama işaretleri (',', '.', ';', '!', '?') gerçek Windows sanal tuş + Shift (VkKeyScanEx) ile gönderilir (Türkçe harfler ve Unicode layout-bağımsız KEYEVENTF_UNICODE ile korunur); Ctrl+V yapıştırmayı engelleyen web formları/yazım testleri/terminallerde ekran değişimi algılanmazsa otomatik gerçek tuş vuruşuna düşer (ayrıca type_text mode='keystrokes' eklendi).
- Canlı Olay & Film Şeridi Aracı (M2 — capture_temporal_events): Laptop dostu ROI odaklı ~20 FPS yerel izleme ($0 maliyet) ile yanıp sönen kareler, 1 saniyede kaybolan Windows toast/hata pop-up'ları ve kısa animasyonlar numaralı tek bir Storyboard görseli + tam ekran 1:1 click=(x,y) koordinat listesi olarak tek turda modele sunulur (isteğe bağlı click_first_x/y ile tetikleme anı 0 ms kaçırmadan yakalanır).
- Yerel Görsel Refleks Aracı (M3 — watch_and_click_change): ~50-180 ms tepkiyle ($0 maliyet, aktif pencere + Takeover kilidiyle güvenli) ROI içindeki renk değişimlerini (mode='fixed') veya yeni beliren hedef/pop-up merkezlerini (mode='centroid', önceki tıklama bölgesini dışlayan akıllı küme merkezi ile) buluta gitmeden tıklar; doğal hız sözlerinde ('hızlıca', 'seri', 'çabuk', 'anında', 'refleks') Instant fare + Turbo hız profili devreye girer.
- Kısa Görsel Zincir (M4): Sürekli/hızlı görsel döngülerde compaction 12 yerine 5 adımda (normal görevlerde 8 adım veya >=18k token) sıfırlanarak biriken ekran görüntüsü şişmesi (-350..500 ms) önlenir; TASK_SCRATCHPAD ile sıfır hafıza kaybı.
- Türkçe Sohbet & Yorum Ayrımı (M5): 'helal olsun', 'açacağım', 'geçemedik', 'güzel geçti', 'anladığım kadarıyla' gibi 1. tekil/geçmiş/övgü cümleleri ajana emir sanılmadan doğrudan hafif sohbete yönlenir; 'hadi başla' gibi açık emirler doğrudan masaüstü görevini başlatır.

[v1.2.5] — 2026-12-28
Olay-Güdümlü Hafif Gözcü, Eylem Öncesi Bayat-Plan Koruması, Akıllı UIA & Canlı Sesli Test Düzeltmeleri:
- Hafif olay-güdümlü ekran gözcüsü: Acting/Thinking modlarında 15 FPS boş JPEG/OCR yerine hafif pencere+başlık+dHash gözcüsü (ScreenEpoch) çalışır; arka plan CPU tüketimi %60-80 azalır.
- Eylem öncesi bayat-plan koruması (Pre-Action Stale Guard): Model düşünürken aynı tarayıcı/editör penceresi içinde sayfa veya sekme değiştiyse eski plana ait tıklama yapılmadan önce iptal edilip taze ekranla yeniden planlanır (okunmamış sayaç değişimleri yanlış iptal tetiklemez).
- Etkileşim-öncelikli & durum-farkında UIA: TabItem sekmeleri ([selected] etiketiyle) her zaman listenin başında görünür; CheckBox/ComboBox durum etiketleri ([checked]/[unchecked]/[expanded]/[collapsed]) eklenir, yinelenen kontroller tekilleştirilir ve limit 36'ya yükseltildi.
- Asenkron diagnostics.log yazıcısı: Disk loglama sınırlı arka plan kanalından akarak görev yürütme hattını bloklamaz.
- Canlı sesli test iyileştirmeleri: 'tıklama ona, boş ver. Geri gel. Aşağı in...' gibi negasyon+takip komutları artık takip emrini yutmadan eski görevi durdurup yenisini yürütür; 'Brave'de ne var?' / 'ChatGPT ne yazmış?' gibi salt okuma soruları hafif Q&A yolundan OK olarak yanıtlanır; düşük güvenli (<0.45) STT gürültüleri çalışan görevi bozmaz; YouTube yorum altındaki boş 'Yanıtla' kutusunu açma talebi (mesaj gönderimi olmadan) gereksiz onaya takılmaz (gerçek gönderim/paylaşımlar %100 onaylı kalır).
- Yeni $0 / <20 ms yerel hızlı yollar: 'geri gel/dön' (Alt+Left), 'ileri git' (Alt+Right), 'sayfayı yenile' (F5), 'yeni sekme aç' (Ctrl+T), 'pencereyi sola/sağa yasla' (Win+Left/Right) + halüsinasyon önleyici grounding kuralı.

[v1.2.4] — 2026-12-28
Tepkime Süresi ve Gecikme Optimizasyonu (reasoning = medium %100 korunur):
- Çifte beklemeyi kaldırma + hızlı erken uyanma: wait erken uyanma eşiği 900 ms -> 350 ms indirildi (ilk kontrol 160 ms); wait ile biten batch'lerde ekstra 160 ms doğrulama uykusu 0 ms yapıldı ve taze ekran görüntüsü (<140 ms) yeniden yakalama yapmadan doğrudan kullanılır. Normal tık/klavye sonrası bekleme 160/80 ms -> 95/45 ms çekildi.
- Akıllı çoklu aksiyon batch & wait hijyeni: Aynı ekranda görünen ardışık alanlar tek turda batch'lenir; yerel yazma, tuş basma, checkbox tıklama ve scroll sonrasında gereksiz wait(...) eklenmez.
- Paralel algı + akıllı OCR + hafif rutin JPEG: Ekran yakalama ve OPEN WINDOWS taraması paralel yürür; zengin UIA pencerelerinde (Chrome/Brave/VS Code/Office) gereksiz ~140 ms ağır OCR atlanır (Canvas/oyun/PDF gibi seyrek UIA pencerelerinde OCR tam korunur). Rutin turlarda hızlı Bilinear küçültme + hafif JPEG kullanılır.
- HTTP/2 Keep-Alive + sıkıştırmalı akış & hızlı yönlendirme: OpenAI HttpClient artık SocketsHttpHandler üzerinden HTTP/2 çoklu bağlantı, keep-alive ping ve gzip/brotli sıkıştırma kullanır; açık düzenleme/güncelleme/sıralama komutları Decisions API turuna girmeden doğrudan Luna Medium'a yönlenir.

[v1.2.3] — 2026-12-28
Dinamik Dayanıklılık, Kesinti Hafızası, HTML5 Drag & Akıllı Kenar Koruması:
- Dinamik bölüm tamamlama disiplini: Çok öğeli herhangi bir form, liste, kontrol paneli veya test sayfasında 'Next / Save & Next / İleri' düğmesine basmadan önce tüm görünür/aşağıdaki maddeleri tarayıp tamamlama kuralı eklendi (statik prompt cache'li, $0 ek maliyet).
- Kesinti / Takeover hafıza koruması: Görev kullanıcı kontrol devri (Takeover), 'dur' iptali, döngü kırıcı veya duraklama ile kesildiğinde gezilen benzersiz ekranlar ve progress_note özetleri tasks.json, summary.md ve session.json içine kaydedilir; hemen ardından 'şu ana kadar ne yaptın?' sorulduğunda geçmiş ilerleme eksiksiz hatırlanır.
- HTML5 / modern UI Drag-and-Drop motoru: DragAsync başlangıçta 8 px dragstart eşiği, mesafeye göre 10-18 kademeli ara hareket ve hedef üstü drop yerleşimi ile Chromium/React/SortableJS/Explorer sürükle-bırak işlemlerini güvenilir kılar.
- Akıllı koordinat kenar koruması: scroll/move/drag kenar dışına taşan koordinatları güvenli alana çeker; click off-by-one kenar yuvarlamalarını (<=16 px) tolere ederken aşırı hatalı tıklamaları yine engeller.
- Sekme değişimine dayanıklı focus_window: Tarayıcıda yeni sekme açılıp başlık değiştiğinde bileşik başlık site/uygulama segmentinden ('| ...', '- Brave/- Chrome/- Edge/- VS Code') akıllı odaklama yapılır.
- Güvenliği gevşetmeden çalışma alanı silme düzeltmesi: Shift+Delete, Dosya Gezgini, Gmail/Outlook, WhatsApp/Telegram/sosyal medya silmeleri %100 katı koruma altında kalırken, sıradan web/editör çalışma alanlarında metin/öğe silme yanlış kapsam engeline takılmaz.
- Doğru ekran değişim logu: wait_for_screen_change artık yanıltıcı 'diff=%0,0' yerine gerçek değişim nedenini (window_change / diff / dhash_bits) raporlar.

[v1.2.2] — 2026-12-27
Çok Sayfalı Akış Sürekliliği, Türkçe Yönlendirme ve Hassas Döngü Düzeltmeleri:
- İlerleme-duyarlı kontrol noktası: Aktif ilerleyen uzun/çok sayfalı görevler artık 35. adımda kesilmez; duraklama yalnızca ardışık 10 ilerlemesiz adımda (stagnation) veya 90 adım güvenlik tavanında tetiklenir.
- Router Türkçe fiil ekleri & onay devamlılığı: 'tıklayıp', 'doldurup', 'tüm testleri yap dur diyene kadar' gibi komutlar doğrudan masaüstü görevi başlar; asistan sorusu sonrası 'evet başla' / 'izin veriyorum' yanıtları masaüstü araçlarını ve 'dur diyene kadar' niyetini kaybetmeden devralır.
- Kırpılmış pencere başlığı eşleşmesi: OPEN WINDOWS içindeki '...'/'…' kırpılmış başlıklar ve '[proc]' etiketleri focus_window ile ilk denemede eşleşir.
- Hassas ping-pong imzası: type_text metni ve satır aralığı imzaya dahil edilerek aynı alana sırayla farklı dosya/metin girme (ör. PNG ardından TXT yükleme) asla sahte döngü sayılmaz; list_directory 25 dosya ile token dostu hale getirildi.

[v1.2.1] — 2026-12-27
UX, Ses Dayanıklılığı, Doğrulama ve Kompakt Overlay Güncellemesi:
- Doğrulama & tamamlama motoru: Başarılı UIA/OS deterministik işlemler (Sessiz, Duraklat, dosya araçları vb.) sonrası veya öncesinde başarılı adımlar tamamlanmışken modelin mark_task_complete özetinin 'Sonuç doğrulanamadı.' ile ezilmesi tamamen giderildi.
- Çoklu-oturum medya kontrolü & doğal hızlı yol: Windows SMTC üzerinde birden fazla medya oturumu (Chrome + Medya Oynatıcı + Spotify) varken aktif çalan tüm oturumlar $0 maliyetle duraklatılır; 'şu arka plandaki çalan müziği keser misin tamamen' gibi doğal komutlar ekran takibi kapalı olsa dahi anında çalışır.
- WASAPI ses dayanıklılığı: Varsayılan mikrofon Role.Console/Multimedia öncelikli açılır (Windows Communications ducking / Bluetooth HFP arka plan ses kesilmesini önler); cihaz kopması/değişimi sonrası otomatik kurtarma eklendi.
- Canlı, çok dilli adım-adım zincir akışı: Görev çalışırken kartın altında 3 satırlık kompakt zincir (✓ tamamlanan / ▸ aktif adım) kullanıcının dilinde $0 ek çağrıyla gösterilir ve bitince otomatik kapanır.
- Ultra-kompakt engellemeyen yüzen overlay: 52x52 küre, 316px kompakt kart, kart genişliğine sığan ikon-öncelikli mikro kontrol çubuğu, tek tık küreye küçültme (—), yazılı komut kutusunun otomatik kapanması ve çoklu monitör/DPI ekran kenarı kenetlenmesi.

[v1.2.0] — 2026-12-27
Mimari İyileştirmeler, Maliyet/F-P Optimizasyonu ve Kararlılık Güncellemesi:
- Süreç duyarlı güvenlik politikası: VS Code, Notepad, Word, Excel vb. yerel editörlerde dosya adında 'Gmail', 'Chat', 'YouTube' geçse bile yanlış 'possible submit' engeli kaldırıldı; Gmail/WhatsApp/Telegram/Instagram/sosyal medya/ChatGPT 3. taraf gönderimleri ile ödeme/kart/kalıcı silme/güvenlik değişiklikleri için kesin kullanıcı onayı güçlendirildi.
- Kesintisiz odak (focus) & batch motoru: Overlay odak kilitlenmesi otomatik iyileştirildi, görev çubuğu/Başlat menüsü odak kirlenmesi önlendi, Alt+Tab / Win / Ctrl+O / Ctrl+S / open_app / tıklama sonrası çok adımlı batch akışı korundu ve modele açık pencereler listesi (OPEN WINDOWS) eklendi.
- Doğru tam ekran görsel değişim algılama: 64-bit dHash artık ekranın sol ve sağ yarısını birlikte tarar; tıklama sonrası değişim kontrolü tüm ekranı doğrular (sahte 'no visible screen change' ve gereksiz high-detail maliyeti giderildi).
- Evrensel uygulama & yol çözümleyici + Notepad WinUI desteği: %USERPROFILE%/Desktop/Documents/Downloads yol genişletme, çalışan uygulamaya anında odaklanma, App Paths/VS Code/Telegram çözümlemesi ve Notepad Ctrl+F/Ctrl+H düzeltmesi.
- Görev içi çalışma belleği (TASK_SCRATCHPAD) + Akıllı Compaction + Ping-Pong Döngü Kırıcı: Çok adımlı görevlerde hafıza kaybı ve tekrar döngüleri engellendi.
- Genel güvenli yerel dosya & pano araçları (list_directory, read_text_file, write_text_file, read_clipboard): Kullanıcı profili sınırları içinde hızlı ve kayıpsız dosya okuma/yazma/güncelleme ile adım sayısı ve API maliyeti dramatik biçimde düşürüldü.
- Delta-Prompt token ekonomisi & gerçek Terra eskalasyon kapısı: Zincirli turlarda tekrarlanan bağlam tokenları %55-60 azaltıldı; odak/yerel araç hataları gereksiz Terra eskalasyonuna yol açmaz.

[v1.0.0] — 2026-12-26
Yeni Özellikler / Added:
- .NET 10 / WPF x64 native Windows uygulaması ve yüzen masaüstü asistan arayüzü (overlay).
- Adaptif OpenAI model yönlendirme mimarisi (Yerel Hızlı Yol, GPT-Realtime-2.1 Mini, Decisions API /v1/decisions, GPT-6 Luna Medium, GPT-6.1 Terra Medium).
- Yapay zekâ sesli çıkışı / TTS tamamen kapalı; akıcı streaming yazılı yanıt animasyonu.
- 3 katmanlı Hibrit Bilgisayar Kullanım Motoru: Windows UI Automation + Görsel Computer Use (native/structured fallback) + Win32 SendInput.
- Adaptif ekran yakalama, perceptual hash/diff filtreleme, bölgesel yakınlaştırma (regional zoom), yerleşik Windows.Media.Ocr ve overlay gizleme (WDA_EXCLUDEFROMCAPTURE).
- WASAPI mikrofon ve WASAPI Loopback sistem sesi (bağımsız kontrol, VAD, sessizlik filtreleme, konuşma başı tamponu; sistem sesi asla yetkili komut sayılmaz).
- Gerçek zamanlı Ortak Kontrol ve Fare/Klavye Çakışma Yönetimi (WH_MOUSE_LL / WH_KEYBOARD_LL sentetik girdi ayrımı, "Ajana bırak / Kendim devam edeceğim" bildirimi, global acil durdurma: Ctrl+Alt+Shift+Escape).
- İsteğe bağlı oturum bazlı Elevated Execution Mode (standart Windows UAC onayı, UIPI ve Secure Desktop uyumu).
- SQLite + FTS5 tabanlı kalıcı yerel hafıza ve eksik dosya toleranslı ayna dosyalar (memory/).
- Doğrulanmış 2026 OpenAI fiyat tablosu ile günlük/aylık USD bütçe takibi ve cache hit oranı ölçümü.
- 12 dilde tam arayüz lokalizasyonu (TR, EN, DE, FR, ES, IT, PT, RU, HY, AR [RTL], ZH, JA) ve bağımsız yapay zekâ komut dili.
- 9 adımlı ilk kurulum (BYOK) sihirbazı ve Windows DPAPI şifreli API anahtarı saklama.
- Self-contained win-x64 dağıtım (CBDesktopAgent.exe) ve Inno Setup 6 kurulum paketi (CBDesktopAgent_Setup.exe).

Bilinen Sınırlamalar / Known Limitations:
- Canlı ücretli OpenAI API anahtarı olmadan bulut inference gecikmesi bu derlemede ölçülmemiştir; yerel bileşenler canlı Windows 11 üzerinde ölçülmüş ve doğrulanmıştır.
- Kod imzalama sertifikası bulunmadığından Windows SmartScreen ilk çalıştırmada uyarı gösterebilir.
""",

    "KURULUM_VE_KULLANIM.txt": f"""CB Desktop Agent v{VERSION} — Kurulum ve Kullanım Kılavuzu
Geliştirici: Cenk Barut

1. KURULUM
- CBDesktopAgent_Setup.exe dosyasını çalıştırın.
- Kurulum klasörünü, Masaüstü kısayolunu ve isteğe bağlı Windows ile otomatik başlatma seçeneğini belirleyin.
- Kurulum .NET 10 çalışma zamanını uygulama içinde (self-contained) taşır; ek runtime kurulumu gerekmez.
- Alternatif olarak App\\ klasörü içindeki CBDesktopAgent.exe doğrudan çalıştırılabilir (klasördeki destekleyici DLL dosyalarını silmeyin).
- Not: Sertifikasız derlemelerde Windows SmartScreen uyarısı görülebilir. Güvenlik yazılımınızı kapatmanız önerilmez.

2. İLK ÇALIŞTIRMA VE BYOK KURULUMU (9 ADIM)
1) Karşılama ekranı.
2) Arayüz dili (12 dil) ve bağımsız Yapay Zekâ komut dili seçimi.
3) OpenAI API anahtarınızı girin (platform.openai.com üzerinden alınır; Windows DPAPI ile yalnızca bu bilgisayarda şifrelenir).
4) "Bağlantıyı ve Modelleri Doğrula" düğmesiyle anahtarınızı test edin.
5) gpt-realtime-2.1-mini, /v1/decisions, gpt-6-luna ve gpt-6.1-terra erişim durumunu inceleyin.
6) Mikrofon cihazı, ekran takibi, sistem sesi ve bilgisayar kontrol seçeneklerini belirleyin.
7) Günlük (varsayılan $1.50) ve aylık (varsayılan $12.00) bütçe sınırlarını ayarlayın.
8) Güvenlik, onay sınırları ve acil durdurma bilgilerini onaylayın.
9) "Başlat" ile yüzen masaüstü asistanını açın.

3. YÜZEN MASAÜSTÜ ARAYÜZÜ (OVERLAY)
- Üstteki yuvarlak simgeyi sürükleyerek dilediğiniz monitöre taşıyın (son konum hatırlanır).
- Simgeye çift tıklayarak küçültüp büyütebilir, sağ tıklayarak menüye ulaşabilirsiniz.
- Durum Renkleri: Yeşil = Dinliyor/Hazır | Mavi = Analiz/İşlem | Sarı = Onay/Kontrol Devri | Kırmızı = Durduruldu/Hata.
- Kontrol Çubuğu: [Mikrofon] [Ekran] [Sistem Sesi] [Kontrol] [Durdur] + [⌨ Yazılı Komut] [☰ Geçmiş] [⚙ Ayarlar].
- Yazılı komutlar Realtime Mini'yi atlayarak doğrudan ilgili modele gider (ekonomik ve hızlı).

4. KONTROL DEVRİ VE ACİL DURDURMA
- Ajan işlem yaparken farenizi hareket ettirir veya klavyede tuşa basarsanız ajan otomatik duraklatılır ve tuşları bırakır.
- Simge altında "Ajana bırak" veya "Kendim devam edeceğim" seçenekleri çıkar.
- Global Acil Durdurma Kısayolu: Ctrl + Alt + Shift + Escape (veya kontrol çubuğundaki Durdur düğmesi).

5. YÖNETİCİ MODU (ELEVATED EXECUTION MODE)
- Standart kullanıcı haklarıyla başlar. Yönetici yetkili pencerelerde işlem gerekirse Ayarlar -> Kontrol & Yönetici sekmesinden Windows UAC onayıyla etkinleştirilebilir ve istenildiğinde standart yetkiye geri dönülebilir.

6. KALDIRMA
- Windows "Ayarlar -> Uygulamalar" veya Başlat Menüsü üzerinden kaldırabilirsiniz.
- Kaldırma sonunda kişisel ayarlarınızı, şifreli API anahtarınızı ve yerel hafızanızı koruma veya tamamen silme seçeneği sunulur.
""",

    "INSTALL_AND_USAGE.txt": f"""CB Desktop Agent v{VERSION} — Installation & Usage Guide
Developed by Cenk Barut

1. INSTALLATION
- Run CBDesktopAgent_Setup.exe.
- Choose install folder, Desktop shortcut, and optional Start with Windows toggle.
- Runtime dependencies are bundled self-contained (win-x64); no manual .NET installation is required.
- Alternatively, run App\\CBDesktopAgent.exe directly (keep all companion files inside the App folder intact).
- Note: Without an Authenticode signing certificate, Windows SmartScreen may display a prompt on first launch. Never disable Windows security protections.

2. FIRST LAUNCH & BYOK SETUP WIZARD (9 STEPS)
1) Welcome overview.
2) Choose UI language (12 supported languages) and independent AI command language.
3) Enter your OpenAI API key (encrypted locally via Windows DPAPI CurrentUser).
4) Click "Verify Connection & Models" to test connectivity.
5) Review model availability (gpt-realtime-2.1-mini, /v1/decisions, gpt-6-luna, gpt-6.1-terra).
6) Configure Microphone device (WASAPI), Screen tracking, System Audio, and Computer Control.
7) Configure Daily ($1.50 default) and Monthly ($12.00 default) USD budget limits.
8) Review safety boundaries, confirmation rules, and emergency stop shortcut.
9) Click Launch to start the floating desktop overlay.

3. USING THE FLOATING OVERLAY
- Drag the top circular orb anywhere across monitors (last position is remembered).
- Double-click the orb to collapse/expand; right-click for quick menu.
- Status Colors: Green = Listening/Ready | Blue = Analyzing/Acting | Yellow = Approval/Takeover | Red = Stopped/Error.
- Control Bar: [Microphone] [Screen] [System Audio] [Control] [Stop] + [⌨ Text Input] [☰ History] [⚙ Settings].
- Typed commands bypass Realtime Mini directly to reduce latency and API cost.

4. USER TAKEOVER & EMERGENCY STOP
- Moving the physical mouse or pressing keys while the agent acts immediately pauses execution and releases held keys/buttons.
- Choose "Leave to Agent" or "Continue Myself" inline below the orb.
- Global Emergency Stop Hotkey: Ctrl + Alt + Shift + Escape (or the Stop button).

5. ELEVATED EXECUTION MODE
- Runs as Standard User by default. Enable session-based Elevated Mode in Settings -> Control & Admin via standard Windows UAC consent, and revoke back to Standard User anytime.

6. UNINSTALLATION
- Uninstall via Windows Apps & Features or the Start Menu.
- During uninstall you are asked whether to keep or permanently delete your settings, DPAPI key, and local memory.
""",

    "OZELLIKLER.txt": f"""CB Desktop Agent v{VERSION} — Doğrulanmış Özellikler
Geliştirici: Cenk Barut

Bu belgede yalnızca v{VERSION} sürümünde kodlanmış ve doğrulanmış özellikler yer almaktadır.

1. AKILLI MODEL YÖNLENDİRME VE OPENAI KADROSU
- GPT-Realtime-2.1 Mini: Sürekli WebSocket bağlantısı, yalnızca yazılı çıkış (output_modalities: ["text"]), TTS/ses sentezi tamamen kapalı.
- Decisions API (/v1/decisions, gpt-6-luna): Yalnızca belirsiz komutlarda düşük gecikmeli sınıflandırma ve yönlendirme.
- GPT-6 Luna (Reasoning: medium): Varsayılan ekran analizi ve rutin bilgisayar kullanım modeli.
- GPT-6.1 Terra (Reasoning: medium): Karmaşık, çok adımlı veya alışılmadık arayüzlerde doğrudan yönlendirme veya Luna başarısızlığında devralma.
- Yerel Hızlı Yol (Path A): Bilinen basit komutlar (<1 ms) bulut çağrısı yapmadan yerel yürütülür.
- Yazılı Komutlar (Path F): Realtime Mini'yi atlar.

2. ÜÇ KATMANLI BİLGİSAYAR KULLANIM MOTORU
- Katman A: Windows UI Automation (doğrudan erişilebilir kontrol çağırma, metin yazma, pencere odaklama/taşıma/boyutlandırma/kapatma).
- Katman B: Görsel Computer Use (ekran görüntüsü koordinat eşleme, çoklu monitör & DPI uyumu, güvenli toplu eylem yürütme, bölgesel yakınlaştırma).
- Katman C: Native Win32 SendInput (Hızlı/Doğal/Anlık fare modları, tüm klavye düzenleri için Unicode yazma, kısayollar, sürükle-bırak, kaydırma).

3. ADAPTİF EKRAN TAKİBİ VE YEREL SES ALTYAPISI
- Boşta/Konuşurken/İşlem yaparken adaptif FPS; değişmeyen karelerin API'ye tekrar gönderilmesini önleyen hash/diff filtresi.
- Yerleşik Windows.Media.Ocr ile hafif yerel metin algılama.
- WDA_EXCLUDEFROMCAPTURE ile kendi overlay penceresini analiz görüntüsünden hariç tutma.
- WASAPI mikrofon ve WASAPI Loopback sistem sesi (bağımsız kontrol, VAD, sessizlik filtresi, konuşma başı ring tamponu).

4. ORTAK KONTROL, GÜVENLİK VE YÖNETİCİ MODU
- Sentetik ajan girdisi ile fiziksel kullanıcı girdisini ayıran düşük seviyeli Windows kancaları.
- Yüksek riskli işlemlerde (e-posta/mesaj gönderme, ödeme, kalıcı silme, güvenlik değişikliği) satır içi onay kartı.
- Oturum bazlı, UAC/UIPI/Secure Desktop uyumlu Elevated Execution Mode.

5. HAFIZA, BÜTÇE, ÇOKLU DİL VE ARAYÜZ
- SQLite + FTS5 yerel hafıza + eksik dosya toleranslı ayna dosyalar (görüntüleme, ekleme, silme, JSON dışa aktarma).
- Model bazlı token/cache/maliyet takibi ve kullanıcı bütçe sınırları.
- 12 dilde arayüz (TR, EN, DE, FR, ES, IT, PT, RU, HY, AR [RTL], ZH, JA) + bağımsız AI komut dili.
- Minimalist yüzen overlay, 9 adımlı BYOK kurulumu, 12 sekmeli ayarlar ve sistem tepsisi.
""",

    "FEATURES.txt": f"""CB Desktop Agent v{VERSION} — Implemented & Verified Features
Developed by Cenk Barut

Only features implemented and verified in v{VERSION} are listed below.

1. ADAPTIVE MODEL ROUTING & OPENAI CADRE
- GPT-Realtime-2.1 Mini: Persistent WebSocket voice input with text-only output (NO TTS / NO AI voice synthesis).
- Decisions API (/v1/decisions, gpt-6-luna): Low-latency typed classification invoked only when routing is ambiguous.
- GPT-6 Luna (Reasoning: medium): Default Computer Use and visual analysis model.
- GPT-6.1 Terra (Reasoning: medium): Direct routing for complex/multi-step UI tasks and automatic escalation after repeated Luna failures.
- Local Fast-Path (Path A): Instant (<1 ms) local execution for unambiguous simple Windows commands with $0 API cost.
- Text Commands (Path F): Skip Realtime Mini completely.

2. THREE-TIER HYBRID COMPUTER USE ENGINE
- Tier A: Windows UI Automation (direct accessible element Invoke/SetValue/Toggle and window management).
- Tier B: Visual Computer Use (multi-monitor & DPI-aware coordinate mapping, batched safe actions, high-res regional crop zoom, native tool with structured fallback).
- Tier C: Native Win32 SendInput (Fast/Natural/Instant cursor modes, layout-independent Unicode typing, shortcuts, drag-and-drop, scroll).

3. ADAPTIVE SCREEN MONITORING & NATIVE AUDIO
- Adaptive FPS (Idle / Speaking / Acting) independent of API sends; perceptual hash/diff filtering prevents resending static frames.
- Lightweight native Windows.Media.Ocr local text extraction.
- Excludes agent overlay from capture via SetWindowDisplayAffinity (WDA_EXCLUDEFROMCAPTURE).
- Independent WASAPI Microphone and WASAPI Loopback System Audio (VAD, noise gate, pre-speech ring buffer; system audio is strictly non-authoritative).

4. CO-CONTROL, SAFETY & ELEVATED EXECUTION MODE
- Low-level input hooks distinguishing synthetic agent input from physical user input for instant takeover pause.
- Inline confirmation cards for high-impact actions (sending emails/messages, payments, permanent delete, security changes).
- Optional session-based Elevated Execution Mode respecting Windows UAC, UIPI, and Secure Desktop.

5. MEMORY, BUDGETING, LOCALIZATION & UI
- SQLite + FTS5 local memory with resilient file mirrors, compaction, and JSON export.
- Per-model usage & prompt cache hit-rate tracking with daily/monthly USD budget guardrails.
- 12-language UI (TR, EN, DE, FR, ES, IT, PT, RU, HY, AR with RTL, ZH, JA) + independent AI command language.
- Minimalist floating overlay, 9-step BYOK setup wizard, 12-tab Settings window, and System Tray integration.
""",

    "SISTEM_GEREKSINIMLERI.txt": f"""CB Desktop Agent v{VERSION} — Sistem Gereksinimleri
Geliştirici: Cenk Barut

İŞLETİM SİSTEMİ
- Desteklenen: Windows 10 (64-bit, sürüm 2004 / Build 19041 ve üzeri) ve Windows 11 (64-bit).
- Mimari: x64 (64-bit) zorunludur. 32-bit (x86) Windows desteklenmez.

MİNİMUM DONANIM (Teknik Gereksinimler)
- İşlemci: 4 çekirdekli x64 işlemci (Intel Core i3/i5 10. nesil+ veya AMD Ryzen 3/5+).
- Bellek (RAM): 8 GB (uygulama boşta ~50–150 MB özel bellek kullanır; ağır yerel LLM çalıştırmaz).
- Ekran Kartı: Ayrı ekran kartı (GPU) gerekmez; Intel UHD Graphics / entegre GPU yeterlidir.
- Disk Alanı: Kurulum için yaklaşık 250 MB boş SSD/HDD alanı + yerel SQLite hafıza için 50 MB.
- İnternet: OpenAI API bağlantısı için kararlı genişbant internet bağlantısı.
- Ses: Sesli komutlar için Windows WASAPI uyumlu mikrofon (yalnızca yazılı kullanım için mikrofon zorunlu değildir).

ÖNERİLEN DONANIM
- İşlemci: Intel Core i5-12450H / AMD Ryzen 5 5600 veya üzeri (Referans hedef: Huawei MateBook D16 2024, i5-12450H, 16 GB RAM, Intel UHD Graphics, 512 GB SSD).
- Bellek (RAM): 16 GB.
- Disk: SSD.

GERÇEK ÖLÇÜM SONUÇLARI (Doğrulanmış Test Ortamı)
Not: Bu derleme Huawei MateBook D16 üzerinde değil, aşağıdaki canlı Windows 11 x64 ortamında ölçülmüştür:
- Test Sistemi: Windows 11 Home x64 (Build 26300), AMD Ryzen 5 5600 (6 Çekirdek / 12 İş Parçacığı), 16 GB RAM.
- Ekran yakalama + diff + JPEG (OCR kapalı, n=15): Medyan 62 ms | Ortalama 62.7 ms | P95 85 ms.
- Ekran yakalama + Windows.Media.Ocr (n=5): Medyan 159 ms | Ortalama 164.2 ms | P95 194 ms.
- UI Automation pencere ağacı taraması (n=10): Medyan 66.1 ms | Ortalama 80.7 ms | P95 203 ms.
- SQLite FTS5 hafıza araması (n=25): Medyan 0.3 ms | P95 0.3 ms.
- Yerel Hızlı Yol komut eşleşmesi (n=50): < 0.1 ms.
""",

    "SYSTEM_REQUIREMENTS.txt": f"""CB Desktop Agent v{VERSION} — System Requirements
Developed by Cenk Barut

OPERATING SYSTEM
- Supported: Windows 10 (64-bit, Version 2004 / Build 19041 or newer) and Windows 11 (64-bit).
- Architecture: x64 (64-bit) required. 32-bit Windows is not supported.

MINIMUM HARDWARE
- CPU: 4-core x64 processor (Intel Core i3/i5 10th gen+ or AMD Ryzen 3/5+).
- RAM: 8 GB (no local LLMs or local Whisper; typical private memory footprint ~50–150 MB).
- GPU: No dedicated GPU required; integrated graphics (e.g., Intel UHD Graphics) are sufficient.
- Storage: ~250 MB free disk space for self-contained installation + 50 MB for local SQLite storage.
- Network: Stable broadband internet connection for OpenAI API access.
- Audio: WASAPI-compatible microphone for voice commands (optional for text-only usage).

RECOMMENDED HARDWARE
- CPU: Intel Core i5-12450H / AMD Ryzen 5 5600 or better (Reference target: Huawei MateBook D16 2024, i5-12450H, 16 GB RAM, Intel UHD Graphics, 512 GB SSD).
- RAM: 16 GB.
- Storage: SSD.

MEASURED BENCHMARK ENVIRONMENT (Live Windows 11 x64)
Note: Measurements below were recorded on live Windows 11 x64 (not physically tested on Huawei MateBook D16):
- System: Windows 11 Home x64 (Build 26300), AMD Ryzen 5 5600 (6C/12T), 16 GB RAM.
- Screen capture + diff + JPEG (no OCR, n=15): Median 62 ms | Mean 62.7 ms | P95 85 ms.
- Screen capture + Windows.Media.Ocr (n=5): Median 159 ms | Mean 164.2 ms | P95 194 ms.
- UI Automation foreground tree inspect (n=10): Median 66.1 ms | Mean 80.7 ms | P95 203 ms.
- SQLite FTS5 memory lookup (n=25): Median 0.3 ms | P95 0.3 ms.
- Local Fast-Path command match (n=50): < 0.1 ms.
""",

    "MALIYET_VE_API.txt": f"""CB Desktop Agent v{VERSION} — Maliyet ve OpenAI API Kullanımı
Geliştirici: Cenk Barut

1. KENDİ API ANAHTARINIZ (BYOK)
- CB Desktop Agent abonelik satmaz; kullanıcı kendi OpenAI API anahtarını girer ve ücretlendirme doğrudan kullanıcının kendi OpenAI hesabından yapılır.

2. KULLANILAN OPENAI MODELLERİ VE DOĞRULANMIŞ 2026 FİYATLARI (1 Milyon Token Başına USD)
- GPT-Realtime-2.1 Mini (Ses girişi -> Yalnızca yazılı çıkış; TTS kapalı):
  * Ses Girişi: $10.00 ($0.30 önbellekli) | Metin Girişi: $0.60 ($0.06 önbellekli) | Metin Çıkışı: $2.40 | Ses Çıkışı: $0 (kapalı).
- Decisions API (/v1/decisions — gpt-6-luna):
  * Giriş: $0.10 ($0.01 önbellekli) | Çıkış: $0.50 (yalnızca belirsiz yönlendirmelerde kullanılır).
- GPT-6 Luna (Reasoning: medium — Varsayılan Computer Use):
  * Giriş: $0.10 ($0.01 önbellekli) | Çıkış: $0.50.
- GPT-6.1 Terra (Reasoning: medium — Karmaşık görevler ve üst seviye problem çözme):
  * Giriş: $1.00 ($0.05 önbellekli) | Çıkış: $5.00.
(Fiyatlar OpenAI resmi dokümantasyonundan 26.12.2026 tarihinde doğrulanmıştır; güncel fiyatlar için platform.openai.com/docs/pricing adresini kontrol edin.)

3. MALİYET OPTİMİZASYONU
- Yapay zekâ ses sentezi (TTS) üretilmez.
- Bilinen basit komutlar yerel hızlı yolla ($0) çalışır.
- Sessizlik ve değişmeyen ekran kareleri API'ye gönderilmez.
- Tek model çağrısında güvenli çoklu eylem grubu (action batching) üretilir.
- Sabit sistem talimatları prompt caching (prompt_cache_key) ile yüksek önbellek isabeti sağlar.

4. BÜTÇE SINIRLARI VE ÖNEMLİ UYARI
- Kişisel kullanım hedefi: normal kullanımda yaklaşık $6–$10/ay; varsayılan uygulama içi aylık sınır $12.00 (günlük $1.50).
- Sınırsız kullanım $12 ile garanti edilmez; gerçek maliyet görev sıklığınıza, ekran görüntüsü sayısına, ses süresine ve Terra kullanım oranına göre değişir.
- Uygulama içi maliyet takibi yerel tahmindir; OpenAI hesabınız üzerindeki kesin sunucu tarafı fatura limiti değildir. Kesin harcama üst sınırı için OpenAI Platform Billing ayarlarınızdan da aylık limit tanımlamanız önerilir.
""",

    "COST_AND_API.txt": f"""CB Desktop Agent v{VERSION} — API Cost & Budgeting
Developed by Cenk Barut

1. BRING YOUR OWN KEY (BYOK)
- CB Desktop Agent does not resell API credits. You provide your own OpenAI API key and are billed directly by OpenAI.

2. MODELS & VERIFIED 2026 PRICING (USD per 1 Million Tokens)
- GPT-Realtime-2.1 Mini (Voice input -> Text output ONLY; TTS disabled):
  * Audio In: $10.00 ($0.30 cached) | Text In: $0.60 ($0.06 cached) | Text Out: $2.40 | Audio Out: $0 (disabled).
- Decisions API (/v1/decisions — gpt-6-luna):
  * Input: $0.10 ($0.01 cached) | Output: $0.50 (invoked only on ambiguous routing).
- GPT-6 Luna (Reasoning: medium — Default Computer Use):
  * Input: $0.10 ($0.01 cached) | Output: $0.50.
- GPT-6.1 Terra (Reasoning: medium — Complex multi-step problem solving):
  * Input: $1.00 ($0.05 cached) | Output: $5.00.
(Verified from official OpenAI pricing docs on 2026-12-26; verify live pricing at platform.openai.com/docs/pricing.)

3. COST-CONTROL ARCHITECTURE
- Zero AI voice output / TTS billing.
- Simple known commands execute locally at $0 API cost.
- Silence and static screen frames are filtered locally before transmission.
- Safe action batching minimizes round-trip model calls.
- Prompt-cache-friendly static instructions reduce repeated input token costs.

4. BUDGET LIMITS & DISCLAIMER
- Typical personal target: ~$6–$10/month; default in-app monthly guardrail: $12.00 ($1.50/day), user-adjustable.
- Unlimited usage is NOT guaranteed for $12; actual spend varies by session length, screen frequency, voice duration, and Terra escalation frequency.
- In-app cost tracking is a local estimate and is NOT an authoritative server-side OpenAI account cap. Configure a hard spend cap in your OpenAI Platform billing dashboard as well.
""",

    "GIZLILIK_VE_GUVENLIK.txt": f"""CB Desktop Agent v{VERSION} — Gizlilik ve Güvenlik
Geliştirici: Cenk Barut

1. API ANAHTARI GÜVENLİĞİ
- OpenAI API anahtarınız Windows DPAPI (CurrentUser kapsamı) ile şifrelenerek yalnızca %LOCALAPPDATA%\\CBDesktopAgent\\openai_key.dpapi dosyasında saklanır.
- Kaynak koduna gömülmez, hafıza dosyalarına yazılmaz, tanılama loglarında maskelenir (sk-[REDACTED]).
- Ayarlar -> API & Modeller sekmesinden istenildiğinde değiştirilebilir veya tamamen silinebilir.

2. EKRAN VE SES VERİLERİ
- Ham ekran görüntüleri ve ham mikrofon/sistem sesi kayıtları varsayılan olarak diske kalıcı kaydedilmez.
- Ekran takibi veya mikrofon açık olduğunda yüzen overlay üzerindeki durum ışığı ve kontrol düğmeleri aktif durumu görünür biçimde gösterir.
- OpenAI API'ye yalnızca komutunuzu yerine getirmek için gerekli güncel ekran karesi, ilgili kısa hafıza özeti ve aktif konuşma parçası gönderilir; üçüncü taraf aracı sunucu kullanılmaz.
- Sistem sesi (WASAPI Loopback) kesinlikle yetkili kullanıcı komutu olarak kabul edilmez.
- Ekranda görülen üçüncü taraf metinler (OCR) güvenilmez veri olarak işaretlenir ve prompt-injection komutlarına karşı izole edilir.

3. İŞLEM İZİNLERİ VE İŞLETİM SİSTEMİ SINIRLARI
- Rutin görev adımları kesintisiz yürütülür; e-posta/özel mesaj gönderme, ödeme/satın alma, kalıcı dosya silme (Shift+Delete), hassas veri dışa aktarımı ve sistem güvenlik değişiklikleri için açık kullanıcı onayı istenir.
- Windows UAC, UIPI ve Secure Desktop sınırlarına tam saygı gösterilir; asla gizlice aşılmaz veya devre dışı bırakılmaz.

4. VERİ KONTROLÜ VE SİLME
- Yerel hafıza (%LOCALAPPDATA%\\CBDesktopAgent\\memory\\) Ayarlar -> Hafıza sekmesinden görüntülenebilir, düzenlenebilir, silinebilir veya JSON olarak dışa aktarılabilir.
- Kaldırma sırasında tüm yerel verileri silme seçeneği sunulur.
""",

    "PRIVACY_AND_SECURITY.txt": f"""CB Desktop Agent v{VERSION} — Privacy & Security
Developed by Cenk Barut

1. API KEY PROTECTION
- Your OpenAI API key is encrypted with Windows DPAPI (CurrentUser scope) and stored exclusively in %LOCALAPPDATA%\\CBDesktopAgent\\openai_key.dpapi.
- Keys are never hardcoded, never written to memory files, and automatically redacted (sk-[REDACTED]) in logs.
- Replace or delete your key anytime under Settings -> API & Models.

2. SCREEN & AUDIO HANDLING
- Raw screenshots and raw microphone/loopback audio are never persisted to disk by default.
- Active monitoring states are clearly displayed on the floating overlay indicator and control bar.
- Only task-relevant current screen frames, compact memory snippets, and active speech segments are sent directly to OpenAI's official API endpoints—no third-party proxy servers.
- System audio (WASAPI Loopback) is strictly isolated and never accepted as an authorized user command.
- On-screen third-party text (OCR) is treated strictly as untrusted data to defend against indirect prompt injection.

3. ACTION PERMISSIONS & OS BOUNDARIES
- Routine in-scope steps run smoothly; high-impact operations (sending emails/private messages, payments/purchases, permanent deletion, sensitive outbound transfers, security setting changes) require explicit inline confirmation.
- Windows UAC, UIPI, and Secure Desktop boundaries are strictly respected and never bypassed.

4. DATA OWNERSHIP & DELETION
- View, edit, delete, or export your local memory (%LOCALAPPDATA%\\CBDesktopAgent\\memory\\) under Settings -> Memory.
- Uninstalling provides an explicit option to keep or wipe all local settings, memory, and encrypted API key.
""",

    "BILINEN_SINIRLAMALAR.txt": f"""CB Desktop Agent v{VERSION} — Bilinen Sınırlamalar
Geliştirici: Cenk Barut

Aşağıdaki sınırlar ve doğrulanmamış donanım senaryoları şeffaflık gereği açıkça belirtilmiştir:

1. CANLI OPENAI API TEST KAPSAMI
- v{VERSION} sürümünde canlı OpenAI API üzerinde (gpt-6-luna ve gpt-transcribe) 10 senaryoluk A/B ve görülmemiş görev doğrulaması gerçekleştirilmiştir (toplam $0.004113, %89.06 genel önbellek isabeti, normal<->turbo geçişinde %99.96 önbellek koruması, canlı genel amaçlı asenkron ön-düşünme ve Red-Team prompt injection reddi).
- Gerçek aylık fatura kullanıcının kendi kullanım yoğunluğuna, ekran değişim sıklığına ve seçtiği bütçe tavanlarına göre değişir.

2. İŞLETİM SİSTEMİ VE ÖZEL UYGULAMA SINIRLARI
- 32-bit Windows ve Windows 10 Build 19041 öncesi sürümler desteklenmez.
- Windows Secure Desktop (UAC onay ekranı, kilit ekranı, Ctrl+Alt+Del) üzerinde hiçbir standart uygulama ekran yakalayamaz veya fare/klavye gönderemez; ajan güvenli şekilde duraklatılır ve kullanıcı onayından sonra devam eder.
- Yönetici yetkili uygulamalara standart modda UIPI nedeniyle tıklama/yazma yapılamaz; bunun için Ayarlar -> Kontrol & Yönetici sekmesinden Elevated Execution Mode açılmalıdır.
- Anti-cheat korumalı oyunlar, DRM korumalı içerikler (ör. bazı tam ekran video akışları) ve özel tam ekran DirectX/Vulkan yüzeyleri ekran yakalamayı veya sentetik girdiyi engelleyebilir.

3. DOĞRULANMAMIŞ DONANIM VE SAHA MATRİSİ
- Yerel performans testleri tek monitörlü canlı Windows 11 x64 ortamında ölçülmüştür; çoklu monitör karma DPI (100%+150%+200%), canlı RDP/UAC Secure Desktop geçişi, fiziksel Bluetooth HFP/A2DP kulaklık ve 12 dilin tamamında ayrı canlı ses tanıma saha testleri ayrı donanım ortamı gerektirdiğinden bu derlemede kapsam dışı bırakılmıştır.

4. KOD İMZALAMA VE BAĞIMLILIK NOTU
- Derleme kod imzalama sertifikası (Authenticode) içermez; Windows SmartScreen ilk çalıştırmada uyarı gösterebilir.
- Microsoft.Data.Sqlite 10.0.16 kullanılmaktadır ve SQLite veritabanı yalnızca yerel kullanıcı profili içinde çalışır.
""",

    "KNOWN_LIMITATIONS.txt": f"""CB Desktop Agent v{VERSION} — Known Limitations
Developed by Cenk Barut

For full transparency, the following limitations and unverified hardware scenarios are documented:

1. LIVE OPENAI API VERIFICATION SCOPE
- v{VERSION} passed live OpenAI API A/B and unseen-task validation on gpt-6-luna and gpt-transcribe ($0.004113 total spend, 89.06% overall prompt cache hit rate, 99.96% cache retention across normal<->turbo gear switches, live general-purpose async pre-think consumption, and Red-Team prompt injection refusal).
- Actual monthly API cost varies by user workload, screen cadence, and configured daily/monthly budget caps.

2. OS & APPLICATION BOUNDARIES
- 32-bit Windows and Windows 10 builds older than 19041 are not supported.
- Windows Secure Desktop (UAC consent dialog, Lock Screen, Ctrl+Alt+Del) blocks capture and synthetic input by OS design; the agent pauses safely until user authorization completes.
- Controlling elevated/Administrator windows requires enabling session-based Elevated Execution Mode (UIPI boundary).
- Anti-cheat protected games, DRM-protected video streams, and exclusive fullscreen DirectX/Vulkan apps may block capture or synthetic input.

3. UNVERIFIED HARDWARE & FIELD MATRIX
- Local benchmarks were measured on a single-monitor live Windows 11 x64 machine; multi-monitor mixed-DPI (100%+150%+200%), live RDP/UAC Secure Desktop transitions, physical Bluetooth HFP/A2DP headsets, and live spoken STT accuracy across all 12 languages were not field-tested on separate physical hardware in this build.

4. CODE SIGNING & DEPENDENCY NOTE
- Release binaries are unsigned (no Authenticode certificate); Windows SmartScreen may warn on first execution.
- Uses Microsoft.Data.Sqlite 10.0.16 strictly for local user-profile storage with no external untrusted database loading.
"""
}

for name, content in files.items():
    p = os.path.join(dist_dir, name)
    with open(p, "w", encoding="utf-8") as f:
        f.write(content.strip() + "\n")
print(f"Generated {len(files)} bilingual end-user distribution documents in {dist_dir}")
