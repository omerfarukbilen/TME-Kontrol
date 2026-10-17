# TME Kontrol v2 — Tasarım (2026-10-17)

Hedef: (1) internet üzerinden çok hızlı uzak ekran kontrolü, (2) uzak bilgisayarın Ethernet, USB ve seri
portlarının yerelde gerçek cihaz gibi görünmesi, (3) arayüzün yeniden tasarımı.
Kullanım: genel uzak masaüstü + uzaktan PLC/makine erişimi, eşit ağırlık. Bağlantı çoğunlukla internet üzerinden.

## Değişmez ilkeler
- Karşı taraftan **açık rıza** (onay penceresi) ve kontrol sırasında host ekranında **görünür gösterge** korunur.
  Gizli/görünmez mod, antivirüs atlatma, onaysız kurulum yok. Kalıcı parola (gözetimsiz) yalnız host sahibinin
  kendi ayarıyla açılır (mevcut davranış).
- Mevcut SecureChannel (ECDH+PBKDF2+AES-GCM) ve Mux katmanı korunur; yeni her şey Mux üzerinde mesaj tipi ya da
  stream olarak taşınır. PROTOKOL.md her değişiklikte güncellenir.
- Her cihaz katmanı sürücü yoksa çökmez: "sürücü kurulu değil" durumunu ve kurulum bağlantısını arayüze bildirir.

## Alt proje 1 — Hızlı ekran
- Yakalama: DXGI Desktop Duplication (GPU'da kalır, dirty rect; durağan ekranda kare yok). GDI yedek.
- Kodlama: Media Foundation H.264 — donanım MFT (NVENC/QSV/AMF), düşük gecikme, B-kare yok, CBR/VBR,
  istek üzerine IDR. Yedek zinciri: yazılım MF H.264 → mevcut JPEG karo.
- İmleç kareye çizilmez; şekil + konum ayrı Control mesajlarıyla gönderilir, yerelde çizilir.
- Çözme: WebView2 WebCodecs `VideoDecoder` (prefer-hardware), canvas'a çizim.
- Uyarlama: kare onay RTT'si ve kuyruk doluluğuna göre bitrate (1–20 Mbps), FPS (≤60), ölçek.
- Girdi: fare hareketi rAF başına birleştirilir.
- Protokol: `VideoH264` mesaj tipi; `hello`'da codec pazarlığı; tüm soketlerde TCP_NODELAY.
- Gösterge: FPS, gecikme ms, kbps, codec + donanım/yazılım bilgisi.

## Alt proje 2 — Arayüz
- Dil: bold sans (serif yok), katı grid ve oran, düz yüzeyler; gradyan, cam/blur, parıltı, emoji ikon,
  rastgele yuvarlak kart yığını yok. Endüstriyel araç hissi: yoğun ama sakin, tek vurgu rengi.
- Ekranlar: Bağlan, Bu Bilgisayar, Oturum (uzak ekran + yan panel: Ekran / Portlar / Cihazlar / Bilgi),
  Ayarlar, onay penceresi. Mock modu korunur.

## Alt proje 3 — Ethernet Katman 2 köprü
- Yerel: TAP-Windows6 sanal adaptörü ("TME Uzak Ağ"); çerçeveler okunur/yazılır.
- Uzak: Npcap ile seçilen fiziksel NIC'de promiscuous yakalama + enjeksiyon.
- Taşıma: Mux stream'i (`kind:"ether"`), her çerçeve `len:u16 · frame`. MAC öğrenme ile gereksiz trafik süzülür.
- Not: Npcap'in ticari dağıtımı OEM lisansı ister; satış öncesi değerlendirilmeli.

## Alt proje 4 — USB + seri sanal cihazlar
- Seri: uzak COM portu yerelde sanal COM çifti (com0com veya eşdeğeri imzalı sürücü) üzerinden görünür;
  baud/parite değişiklikleri karşıya iletilir.
- USB: USB/IP protokolü; yerel tarafta usbip-win2 VHCI. Uzak (Windows) tarafta imzalı ve ücretsiz bir USB/IP
  sunucu sürücüsü bulunamazsa USB-seri cihazlar seri katmanıyla karşılanır ve sınırlama belgelenir.

## Ağ yolu
- Relay (Tme.Relay) simull sunucusunda Docker ile çalışacak şekilde paketlenir; sunucu güvenlik duvarı
  değişikliği kullanıcı onayıyla yapılır.
- Doğrudan yol: relay üzerinden UDP uç nokta değişimi + hole punching + QUIC (System.Net.Quic); başarısızsa relay.

## Test
- Her alt proje kendi birim/loopback testleriyle gelir; mevcut 17 test geçmeye devam eder.
- Uçtan uca: uygulama kendine (127.0.0.1) bağlanır, H.264 görüntü + gecikme göstergesi doğrulanır.
