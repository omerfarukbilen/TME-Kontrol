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
| `host.respond` | `{requestId, accept, permissions:{view,input,tunnel,serial}}` | `{}` |
| `host.kick` | `{sessionId}` | `{}` |
| `client.connect` | `{target, password, mode:"auto"\|"direct"\|"relay"}` | `{sessionId}` (bağlanma tamamlanınca; onay bekleme sırasında `session.state` olayları gelir) |
| `client.disconnect` | `{sessionId}` | `{}` |
| `client.selectMonitor` | `{sessionId, index}` | `{}` |
| `client.quality` | `{sessionId, jpeg, maxFps, scale}` | `{}` |
| `client.sendText` | `{sessionId, text}` | `{}` |
| `client.cad` | `{sessionId}` | `{}` (Ctrl+Alt+Del) |
| `client.clipboard` | `{sessionId, text}` | `{}` |
| `remote.inventory` | `{sessionId}` | `Inventory` |
| `tunnel.list` | — | `Tunnel[]` |
| `tunnel.create` | `TunnelSpec` | `Tunnel` |
| `tunnel.remove` | `{tunnelId}` | `{}` |
| `discovery.list` | — | `Discovered[]` |
| `history.list` | — | `HistoryItem[]` |
| `history.remove` | `{target}` | `{}` |
| `settings.get` | — | `AppSettings` |
| `settings.set` | `Partial<AppSettings>` | `AppSettings` |

## 3. Olaylar
| event | data |
|---|---|
| `host.state` | `HostState` |
| `host.incoming` | `{requestId, remoteName, remoteAddress, via:"direct"\|"relay"}` → UI onay penceresi gösterir |
| `session.state` | `Session` (her değişimde) |
| `session.closed` | `{sessionId, reason}` |
| `session.stats` | `{sessionId, fps, kbps, rttMs, frameMs}` (saniyede bir) |
| `tunnel.update` | `Tunnel` |
| `tunnel.removed` | `{tunnelId}` |
| `discovery.update` | `Discovered[]` |
| `clipboard` | `{sessionId, text}` |
| `toast` | `{kind:"info"\|"success"\|"warn"\|"error", text}` |

## 4. Tipler (TypeScript gösterimi)
```ts
type Perms = { view: boolean; input: boolean; tunnel: boolean; serial: boolean };

type HostState = {
  id: string;               // "123456789" (UI "123 456 789" diye gösterir)
  password: string;         // geçici parola, 8 karakter
  listening: boolean; port: number;
  relayConnected: boolean; relayAddress: string;
  lanAddresses: string[];   // ["192.168.1.20", ...]
  settings: HostSettings;
  sessions: { sessionId: string; remoteName: string; remoteAddress: string; since: string; perms: Perms }[];
};
type HostSettings = {
  enabled: boolean; port: number; requireConsent: boolean;
  permanentPassword: string | null;   // ayarlıysa onaysız (gözetimsiz) erişim; UI sadece "ayarlı/ayarsız" gösterir — backend "••••" döndürür
  defaultPerms: Perms; allowLanDiscovery: boolean; useRelay: boolean;
};

type Session = {
  sessionId: string; target: string; remoteName: string; os?: string;
  state: "connecting" | "handshake" | "waiting-approval" | "connected" | "closed" | "failed";
  via: "direct" | "relay"; error?: string;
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
type HistoryItem = { target: string; name: string; lastConnected: string; via: "direct"|"relay" };
type AppSettings = { relayAddress: string; theme: "system"|"light"|"dark"; displayName: string };
```

## 5. Görüntüleme WebSocket'i: `ws://127.0.0.1:<port>/view?token=<token>&session=<sessionId>`
- backend → UI **binary**: Tel protokolü §5 `VideoFrame` payload'ı **aynen** (değiştirilmeden).
- backend → UI text: `{"t":"cursor","x":..,"y":..}` (isteğe bağlı)
- UI → backend text (JSON), düşük gecikme için kısa alanlar:
  - `{"t":"ack","f":frameNo}` — son parçalı kare çizildiğinde
  - `{"t":"mm","x":0-65535,"y":0-65535}`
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
