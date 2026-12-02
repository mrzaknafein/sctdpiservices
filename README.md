# sctdpiservices

Türkiye'deki internet servis sağlayıcıları (Kablonet, TurkNet, Türk Telekom, Turkcell Superonline, mobil hotspot vb.) için **GoodbyeDPI** yönetimini tek bir taşınabilir Windows sistem tepsisi (System Tray) uygulamasına dönüştüren, sıfır harici çalışma zamanı bağımlılıklı (.NET Framework 4.x / C# 5.0) açık kaynak kontrol paneli.

---

## ✨ Özellikler

- **Tek `.exe` Taşınabilir Mimari:** `build.ps1`, resmi `ValdikSS/GoodbyeDPI` (`x86_64` ve `x86` `goodbyedpi.exe`, `WinDivert.dll`, `WinDivert32.sys`, `WinDivert64.sys`) dosyalarını ve `blacklist.txt` listesini tek bir `sctdpiservices.exe` içine gömer. Çalışma anında SHA-256 doğrulamasıyla `%LocalAppData%\sctdpiservices\engine\` altına çıkarır.
- **Sıfır SDK / Harici Runtime Gereksinimi:** Windows 10/11 üzerinde yerleşik gelen `.NET Framework 4.x` (`csc.exe`) ile saniyeler içinde derlenir.
- **Türkiye ISS Profilleri & `.gov.tr` Uyumluluğu:**
  - **Ev İnterneti (Varsayılan — `kablonet`):** Kablonet, TurkNet ve genel sabit hatlar için `-f 2 --set-ttl 5 --max-payload -q --dns-addr 1.1.1.1 --dns-port 53` (devlet/üniversite WAF'larını kıran `-e` / `--reverse-frag` ana profilden dışarıda tutulur).
  - **Türk Telekom Altyapısı (`turktelekom`):** `-6 -q` + OpenDNS (`208.67.222.222:5353`) + görsel CDN'lerini (`rbxcdn.com`, `cloudfront.net`, `amazonaws.com`) bozmayan otomatik türetilmiş çekirdek liste (`blacklist_core.txt`).
  - **Turkcell Superonline (`superonline`):** `-6 --set-ttl 3 -q` + Yandex DNS (`77.88.8.8:1253`) + `--blacklist`.
  - **Mobil Hotspot / Diğer Ağlar (`hotspot`):** `--native-frag --reverse-frag --wrong-seq` + OpenDNS (`:5353`) + `--blacklist`.
  - **Gelişmiş Yedek Profiller:** `TT (SNI + Görsel)`, `TT (Fake + Yandex)`, `TT (Düşük TTL -3)`, `Superonline (-6)`, `Tam Trafik (-5)`, `Ev Güçlendirilmiş (-e 2)`, `Evrensel (-9)`.
- **UAC'siz Otomatik Başlangıç:** Windows Görev Zamanlayıcısı (`\sctdpiservices`, `HighestAvailable`) üzerinden bilgisayar açılışında sessizce başlar.
- **Dahili Bağlantı Testi & Tanı:** Discord, Discord CDN/Media, Roblox API/CDN/Görsel CDN'leri (`tr/t0/t4.rbxcdn.com`), Google ve `.gov.tr` (e-Devlet, MHRS, YÖK, Ankara Üni) uçlarını DNS süresi/IP + TLS süresi ayrımıyla tek tıkla test eder; profil bazlı akıllı öneri sunar.
- **Güvenli Roblox Görsel Önbellek & DNS Temizliği:** Oturum/çerez dosyalarına dokunmadan yalnızca geçici görsel/WebView2 HTTP önbelleğini ve Windows DNS önbelleğini (`ipconfig /flushdns`) temizler.
- **Gizlilik Öncelikli Tasarım:** Herhangi bir kişisel sunucuya veri göndermez. Varsayılan güncelleme kontrolü yalnızca bu GitHub deposundaki SHA-256 imzalı kaynak dosyaları (`version.json`) üzerinden çalışır; tanı raporu panoya kopyalanır (isteğe bağlı olarak kendi sunucunuzu `config.json` içindeki `updateBaseUrl` alanıyla tanımlayabilirsiniz).

---

## 🚀 Tek Tıkla Kurulum (Önerilen)

> **Not:** Bu depo güvenlik ve şeffaflık gereği derlenmiş `.exe` veya üçüncü parti ikili dosyaları içermez. `Kur_ve_Calistir.bat`, resmi `ValdikSS/GoodbyeDPI v0.2.3rc3-2` arşivini **SHA-256 doğrulamasıyla** indirir, yerel `.NET Framework 4.x` (`csc.exe`) ile tek `.exe` olarak derler ve uygulamayı başlatır.

1. Depoyu indirin (`Code` → `Download ZIP` veya `git clone https://github.com/mrzaknafein/sctdpiservices.git`).
2. Klasör içindeki **`Kur_ve_Calistir.bat`** dosyasına çift tıklayın.
   - `goodbyedpi/` klasörü yoksa resmi `ValdikSS/GoodbyeDPI v0.2.3rc3-2` paketi otomatik indirilir ve SHA-256 özeti doğrulanır.
   - `sctdpiservices.exe` derlenir, Yönetici (UAC) izniyle başlatılır ve kurulum penceresi otomatik kapanır.
   - Sistem tepsisi ikonuna **sol tık** ile kompakt kontrol panelini açıp kapatabilirsiniz.
   - Panel içindeki **Bilgisayar açılışında otomatik başlat** anahtarını açtığınızda UAC penceresi çıkmadan açılışta başlar.
   - Çıkarken sağ üstteki **Kapatıp Çık** butonu arka plandaki `goodbyedpi.exe` sürecini temizce sonlandırır.

---

## 🛠️ Manuel Kurulum & Kaynak Koddan Derleme

### 1. Gereksinimler
- Windows 10 veya Windows 11 (x64 / x86)
- Yerleşik `.NET Framework 4.x` (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` — tüm güncel Windows kurulumlarında hazır gelir)
- Resmi [ValdikSS/GoodbyeDPI v0.2.3rc3-2](https://github.com/ValdikSS/GoodbyeDPI/releases/tag/0.2.3rc3) arşivi *(veya `-AutoDownload` parametresi)*

### 2. Adım Adım Kurulum

1. Depoyu klonlayın:
   ```powershell
   git clone https://github.com/mrzaknafein/sctdpiservices.git
   cd sctdpiservices
   ```

2. Tek `.exe` çıktısını derleyin (GoodbyeDPI eksikse otomatik indirip SHA-256 doğrular):
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -AutoDownload
   ```
   *(İsterseniz resmi [GoodbyeDPI v0.2.3rc3-2](https://github.com/ValdikSS/GoodbyeDPI/releases/tag/0.2.3rc3) sürümünü elle indirip `.\goodbyedpi\` klasörüne çıkarabilir veya `-EngineRoot "C:\yol\goodbyedpi-0.2.3rc3-2"` / `$env:GOODBYEDPI_DIR` ile gösterebilirsiniz.)*

3. Oluşan `sctdpiservices.exe` dosyasını **Yönetici olarak** çalıştırın (WinDivert sürücüsü için yönetici yetkisi gereklidir).

---

## ⚙️ İsteğe Bağlı Yapılandırma (`config.json`)

Uygulama ilk açılışta kendi yanına (salt okunursa `%LocalAppData%\sctdpiservices\config.json` içine) `config.json` oluşturur. Örnek şablon için [config.example.json](config.example.json) dosyasına bakabilirsiniz:

```json
{
  "goodbyedpiDir": "",
  "activeProfile": "kablonet",
  "lastNetworkProfile": "kablonet",
  "startMinimized": true,
  "updateBaseUrl": ""
}
```

- `goodbyedpiDir`: Boş bırakılırsa gömülü motor otomatik çıkarılır; özel bir GoodbyeDPI klasörü göstermek isterseniz yol yazabilirsiniz.
- `updateBaseUrl`: Boş bırakılırsa varsayılan olarak bu GitHub deposundan (`version.json`) SHA-256 doğrulamalı kaynak güncellemesi kontrol edilir. Kendi güncelleme/tanı sunucunuzu barındırıyorsanız URL'sini buraya yazabilirsiniz.

---

## 🔍 Doğrulama

Derleme ve yerel canlı uç doğrulaması için:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\test_verify.ps1
```

Teknik mimari kurallar ve ISS değişmezleri için [RULES.md](RULES.md) dosyasına göz atabilirsiniz.

---

## 📄 Lisans

`sctdpiservices` kaynak kodu [MIT Lisansı](LICENSE) altında sunulmaktadır. Gömülerek kullanılan [GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI) (Apache 2.0) ve [WinDivert](https://reqrypt.org/windivert.html) (LGPLv3/GPLv2) ilgili projelerin kendi lisanslarına tabidir.
