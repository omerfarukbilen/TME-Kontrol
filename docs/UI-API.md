# Arayüz ↔ Backend Köprü API'si

Uygulama açılınca backend `127.0.0.1:<rastgele port>` üzerinde HTTP sunar ve WebView2'yi
`http://127.0.0.1:<port>/index.html?token=<token>` adresine yönlendirir. Arayüz `token`'ı URL'den okur.

Arayüz `index.html` doğrudan dosya olarak / token'sız açılırsa **mock modu**na geçer (sahte veriyle tüm ekranlar çalışır — tasarım önizlemesi için).

## 1. Ana WebSocket: `ws://127.0.0.1:<port>/ws?token=<token>`
Tüm mesajlar JSON metin.

### İstek / yanıt
UI → backend: `{"id": 12, "cmd": "client.connect", "args": {...}}`
backend → UI: `{"id": 12, "ok": true, "result": {...}}` veya `{"id": 12, "ok": false, "error": "Türkçe hata mesajı"}`

### Olaylar
backend → UI: `{"event": "session.state", "data": {...}}`

## 2. Komutlar
| cmd | args | result |
|---|---|---|
| `app.info` | — | `{version, machineName, os}` |
| `host.getState` | — | `HostState` |
| `host.setSettings` | `Partial<HostSettings>` | `HostState` |
| `host.newPassword` | — | `HostState` |
| `host.respond` | `{requestId, accept, permissions:{view,input,tunnel,serial,ether,usb}}` | `{}` (eksik izin alanı `false`) |
| `host.kick` | `{sessionId}` | `{}` |
| `client.connect` | `{target, password, mode:"auto"\|"direct"\|"relay"\|"tunnel", connectId?}` | `{sessionId}` (bağlanma tamamlanınca; onay bekleme sırasında `session.state` olayları gelir). `connectId`: arayüzün ürettiği deneme kimliği (`client.cancel` için). Başarılı bağlantı son bağlantılara (`history.list`) yazılır |
| `client.cancel` | `{connectId?, target?}` (en az biri) | `{cancelled: number}` — süren bağlanma denemesini iptal eder ("Vazgeç"): soket kapanır, bekleyen `client.connect` `"Bağlantı denemesi iptal edildi."` hatasıyla döner ve geçici oturum için `session.state {state:"failed"}` gelir. `connectId` varsa yalnız o deneme, yoksa o hedefe giden tüm denemeler. Bitmiş deneme için `cancelled: 0` |
| `client.disconnect` | `{sessionId}` | `{}` |
| `client.selectMonitor` | `{sessionId, index}` | `{}` |
| `client.quality` | `{sessionId, jpeg, maxFps, scale, maxKbps}` | `{}` — `maxKbps`: azami bit hızı (kbps); arayüz 1–20 Mbps kaydırıcısından gönderir (varsayılan 10000) |
| `client.sendText` | `{sessionId, text}` | `{}` |
| `client.cad` | `{sessionId}` | `{}` (Ctrl+Alt+Del) |
| `client.clipboard` | `{sessionId, text}` | `{}` |
| `remote.inventory` | `{sessionId}` | `Inventory` |
| `tunnel.list` | — | `Tunnel[]` |
| `tunnel.create` | `TunnelSpec` | `Tunnel` |
| `tunnel.remove` | `{tunnelId}` | `{}` |
| `discovery.list` | — | `Discovered[]` |
| `history.list` | — | `HistoryItem[]` (en yeni başta, en çok 12; `config.json` → `History`, parola **saklanmaz**) |
| `history.remove` | `{target}` | `{}` (kayıt yoksa da `{}`) |
| `settings.get` | — | `AppSettings` |
| `settings.set` | `Partial<AppSettings>` | `AppSettings` |

## 3. Olaylar
| event | data |
|---|---|
| `host.state` | `HostState` |
| `host.incoming` | `{requestId, remoteName, remoteAddress, via:"direct"\|"relay"\|"tunnel"\|"invite", permissions: Perms}` → UI onay penceresi gösterir; `permissions` = `defaultPerms` (ön seçim) |
| `host.incoming.cancelled` | `{requestId, reason}` — istek yanıtlanmadan bitti; `reason`: `"timeout"` (onay süresi 60 sn doldu), `"peer-cancelled"` (controller vazgeçti / bağlantısı koptu; UI "Karşı taraf vazgeçti" der), `"shutdown"` (servis kapandı). UI pencereyi kapatır, kuyruktan çıkarır. Sonraki `host.respond` hata döner |
| `session.state` | `Session` (her değişimde) |
| `session.closed` | `{sessionId, reason}` — `reason` Türkçe, kullanıcıya gösterilir: "Karşı taraf oturumu sonlandırdı" (host kesti), "Karşı taraf uygulamayı kapattı", "Karşı taraf oturumu kapattı" (nedensiz bye), "Bağlantı koptu" (bye'sız EOF/ağ hatası), "Bağlantı bozuldu (geçersiz veri)", "Oturum kapatıldı" (yerel `client.disconnect`) |
| `session.stats` | `{sessionId, fps, kbps, rttMs, frameMs}` (saniyede bir) |
| `tunnel.update` | `Tunnel` |
| `tunnel.removed` | `{tunnelId}` |
| `discovery.update` | `Discovered[]` |
| `clipboard` | `{sessionId, text}` |
| `toast` | `{kind:"info"\|"success"\|"warn"\|"error", text}` |

## 4. Tipler (TypeScript gösterimi)
```ts
type Perms = { view: boolean; input: boolean; tunnel: boolean; serial: boolean; ether: boolean; usb: boolean }; // bkz. §6.1

type HostState = {
  id: string;               // "123456789" (UI "123 456 789" diye gösterir)
  password: string;         // geçici parola, 8 karakter
  listening: boolean; port: number;
  relayConnected: boolean; relayAddress: string;
  lanAddresses: string[];   // ["192.168.1.20", ...]
  settings: HostSettings;
  sessions: { sessionId: string; remoteName: string; remoteAddress: string; since: string; perms: Perms;
              activeEther: { nicId: string; name: string }[];                       // açık Ethernet köprüleri
              activeDevices: { deviceId: string; kind: "serial"|"usb"; name: string }[] // uzaktan kullanılan cihazlar
            }[];
};
type HostSettings = {
  enabled: boolean; port: number; requireConsent: boolean;
  permanentPassword: string | null;   // ayarlıysa onaysız (gözetimsiz) erişim; UI sadece "ayarlı/ayarsız" gösterir — backend "••••" döndürür
  defaultPerms: Perms; allowLanDiscovery: boolean; useRelay: boolean;
};

type Session = {
  sessionId: string; target: string; remoteName: string; os?: string;
  state: "connecting" | "handshake" | "waiting-approval" | "connected" | "closed" | "failed";
  via: "direct" | "relay" | "tunnel" | "invite"; error?: string;
  perms: Perms; monitors: Monitor[]; monitorIndex: number;
};
type Monitor = { index: number; name: string; x: number; y: number; w: number; h: number; primary: boolean };

type TunnelSpec =
  | { sessionId: string; kind: "tcp"; localPort: number; remoteHost: string; remotePort: number; bindAll?: boolean; name?: string }
  | { sessionId: string; kind: "udp"; localPort: number; remoteHost: string; remotePort: number; bindAll?: boolean; name?: string }
  | { sessionId: string; kind: "socks"; localPort: number; bindAll?: boolean; name?: string }
  | { sessionId: string; kind: "serial"; localPort: number; serialPort: string; baud: number; dataBits: number;
      parity: "None"|"Odd"|"Even"|"Mark"|"Space"; stopBits: "One"|"OnePointFive"|"Two"; handshake: "None"|"XOnXOff"|"RequestToSend"; bindAll?: boolean; name?: string };

type Tunnel = TunnelSpec & {
  tunnelId: string; state: "listening" | "error" | "closed"; error?: string;
  connections: number; bytesUp: number; bytesDown: number; // up = yerel→uzak
};

type Inventory = {
  machine: { name: string; os: string; user: string; uptimeSec: number; cpu: string; ramMb: number };
  monitors: Monitor[];
  adapters: { name: string; description: string; mac: string; ipv4: string[]; speedMbps: number; up: boolean; kind: string }[];
  listening: { proto: "tcp"|"udp"; address: string; port: number; pid: number; process: string }[];
  serialPorts: { name: string; description: string }[];
  usb: { name: string; deviceId: string; status: string }[];
  neighbors: { ip: string; mac: string }[];          // ARP tablosu → uzak LAN'daki cihazlar
};

type Discovered = { id: string; name: string; address: string; port: number; lastSeen: string };
type HistoryItem = { target: string; name: string; lastConnected: string; via: "direct"|"relay"|"tunnel" };
type AppSettings = { relayAddress: string; theme: "system"|"light"|"dark"; displayName: string };
```

## 5. Görüntüleme WebSocket'i: `ws://127.0.0.1:<port>/view?token=<token>&session=<sessionId>`
- backend → UI **binary**: 1 bayt mesaj türü + tel payload'ı aynen: `0x20` + `VideoFrame` (§5, JPEG karo) veya
  `0x22` + `VideoH264` (§5b, Annex B H.264).
- backend → UI text: host'tan gelen görüntü control mesajları aynen (PROTOKOL §7): `video`, `vstats`,
  `cursor`, `cursorShape`. Host `video` (codec/kodlayıcı) mesajını oturum başında, ekran soketi açılmadan
  yollar; backend son `video` mesajını oturumda saklar ve soket açılınca ilk mesaj olarak yeniden iletir
  (Bilgi sekmesi "Kodlama" alanı bundan dolar).
- UI → backend text (JSON), düşük gecikme için kısa alanlar:
  - `{"t":"ack","f":frameNo}` — JPEG: son parça çizildiğinde; H.264: VideoDecoder karesi çizildiğinde
  - `{"t":"kf"}` — anahtar kare iste (soket açılınca, çözücü hatasında)
  - `{"t":"codec","c":["jpeg"]}` — çözülebilen codec listesi (WebCodecs yok/sürekli hata → JPEG'e düş)
  - `{"t":"mm","x":0-65535,"y":0-65535}` — rAF başına en fazla bir tane (birleştirilmiş)
  - `{"t":"mb","b":0..4,"d":1|0}`
  - `{"t":"wh","dx":0,"dy":-120}`
  - `{"t":"k","code":"KeyA","d":1|0}` (KeyboardEvent.code; backend scan code'a çevirir)
  - `{"t":"rel"}` — pencere odağı kaybolunca tümünü bırak

### Kare çözme (JS)
```js
// little-endian DataView
frameNo=u32, W=u16, H=u16, flags=u8, n=u16; sonra n karo:
x,y,w,h=u16; fmt=u8; len=u32; data
fmt 1/2 → createImageBitmap(new Blob([data],{type:'image/jpeg'|'image/png'})) → ctx.drawImage(bmp,x,y,w,h)
fmt 3 → fillRect (BGRA)
Canvas boyutu W×H; CSS ile sığdır (object-fit: contain). flags&2 ise tüm karolar çizildikten sonra ack gönder.
```
Fare koordinatı: canvas üzerindeki konumu `0..65535` aralığına normalize et (letterbox payını hesaba kat).

### H.264 çözme (JS, view.js)
`VideoDecoder` (`optimizeForLatency`, `hardwareAcceleration: "prefer-hardware"`, hata olursa `"no-preference"`).
`description` verilmez → Annex B. Codec dizgesi anahtar karedeki SPS'ten: `avc1.PPCCLL`. Parçalı kareler
(`flags` bit1 son parça) birleştirilir; anahtar kare gelene kadar delta kareler atılır. `timestamp = frameNo`,
çıktı karesi çizilince `ack`. 10 sn'de 3 çözücü hatası → `{"t":"codec","c":["jpeg"]}`.

### İmleç
Kareye çizilmez. `cursorShape` (PNG, sıcak nokta) gelince kanvasın CSS `cursor`'ı bu şekle ayarlanır (yerel
imleç gecikmesiz uzak şekli taşır); `cursor` konumu ayrı `#cursorLayer` kanvasında çizilir — fare kanvas
üstündeyken ve uzak konum son gönderilen konumla aynıysa çizilmez (çift imleç olmaz).

### İstatistik (`RemoteScreen.onStats`, saniyede bir)
`{fps, kbps, rttMs, codec: "H.264"|"JPEG", hw, encoder, capture: "dxgi"|"gdi"}` — `rttMs` host'un ölçtüğü
kare→onay süresi (ağ + çözme).

---

## 6. v2 eklemeleri

Arayüz (`wwwroot/app.js`) bu komut ve olayları kullanır; mock modunda (`MockBridge`) sahte veriyle çalışır.
Backend: `Tme.Core/Sessions/PeripheralCommands.cs` (LocalBridge'den çağrılır), oturum başına
`ControllerPeripherals` (controller) ve `HostPeripherals` (host). Eski backend komutu "bilinmeyen komut" hatasıyla
dönerse arayüz ilgili sekmede "Arka uç bu sürümde … desteklemiyor" der ve çökmez. Komutlar oturum bazlıdır; `sessionId`
verilmezse tek açık oturum kullanılır (birden çok oturum varsa hata: "Oturum belirtilmedi."). Hatalar Türkçe metindir.

### 6.1 İzinler (genişletildi)
```ts
type Perms = { view: boolean; input: boolean; tunnel: boolean; serial: boolean; ether: boolean; usb: boolean };
```
- `ether`: Ethernet katman 2 köprüsü. `usb`: USB/IP aktarımı. `serial`: seri port (hem eski seri tünel hem v2 sanal COM).
- Varsayılan (`HostSettings.defaultPerms`): `ether` ve `usb` **kapalı**; yalnız onay penceresinde açıkça seçilirse açılır.
  Host tüm denetimleri oturumun onaylanmış izinlerinden yapar (izinsiz ether/usb stream'i Mux'ta reddedilir).
- Host göstergesi: `HostState.sessions[].activeEther` / `activeDevices` doluysa host ekranı bunu oturum satırında
  gösterir (gizleme seçeneği yoktur); değişince `host.state` olayı gelir.
- Onay penceresinde ve `defaultPerms`'te "USB ve seri" tek anahtardır: arayüz `serial` ve `usb`'yi aynı değerle gönderir.
- `host.respond.permissions`, `host.setSettings.defaultPerms`, `Session.perms`, `HostState.sessions[].perms` bu tipi taşır.
  Eksik alan `false` sayılır. `Session.perms`'te izin `false` ise arayüz ilgili sekmeyi (Köprü / Cihazlar / Tüneller) kapatır.

### 6.2 Sürücü durumu (ortak)
```ts
type DriverStatus = "ok" | "missing" | "outdated" | "installing" | "error" | "unsupported";
type Driver = {
  id: "tap" | "npcap" | "vcom" | "usbip" | "usbip-host" | string;
  name: string;               // "TAP-Windows6 · TME Uzak Ağ", "Npcap", "Sanal COM (com0com)", "USB/IP VHCI (usbip-win2)"
  side: "local" | "remote";   // sürücünün gerektiği makine
  status: DriverStatus;
  version?: string; detail?: string;   // detail: hata/uyarı metni (Türkçe)
  installUrl?: string;        // bilgi amaçlı; kurulum backend'in device.installDriver'ı ile başlatılır
};
```
Arayüz yalnız `side:"local"` ve `missing|outdated|error` olan sürücüye "Kurulum yardımı" bağlantısı gösterir (sonuçtaki `message`/`installHint` ve `installUrl` için "Bağlantıyı kopyala").
`side:"remote"` eksikse "uzak tarafta kurulmalı" yazar.

### 6.3 Ethernet köprüsü
| cmd | args | result |
|---|---|---|
| `ether.getState` | `{sessionId}` | `EtherState` (host'tan NIC listesini de tazeler; yanıt `ether.update` ile) |
| `ether.enable` | `{sessionId?, remoteNicId}` | `EtherState` (genelde `state:"starting"`; tamamlanınca `ether.update`). NIC listede yoksa / `bridgeable=false` / izin yoksa hata |
| `ether.disable` | `{sessionId}` | `EtherState` (`"stopping"` → `"off"`) |

| event | data |
|---|---|
| `ether.update` | `EtherState` (durum değişiminde ve köprü açıkken saniyede bir istatistikle) |

```ts
type EtherState = {
  sessionId: string;
  state: "off" | "starting" | "on" | "stopping" | "error";
  error?: string | null;
  localAdapter: string;          // yerel TAP adaptörünün adı, ör. "TME Uzak Ağ"
  remoteNicId: string | null;    // seçili / köprülenen uzak NIC
  nics: { id: string; name: string; description: string; mac: string; ipv4: string[]; speedMbps: number; up: boolean;
          bridgeable: boolean; reason?: string }[];   // bridgeable=false → reason gösterilir (ör. Wi-Fi)
  drivers: Driver[];             // "tap" (local), "npcap" (remote)
  stats: { bytesUp: number; bytesDown: number; framesUp: number; framesDown: number; macsLearned: number }; // up = yerel→uzak
};
```
Arayüz: herhangi bir sürücü `ok` değilse ve köprü kapalıysa aç/kapa anahtarı devre dışıdır. Köprü açıkken NIC seçimi kilitlidir.

### 6.4 USB ve seri cihazlar
| cmd | args | result |
|---|---|---|
| `device.list` | `{sessionId}` | `DeviceState` |
| `device.attach` | `{sessionId, deviceId, localPort?: string \| null}` | `Device` (`state:"attaching"`; bitince `device.update`) |
| `device.detach` | `{sessionId, deviceId}` | `Device` (`state:"detaching"`) |
| `device.installDriver` | `{driverId}` | `{driverId, name, side, status, installed:false, manual:true, installHint, installUrl, message}` — **kurulum yapmaz/indirmez**; yalnız elle kurulum yönergesi döner (`message`: "… Elle kurun: …"). Arayüz bunu bilgi olarak göstermeli. Bilinmeyen `driverId` → hata |

| event | data |
|---|---|
| `device.update` | `DeviceState` (tam durum; her değişimde) |

```ts
type Device = {
  deviceId: string;
  kind: "serial" | "usb";
  name: string; description?: string;     // ör. "COM3 · 1A86:7523", "busid 1-3 · 0403:6001"
  port?: string;                          // seri: uzak COM adı
  busId?: string; vid?: string; pid?: string;   // usb
  state: "available" | "attaching" | "attached" | "detaching" | "busy" | "error" | "unsupported";
  localPort: string | null;               // bağlıyken: seri → "COM12", usb → "USB port 1"
  error?: string | null;                  // busy/error açıklaması (Türkçe)
};
type DeviceState = { sessionId: string; devices: Device[]; drivers: Driver[] };  // drivers: "vcom", "usbip" (local), "usbip-host" (remote)
```
- `device.attach.localPort`: seri için istenen sanal COM adı (`"COM10"`…`"COM29"`), `null` = backend seçer. USB için yok sayılır.
- Seri: yerelde sanal COM çifti açılır; baud/parite/akış değişiklikleri backend tarafından karşıya iletilir (arayüz baud sormaz).
- Sürücü yoksa (`vcom` veya `usbip`/`usbip-host` `ok` değil) arayüz o türdeki cihazlarda "sürücü yok" gösterir ve bağlamaya izin vermez.

### 6.5 Mevcut olaylara ekler
- `ether.update` ve `device.update` controller oturumu kapanana kadar gelir; köprü açıkken `ether.update` saniyede bir.
- `session.stats` verisine isteğe bağlı `codec: "H.264" | "JPEG"` ve `hw: boolean` eklenebilir; arayüz göstergede "H.264 HW/SW" yazar.
- `RemoteScreen.onStats` sayı (`fps`) **veya** `{fps, rttMs, kbps, codec, hw, frameMs}` nesnesi çağırabilir; ikisi de kabul edilir ve `session.stats` ile birleştirilir.
- `inventory` olayı (mevcut, `ControllerManager.InventoryReceived`) aktif oturuma yazılır; veri `Inventory` tipidir.
- `history.list` / `history.remove` backend'de uygulanmıştır (`AppConfig.History`). Eski backend "bilinmeyen komut"
  dönerse ya da liste boşsa arayüz `localStorage` (`tme-history`) ile çalışır.
- Kapanış nedeni: host oturumu kapatırken `{"type":"bye","reason":"kicked"|"shutdown"}`, controller
  `{"type":"bye","reason":"user"}` yollar; controller bunu `session.closed.reason` Türkçe metnine çevirir (§3).

## 7. Bağlantı bağlantısı (genel adres, Cloudflare tüneli)

Kontrol edilen bilgisayarın sahibi "Bu Bilgisayar" sayfasında **Bağlantı bağlantısı oluştur**'a basar. Backend
yalnız `127.0.0.1`'de bir WebSocket dinleyici (`WsHostListener`) ve `cloudflared` açar, genel `https://` adresi döner.
Sahibi adresi karşı tarafa kendisi iletir; karşı taraf "Bağlan" kutusuna yapıştırıp parolayı girer, host'ta yine onay
penceresi çıkar (`host.incoming.via = "tunnel"`). **Adres tek başına erişim vermez.** Ayrıntı: docs/CLOUDFLARE.md.

- Varsayılan **kapalı**; her uygulama açılışında kapalı başlar (durum saklanmaz, otomatik açılmaz).
- Paylaşım kapalıyken WS dinleyici de kapalıdır. `host.setSettings {enabled:false}` paylaşımı da kapatır;
  `enabled:false` iken `share.start` hata döner.
- Uygulama kapanınca / `HostService.DisposeAsync` cloudflared ve dinleyici kapanır (Job Object ayrıca güvence).
- cloudflared bulunamazsa `state:"missing"`: `installHint` + `installUrl` gösterilir; uygulama **indirmez**.

| cmd | args | result |
|---|---|---|
| `share.getState` | — | `ShareState` |
| `share.start` | — | `ShareState` — en çok ~1,5 sn bekler, sonra o anki durumu döner (genelde `starting`); adres gelince `share.update`. `missing` hemen döner. Açıksa aynı durumu döner |
| `share.stop` | — | `ShareState` (`stopped`); tünelden açılmış oturumlar kopar |
| `share.setPersistent` | `{token, publicUrl, localPort?}` | `ShareState` — kalıcı tünel (kendi Cloudflare hesabı). `publicUrl` `https://` olmalı. `token` boşsa kayıtlı token korunur (yalnız adres değişir). Token DPAPI (CurrentUser) ile şifrelenip `config.json → TunnelTokenProtected`'e yazılır, **hiçbir yanıtta/olayda geri dönmez**. Paylaşım açıksa yeni ayarla yeniden açılır |
| `share.clearPersistent` | — | `ShareState` — token ve adres silinir (sonraki açılış hızlı tünel) |

| event | data |
|---|---|
| `share.update` | `ShareState` — her durum değişiminde; ana WebSocket açılınca da bir kez |

```ts
type ShareState = {
  state: "stopped" | "starting" | "running" | "missing" | "error";
  publicUrl: string | null;      // yalnız running'de: https://<ad>.trycloudflare.com ya da kalıcı adres
  lastError: string | null;      // error'da Türkçe açıklama (token maskeli)
  installHint: string | null;    // missing'de
  installUrl: string | null;     // missing'de: https://github.com/cloudflare/cloudflared/releases/latest
  persistent: boolean;           // kalıcı tünel ayarlı (token kayıtlı)
  persistentUrl: string | null;  // kalıcı tünelin genel adresi
  persistentPort: number;        // kalıcı tünelde panelde yönlendirilecek yerel port (http://127.0.0.1:<port>, varsayılan 47811)
  localPort: number | null;      // açıkken WS dinleyicinin yerel portu (hızlı tünelde rastgele)
};
```

### Controller tarafı
- `client.connect.target` `http://`, `https://`, `ws://`, `wss://` ile başlıyorsa ya da `*.trycloudflare.com` ise
  (veya `mode:"tunnel"`) tünel yolu kullanılır: `https→wss`, `http→ws`, şemasız ad → `wss://`. Ardından normal
  güvenli el sıkışma + parola + host onayı. `Session.via = "tunnel"`, geçmişe hedef adres yazılır (parola yazılmaz).
- Hatalar: tünel/adres hiç yanıt vermezse `"Bağlantı adresine ulaşılamadı. Adresi kontrol edin; tünel kapalı olabilir."`;
  Cloudflare yanıt verip tünele ulaşamazsa (ör. 530) `"Tünel kapalı olabilir: …"`; biçim hatasında `"Bağlantı adresi geçersiz. …"`.
- Arayüz: kutu adresi tanır (yapıştırınca kimlik gibi gruplanmaz, eşit aralıklı yazıyla gösterilir), yol menüsü yerine
  "Tünel" etiketi çıkar, bağlantı çizgisinin ortasında bulut düğümü belirir.
- Host ekranı: paylaşım açıkken (ya da açılırken) en üstte kapatılamayan "Genel bağlantı açık" göstergesi durur.
- Mock modu: `share.*` sahte veriyle çalışır (`starting` → ~2 sn → `running` + örnek adres). `index.html?cf=missing`
  cloudflared yokmuş gibi `missing` durumunu gösterir. Bağlan kutusunda adresinde "kapali" geçen bir tünel adresi
  "ulaşılamadı" hatasını, diğerleri başarılı bağlantıyı taklit eder; paylaşım açıkken "Gelen isteği dene" isteği tünelden gelir.

## 8. Davet (ters bağlantı) ve TME Destek

Kontrol EDEN taraf davet oluşturur; kontrol EDİLEN tarafa yalnız **TME Destek** (tek klasör, kurulum yok, cloudflared
yok) verilir. Edilen taraf adresi yapıştırıp "Bağlan"a basar ve bağlantıyı **dışarı doğru** kendisi kurar (port açmaz).
Taşıma yönü rolleri değiştirmez: el sıkışmada edilen taraf yine **Host** (onay + izin seçimi onda), kontrol eden
**Controller** (el sıkışmayı o başlatır). **Ayrı PIN/parola sorulmaz:** el sıkışmanın gizli girdisi (PBKDF2 → HKDF)
davet kodudur; kodu yalnız iki taraf bilir (kontrol eden üretir, edilen adresin `/r/<kod>` kısmından alır). Doğrudan IP,
relay ve LAN yollarında parola zorunluluğu değişmez. Kod: `Sessions/InviteService.cs`, `Sessions/DestekClient.cs`,
`Sessions/InviteLink.cs`, `Sessions/InviteDns.cs`.

Akış:
1. `invite.create` → yalnız `127.0.0.1`'de WS rendezvous dinleyicisi + cloudflared hızlı tüneli. Adres
   `https://<ad>.trycloudflare.com/r/<kod>`; ad genel DNS'te (DoH, 1.1.1.1) çözülene dek (en çok 25 sn) `starting` kalır.
2. Edilen taraf TME Destek'te adresi yapıştırır → `wss://…/r/<kod>`. Kod doğruysa bağlantı kabul edilir (`connected`)
   ve el sıkışma hemen, davet koduyla başlar (`handshake`).
3. Edilen tarafta yalnız onay penceresi açılır (`host.incoming.via = "invite"`; onay ayardan bağımsız HER ZAMAN sorulur;
   geçici/kalıcı parola bu yolda kabul edilmez) → `waiting-approval` → onaylanırsa `active` (`sessionId` = controller
   oturumu) ve edilen tarafta kaldırılamaz "uzaktan kontrol ediliyor" bandı. Reddedilirse oturum açılmaz (`failed`).
4. Oturum bitince (her iki taraftan) ya da iptal/hata/süre dolumunda tünel + dinleyici kapanır, kod geçersizleşir.

Kurallar:
- Kod 12 karakter (`abcdefghjkmnpqrstuvwxyz23456789`, ≈60 bit), **tek kullanımlık** (ilk geçerli bağlantı tüketir;
  aynı adrese ikinci bağlantı 404) ve **süreli** (15 dk; bağlanılmadan dolarsa `expired`).
- Yanlış kodlu WS isteği yükseltilmeden 404 alır; 20 yanlış denemede davet `failed` ("Çok fazla hatalı deneme").
- Ret / el sıkışmada kod uyuşmazlığı / karşı tarafın vazgeçmesi → `failed`, tünel kapanır; yeni davet gerekir.
  Kaba kuvvet sınırlaması (AuthThrottle) host tarafında aynen işler.
- Güvenlik gerekçesi: kod yaklaşık 60 bit, tek kullanımlık, 15 dakika geçerli ve 20 yanlış denemede iptal; ayrı PIN bunun
  üstüne anlamlı güvenlik eklemiyordu. Kodsuz/yanlış kodlu (çalınmış) adres yükseltme aşamasında 404 alır; kod tüketildikten
  ya da süre dolduktan sonra aynı adres işe yaramaz. Edilen tarafın onayı ve kapatılamaz göstergesi her durumda zorunludur.
  Not: kod adresin yolundadır; tünel sağlayıcısı (Cloudflare kenarı) onu görebilir. Önceki bant dışı PIN'in sağladığı
  tünel sağlayıcısına karşı koruma bu yolda yoktur (onay penceresi korunur).
- Aynı anda tek davet; `invite.create` öncekini kapatır.
- `invite.setPassword` **kaldırıldı** (PIN adımı yok); `invite.create` argüman almaz (`password` verilirse yok sayılır).

| cmd | args | result |
|---|---|---|
| `invite.create` | — | `InviteState` — en çok ~1,5 sn bekler (genelde `starting`), sonrası `invite.update`. `missing` hemen döner |
| `invite.cancel` | — | `InviteState` (`cancelled`) — tünel + dinleyici kapanır; açık davet oturumu da kapanır |
| `invite.getState` | — | `InviteState` |

| event | data |
|---|---|
| `invite.update` | `InviteState` — her durum değişiminde; ana WebSocket açılınca da bir kez (kontrol uygulamasında) |

```ts
type InviteState = {
  state: "idle" | "starting" | "waiting" | "connected" | "handshake" | "waiting-approval" | "active"
       | "closed" | "expired" | "cancelled" | "failed" | "missing";
  url: string | null;          // waiting..active: https://…/r/<kod>
  code: string | null;
  expiresAt: string | null;    // ISO; yalnız bağlanılmadan önce anlamlı
  error: string | null;        // failed/expired: Türkçe açıklama
  sessionId: string | null;    // active: client.* komutlarında kullanılacak oturum
  remoteAddress: string | null;// bağlanan tarafın IP'si (CF-Connecting-IP)
  installHint: string | null;  // missing
  installUrl: string | null;   // missing
};
```

### TME Destek modu (`index.html?mode=destek`)

`TME-Destek.exe` (ya da `TME-Kontrol.exe --destek`) aynı uygulamanın sade kabuğudur: kullanıcının `config.json`'unu
okumaz/yazmaz; dinleyici, relay ve yerel ağ keşfi **kapalı**; onay zorunlu; kalıcı parola yok; varsayılan izinler yalnız
ekran + klavye/fare (köprü, USB/seri, tünel onay penceresinde açıkça işaretlenirse). Köprü yalnız şu komutları kabul eder,
diğerleri hata döner: `app.info` (`mode:"destek"`), `host.getState`, `host.respond`, `host.kick`, `destek.connect`,
`destek.disconnect`, `destek.getState`. Arayüz: büyük adres kutusu + Bağlan → onay penceresi (PIN yok) → kapatılamaz
"Bu bilgisayar uzaktan kontrol ediliyor" bandı (düğmesi "Bağlantıyı kes") + büyük "Bağlantıyı kes". Destek modunda
`HostState.password` her zaman `null` döner (geçici parola gösterilmez/kullanılmaz).

| cmd | args | result |
|---|---|---|
| `destek.connect` | `{url}` | `DestekState` — dışarı wss bağlantısı kurulunca `connected`; ulaşılamazsa `failed` + Türkçe neden. Davet adresi değilse (yol `/r/<kod>` değil, dış adres `http`) hata, bağlantı denenmez |
| `destek.disconnect` | — | `DestekState` (`closed`) — her aşamada: bekleyen onay iptal (`host.incoming.cancelled`), açık oturum sonlandırılır |
| `destek.getState` | — | `DestekState` |

| event | data |
|---|---|
| `destek.update` | `DestekState` — her değişimde; ana WebSocket açılınca da bir kez (Destek modunda) |

```ts
type DestekState = {
  state: "idle" | "connecting" | "connected" | "waiting-approval" | "active" | "closed" | "failed";
  address: string | null;      // davet adresinin ana bilgisayar adı
  error: string | null;        // failed: "Davet geçersiz…", "Davet adresine ulaşılamadı…", "Davet kodu doğrulanamadı…", "Bağlantıyı reddettiniz."
  sessionId: string | null;    // active: host oturumu
};
```

- Otomatik/gizli bağlanma yoktur: bağlantıyı yalnız kullanıcının "Bağlan" tıklaması başlatır; kopunca yeniden denenmez.
- Ad çözümü: işletim sistemi "böyle bir ad yok" derse (yeni tünel adının NXDOMAIN önbelleği) ad DoH ile çözülür; TLS
  sunucu adı ve sertifika doğrulaması değişmez.
- WebView2 çalışma zamanı yoksa açılışta Türkçe yönlendirme gösterilir; uygulama kendisi kurulum yapmaz.
- Dağıtım: `dotnet publish src/Tme.Destek -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/TME-Destek`
  → `TME-Destek.exe` + `wwwroot/` (zip: `dist/TME-Destek.zip`).
- Mock modu: `index.html?mode=destek` (token'sız) sahte akış: geçerli biçimli `…/r/<12 karakter>` adresi → ~1 sn
  "Bağlandı" → ~2,5 sn sonra onay penceresi. Kontrol tarafında "Davet oluştur" → ~2 sn adres → ~6,5 sn "Karşı taraf
  bağlandı" → onay bekleniyor → ~10 sn oturum açık.
