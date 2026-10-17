# DEVAM NOTU (oturumlar arası)

Kullanıcı "devam et" dediğinde buradan sürdür. Proje: Windows uzaktan kontrol uygulaması
(ekran görme/kontrol + tüm port erişimi: TCP/UDP/SOCKS5/seri). .NET 8 + WebView2 arayüz.
Kullanım bağlamı MEŞRU: karşı bilgisayardan onay alınır ve kontrol sırasında görünür gösterge vardır
(AnyDesk/RustDesk sınıfı). Bu iş onaylandı; devam et.

## Durum: Faz 1–5 kodu TAMAM, derleniyor, 17/17 test geçiyor. Kalan: GitHub push + son cila.

### İLK İŞ (limit bitince yarıda kaldı): GitHub'da private repo + push
- Kullanıcı GitHub'ı **MCP olarak kurdu**. Yeni oturumda `mcp__github__*` (veya benzeri) araçları
  YÜKLENMİŞ olmalı → ToolSearch "github" ile bul, repo oluştur (private, ad: TME-Kontrol) ve push et.
  MCP tek dosya push ediyorsa tüm çalışma ağacını göndermek için yine de git+gh daha pratik olabilir.
- Alternatif (MCP yoksa): `gh` kuruldu (C:\Program Files\GitHub CLI\gh.exe, v2.102.0) ama **oturum açılmadı**.
- Bu oturumda token/kimlik yoktu ve GitHub MCP araçları henüz görünmüyordu. Yeni oturumda ikisini de yeniden dene.
- Yapılacak (oturum açıldıktan sonra, PATH'e gh ekleyerek):
  ```
  $env:Path += ";C:\Program Files\GitHub CLI"
  gh auth status   # giriş yapılmış mı kontrol et
  gh repo create TME-Kontrol --private --source . --remote origin --push
  ```
- gh hâlâ girişsizse: kullanıcıdan `gh auth login` yapmasını iste VEYA bir Personal Access Token
  (repo yetkili) iste, sonra: `echo <TOKEN> | gh auth login --with-token` ardından repo create.
- Repo adı: TME-Kontrol. Açıklama: "Uzaktan ekran kontrol + port tünelleme (TCP/UDP/SOCKS/seri)".

### Yapıldı (hepsi commit'li, master dalı)
- `src/Tme.Core` — tüm çekirdek:
  - Net/: SecureChannel (ECDH+PBKDF2+HKDF+AES-GCM el sıkışma, karşılıklı HMAC, kaba kuvvet throttle),
    Mux (öncelikli kuyruk, akış kontrollü MuxStream, stream aç/kapa), HostListener, DirectConnector,
    RelayClient (RelayConnector + RelayHostClient), LanDiscovery, HostIdentity.
  - Screen/: Native (P/Invoke), MonitorEnumerator, GdiCapturer (imleç dahil), FrameEncoder (64x64 karo farkı, JPEG/solid).
  - Input/: InputNative (SendInput), InputInjector, InputCodec, ScanCodeMap (JS code→scan).
  - Tunnels/: HostStreamFactory (tcp/udp/serial), SerialStream, DatagramFramingStream, Socks5, TunnelManager, TunnelTypes.
  - Sessions/: Perms, ScreenStreamer (adaptif FPS), HostSession, ControllerSession, HostService (onay akışı),
    ControllerManager, Inventory.
- `src/Tme.Relay` — bağımsız relay sunucu (Linux'ta da çalışır, Tme.Core'a bağımsız).
- `src/Tme.App` — WinForms+WebView2 kabuk (MainForm, Program), LocalBridge (HTTP/WS köprü), AppConfig,
  wwwroot/ (index.html, app.css, app.js, view.js — Claude tarzı tasarım, motion, mock modu).
- `tests/Tme.Core.Tests` — 17 test: handshake, kayıt, mux stream (5MB+20 eşzamanlı), relay uçtan uca,
  ekran yakalama/kodlama, tcp+socks tünel, tam yığın oturum (onay+welcome+video+input).
- Dokümanlar: docs/MIMARI.md, PROTOKOL.md, UI-API.md.

### KALAN CİLA (push'tan sonra, önem sırası)
1. **UI'yi gerçek uygulamada test et**: `dotnet run --project src/Tme.App`. WebView2 runtime kurulu (v155).
   Pencere açılır, "Bu Bilgisayar" sekmesinde ID+parola görünmeli. Mock önizleme tarayıcıda çalışıyordu.
2. **İki örnek loopback testi**: aynı makinede uygulamayı aç, kendi ID'sine/127.0.0.1'e bağlan,
   onay ver, uzak ekranı gör ve fareyi dene. (Host ve controller aynı process; sorun olursa iki ayrı
   derlenmiş exe ile dene.)
3. **README.md yaz** (kök): ne olduğu, kurulum, relay kurulumu, güvenlik notları, kullanım.
4. **Tek dosya yayın**: `dotnet publish src/Tme.App -c Release -r win-x64 -p:PublishSingleFile=true --self-contained false`.
   publish/ .gitignore'da. Relay için: `dotnet publish src/Tme.Relay -c Release`.
5. İnce ayarlar: pano (clipboard) iki yön; USB envanteri (şu an boş); DXGI hızlı yakalama (opsiyonel,
   GDI çalışıyor); seri port tünelini gerçek COM ile dene (COM4/COM6 mevcut).
6. İmza/ikon: app.manifest asInvoker; istenirse uygulama ikonu eklenebilir.

### Önemli kararlar / tuzaklar
- Hızlı ekran (v2 Alt proje 1): `Screen/DxgiCapturer` + `Encoding/` (ad alanı `Tme.Core.Codecs` — `Tme.Core.Encoding`
  olsaydı `System.Text.Encoding` kullanan dosyalar kırılırdı) + `Sessions/RateController`. Vortice 3.8.3 (D3D11/DXGI/MF);
  ICodecAPI Vortice'te yok → `CodecApi.cs` ham vtable.
- Aynı monitörde eşzamanlı ikinci Desktop Duplication alınamaz → ikinci oturum GDI'ya düşer (2 sn'de bir DXGI'yi
  yeniden dener). Ekran testleri bu yüzden `[Collection("Ekran")]` ile sıralı.
- Senkron yazılım H.264 MFT, BEGIN_STREAMING/START_OF_STREAM mesajlarına E_FAIL verebilir → yok sayılır.
- Mux alım tamponu havuza döner: video olay işleyicileri payload'ı kopyalamalı (ControllerSession kopyalıyor).
- Soket ömrü = oturum ömrü: HostListener ve RelayHostClient ham akışı `new NetworkStream(sock, ownsSocket:true)`
  ile devrediyor; handler dönünce dispose ETME (bu bug'ı çözdük, testler bunu yakaladı).
- Protokol byte-tam: PROTOKOL.md'ye sadık kal. Mux stream id: controller tek, host çift.
- Testlerde PBKDF2 iterations=1000 (hız); üretimde 100000.
- Derleme: `dotnet build` (kök). Test: `dotnet test tests/Tme.Core.Tests`.
- git kimliği repoda ayarlı (hakbilen@gmail.com / Teknik2024). autocrlf false.
- Commit sonu: `Co-Authored-By: Claude Opus 4.8 <noreply@anthropic.com>` (oturumun reminder'ına göre güncelle).
