# TME Kontrol — Mimari ve Faz Planı

Uzaktan ekran görme/kontrol + uzaktan port erişimi (TCP/UDP/SOCKS5 tüm LAN, seri COM/RS232/RS485, çoklu monitör/HDMI çıkışları).

## Teknoloji
- **.NET 8 (net8.0-windows)** — ek kurulum gerekmez, tek exe yayınlanabilir.
- **WebView2** içinde HTML/CSS/JS arayüz (çevrimdışı, CDN yok). Claude benzeri sıcak krem/terrakota tasarım, motion graphics.
- Arayüz ↔ backend: `127.0.0.1` üzerinde token korumalı yerel HTTP + WebSocket köprüsü (`LocalBridge`).

## Projeler
| Proje | Görev |
|---|---|
| `src/Tme.Core` | Protokol, kripto, mux, ekran yakalama/kodlama, girdi enjeksiyonu, tüneller, oturumlar |
| `src/Tme.App` | WinForms + WebView2 kabuğu, yerel köprü, `wwwroot` arayüz |
| `src/Tme.Relay` | NAT arkası için aracı sunucu (uçtan uca şifreli baytları körlemesine aktarır) — Linux'ta da çalışır |
| `tests/Tme.Core.Tests` | Birim + loopback entegrasyon testleri |

## Bağlantı modelleri
1. **Doğrudan (LAN/VPN):** Host TCP `47800` dinler. Controller `IP[:port]` ile bağlanır. LAN keşfi UDP `47801` yayın.
2. **Relay (internet):** Host relay'e kendi 9 haneli ID'si ile kayıt olur, controller ID ile bağlanır. Relay sadece bayt aktarır; şifreleme uçtan uca.

## Güvenlik
- ECDH P-256 + PBKDF2(parola) + HKDF → yön bazlı AES-256-GCM anahtarları; karşılıklı HMAC onayı (bkz. `PROTOKOL.md`).
- Host tarafında **açık rıza**: geçici parola ile gelen bağlantı için onay penceresi (kabul/ret + izinler). Kalıcı parola (gözetimsiz erişim) isteğe bağlı.
- Kontrol edilirken host ekranında görünür gösterge. Hatalı parola denemelerinde gecikme/kilit.
- İzinler: ekran görme, girdi kontrolü, ağ tünelleri, seri port.

## "Bütün portlar" kapsamı
| Port türü | Nasıl |
|---|---|
| Ethernet / ağ | TCP yönlendirme (uzak LAN'daki herhangi bir IP:port, ör. PLC `192.168.0.10:102`), UDP yönlendirme, **SOCKS5 proxy** (uzak ağın tamamı) |
| Seri (COM, RS232/485, USB-seri) | Uzak COM portu yerelde TCP port olarak (raw / RFC2217-benzeri değil, ham akış); com0com ile sanal COM'a bağlanabilir |
| HDMI / DisplayPort / monitörler | Çoklu monitör seçimi, her ekran ayrı görüntülenir |
| Envanter | Uzak makinedeki dinleyen portlar, ağ adaptörleri, COM portları, monitörler, USB cihaz listesi |
| USB cihaz yönlendirme | Çekirdek sürücüsü gerektirir (usbip-win) — v1 kapsamı dışı, envanterde listelenir |

## Fazlar
- **Faz 0 — Sözleşmeler (beyin):** Çözüm iskeleti, `PROTOKOL.md`, `UI-API.md`, `Tme.Core/Protocol` arayüzleri.
- **Faz 1 — Paralel geliştirme (agent'lar):**
  - A: Ağ katmanı — framing, SecureChannel, Mux (öncelikli kuyruk + akış kontrollü stream'ler), relay sunucu/istemci, LAN keşfi.
  - B: Ekran — monitör listesi, GDI yakalama + imleç, karo farkı, JPEG kodlama, adaptif FPS; SendInput enjeksiyonu, DOM code → scan code.
  - C: Tüneller — TCP/UDP dinleyiciler, SOCKS5, seri köprü, host tarafı uç nokta fabrikası, envanter.
  - D: Arayüz — `wwwroot` (Claude tarzı tasarım, motion graphics, mock modu).
- **Faz 2 — Entegrasyon:** HostSession/ControllerSession, LocalBridge, WebView2 kabuğu.
- **Faz 3 — Test & düzeltme:** loopback uçtan uca test, gerçek çalıştırma, ekran görüntüsü doğrulama.
- **Faz 4 — Paketleme:** `dotnet publish` tek dosya, README.
