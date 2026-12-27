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
