# TME Kontrol Tel Protokolü v1

Tüm çok baytlı tamsayılar **little-endian**. Sabitler `src/Tme.Core/Protocol/Wire.cs` içinde.

## 1. Relay ön-anlaşması (yalnızca relay modunda)
Relay TCP portu varsayılan `47900`. Bağlanan taraf önce tek satır UTF-8 JSON + `\n` gönderir; relay tek satır JSON + `\n` ile yanıt verir.

| Rol | İstek | Yanıt |
|---|---|---|
| Host kontrol bağlantısı | `{"op":"register","id":"123456789","v":1}` | `{"ok":true}` veya `{"ok":false,"err":"id_in_use"}` |
| Controller | `{"op":"connect","id":"123456789","v":1}` | Host hazır olunca `{"ok":true}` sonra **ham bayt köprüsü**; yoksa `{"ok":false,"err":"offline"}` |
| Relay → Host (kontrol hattında) | `{"op":"incoming","token":"<32 hex>","ip":"203.0.113.5"}` | — |
| Host veri bağlantısı (yeni TCP) | `{"op":"accept","token":"<32 hex>","v":1}` | `{"ok":true}` sonra ham bayt köprüsü |
| Keepalive (iki yön, kontrol hattı) | `{"op":"ping"}` | `{"op":"pong"}` |

Controller `ok` aldıktan sonra Bölüm 2 el sıkışması uçtan uca başlar (relay içeriği okuyamaz). Bekleyen bağlantı 15 sn içinde host tarafından kabul edilmezse controller'a `{"ok":false,"err":"timeout"}`.

`incoming.ip` (geriye uyumlu ek alan): controller'ın relay'e görünen IP'si (port yok, IPv4-mapped adres IPv4'e çevrilir). Host bunu kaba kuvvet sınırlaması anahtarı olarak kullanır (uç nokta etiketi `relay/<ip>`); yalnız noktalı IPv4 veya IPv6 kabul edilir. Eski host'lar alanı yok sayar.
Alan yoksa ya da geçersizse (eski relay) tüm relay bağlantıları host başına **ortak** bir anahtarı paylaşır (`relay`). Ortak anahtar kilitlenmez (kilit tüm relay kullanıcılarını dışarıda bırakırdı); art arda 5 hatalı paroladan sonra her deneme parola doğrulamasından önce sıraya girer ve bekler: 1 sn, sonra her hatada iki katı (en çok 60 sn). Eşzamanlı denemeler birbirinin ardına dizilir; başarılı giriş ya da 5 dk hatasız geçen süre sayacı sıfırlar. IP anahtarlarında olağan kural geçerlidir: 5 dk içinde 5 hata → 5 dk kilit.

## 1b. WebSocket taşıma (isteğe bağlı)
Bölüm 2–4 değişmeden bir WebSocket üzerinden de çalışır; WebSocket yalnız ham bayt borusudur (TCP/relay köprüsünün yerine geçer).
- Adres: `ws://` veya `wss://` URL (`WsConnector`). Yol serbesttir; alt protokol kullanılmaz.
- Yalnız **binary** mesaj. Mesaj/parça sınırlarının anlamı yoktur: alıcı tüm binary yükleri sırayla birleştirip bayt akışı olarak okur; boş mesaj akış sonu değildir. Gönderen büyük yazmaları ≤ 64 KiB mesajlara böler. Text mesaj gelirse bağlantı `1003` ile kapatılır.
- Kapanış: normal WebSocket kapanış el sıkışması (`1000`); kapanış çerçevesi alan taraf okumada akış sonu (0) görür ve kapanışı yanıtlar.
- Keepalive: iki taraf 20 sn'de bir ping/pong (tünel boşta zaman aşımına karşı).
- Host tarafı (`WsHostListener`) yalnız `http://127.0.0.1:<port>/` dinler (yönetici izni gerekmez); dışarıya bir tünel (ör. cloudflared) ile açılır. WebSocket olmayan istek `426`.
- Adresin bilinmesi erişim vermez: her bağlantı Bölüm 2 el sıkışmasından (parola + host onayı) geçer.
- Kaba kuvvet sınırlaması anahtarı istemci IP'sidir (port içermez). Bağlantı loopback'ten geliyorsa (tünel) sırayla `CF-Connecting-IP`, sonra `X-Forwarded-For`'un en sağdaki geçerli IP'si kullanılır; loopback dışından gelen bağlantıda başlıklar yok sayılır ve soket adresi kullanılır.

## 2. Güvenli el sıkışma
Kısaltmalar: `C` controller (istemci), `H` host (sunucu).

1. **C → H** `ClientHello`: `"TMEK"` (4) · `version:u16=1` · `flags:u8=0` · `clientPub` (65, P-256 sıkıştırılmamış `0x04||X||Y`) · `clientNonce` (32) ⇒ **4+2+1+65+32 = 104 bayt**.
2. **H → C** `ServerHello`: `"TMEH"` (4) · `version:u16` · `serverPub` (65) · `serverNonce` (32) · `salt` (16) · `iterations:u32` (PBKDF2 tur sayısı, varsayılan 100000) · `hostId` (9 ASCII rakam) ⇒ **4+2+65+32+16+4+9 = 132 bayt**.
3. Her iki taraf:
   - `shared = ECDH(priv, peerPub)` (32 bayt X koordinatı)
   - `pw = PBKDF2-SHA256(UTF8(password), salt, iterations, 32)`
   - `transcript = SHA256(ClientHello || ServerHello)`
   - `okm = HKDF-SHA256(ikm = shared || pw, salt = clientNonce || serverNonce, info = "TME-K v1" || transcript, L = 96)`
   - `kC2S = okm[0..32]`, `kS2C = okm[32..64]`, `kConfirm = okm[64..96]`
4. **C → H** `ClientConfirm` (32): `HMAC-SHA256(kConfirm, "C" || transcript)`
5. H doğrular. Hatalıysa **H → C** `AuthResult` = `0x00` + `reason:u8` (1=parola, 2=reddedildi, 3=kilitli, 4=meşgul) ve bağlantıyı kapatır.
   Doğruysa (ve gerekiyorsa kullanıcı onayından sonra) **H → C** `AuthResult` = `0x01` + `HMAC-SHA256(kConfirm, "H" || transcript)` (32) ⇒ 33 bayt.
6. C sunucu HMAC'ini doğrular. Bundan sonra tüm trafik şifreli kayıtlardır.

> Not: Onay bekleme sırasında H, `AuthResult` göndermeden önce `0x02` (pending, 1 bayt) gönderebilir; C bunu "karşı taraf onay bekliyor" olarak gösterir ve beklemeye devam eder (maks. 60 sn).
> C bu sürede hiçbir şey göndermez. H, `0x02`'den sonra akışta 1 baytlık bir okuma bekletir: okuma akış sonu (EOF) ya da hata verirse C vazgeçmiştir; H onay beklemesini hemen iptal eder (arayüzde `host.incoming.cancelled`, `reason:"peer-cancelled"`). Okuma bir bayt getirirse bayt saklanır ve kayıt katmanının ilk okumasına verilir (veri kaybolmaz).

## 3. Şifreli kayıt katmanı
Her kayıt: `len:u32` (ciphertext+tag uzunluğu) · `ciphertext` · `tag` (16).
- AES-256-GCM, gönderen yönün anahtarı (`kC2S` veya `kS2C`).
- Nonce (12): `0x00000000` (4) · `counter:u64` — her yönde 0'dan başlar, her kayıtta +1. Alıcı beklediği sayacı kullanır (yeniden oynatma koruması).
- Maks. düz metin boyutu: 1 MiB + 16. Daha büyük video kareleri birden çok karo mesajına bölünür (aşağıda).

## 4. Mux mesajı (düz metin kaydın içeriği)
`type:u8` · `channel:u32` · `payload` (kalan bayt)

| Tip | Ad | Kanal | Payload | Öncelik |
|---|---|---|---|---|
| 0x10 | Control | 0 | UTF-8 JSON (`{"type":"..."}`) | Yüksek |
| 0x20 | VideoFrame | 0 | Bkz. §5 | Normal |
| 0x21 | VideoAck | 0 | `frameNo:u32` | Yüksek |
| 0x22 | VideoH264 | 0 | Bkz. §5b | Normal |
| 0x30 | Input | 0 | Bkz. §6 | Yüksek |
| 0x40 | StreamOpen | streamId | UTF-8 JSON `StreamTarget` | Yüksek |
| 0x41 | StreamOpenResult | streamId | `ok:u8` · UTF-8 hata mesajı (ok=0 ise) | Yüksek |
| 0x42 | StreamData | streamId | ham bayt (maks. 32 KiB) | Düşük |
| 0x43 | StreamClose | streamId | `reason:u8` (0=normal,1=hata) | Yüksek |
| 0x44 | StreamCredit | streamId | `bytes:u32` (alıcının işlediği bayt) | Yüksek |
| 0x50 | Ping | 0 | `ticks:i64` | Yüksek |
| 0x51 | Pong | 0 | `ticks:i64` (aynen geri) | Yüksek |

**StreamId:** Açan taraf belirler. Controller tek sayılar (1,3,5…), host çift sayılar (2,4…).
**Akış kontrolü:** Her stream için başlangıç penceresi 256 KiB. Gönderen, alınan kredi kadar ek veri gönderebilir. Alıcı uygulama veriyi okudukça (≥ 64 KiB biriktiğinde) `StreamCredit` yollar.
**Öncelik:** Gönderici kuyruğu Yüksek > Normal > Düşük sırasıyla boşaltır; ancak Düşük kuyruk aç kalmasın diye her 8 yüksek/normal mesajda bir düşük mesaj gönderilir.

### StreamTarget JSON
```json
{"kind":"tcp","host":"192.168.0.10","port":102}
{"kind":"udp","host":"192.168.0.255","port":2222}
{"kind":"serial","port":"COM4","baud":9600,"dataBits":8,"parity":"None","stopBits":"One","handshake":"None"}
{"kind":"ether","nicId":"\\Device\\NPF_{GUID}"}
```
UDP akışı: stream içinde her datagram `len:u16` · `data` olarak çerçevelenir (iki yönde).

#### Ethernet katman 2 köprüsü (`kind:"ether"`)
Uzak bilgisayarın bir fiziksel NIC'ini yerelde sanal bir ağ kartı (TAP-Windows6, "TME Uzak Ağ") gibi gösterir.
İzin: yalnızca karşı tarafın açık rızasıyla (`perms.ether`); izin yoksa `StreamOpenResult` ok=0 ile reddedilir.
`nicId`: host'un döndürdüğü NIC listesindeki kimlik (Npcap aygıt adı). Wi-Fi NIC'leri köprülenemez (`bridgeable=false`).

**NIC envanteri (Control):** controller `{"type":"etherInventory"}` gönderir (welcome'da `permissions.ether=true` ise
kendiliğinden, ayrıca arayüz `ether.getState` istediğinde); host yanıtlar:
```json
{"type":"etherInventory","data":{"allowed":true,
  "nics":[{"id":"\Device\NPF_{GUID}","name":"Ethernet","description":"Intel I219-V","mac":"00:11:22:33:44:55",
           "ipv4":["192.168.1.20"],"speedMbps":1000,"up":true,"bridgeable":true,"reason":null}],
  "drivers":[{"id":"npcap","name":"Npcap","side":"remote","status":"ok|missing|error|unsupported","version":"...","detail":null,"installUrl":"..."}]}}
```
İzin yoksa `{"allowed":false,"nics":[],"drivers":[]}` — NIC listesi sızmaz. Controller bunu yerel `tap` sürücü durumuyla
birleştirip arayüze `EtherState` olarak verir (UI-API §6.3).
**Host göstergesi:** açık her ether stream'i ve uzaktan kullanılan her seri/USB cihaz host arayüzünde oturum satırında
(`host.state.sessions[].activeEther / activeDevices`) gösterilir; stream kapanınca düşer.

Stream içinde her Ethernet çerçevesi iki yönde `len:u16` · `frame` olarak çerçevelenir (`len` = ham L2 çerçeve uzunluğu,
maks. 1522). Host tarafı seçilen NIC'te promiscuous yakalar + enjekte eder; controller tarafı TAP adaptörüne yazar/okur.
Döngü önleme: enjekte edilen çerçevenin karması kısa süre tutulur, promiscuous yakalamada aynı çerçeve görülürse elenir.
MAC öğrenme: hedefi aynı tarafta (cihaz) bilinen unicast çerçeveler köprüye verilmez; broadcast/çok noktaya yayın her
zaman ve biriktirilmeden iletilir (ARP gecikmesi önemli). Öncelik: `StreamData` düşük kuyrukta (bkz. §4).

#### USB ve seri cihazlar (`kind:"serial-bridge"` / `kind:"usbip"`)
Kod: `src/Tme.Core/Devices/`. **İzin:** seri için `perms.serial`, USB için `perms.usb` — karşı tarafın açık rızası
olmadan hiçbir port/cihaz açılmaz; izin hem `HostStreamFactory`'de hem cihaz katmanında denetlenir. Reddetme mesajları
`StreamOpenResult` hata metninde `"[kod] Türkçe açıklama"` biçimindedir; kodlar: `permission-denied`, `unsupported-host`,
`driver-missing`, `busy`, `not-found`, `not-shared`, `failed`.

```json
{"kind":"serial-bridge","port":"COM3","baud":9600,"dataBits":8,"parity":"None","stopBits":"One","handshake":"None"}
{"kind":"usbip","busId":"1-3"}
```

**Cihaz listesi (Control):** controller `{"type":"deviceList"}` gönderir; host `{"type":"devices","data":{...}}` ile yanıtlar
ve envanter (SetupAPI, 2 sn yoklama) ya da uzaktan kullanım değiştikçe kendiliğinden yeniden yollar:
```json
{"devices":[{"deviceId":"serial:COM3","kind":"serial","name":"USB-SERIAL CH340 (COM3)","description":"COM3 · 1A86:7523",
             "port":"COM3","vid":"1A86","pid":"7523","present":true,"inUse":false,"attachedRemote":false},
            {"deviceId":"usb:1-3","kind":"usb","name":"USB-SERIAL CH340","busId":"1-3","vid":"1A86","pid":"7523",
             "present":true,"inUse":false,"attachedRemote":false,"serialPort":"COM3"}],
 "drivers":[{"id":"usbip-host","name":"USB/IP sunucu (usbipd-win)","side":"remote","status":"ok|unsupported","detail":"..."}],
 "serial":true,"usb":false}
```
Yalnız izin verilen türler listelenir. `inUse` = host'ta başkası kullanıyor (bu oturumun kendi bağlantısı `attachedRemote`).
`serialPort`: USB-seri adaptörün (FTDI/CH340/CP210x) COM karşılığı. Host, port açarak "kullanımda mı" yoklaması yapmaz
(DTR'yi oynatıp kartları sıfırlayabilir); meşguliyet açma denemesinde `busy` olarak ortaya çıkar.

**Sanal COM köprüsü (`serial-bridge`):** stream içeriği bant içi çerçevelidir: `type:u8 · len:u16 (LE) · payload`.

| type | Ad | Yön | Payload |
|---|---|---|---|
| 0x01 | Data | iki yön | ham seri bayt |
| 0x02 | Config | C → H | UTF-8 JSON `{"baud":19200,"dataBits":7,"parity":"Even","stopBits":"Two","handshake":"None"}` |
| 0x03 | Lines | iki yön | `u8` bayrak: C→H çıkışlar `RTS 0x01 · DTR 0x02 · BREAK 0x04`; H→C girişler `CTS 0x10 · DSR 0x20 · RI 0x40 · DCD 0x80` |
| 0x04 | Error | H → C | UTF-8 metin (ör. desteklenmeyen baud) |

Ayar/hat değişiklikleri veriyle aynı stream'de sıralı gider (baud değişikliği önceki/sonraki baytlarla karışmaz).
Controller bağlanınca ilk çerçeve Config'dir. Host gerçek portu StreamTarget ayarlarıyla, DTR/RTS kapalı açar; Lines ile
uygular, `PinChanged` ile CTS/DSR/DCD bildirir.
Controller tarafı: com0com (imzalı 2.2.2.0) çiftinin `CNCAn` ucu uygulamaya `COMx` olarak görünür, `\\.\CNCBn` ucunu TME açar
ve com0com escape modunu (`IOCTL_SERIAL_LSRMST_INSERT` + `"c0c"` uzantısı, kaçış baytı `0xFF`) etkinleştirir: uygulamanın
`SetCommState`'i akışa `RBR` (16, `baud:u32`) ve `RLC` (17, `StopBits·Parity·WordLength`) dizileri, `EscapeCommFunction`
RTS/DTR'si `MST` (3) dizisi olarak (bizim CTS/DSR'miz) gelir → Config/Lines çerçevesine çevrilir. Uzak CTS/DSR, bizim
RTS/DTR'mizle yansıtılır (com0com varsayılan pin eşlemesi RTS→CTS, DTR→DSR+DCD). Çift yoksa `setupc install PortName=COMx -`
(COM10–COM29, yönetici gerekir). Sürücü yoksa `drivers[vcom].status = missing` + `installHint`; bağlama `driver-missing`.

**USB/IP (`usbip`):** stream içeriği ham USB/IP'dir (Linux `usbip_protocol`, big-endian, sürüm `0x0111`): ilk mesaj
`OP_REQ_IMPORT(busId)`, yanıt `OP_REP_IMPORT`, sonra `USBIP_CMD_SUBMIT/RET_SUBMIT/CMD_UNLINK/RET_UNLINK`. Host ilk mesajı
denetler: yalnız StreamTarget'taki `busId` için `OP_REQ_IMPORT` kabul edilir (başka cihaz içe aktarılamaz; aksi halde
`OP_REP_IMPORT status=1`). Controller tarafı 127.0.0.1'de geçici bir TCP uç noktası açar ve usbip-win2 VHCI'yi ona bağlatır
(`usbip attach -r 127.0.0.1 -t <port> -b <busId>`); her TCP bağlantısı bir `usbip` stream'idir.

**Kısıt (USB host tarafı):** Windows'ta ücretsiz ve imzalı USB/IP *sunucu* sürücüsü olarak yalnız **usbipd-win** kullanılır
(usbip-win2 yalnız istemci/VHCI sağlar). Host'ta usbipd-win yoksa USB listesi yine SetupAPI'den gelir, `usbip-host`
`unsupported` olur ve bağlama `[unsupported-host]` + Türkçe açıklamayla reddedilir; USB-seri adaptörler seri katmanından
(`serial-bridge`, `serialPort` alanındaki COM) karşılanır. usbipd-win varken cihaz önce paylaşılmalıdır
(`usbipd bind --busid X`, yönetici); host uygulaması yönetici değilse `not-shared` döner. Sürücü kurulumu bu uygulamanın işi değildir.

## 5. VideoFrame payload
```
frameNo:u32 · screenW:u16 · screenH:u16 · flags:u8 · tileCount:u16 ·
  tileCount × { x:u16 · y:u16 · w:u16 · h:u16 · fmt:u8 · len:u32 · data[len] }
```
- `flags` bit0 = keyframe (tüm ekran), bit1 = bu karenin son parçası (bir kare birden çok VideoFrame mesajına bölünebilir; hepsi aynı `frameNo`).
- `fmt`: 1 = JPEG, 2 = PNG, 3 = düz renk (`data` = 4 bayt BGRA).
- Controller her **son parçayı** işledikten sonra `VideoAck(frameNo)` yollar. Host en fazla **2** onaylanmamış kare tutar → doğal adaptif FPS.
- İmleç kareye **çizilmez**; Control `cursor` / `cursorShape` ile ayrı gider (§7).

## 5b. VideoH264 payload
```
frameNo:u32 · w:u16 · h:u16 · flags:u8 · data (H.264 Annex B, başlangıç kodlu)
```
- `flags` bit0 = IDR (anahtar kare), bit1 = son parça. ~900 KiB'tan büyük kareler aynı `frameNo` ile parçalanır.
- IDR karede SPS + PPS her zaman başta bulunur (kodlayıcı vermezse host önbellektekini ekler).
- Kodlayıcı: Media Foundation H.264 — önce donanım MFT (NVENC/QSV/AMF, D3D11), olmazsa yazılım MFT. Main profil,
  B-kare yok, düşük gecikme modu, CBR. Yalnızca ekran değiştiğinde kare üretilir (DXGI kirli bölge).
- Onay `VideoAck(frameNo)` — controller kareyi **çözüp çizdikten** sonra. Uçuştaki kare sınırı FPS'e göre 2–10
  (~150 ms); 1 sn'de onaylanmayan kare kayıp sayılır (akış kilitlenmez).
- Host uyarlaması (AIMD, 500 ms'de bir): onay RTT'si taban + max(40 ms, %50) üstündeyse ya da gönderim kuyruğu
  ~200 ms'lik veriyi aşarsa önce bit hızı (×0,75, taban 1 Mbps), sonra FPS (taban 10), en son ölçek (taban 0,5)
  düşer; sağlıklıyken ters sırayla toparlanır (üst sınırlar `quality` mesajından).

## 6. Input payload
`kind:u8` + alanlar:
| kind | Ad | Alanlar |
|---|---|---|
| 1 | MouseMove | `x:u16 · y:u16` (0–65535, seçili monitöre göre normalize) |
| 2 | MouseButton | `button:u8` (0 sol,1 orta,2 sağ,3 X1,4 X2) · `down:u8` |
| 3 | Wheel | `dx:i16 · dy:i16` (WHEEL_DELTA=120 birimleri) |
| 4 | Key | `scan:u16` (bit 0x100 = extended/E0) · `down:u8` |
| 5 | Text | UTF-8 metin (unicode karakter enjeksiyonu) |
| 6 | SecureAttention | — (Ctrl+Alt+Del; servis olmadan mümkünse) |
| 7 | ReleaseAll | — (tüm basılı tuş/butonları bırak) |

## 7. Control JSON mesajları
Controller → Host:
- `{"type":"hello","name":"PC-ADI","app":"TME-Kontrol/1.0","codecs":["h264","jpeg"]}` — `codecs` çözülebilen
  codec'ler (tercih sırası). Yoksa (v1 controller) host yalnız JPEG karo (`VideoFrame`) yollar.
- `{"type":"codec","codecs":["jpeg"]}` — codec listesini oturum içinde değiştirir (ör. çözücü başarısız).
- `{"type":"selectMonitor","index":0}`
- `{"type":"quality","jpeg":70,"maxFps":30,"scale":1.0,"maxKbps":8000}` (scale: 0.25–1.0; `maxKbps` isteğe bağlı,
  1000–20000, varsayılan 10000 — H.264 uyarlamasının üst sınırları; `jpeg` yalnız JPEG karoda)
- `{"type":"keyframe"}` — JPEG: tam kare; H.264: IDR
- `{"type":"inventory"}` → host `{"type":"inventory","data":{...}}` (bkz. UI-API)
- `{"type":"etherInventory"}` → host `{"type":"etherInventory","data":{...}}` (bkz. §4)
- `{"type":"deviceList"}` → host `{"type":"devices","data":{...}}` (bkz. §4)
- `{"type":"clipboard","text":"..."}`
- `{"type":"bye"}`

Host → Controller:
- `{"type":"welcome","name":"HOST-PC","os":"Windows 11 ...","permissions":{"view":true,"input":true,"tunnel":true,"serial":true,"ether":false,"usb":false},"monitors":[{"index":0,"name":"\\\\.\\DISPLAY1","x":0,"y":0,"w":1920,"h":1080,"primary":true}]}`
- `{"type":"monitors","monitors":[...]}` (değişince)
- `{"type":"inventory","data":{...}}`
- `{"type":"clipboard","text":"..."}`
- `{"type":"permissions","permissions":{...}}` — izinler değişirse (aynı şekil; şu an host oturum içinde değiştirmez).
  İzinler oturum kurulurken kullanıcının onay penceresinde seçtiğidir; `ether` ve `usb` varsayılan kapalıdır. v1 host'ta
  olmayan alan `false` sayılır.
- `{"type":"etherInventory","data":{...}}` (bkz. §4 Ethernet köprüsü)
- `{"type":"devices","data":{...}}` (bkz. §4 USB ve seri cihazlar)
- `{"type":"video","codec":"h264"|"jpeg","hw":true,"encoder":"NVIDIA H.264 Encoder MFT","capture":"dxgi"|"gdi","captureError":null,"adapter":"...","srcW":1920,"srcH":1080,"w":1920,"h":1080}`
  — codec/kodlayıcı/yakalayıcı değişince. `w,h` kodlanan boyut; `srcW,srcH` monitör pikseli.
- `{"type":"vstats","rtt":18,"kbps":4200,"fps":58,"targetKbps":8000,"targetFps":60,"scale":1.0}` — saniyede bir.
- `{"type":"cursor","x":812,"y":440,"v":true}` — imleç konumu (monitör pikseli, monitöre göre), değişince (≤125/sn).
- `{"type":"cursorShape","id":3,"hx":0,"hy":0,"w":32,"h":32,"png":"<base64>"}` — şekil değişince; PNG RGBA,
  `hx,hy` sıcak nokta. Ters çeviren (XOR) imleç pikselleri siyah + beyaz kenarla gelir.
- `{"type":"bye","reason":"..."}`
  — `bye` gönderen taraf (her iki yön) soketi kapatmadan önce gönderim kuyruğunu boşaltır (`Mux.FlushAsync`, en çok 1 sn): bye ve ondan önce kuyruğa alınan her şey kanala yazılmış olur.
