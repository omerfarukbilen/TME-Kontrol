/* TME Kontrol arayüz mantığı.
   URL'de ?token= varsa yerel köprüye (ws) bağlanır; yoksa mock modu (sahte veriyle tüm ekranlar). */
(function () {
  "use strict";
  const $ = (s, r = document) => r.querySelector(s);
  const $$ = (s, r = document) => [...r.querySelectorAll(s)];
  const token = new URLSearchParams(location.search).get("token");
  // TME Destek: kontrol EDİLEN tarafın sade kabuğu (yalnız davete bağlan + onay + gösterge + kes).
  const destekMode = new URLSearchParams(location.search).get("mode") === "destek";
  if (destekMode) { document.body.classList.add("mode-destek"); document.title = "TME Destek"; $("#destek").hidden = false; }
  // Bağlantı adresi mi (bağlantı bağlantısı): http(s)://, ws(s):// ya da *.trycloudflare.com. Backend ile aynı kural.
  function isTunnelTarget(t) {
    t = String(t || "").trim();
    if (/^(https?|wss?):\/\//i.test(t)) return true;
    return /\.trycloudflare\.com$/i.test(t.split("/")[0].split(":")[0]);
  }

  // ======================================================================
  // Köprü
  // ======================================================================
  class WsBridge {
    constructor(token) {
      this.token = token; this.seq = 1; this.pending = new Map(); this.handlers = {};
      this.ready = new Promise((res) => (this._ready = res));
      this._open();
    }
    _open() {
      // nosemgrep: javascript.lang.security.detect-insecure-websocket.detect-insecure-websocket -- yerel köprü yalnız 127.0.0.1'de (aynı makine, token'lı); dış trafik bu soketten geçmez
      this.ws = new WebSocket(`ws://${location.host}/ws?token=${encodeURIComponent(this.token)}`);
      this.ws.onopen = () => this._ready();
      this.ws.onmessage = (e) => {
        let m; try { m = JSON.parse(e.data); } catch { return; }
        if (m.id && this.pending.has(m.id)) {
          const { resolve, reject } = this.pending.get(m.id); this.pending.delete(m.id);
          m.ok ? resolve(m.result) : reject(new Error(m.error || "hata"));
        } else if (m.event) this._emit(m.event, m.data);
      };
      this.ws.onclose = () => setTimeout(() => this._open(), 1500);
    }
    send(cmd, args) {
      // client.connect karşı tarafın onayını bekler: host 60 sn, backend el sıkışması 75 sn sınırlı.
      const timeoutMs = cmd === "client.connect" ? 90000 : 20000;
      return new Promise((resolve, reject) => {
        if (!this.ws || this.ws.readyState !== 1) { reject(new Error("köprü bağlı değil")); return; }
        const id = this.seq++; this.pending.set(id, { resolve, reject });
        this.ws.send(JSON.stringify({ id, cmd, args: args || {} }));
        setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); reject(new Error("zaman aşımı")); } }, timeoutMs);
      });
    }
    on(ev, cb) { (this.handlers[ev] = this.handlers[ev] || []).push(cb); }
    _emit(ev, data) { (this.handlers[ev] || []).forEach((cb) => cb(data)); }
    // nosemgrep: javascript.lang.security.detect-insecure-websocket.detect-insecure-websocket -- yerel köprü (127.0.0.1, token'lı); uzak ekran verisi buraya şifreli kanaldan çözülmüş gelir
    viewUrl(sid) { return `ws://${location.host}/view?token=${encodeURIComponent(this.token)}&session=${encodeURIComponent(sid)}`; }
    isMock() { return false; }
  }

  // ---------- Mock: tasarım önizlemesi; v2 komutlarını da taklit eder ----------
  class MockBridge {
    constructor() {
      this.handlers = {}; this.ready = Promise.resolve(); this.tunnels = {}; this.ether = {}; this.dev = {};
      this.host = {
        id: "482910375", password: "K7MXQ9PA", listening: true, port: 47800,
        relayConnected: true, relayAddress: "relay.ornek.com:47900",
        lanAddresses: ["192.168.1.24", "10.0.0.5"],
        settings: { enabled: true, port: 47800, requireConsent: true, permanentPassword: null,
          defaultPerms: { view: true, input: true, tunnel: false, serial: false, ether: false, usb: false },
          allowLanDiscovery: true, useRelay: true },
        sessions: [],
      };
      this.peers = [
        { id: "111222333", name: "ATOLYE-PC", address: "192.168.1.31", port: 47800, lastSeen: new Date().toISOString() },
        { id: "444555666", name: "SAHA-LAPTOP", address: "192.168.1.52", port: 47800, lastSeen: new Date(Date.now() - 95000).toISOString() },
        { id: "707808909", name: "HAT2-HMI", address: "192.168.1.70", port: 47800, lastSeen: new Date(Date.now() - 420000).toISOString() },
      ];
      setTimeout(() => this._emit("discovery.update", this.peers), 500);
      // Bağlantı bağlantısı (genel adres). ?cf=missing → cloudflared kurulu değilmiş gibi.
      this.cfMissing = new URLSearchParams(location.search).get("cf") === "missing";
      this.share = { state: "stopped", publicUrl: null, lastError: null, installHint: null, installUrl: null,
        persistent: false, persistentUrl: null, persistentPort: 47811, localPort: null };
    }
    _shareSet(patch) { Object.assign(this.share, patch); this._emit("share.update", this._clone(this.share)); }
    _inv(p) { this.invite = Object.assign({ state: "idle" }, this.invite, p); this._emit("invite.update", this._clone(this.invite)); return this._clone(this.invite); }
    _ds(p) { this.destek = Object.assign({ state: "idle" }, this.destek, p); this._emit("destek.update", this._clone(this.destek)); return this._clone(this.destek); }
    on(ev, cb) { (this.handlers[ev] = this.handlers[ev] || []).push(cb); }
    _emit(ev, d) { (this.handlers[ev] || []).forEach((cb) => cb(d)); }
    viewUrl() { return "mock"; }
    isMock() { return true; }
    _later(ms, fn) { setTimeout(fn, ms); }
    _clone(o) { return JSON.parse(JSON.stringify(o)); }

    _etherFor(sid) {
      return this.ether[sid] || (this.ether[sid] = {
        sessionId: sid, state: "off", remoteNicId: "nic1", localAdapter: "TME Uzak Ağ", error: null,
        nics: [
          { id: "nic0", name: "Ethernet", description: "Intel I219-LM", mac: "3C:52:82:1A:9F:04", ipv4: ["192.168.1.31"], speedMbps: 1000, up: true, bridgeable: true },
          { id: "nic1", name: "Ethernet 2 · Makine ağı", description: "Realtek USB GbE", mac: "00:E0:4C:68:01:2B", ipv4: ["10.10.0.5"], speedMbps: 100, up: true, bridgeable: true },
          { id: "nic2", name: "Wi-Fi", description: "Intel Wi-Fi 6 AX201", mac: "A4:C3:F0:11:22:33", ipv4: [], speedMbps: 0, up: false, bridgeable: false, reason: "Kablosuz kart katman 2 köprüsünü desteklemez" },
        ],
        drivers: [
          { id: "tap", name: "TAP-Windows6 · TME Uzak Ağ", side: "local", status: "ok", version: "9.24.7" },
          { id: "npcap", name: "Npcap", side: "remote", status: "ok", version: "1.79" },
        ],
        stats: { bytesUp: 0, bytesDown: 0, framesUp: 0, framesDown: 0, macsLearned: 0 },
      });
    }
    _devFor(sid) {
      return this.dev[sid] || (this.dev[sid] = {
        sessionId: sid,
        devices: [
          { deviceId: "ser-com3", kind: "serial", name: "USB-SERIAL CH340", description: "COM3 · 1A86:7523", port: "COM3", state: "available", localPort: null },
          { deviceId: "ser-com1", kind: "serial", name: "Communications Port", description: "COM1 · yerleşik", port: "COM1", state: "available", localPort: null },
          { deviceId: "usb-1-3", kind: "usb", name: "PLC programlama kablosu", description: "busid 1-3 · 0403:6001", busId: "1-3", vid: "0403", pid: "6001", state: "available", localPort: null },
          { deviceId: "usb-1-7", kind: "usb", name: "HID barkod okuyucu", description: "busid 1-7 · 05E0:1200", busId: "1-7", vid: "05E0", pid: "1200", state: "busy", localPort: null, error: "Uzak tarafta bir uygulama kullanıyor" },
        ],
        drivers: [
          { id: "vcom", name: "Sanal COM (com0com)", side: "local", status: "ok", version: "3.0.0" },
          { id: "usbip", name: "USB/IP VHCI (usbip-win2)", side: "local", status: "missing", installUrl: "https://github.com/vadimgrn/usbip-win2/releases" },
          { id: "usbip-host", name: "USB/IP sunucu", side: "remote", status: "ok", version: "0.9.7" },
        ],
      });
    }

    async send(cmd, a = {}) {
      await new Promise((r) => setTimeout(r, 60));
      switch (cmd) {
        case "app.info": return { version: "2.0.0-önizleme", machineName: "BENIM-PC", os: "Windows 11 Pro 24H2" };
        case "host.getState": return this.host;
        case "host.newPassword":
          this.host.password = Array.from({ length: 8 }, () => "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"[Math.random() * 32 | 0]).join("");
          return this.host;
        case "host.setSettings": Object.assign(this.host.settings, a); this.host.listening = this.host.settings.enabled; return this.host;
        case "host.respond":
          if (this._lastReq && this._lastReq.requestId === a.requestId) {
            if (this._lastReq.answered) throw new Error("Bu bağlantı isteği artık geçerli değil (süresi doldu ya da vazgeçildi).");
            this._lastReq.answered = true;
          }
          if (a.accept) {
            const req = this._lastReq || {};
            const hs = { sessionId: "h" + Date.now(), remoteName: req.remoteName || "UZAK", remoteAddress: req.remoteAddress || "", since: new Date().toISOString(), perms: a.permissions, activeEther: [], activeDevices: [] };
            this.host.sessions.push(hs);
            this._emit("host.state", this.host);
            // Örnek: karşı taraf izin verilen köprüyü / cihazı birkaç saniye sonra kullanmaya başlar.
            const p = a.permissions || {};
            if (p.ether) this._later(1800, () => { hs.activeEther = [{ nicId: "nic1", name: "Ethernet 2 · Makine ağı" }]; this._emit("host.state", this.host); });
            if (p.serial || p.usb) this._later(3000, () => {
              hs.activeDevices = [p.usb ? { deviceId: "usb-1-3", kind: "usb", name: "PLC programlama kablosu" } : { deviceId: "ser-com3", kind: "serial", name: "USB-SERIAL CH340" }];
              this._emit("host.state", this.host);
            });
            if (this.destek && this.destek.state === "waiting-approval") this._ds({ state: "active", sessionId: hs.sessionId });
          } else if (this.destek && this.destek.state === "waiting-approval") this._ds({ state: "failed", error: "Bağlantıyı reddettiniz." });
          return {};
        case "host.kick":
          this.host.sessions = this.host.sessions.filter((s) => s.sessionId !== a.sessionId);
          this._emit("host.state", this.host);
          if (this.destek && this.destek.state === "active") this._ds({ state: "closed", sessionId: null });
          return {};
        // ---- Davet (kontrol eden) ----
        case "invite.getState": return this._clone(this.invite || { state: "idle" });
        case "invite.create":
          this._inv({ state: "starting", url: null, code: null, error: null, sessionId: null, expiresAt: null });
          this._later(1800, () => this.invite.state === "starting" && this._inv({ state: "waiting", code: "k7mxq9pa2bcd",
            url: "https://sakin-nehir-ornek-tepe.trycloudflare.com/r/k7mxq9pa2bcd", expiresAt: new Date(Date.now() + 900000).toISOString() }));
          this._later(6500, () => this.invite.state === "waiting" && this._inv({ state: "connected", remoteAddress: "176.88.140.23" }));
          return this._clone(this.invite);
        case "invite.setPassword":
          if (!this.invite || !["waiting", "connected"].includes(this.invite.state)) throw new Error("Parola girilecek açık bir davet yok.");
          this._inv({ state: "waiting-approval", hasPassword: true });
          this._later(2200, () => {
            if (this.invite.state !== "waiting-approval") return;
            const sid = "mockinv" + Date.now();
            this._emit("session.state", { sessionId: sid, target: this.invite.url, remoteName: "MUHASEBE-PC", os: "Windows 11 Pro 23H2", state: "connected", via: "invite",
              perms: { view: true, input: true, tunnel: false, serial: false, ether: false, usb: false },
              monitors: [{ index: 0, name: "DISPLAY1", x: 0, y: 0, w: 1920, h: 1080, primary: true }], monitorIndex: 0 });
            this._inv({ state: "active", sessionId: sid, expiresAt: null });
          });
          return this._clone(this.invite);
        case "invite.cancel":
          if (this.invite && this.invite.sessionId && this.invite.state === "active") this._emit("session.closed", { sessionId: this.invite.sessionId, reason: "davet kapatıldı" });
          return this._inv({ state: this.invite && this.invite.state !== "idle" ? "cancelled" : "idle", url: null, code: null, expiresAt: null });
        // ---- TME Destek (kontrol edilen) ----
        case "destek.getState": return this._clone(this.destek || { state: "idle" });
        case "destek.connect": {
          if (!/\/r\/[a-z2-9]{12}\/?$/i.test(String(a.url || "").trim())) throw new Error("Bu bir davet adresi değil. Destek veren kişinin gönderdiği adresi olduğu gibi yapıştırın (…/r/ ile biten kodlu adres).");
          const address = String(a.url).trim().replace(/^\w+:\/\//, "").split("/")[0];
          this._ds({ state: "connecting", address, error: null, sessionId: null });
          this._later(900, () => this.destek.state === "connecting" && this._ds({ state: "connected" }));
          this._later(4200, () => {
            if (this.destek.state !== "connected") return;
            this._ds({ state: "waiting-approval" });
            const req = this._lastReq = { requestId: "r" + Date.now(), remoteName: address, remoteAddress: address, via: "invite", permissions: { view: true, input: true, tunnel: false, serial: false, ether: false, usb: false } };
            this._emit("host.incoming", req);
          });
          return this._clone(this.destek);
        }
        case "destek.disconnect":
          if (this._lastReq && !this._lastReq.answered && this.destek && this.destek.state === "waiting-approval") { this._lastReq.answered = true; this._emit("host.incoming.cancelled", { requestId: this._lastReq.requestId, reason: "peer-cancelled" }); }
          if (this.host.sessions.length) { this.host.sessions = []; this._emit("host.state", this.host); }
          return this._ds({ state: this.destek && this.destek.state !== "idle" ? "closed" : "idle", sessionId: null });
        case "settings.get": return { relayAddress: this.host.relayAddress, theme: "system", displayName: "BENIM-PC" };
        case "settings.set": return a;
        case "discovery.list": return this.peers;
        case "history.list": return [
          { target: "111222333", name: "ATOLYE-PC", lastConnected: new Date(Date.now() - 3600e3 * 3).toISOString(), via: "direct" },
          { target: "903441207", name: "ANKARA-SCADA", lastConnected: new Date(Date.now() - 86400e3 * 2).toISOString(), via: "relay" },
          { target: "10.10.0.12", name: "PRES-3", lastConnected: new Date(Date.now() - 86400e3 * 9).toISOString(), via: "direct" },
        ];
        case "history.remove": return {};
        case "share.getState": return this._clone(this.share);
        case "share.start": {
          if (this.share.state === "running" || this.share.state === "starting") return this._clone(this.share);
          clearTimeout(this._shareTimer);
          if (this.cfMissing) {
            this._shareSet({ state: "missing", publicUrl: null, localPort: null, lastError: null,
              installHint: "cloudflared bulunamadı. Cloudflare'in resmi indirme sayfasından Windows için \"cloudflared-windows-amd64.exe\" dosyasını indirip adını \"cloudflared.exe\" yapın ve uygulama klasörüne ya da %LOCALAPPDATA%\\TME-Kontrol\\ klasörüne koyun (veya PATH'teki bir klasöre kurun). Uygulama bu aracı kendisi indirmez.",
              installUrl: "https://github.com/cloudflare/cloudflared/releases/latest" });
            return this._clone(this.share);
          }
          this._shareSet({ state: "starting", publicUrl: null, lastError: null, installHint: null, installUrl: null, localPort: 52417 });
          this._shareTimer = setTimeout(() => this._shareSet({ state: "running",
            publicUrl: this.share.persistent ? this.share.persistentUrl : "https://sakin-nehir-ornek-tepe.trycloudflare.com" }), 2200);
          return this._clone(this.share);
        }
        case "share.stop":
          clearTimeout(this._shareTimer);
          this._shareSet({ state: "stopped", publicUrl: null, localPort: null, lastError: null, installHint: null, installUrl: null });
          return this._clone(this.share);
        case "share.setPersistent": {
          // Önizleme token'ı saklamaz; yalnız adresi ve "ayarlı" bilgisini tutar (gerçek backend DPAPI ile şifreler).
          if (!a.token && !this.share.persistent) throw new Error("Tünel token'ı gerekli.");
          if (!/^https:\/\/[^\s/]+/i.test(a.publicUrl || "")) throw new Error("Genel adres https:// ile başlayan tam bir adres olmalı.");
          this._shareSet({ persistent: true, persistentUrl: a.publicUrl.replace(/\/+$/, "") });
          return this._clone(this.share);
        }
        case "share.clearPersistent":
          this._shareSet({ persistent: false, persistentUrl: null });
          return this._clone(this.share);
        case "client.connect": return this._connect(a);
        case "client.cancel": {
          const hit = Object.entries(this.attempts || {}).filter(([id, x]) => a.connectId ? id === a.connectId : x.target === a.target);
          hit.forEach(([, x]) => x.cancel());
          return { cancelled: hit.length };
        }
        case "client.disconnect":
          this._later(100, () => this._emit("session.closed", { sessionId: a.sessionId, reason: "kapatıldı" })); return {};
        case "client.selectMonitor": return {};
        case "remote.inventory":
          this._later(500, () => this._emit("inventory", {
            machine: { name: "ATOLYE-PC", os: "Windows 11 Pro 23H2", user: "operator", uptimeSec: 273600, cpu: "Intel Core i5-10500T", ramMb: 16384 },
            adapters: this._etherFor(a.sessionId).nics.map((n) => ({ name: n.name, description: n.description, mac: n.mac, ipv4: n.ipv4, speedMbps: n.speedMbps, up: n.up, kind: "ethernet" })),
            listening: [{ proto: "tcp", address: "0.0.0.0", port: 502, pid: 2140, process: "modbus-gw" }, { proto: "tcp", address: "0.0.0.0", port: 3389, pid: 1100, process: "svchost" }, { proto: "udp", address: "0.0.0.0", port: 1740, pid: 3020, process: "CODESYSControl" }],
            serialPorts: [{ name: "COM1", description: "Communications Port" }, { name: "COM3", description: "USB-SERIAL CH340" }],
            usb: [], neighbors: [{ ip: "10.10.0.20", mac: "00:1B:1B:4A:10:02" }, { ip: "10.10.0.21", mac: "00:1B:1B:4A:10:7F" }, { ip: "192.168.1.1", mac: "F4:EC:38:0A:00:01" }],
          }));
          return {};
        case "tunnel.list": {
          const l = this.tunnels[a.sessionId] || [];
          l.forEach((t) => { if (t.connections) { t.bytesUp += 900 + (Math.random() * 400 | 0); t.bytesDown += 2400 + (Math.random() * 900 | 0); } });
          return this._clone(l);
        }
        case "tunnel.create": {
          if (a.kind !== "socks" && (!a.remoteHost || !a.remotePort)) throw new Error("Uzak host ve port gerekli");
          const t = { tunnelId: "t" + Date.now(), ...a, localPort: a.localPort || 15000 + (Math.random() * 900 | 0), state: "listening", connections: 1, bytesUp: 0, bytesDown: 0 };
          (this.tunnels[a.sessionId] = this.tunnels[a.sessionId] || []).push(t);
          return t;
        }
        case "tunnel.remove":
          this.tunnels[a.sessionId] = (this.tunnels[a.sessionId] || []).filter((t) => t.tunnelId !== a.tunnelId);
          return {};

        // ---- v2: Ethernet köprüsü ----
        case "ether.getState": return this._clone(this._etherFor(a.sessionId));
        case "ether.enable": {
          const e = this._etherFor(a.sessionId);
          const nic = e.nics.find((n) => n.id === a.remoteNicId);
          if (!nic || !nic.bridgeable) throw new Error("Bu ağ kartı köprülenemez");
          e.remoteNicId = a.remoteNicId; e.state = "starting"; e.error = null;
          this._later(1400, () => { e.state = "on"; this._emit("ether.update", this._clone(e)); this._etherTick(a.sessionId); });
          return this._clone(e);
        }
        case "ether.disable": {
          const e = this._etherFor(a.sessionId); e.state = "stopping";
          this._later(500, () => { e.state = "off"; this._emit("ether.update", this._clone(e)); });
          return this._clone(e);
        }

        // ---- v2: USB / seri cihazlar ----
        case "device.list": return this._clone(this._devFor(a.sessionId));
        case "device.attach": {
          const s = this._devFor(a.sessionId); const d = s.devices.find((x) => x.deviceId === a.deviceId);
          if (!d) throw new Error("Cihaz bulunamadı");
          if (d.kind === "usb" && s.drivers.find((x) => x.id === "usbip").status !== "ok") throw new Error("USB/IP sürücüsü kurulu değil");
          d.state = "attaching"; d.error = null;
          this._later(1300, () => {
            d.state = "attached";
            d.localPort = d.kind === "serial" ? (a.localPort || "COM" + (12 + s.devices.filter((x) => x.localPort).length)) : "USB port " + (1 + s.devices.filter((x) => x.kind === "usb" && x.localPort).length);
            this._emit("device.update", this._clone(s));
          });
          return this._clone(d);
        }
        case "device.detach": {
          const s = this._devFor(a.sessionId); const d = s.devices.find((x) => x.deviceId === a.deviceId);
          d.state = "detaching";
          this._later(600, () => { d.state = "available"; d.localPort = null; this._emit("device.update", this._clone(s)); });
          return this._clone(d);
        }
        case "device.installDriver": {
          const all = [...Object.values(this.dev).flatMap((s) => s.drivers), ...Object.values(this.ether).flatMap((s) => s.drivers)];
          const d = all.find((x) => x.id === a.driverId);
          if (!d) throw new Error("Bilinmeyen sürücü: " + a.driverId);
          const url = d.installUrl || "https://github.com/vadimgrn/usbip-win2/releases";
          return { driverId: d.id, name: d.name, side: d.side, status: d.status, installed: false, manual: true,
            installHint: "Kurulum dosyasını indirip yönetici olarak çalıştırın, ardından bu pencereyi yeniden açın.", installUrl: url,
            message: d.name + " otomatik kurulmaz. Elle kurun: " + url };
        }
        default: return {};
      }
    }
    _etherTick(sid) {
      const e = this.ether[sid];
      if (!e || e.state !== "on") return;
      const up = 40 + (Math.random() * 30 | 0), dn = 90 + (Math.random() * 60 | 0);
      e.stats.framesUp += up; e.stats.framesDown += dn;
      e.stats.bytesUp += up * 180; e.stats.bytesDown += dn * 420; e.stats.macsLearned = 7;
      this._emit("ether.update", this._clone(e));
      setTimeout(() => this._etherTick(sid), 1000);
    }
    _connect(a) {
      const target = a.target, tmp = "tmp" + Date.now(), cid = a.connectId || tmp;
      const via = a.mode === "tunnel" || isTunnelTarget(target) ? "tunnel" : a.mode === "relay" ? "relay" : "direct";
      const st = (state, extra) => this._emit("session.state", { sessionId: tmp, target, via, state, ...extra });
      const timers = [];
      const later = (ms, fn) => timers.push(setTimeout(fn, ms));
      this.attempts = this.attempts || {};
      return new Promise((res, rej) => {
        const resolve = (x) => { delete this.attempts[cid]; res(x); };
        const reject = (e) => { delete this.attempts[cid]; rej(e); };
        // client.cancel: zamanlayıcıları durdur, denemeyi hatayla bitir (gerçek backend gibi).
        this.attempts[cid] = { target, cancel: () => {
          timers.forEach(clearTimeout);
          st("failed", { error: "Bağlantı denemesi iptal edildi." }); reject(new Error("Bağlantı denemesi iptal edildi."));
        } };
        st("connecting");
        if (via === "tunnel" && /kapal|closed|yok/i.test(target)) {
          later(1300, () => { const m = "Bağlantı adresine ulaşılamadı. Adresi kontrol edin; tünel kapalı olabilir."; st("failed", { error: m }); reject(new Error(m)); });
          return;
        }
        later(500, () => st("handshake"));
        if (target.replace(/\D/g, "") === "000000000") {
          later(1100, () => { st("failed", { error: "Hedef bulunamadı (relay: kimlik kayıtlı değil)" }); reject(new Error("Hedef bulunamadı")); });
          return;
        }
        later(1100, () => st("waiting-approval"));
        later(2600, () => {
          const sid = "mock" + Date.now();
          const peer = this.peers.find((p) => p.id === target.replace(/\D/g, "") || p.address === target);
          this._emit("session.state", {
            sessionId: sid, target, remoteName: peer ? peer.name : "ATOLYE-PC", os: "Windows 11 Pro 23H2",
            state: "connected", via,
            perms: { view: true, input: true, tunnel: true, serial: true, ether: true, usb: true },
            monitors: [{ index: 0, name: "DISPLAY1", x: 0, y: 0, w: 1920, h: 1080, primary: true },
                       { index: 1, name: "DISPLAY2", x: 1920, y: 0, w: 1280, h: 1024, primary: false }],
            monitorIndex: 0,
          });
          resolve({ sessionId: sid });
        });
      });
    }
    simulateIncoming() {
      // Genel adres açıksa istek tünelden gelir (adres, Cloudflare'in ilettiği istemci IP'si).
      const viaTunnel = this.share.state === "running";
      const req = this._lastReq = { requestId: "r" + Date.now(), remoteName: viaTunnel ? "176.88.140.23" : "SERVIS-LAPTOP", remoteAddress: viaTunnel ? "176.88.140.23" : "85.104.22.17", via: viaTunnel ? "tunnel" : "relay", permissions: this._clone(this.host.settings.defaultPerms) };
      this._emit("host.incoming", req);
      // Gerçek host gibi: 60 sn içinde yanıt yoksa istek düşer.
      this._later(this.approvalMs || 60000, () => { if (!req.answered) (req.answered = true) && this._emit("host.incoming.cancelled", { requestId: req.requestId, reason: "timeout" }); });
    }
  }

  // ---------- Mock uzak ekran: düz, sahte bir HMI masaüstü ----------
  class DemoScreen {
    constructor(canvas, hint) { this.canvas = canvas; this.ctx = canvas.getContext("2d", { alpha: false }); this.hint = hint; this.onStats = null; this._raf = 0; this._t0 = 0; this._frames = 0; }
    connect() {
      this.canvas.width = 1600; this.canvas.height = 900;
      const reduce = matchMedia("(prefers-reduced-motion: reduce)").matches;
      let last = 0, lastStat = performance.now();
      const draw = (t) => {
        this._raf = requestAnimationFrame(draw);
        if (t - last < 33) return; last = t; this._frames++;
        this._paint(reduce ? 0 : t);
        if (this.hint) this.hint.style.display = "none";
        if (t - lastStat >= 1000) {
          const fps = Math.round(this._frames * 1000 / (t - lastStat)); this._frames = 0; lastStat = t;
          this.onStats && this.onStats({ fps, rttMs: 18 + (Math.random() * 14 | 0), kbps: 3200 + (Math.random() * 1600 | 0), codec: "H.264", hw: true });
        }
      };
      this._raf = requestAnimationFrame(draw);
    }
    _paint(t) {
      const c = this.ctx, W = 1600, H = 900;
      c.fillStyle = "#2d3136"; c.fillRect(0, 0, W, H);
      c.fillStyle = "#1c1f23"; c.fillRect(0, H - 44, W, 44);
      c.fillStyle = "#3a3f46"; for (let i = 0; i < 6; i++) c.fillRect(16 + i * 52, H - 34, 36, 24);
      c.fillStyle = "#a4a9b0"; c.font = "600 15px Segoe UI, sans-serif"; c.textAlign = "right";
      const d = new Date(); c.fillText(d.toLocaleTimeString("tr-TR", { hour: "2-digit", minute: "2-digit" }), W - 20, H - 16);
      // pencere
      const x = 140, y = 80, w = 1080, h = 640;
      c.fillStyle = "#f3f3f1"; c.fillRect(x, y, w, h);
      c.fillStyle = "#dcdcd8"; c.fillRect(x, y, w, 36);
      c.fillStyle = "#111"; c.textAlign = "left"; c.font = "600 15px Segoe UI, sans-serif";
      c.fillText("Hat 2 · Dolum istasyonu — HMI", x + 14, y + 23);
      const tags = [["Basınç", (4.2 + Math.sin(t / 900) * .3).toFixed(2), "bar"], ["Sıcaklık", (68 + Math.sin(t / 1700) * 2).toFixed(1), "°C"],
        ["Hız", Math.round(1480 + Math.sin(t / 600) * 20), "rpm"], ["Sayaç", 18240 + Math.floor(t / 1000), "adet"]];
      tags.forEach((g, i) => {
        const tx = x + 20 + i * 262, ty = y + 56;
        c.strokeStyle = "#c9c9c4"; c.lineWidth = 1; c.strokeRect(tx + .5, ty + .5, 246, 96);
        c.fillStyle = "#666"; c.font = "600 13px Segoe UI, sans-serif"; c.fillText(g[0].toUpperCase(), tx + 12, ty + 24);
        c.fillStyle = "#111"; c.font = "600 36px Consolas, monospace"; c.fillText(String(g[1]), tx + 12, ty + 70);
        c.fillStyle = "#666"; c.font = "14px Segoe UI, sans-serif"; c.fillText(g[2], tx + 200, ty + 70);
      });
      const gx = x + 20, gy = y + 176, gw = w - 40, gh = 420;
      c.strokeStyle = "#c9c9c4"; c.strokeRect(gx + .5, gy + .5, gw, gh);
      c.strokeStyle = "#e4e4e0"; for (let i = 1; i < 6; i++) { c.beginPath(); c.moveTo(gx, gy + i * gh / 6 + .5); c.lineTo(gx + gw, gy + i * gh / 6 + .5); c.stroke(); }
      c.strokeStyle = "#d4490b"; c.lineWidth = 2; c.beginPath();
      for (let i = 0; i <= 200; i++) {
        const px = gx + i * gw / 200, v = Math.sin((i + t / 80) / 14) * .35 + Math.sin((i + t / 50) / 5) * .08;
        const py = gy + gh / 2 - v * gh; i ? c.lineTo(px, py) : c.moveTo(px, py);
      }
      c.stroke();
      // yan pencere
      c.fillStyle = "#15171a"; c.fillRect(1250, 80, 300, 380);
      c.fillStyle = "#2a2e34"; c.fillRect(1250, 80, 300, 30);
      c.fillStyle = "#a4a9b0"; c.font = "13px Consolas, monospace";
      ["> ping 10.10.0.20", "yanıt: süre=1ms TTL=64", "yanıt: süre=1ms TTL=64", "> modbus read 40001 4", "40001 = 4213", "40002 = 0681"].forEach((l, i) => c.fillText(l, 1264, 136 + i * 22));
    }
    close() { cancelAnimationFrame(this._raf); }
  }

  const bridge = token ? new WsBridge(token) : new MockBridge();
  const mock = bridge.isMock();

  const Mo = window.Motion || { count: (el, v) => (el.textContent = v ?? "—"), paintList: (el, h) => (el.innerHTML = h), slider: () => ({ update() {} }), linkScene: () => ({ set() {} }), drawIn() {}, reduced: true };

  // ======================================================================
  // Yardımcılar
  // ======================================================================
  const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  const icon = (id, cls = "ico") => `<svg class="${cls}" aria-hidden="true"><use href="#${id}"/></svg>`;
  const fmtId = (id) => { const d = String(id || "").replace(/\D/g, ""); return d.length === 9 ? `${d.slice(0, 3)} ${d.slice(3, 6)} ${d.slice(6)}` : (id || "— — —"); };
  const fmtTarget = (t) => /^\d[\d\s]{8,}$/.test(String(t || "").trim()) ? fmtId(t)
    : isTunnelTarget(t) ? String(t).trim().replace(/^(https?|wss?):\/\//i, "").replace(/\/+$/, "") : (t || "");
  function fmtBytes(n) { n = n || 0; if (n < 1024) return n + " B"; if (n < 1048576) return (n / 1024).toFixed(1) + " KB"; if (n < 1073741824) return (n / 1048576).toFixed(1) + " MB"; return (n / 1073741824).toFixed(2) + " GB"; }
  function fmtDur(ms) { const s = Math.max(0, ms / 1000 | 0); const p = (n) => String(n).padStart(2, "0"); return `${p(s / 3600 | 0)}:${p((s % 3600) / 60 | 0)}:${p(s % 60)}`; }
  function fmtAgo(iso) {
    if (!iso) return "—"; const s = (Date.now() - new Date(iso).getTime()) / 1000;
    if (isNaN(s)) return "—"; if (s < 45) return "şimdi"; if (s < 3600) return Math.round(s / 60) + " dk önce";
    if (s < 86400) return Math.round(s / 3600) + " sa önce"; return Math.round(s / 86400) + " gün önce";
  }
  const viaText = (v) => (v === "relay" ? "Relay" : v === "direct" ? "Doğrudan" : v === "tunnel" ? "Tünel" : v === "invite" ? "Davet" : v || "—");
  const viaIcon = (v) => (v === "relay" ? "i-relay" : v === "tunnel" || v === "invite" ? "i-cloud" : "i-direct");

  function toast(text, kind = "info") {
    const el = document.createElement("div");
    el.className = "toast " + kind;
    el.innerHTML = icon(kind === "success" ? "i-check" : kind === "info" ? "i-info" : "i-alert") + `<span>${esc(text)}</span>`;
    $("#toasts").appendChild(el);
    setTimeout(() => { el.classList.add("out"); setTimeout(() => el.remove(), 260); }, kind === "error" ? 5200 : 3200);
  }
  const call = (cmd, args) => bridge.send(cmd, args).catch((e) => { toast(e.message, "error"); throw e; });

  // İzinler: tel üzerinde 6 alan {view,input,tunnel,serial,ether,usb}; arayüzde "USB/seri cihazlar" tek anahtar
  // (serial + usb aynı değerle gider). Köprü ve cihaz yetkileri riskli: tek satır açıklamayla ayrı gösterilir.
  const PERMS = [
    { k: "view", t: "Ekranı gör", d: "görüntü aktarılır" },
    { k: "input", t: "Klavye ve fare", d: "girdi gönderebilir" },
    { k: "tunnel", t: "Tüneller", d: "TCP / UDP / SOCKS" },
    { k: "ether", t: "Ağ köprüsü (Ethernet)", d: "Karşı taraf bu bilgisayarın yerel ağına doğrudan katılabilir", risk: true },
    { k: "devices", t: "USB/seri cihazlar", d: "Takılı USB ve seri cihazlar karşı tarafa aktarılabilir", risk: true },
  ];
  const permVal = (p, k) => (k === "devices" ? !!(p && (p.serial || p.usb)) : !!(p && p[k]));
  // Ön seçimde temkinli: cihaz anahtarı yalnız serial ve usb birlikte açıksa işaretli gelir.
  const permPre = (p, k) => (k === "devices" ? !!(p && p.serial && p.usb) : !!(p && p[k]));
  function renderPermChecks(box, prefix, perms) {
    box.innerHTML = PERMS.map((p) => `
      <label class="check${p.risk ? " risk" : ""}"><input type="checkbox" id="${prefix}-${p.k}" ${permPre(perms, p.k) ? "checked" : ""}>
        <span class="box">${icon("i-check")}</span><span><b>${p.t}</b><small>${p.d}</small></span></label>`).join("");
  }
  function readPermChecks(prefix) {
    const v = (k) => !!$(`#${prefix}-${k}`)?.checked;
    return { view: v("view"), input: v("input"), tunnel: v("tunnel"), ether: v("ether"), serial: v("devices"), usb: v("devices") };
  }
  const PERM_SHORT = { view: "Ekran", input: "Girdi", tunnel: "Tünel", ether: "Köprü", devices: "USB/Seri" };
  const permList = (p) => PERMS.filter((x) => permVal(p, x.k)).map((x) => PERM_SHORT[x.k]);
  const permText = (p) => permList(p).join(" · ") || "izin yok";

  // ======================================================================
  // Durum
  // ======================================================================
  const state = {
    host: null,
    sessions: new Map(),       // sessionId -> { info, openedAt, stats, statsAt, ether, dev, tunnels, inventory }
    active: null,
    pending: null,             // { target, step, done }
    history: [], peers: [],
    view: "connect",
  };

  // ======================================================================
  // Gezinme
  // ======================================================================
  const TITLES = { connect: "Bağlan", host: "Bu Bilgisayar", settings: "Ayarlar" };
  $$(".nav-item").forEach((b) => b.addEventListener("click", () => {
    if (b.dataset.view === "session") { showSession(state.active || [...state.sessions.keys()][0]); return; }
    showView(b.dataset.view);
  }));
  function showView(name) {
    const same = state.view === name && $("#session").hidden;
    state.view = name;
    hideSession();
    $$(".nav-item").forEach((n) => { const on = n.dataset.view === name; n.classList.toggle("active", on); on ? n.setAttribute("aria-current", "page") : n.removeAttribute("aria-current"); });
    if (!same) $$(".view").forEach((v) => v.classList.toggle("active", v.id === "view-" + name));
    $("#pageTitle").textContent = TITLES[name] || "";
    $(".main").scrollTop = 0;
  }
  document.addEventListener("keydown", (e) => {
    if (e.altKey && !e.ctrlKey && /^[123]$/.test(e.key) && $("#session").hidden && $("#incoming").hidden) {
      e.preventDefault(); showView(["connect", "host", "settings"][+e.key - 1]);
    }
  });
  // Tuval odaktayken bile çalışan iki kısayol (yakalama aşamasında, uzak tarafa gitmez)
  window.addEventListener("keydown", (e) => {
    if ($("#session").hidden) return;
    if (e.ctrlKey && e.shiftKey && (e.key === "P" || e.key === "p")) { e.preventDefault(); e.stopPropagation(); togglePanel(); }
    else if (e.ctrlKey && e.shiftKey && e.key === "Escape" && document.activeElement === $("#screen")) { e.preventDefault(); e.stopPropagation(); $("#sBack").focus(); }
  }, true);

  // Selamlama (claude.ai karşılaması gibi: saate göre)
  function greet() {
    const h = new Date().getHours();
    $("#greet").textContent = h < 6 ? "İyi geceler" : h < 11 ? "Günaydın" : h < 17 ? "İyi günler" : h < 22 ? "İyi akşamlar" : "İyi geceler";
  }

  // ======================================================================
  // Bu bilgisayar (host)
  // ======================================================================
  let passShown = false;
  function renderHost(s) {
    if (!s) return;
    const prevPass = state.host && state.host.password;
    state.host = s;
    const st = s.settings || {};
    $("#hostId").textContent = fmtId(s.id);
    $("#railId").textContent = fmtId(s.id);
    $("#hostPass").textContent = passShown ? (s.password || "—") : "••••••••";
    if (prevPass && prevPass !== s.password) { const el = $("#hostPass"); el.classList.remove("flash"); void el.offsetWidth; el.classList.add("flash"); }
    const ready = s.listening || s.relayConnected;
    const closed = st.enabled === false;
    const cls = closed ? "" : ready ? "ok" : "err";
    const txt = closed ? "Gelen bağlantı kapalı" : ready ? "Bağlantıya hazır" : "Erişilemiyor";
    $("#railLed").className = "dot " + cls;
    $("#railStatusText").textContent = closed ? "Kapalı" : ready ? "Hazır" : "Erişilemiyor";
    $("#hostStatus").innerHTML = `<span class="dot ${cls}"></span><span>${txt}</span>`;

    const lan = s.lanAddresses || [];
    const row = (k, v) => `<div><dt>${k}</dt><dd>${v}</dd></div>`;
    $("#hostKv").innerHTML =
      row("Dinleme", `<span class="dot ${s.listening ? "ok" : "err"}"></span><span class="num">${s.listening ? "TCP " + s.port : "kapalı"}</span>`) +
      row("Relay", `<span class="dot ${s.relayConnected ? "ok" : st.useRelay ? "warn" : ""}"></span><span class="num">${esc(s.relayAddress || "—")}</span>`) +
      row("Yerel adresler", lan.length ? lan.map((a) => `<span class="num">${esc(a)}</span>`).join(" · ") : "—") +
      row("Onay", st.requireConsent ? "Her bağlantıda sorulur" : `<span class="warn-text">Onay sorulmuyor</span>`) +
      row("Kalıcı parola", st.permanentPassword ? `<span class="warn-text">Ayarlı · gözetimsiz erişim açık</span>` : "Ayarsız");

    $("#setEnabled").checked = !!st.enabled; $("#setConsent").checked = !!st.requireConsent;
    $("#setDiscovery").checked = !!st.allowLanDiscovery; $("#setRelay").checked = !!st.useRelay;
    if (!$("#defaultPerms").contains(document.activeElement)) renderPermChecks($("#defaultPerms"), "dp", st.defaultPerms);
    renderHostSessions();
    if (destekMode) { renderDestekPin(); if (dState.state === "active") renderDestekKv(); }
  }
  // Karşı tarafın bu bilgisayarda o an kullandığı köprü / cihazlar (gizlenemez).
  function useLines(x) {
    const out = [], eth = x.activeEther || [], dev = x.activeDevices || [];
    if (eth.length) out.push("Ağ köprüsü açık: " + eth.map((e) => e.name || e.nicId).join(", "));
    if (dev.length) out.push("USB/seri: " + dev.map((d) => d.name || d.deviceId).join(", ") + " kullanılıyor");
    return out;
  }
  function renderHostSessions() {
    const list = (state.host && state.host.sessions) || [];
    $("#hostSessMeta").textContent = list.length;
    $("#hostSessBox").hidden = list.length === 0;
    Mo.paintList($("#hostSessions"), list.map((x) => `
      <li><span class="dot ok"></span>
        <span class="who"><b>${esc(x.remoteName || "Bilinmeyen")}</b><small><span class="num">${esc(x.remoteAddress || "")}</span> · ${esc(permText(x.perms))}</small>${useLines(x).map((t) => `<span class="in-use">${esc(t)}</span>`).join("")}</span>
        <span class="num muted" data-since="${esc(x.since || "")}">${fmtDur(Date.now() - new Date(x.since || Date.now()))}</span>
        <button class="btn sm quiet-danger" data-kick="${esc(x.sessionId)}" type="button">Sonlandır</button>
      </li>`).join(""), list.map((x) => x.sessionId).join("|"));
    // Güvenlik bandı (host tarafı) — kapatılamaz
    const band = $("#hostBand");
    band.hidden = list.length === 0;
    if (list.length) $("#hostBandWho").textContent = list.map((x) => `${x.remoteName || "?"} (${x.remoteAddress || "?"})`).join(", ");
    const use = list.flatMap(useLines);
    $("#hostBandUse").hidden = !use.length;
    $("#hostBandUse").textContent = $("#hostBandUse").title = use.join(" · ");
    tick();
  }
  $("#hostSessions").addEventListener("click", (e) => {
    const b = e.target.closest("[data-kick]"); if (b) call("host.kick", { sessionId: b.dataset.kick }).catch(() => {});
  });
  $("#hostBandKick").addEventListener("click", () => {
    if (destekMode) { call("destek.disconnect").then(renderDestek).catch(() => {}); return; }
    ((state.host && state.host.sessions) || []).forEach((x) => call("host.kick", { sessionId: x.sessionId }).catch(() => {}));
  });
  ["setEnabled", "setConsent", "setDiscovery", "setRelay"].forEach((id) => $("#" + id).addEventListener("change", saveHostSettings));
  $("#defaultPerms").addEventListener("change", saveHostSettings);
  function saveHostSettings() {
    call("host.setSettings", {
      enabled: $("#setEnabled").checked, requireConsent: $("#setConsent").checked,
      allowLanDiscovery: $("#setDiscovery").checked, useRelay: $("#setRelay").checked,
      defaultPerms: readPermChecks("dp"),
    }).then(renderHost).catch(() => {});
  }
  $("#newPass").addEventListener("click", () => call("host.newPassword").then((s) => { renderHost(s); toast("Yeni parola üretildi", "success"); }).catch(() => {}));
  $("#showPass").addEventListener("click", (e) => {
    passShown = !passShown; e.currentTarget.setAttribute("aria-pressed", passShown);
    e.currentTarget.setAttribute("aria-label", passShown ? "Parolayı gizle" : "Parolayı göster");
    $("#hostPass").textContent = passShown ? (state.host?.password || "—") : "••••••••";
  });
  function copy(text, what) {
    const done = () => toast(what + " kopyalandı", "success");
    if (navigator.clipboard) navigator.clipboard.writeText(text).then(done, () => toast("Kopyalanamadı", "error")); else toast("Pano erişimi yok", "warn");
  }
  $("#copyId").addEventListener("click", () => copy((state.host?.id || "").replace(/\s/g, ""), "Kimlik"));
  $("#copyPass").addEventListener("click", () => copy(state.host?.password || "", "Parola"));

  // ======================================================================
  // Bağlantı bağlantısı (genel adres) — host sahibi açar, adresi kendisi iletir
  // ======================================================================
  let share = { state: "stopped" };
  const SHARE_STATUS = {
    stopped: ["", "Kapalı"], starting: ["busy", "Hazırlanıyor"], running: ["ok", "Açık"],
    missing: ["warn", "cloudflared yok"], error: ["err", "Açılamadı"],
  };
  function renderShare(s) {
    if (!s || !s.state) return;
    const prevUrl = share.publicUrl;
    share = s;
    const known = !!SHARE_STATUS[s.state];
    $("#share").dataset.state = known ? s.state : "error";
    const [cls, txt] = SHARE_STATUS[known ? s.state : "error"];
    $("#shareStatus").innerHTML = `<span class="dot ${cls}"></span><span>${txt}</span>`;
    $("#shareStart").disabled = false;

    const url = $("#shareUrl");
    if (s.state === "running" && s.publicUrl) {
      url.textContent = s.publicUrl;
      if (s.publicUrl !== prevUrl && !Mo.reduced) { url.classList.remove("reveal"); void url.offsetWidth; url.classList.add("reveal"); }
    }
    $("#shareHint").textContent = (s.installHint || "").replace(/^cloudflared bulunamadı\.\s*/i, ""); // başlık zaten söylüyor
    $("#shareInstallUrl").textContent = s.installUrl || "";
    $("#shareError").textContent = s.lastError || "Bağlantı açılamadı.";
    $("#shareLead").innerHTML = s.persistent && s.persistentUrl
      ? `Kalıcı tünel ayarlı: <span class="num">${esc(s.persistentUrl)}</span>. Açınca bu sabit adres kullanılır.`
      : "Farklı bir ağdaki birine geçici bir adres verin. Adresi karşı tarafa siz iletirsiniz.";

    // Kalıcı tünel alanları: token asla geri gelmez; yalnız "kayıtlı" bilgisi.
    $("#persistClear").hidden = !s.persistent;
    $("#persistToken").placeholder = s.persistent ? "•••••••• kayıtlı · değiştirmek için yeni token yazın" : "eyJh…";
    if (document.activeElement !== $("#persistUrl")) $("#persistUrl").value = s.persistentUrl || "";
    $("#shareRoute").textContent = `http://127.0.0.1:${s.persistentPort || 47811}`;

    // Host ekranı göstergesi (kapatılamaz): paylaşım açıkken/açılırken her ekranda görünür.
    const on = s.state === "running" || s.state === "starting";
    $("#shareBand").hidden = !on;
    $("#shareBandUrl").textContent = s.state === "running" ? (s.publicUrl || "") : "adres hazırlanıyor…";
  }
  function shareCall(cmd, args) { return call(cmd, args).then((s) => { renderShare(s); return s; }); }
  function startShare() {
    $("#shareStart").disabled = true;
    shareCall("share.start").then((s) => { if (s.state === "missing") toast("cloudflared bulunamadı", "warn"); })
      .catch(() => { $("#shareStart").disabled = false; });
  }
  $("#shareStart").addEventListener("click", startShare);
  $("#shareRetry").addEventListener("click", startShare);
  $("#shareRetry2").addEventListener("click", startShare);
  const stopShare = () => shareCall("share.stop").then(() => toast("Genel bağlantı kapatıldı", "info")).catch(() => {});
  $("#shareStop").addEventListener("click", stopShare);
  $("#shareCancel").addEventListener("click", stopShare);
  $("#shareCopy").addEventListener("click", () => copy(share.publicUrl || "", "Adres"));
  $("#shareUrl").addEventListener("click", () => { const r = document.createRange(); r.selectNodeContents($("#shareUrl")); const sel = getSelection(); sel.removeAllRanges(); sel.addRange(r); });
  $("#shareCopyInstall").addEventListener("click", () => copy(share.installUrl || "", "İndirme bağlantısı"));
  $("#shareBandGo").addEventListener("click", () => {
    hideSession(); showView("host");
    setTimeout(() => $("#share").scrollIntoView({ block: "center", behavior: Mo.reduced ? "auto" : "smooth" }), 60);
  });
  $("#persistForm").addEventListener("submit", (e) => {
    e.preventDefault();
    const tokenIn = $("#persistToken");
    shareCall("share.setPersistent", { token: tokenIn.value.trim(), publicUrl: $("#persistUrl").value.trim() })
      .then(() => { tokenIn.value = ""; toast("Kalıcı tünel kaydedildi", "success"); }).catch(() => {});
  });
  $("#persistClear").addEventListener("click", () => shareCall("share.clearPersistent")
    .then(() => { $("#persistToken").value = ""; $("#persistUrl").value = ""; toast("Kalıcı tünel kaldırıldı", "info"); }).catch(() => {}));

  // ======================================================================
  // Davet (ters bağlantı) — kontrol eden taraf. Karşı taraf TME Destek ile bu adrese kendisi bağlanır;
  // PIN'i burada siz girersiniz, izinleri o onaylar. docs/UI-API.md §Davet.
  // ======================================================================
  let invite = { state: "idle" };
  const INVITE_PANE = { idle: "idle", starting: "starting", waiting: "waiting", connected: "connected", handshake: "approval", "waiting-approval": "approval", active: "active" };
  const INVITE_STATUS = {
    idle: ["", "Hazır"], starting: ["busy", "Hazırlanıyor"], waiting: ["ok", "Karşı taraf bekleniyor"], connected: ["busy", "Karşı taraf bağlandı"],
    handshake: ["busy", "Şifreli kanal kuruluyor"], "waiting-approval": ["busy", "Onay bekleniyor"], active: ["ok", "Oturum açık"],
    closed: ["", "Kapandı"], expired: ["warn", "Süresi doldu"], cancelled: ["", "İptal edildi"], failed: ["err", "Başarısız"], missing: ["warn", "cloudflared yok"],
  };
  const INVITE_END = {
    closed: "Oturum bitti; davet ve tünel kapandı.", expired: "Davetin süresi doldu; tünel kapandı.", cancelled: "Davet iptal edildi; tünel kapandı.",
    failed: "Davet başarısız oldu; tünel kapandı.", missing: "cloudflared bu bilgisayarda bulunamadı.",
  };
  const INVITE_DONE = ["idle", "closed", "expired", "cancelled", "failed", "missing"];
  function showInvite(open) {
    $("#invite").hidden = !open; $("#inviteOpenRow").hidden = open;
    $("#inviteOpen").setAttribute("aria-expanded", open);
  }
  function renderInvite(s) {
    if (!s || !s.state) return;
    const prev = invite; invite = s;
    const pane = INVITE_PANE[s.state] || "end";
    $("#invite").dataset.pane = pane;
    const [cls, txt] = INVITE_STATUS[s.state] || ["err", s.state];
    $("#inviteStatus").innerHTML = `<span class="dot ${cls}"></span><span>${esc(txt)}</span>`;
    if (s.state !== prev.state && !INVITE_DONE.includes(s.state)) showInvite(true);
    const u = $("#inviteUrl");
    if (s.url && u.textContent !== s.url) {
      u.textContent = s.url;
      if (!Mo.reduced) { u.classList.remove("reveal"); void u.offsetWidth; u.classList.add("reveal"); }
    }
    $("#inviteCode").textContent = s.code || "—";
    $("#inviteApprovalText").textContent = s.state === "handshake" ? "Şifreli kanal kuruluyor…" : "Karşı tarafın onayı bekleniyor… Ekranında izin penceresi açık.";
    if (pane === "end") {
      $("#inviteEndText").textContent = s.error || INVITE_END[s.state] || "Davet kapandı.";
      $("#inviteHint").hidden = s.state !== "missing";
      $("#inviteHint").textContent = s.state === "missing" ? `${(s.installHint || "").replace(/^cloudflared bulunamadı\.\s*/i, "")} ${s.installUrl || ""}`.trim() : "";
    }
    if (s.state === "connected" && prev.state !== "connected") { toast("Karşı taraf bağlandı. Ekranındaki PIN'i sorun.", "info"); setTimeout(() => $("#invitePass").focus(), 60); }
    if (s.state === "active" && s.sessionId && prev.state !== "active") openWhenReady(s.sessionId);
    tickInvite();
  }
  // Oturum kaydı session.state ile gelir; gelene dek kısa süre bekle.
  function openWhenReady(sid, tries = 30) {
    if (state.sessions.has(sid)) { toast("Davet kabul edildi. Oturum açılıyor.", "success"); showSession(sid); return; }
    if (tries > 0) setTimeout(() => openWhenReady(sid, tries - 1), 100);
  }
  function tickInvite() {
    if (invite.state !== "waiting" || !invite.expiresAt) return;
    const ms = new Date(invite.expiresAt).getTime() - Date.now();
    const s = Math.max(0, ms / 1000 | 0);
    $("#inviteLeft").textContent = `${String(s / 60 | 0).padStart(2, "0")}:${String(s % 60).padStart(2, "0")}`;
  }
  function createInvite() {
    $("#inviteCreate").disabled = $("#inviteAgain").disabled = true;
    call("invite.create").then(renderInvite).catch(() => {})
      .finally(() => { $("#inviteCreate").disabled = $("#inviteAgain").disabled = false; });
  }
  function hideInvite() {
    if (!INVITE_DONE.includes(invite.state)) return;
    showInvite(false); $("#inviteOpen").focus();
  }
  $("#inviteOpen").addEventListener("click", () => {
    showInvite(true);
    if (INVITE_DONE.includes(invite.state) && invite.state !== "idle") renderInvite({ state: "idle" });
    $("#inviteCreate").focus();
  });
  $("#inviteHide").addEventListener("click", hideInvite);
  $("#inviteHide2").addEventListener("click", hideInvite);
  $("#inviteCreate").addEventListener("click", createInvite);
  $("#inviteAgain").addEventListener("click", createInvite);
  $$("[data-invite-cancel]").forEach((b) => b.addEventListener("click", () => call("invite.cancel").then(renderInvite).catch(() => {})));
  $("#inviteCopy").addEventListener("click", () => copy(invite.url || "", "Davet adresi"));
  $("#inviteUrl").addEventListener("click", () => { const r = document.createRange(); r.selectNodeContents($("#inviteUrl")); const sel = getSelection(); sel.removeAllRanges(); sel.addRange(r); });
  $("#invitePinForm").addEventListener("submit", (e) => {
    e.preventDefault();
    const pin = $("#invitePass").value.replace(/\s+/g, "").toUpperCase();
    if (!pin) { toast("Karşı tarafın ekranındaki PIN'i yazın", "warn"); $("#invitePass").focus(); return; }
    call("invite.setPassword", { password: pin }).then((s) => { $("#invitePass").value = ""; renderInvite(s); }).catch(() => {});
  });
  $("#inviteGo").addEventListener("click", () => { if (invite.sessionId && state.sessions.has(invite.sessionId)) showSession(invite.sessionId); });

  // ======================================================================
  // TME Destek — kontrol EDİLEN taraf (?mode=destek)
  // ======================================================================
  let dState = { state: "idle" };
  const D_PANES = ["connecting", "connected", "waiting-approval", "active"];
  function renderDestek(s) {
    if (!s || !s.state) return;
    const prev = dState; dState = s;
    const pane = D_PANES.includes(s.state) ? s.state : "idle";
    $("#destek").dataset.pane = pane;
    const msg = $("#dMsg");
    if (pane === "idle") {
      const text = s.state === "failed" ? (s.error || "Bağlantı kurulamadı.") : s.state === "closed" ? (s.error || "Bağlantı kapandı. Uzaktan erişim sona erdi.") : "";
      msg.hidden = !text; msg.textContent = text; msg.className = "d-msg" + (s.state === "closed" ? " info" : "");
      if (prev.state !== s.state) setTimeout(() => $("#dUrl").focus(), 40);
    } else msg.hidden = true;
    renderDestekPin();
    if (pane === "active") renderDestekKv();
  }
  function renderDestekPin() { $("#dPin").textContent = (state.host && state.host.password) || "—"; }
  function renderDestekKv() {
    const x = ((state.host && state.host.sessions) || [])[0];
    const row = (k, v) => `<div><dt>${k}</dt><dd>${v}</dd></div>`;
    $("#dKv").innerHTML = x
      ? row("Bağlanan", `<b>${esc(x.remoteName || "Destek veren")}</b>`) + row("Adres", `<span class="num">${esc(x.remoteAddress || dState.address || "—")}</span>`)
        + row("İzinler", esc(permText(x.perms))) + row("Süre", `<span class="num" data-since="${esc(x.since || "")}">${fmtDur(Date.now() - new Date(x.since || Date.now()))}</span>`)
        + useLines(x).map((t) => row("Kullanımda", `<span class="warn-text">${esc(t)}</span>`)).join("")
      : row("Durum", "Oturum açılıyor…");
  }
  $("#dForm").addEventListener("submit", (e) => {
    e.preventDefault();
    const url = $("#dUrl").value.trim();
    const msg = $("#dMsg");
    if (!url) { msg.hidden = false; msg.className = "d-msg"; msg.textContent = "Önce destek veren kişinin gönderdiği adresi yapıştırın."; $("#dUrl").focus(); return; }
    $("#dConnect").disabled = true;
    bridge.send("destek.connect", { url }).then(renderDestek)
      .catch((err) => { msg.hidden = false; msg.className = "d-msg"; msg.textContent = err.message; })
      .finally(() => { $("#dConnect").disabled = false; });
  });
  $$("[data-d-cut]").forEach((b) => b.addEventListener("click", () => call("destek.disconnect").then(renderDestek).catch(() => {})));
  if (destekMode) {
    $("#hostBandKick").textContent = "Bağlantıyı kes";
    $("#inTitle").textContent = "Destek veren kişi bağlanmak istiyor";
  }

  // ======================================================================
  // Keşif ve geçmiş (çipler)
  // ======================================================================
  function renderDiscovery(peers) {
    state.peers = peers || [];
    $("#discMeta").textContent = state.peers.length ? "· " + state.peers.length : "· aranıyor";
    Mo.paintList($("#discoveryList"), state.peers.length ? state.peers.map((p) => {
      const stale = (Date.now() - new Date(p.lastSeen || 0).getTime()) > 120000;
      return `<li><button class="chip live ${stale ? "stale" : ""}" type="button" data-target="${esc(p.id || p.address)}" title="${esc(p.address)} · ${esc(fmtAgo(p.lastSeen))} görüldü">
        <span class="seen"></span><b>${esc(p.name)}</b><small>${esc(fmtId(p.id))}</small></button></li>`;
    }).join("") : `<li class="chips-empty">Yerel ağda TME çalışan bilgisayar görünmüyor.</li>`, state.peers.map((p) => p.id || p.address).join("|"));
  }
  function loadLocalHistory() { try { return JSON.parse(localStorage.getItem("tme-history") || "[]"); } catch { return []; } }
  async function loadHistory() {
    let h = null;
    try { h = await bridge.send("history.list"); } catch {}
    state.history = Array.isArray(h) && h.length ? h : loadLocalHistory();
    renderHistory();
  }
  function renderHistory() {
    const h = state.history.slice(0, 8);
    Mo.paintList($("#historyList"), h.length ? h.map((x) => `
      <li class="chip has-x" title="${esc(viaText(x.via))} · ${esc(fmtAgo(x.lastConnected || (x.t && new Date(x.t).toISOString())))}">
        <button class="chip-main" type="button" data-target="${esc(x.target)}">${icon(x.via === "relay" ? "i-relay" : x.via === "tunnel" ? "i-cloud" : "i-clock")}<b>${esc(x.name || fmtTarget(x.target))}</b><small>${esc(fmtTarget(x.target))}</small></button>
        <button class="x" type="button" data-forget="${esc(x.target)}" aria-label="${esc(x.name || x.target)} kaydını sil" title="Listeden kaldır">${icon("i-x")}</button>
      </li>`).join("") : `<li class="chips-empty">Henüz bağlantı yok.</li>`, h.map((x) => x.target).join("|"));
  }
  function pushHistory(target, name, via) {
    let h = loadLocalHistory().filter((x) => x.target !== target);
    h.unshift({ target, name, via, lastConnected: new Date().toISOString() });
    try { localStorage.setItem("tme-history", JSON.stringify(h.slice(0, 12))); } catch {}
    state.history = [{ target, name, via, lastConnected: new Date().toISOString() }, ...state.history.filter((x) => x.target !== target)];
    renderHistory();
  }
  function pickTarget(e) {
    const f = e.target.closest("[data-forget]");
    if (f) {
      const t = f.dataset.forget;
      bridge.send("history.remove", { target: t }).catch(() => {});
      try { localStorage.setItem("tme-history", JSON.stringify(loadLocalHistory().filter((x) => x.target !== t))); } catch {}
      state.history = state.history.filter((x) => x.target !== t); renderHistory(); return;
    }
    const b = e.target.closest("[data-target]"); if (!b) return;
    const t = b.dataset.target;
    $("#connTarget").value = isTunnelTarget(t) ? t : fmtTarget(t); syncTargetKind(); $("#connPass").focus();
  }
  $("#discoveryList").addEventListener("click", pickTarget);
  $("#historyList").addEventListener("click", pickTarget);

  // ======================================================================
  // Bağlanma
  // ======================================================================
  const scene = Mo.linkScene($("#linkArt"));
  let connMode = "auto";
  const cancelled = new Set();
  function segRadio(root, attr, onPick) {
    const btns = $$("button", root);
    const mark = (b) => btns.forEach((x) => { const on = x === b; x.classList.toggle("active", on); x.setAttribute("aria-checked", on); x.tabIndex = on ? 0 : -1; });
    const pick = (b, focus) => { mark(b); if (focus) b.focus(); onPick(b.dataset[attr], b); };
    btns.forEach((b) => {
      b.tabIndex = b.classList.contains("active") ? 0 : -1;
      b.addEventListener("click", () => pick(b));
      b.addEventListener("keydown", (e) => {
        const i = btns.indexOf(b), d = e.key === "ArrowRight" || e.key === "ArrowDown" ? 1 : e.key === "ArrowLeft" || e.key === "ArrowUp" ? -1 : 0;
        if (d) { e.preventDefault(); pick(btns[(i + d + btns.length) % btns.length], true); }
      });
    });
    return { set(v) { const b = btns.find((x) => x.dataset[attr] === v); if (b) mark(b); } };
  }

  // Yol menüsü
  const modeBtn = $("#modeBtn"), modeMenu = $("#modeMenu");
  function setMenu(open) {
    modeMenu.hidden = !open; modeBtn.setAttribute("aria-expanded", open);
    if (open) ($(".active", modeMenu) || $("button", modeMenu)).focus();
  }
  modeBtn.addEventListener("click", () => setMenu(modeMenu.hidden));
  document.addEventListener("click", (e) => { if (!modeMenu.hidden && !e.target.closest(".pop-wrap")) setMenu(false); });
  modeMenu.addEventListener("keydown", (e) => { if (e.key === "Escape") { e.preventDefault(); setMenu(false); modeBtn.focus(); } });
  segRadio($("#connMode"), "mode", (v, b) => {
    connMode = v; $("#modeLabel").textContent = b.querySelector("b").textContent;
    setTimeout(() => { setMenu(false); modeBtn.focus(); }, 120);
  });

  // Kimlik alanını yazarken 3'lü grupla (yalnız rakam girildiyse)
  $("#connTarget").addEventListener("input", (e) => {
    const el = e.target, raw = el.value;
    if (/^[\d\s]+$/.test(raw)) {
      const d = raw.replace(/\D/g, "").slice(0, 9);
      const f = d.replace(/(\d{3})(?=\d)/g, "$1 ");
      if (f !== raw) el.value = f;
    }
    syncTargetKind();
  });
  // Yapıştırılan bağlantı adresi: boşluklar atılır, kimlik gibi gruplanmaz; kutu adres olarak biçimlenir, yol "Tünel" olur.
  $("#connTarget").addEventListener("paste", (e) => {
    const text = ((e.clipboardData || window.clipboardData) && (e.clipboardData || window.clipboardData).getData("text")) || "";
    if (!isTunnelTarget(text.trim())) return;
    e.preventDefault();
    $("#connTarget").value = text.trim();
    syncTargetKind();
  });
  let targetIsUrl = false;
  function syncTargetKind() {
    const url = isTunnelTarget($("#connTarget").value);
    if (url === targetIsUrl) return;
    targetIsUrl = url;
    $("#connectForm").classList.toggle("is-url", url);
    $("#connTag").hidden = !url;
    $("#linkArt").dataset.via = url ? "tunnel" : "";
    modeBtn.disabled = url;
    modeBtn.title = url ? "Bağlantı adresi: Cloudflare tüneli üzerinden bağlanılır" : "";
    $("#modeLabel").textContent = url ? "Tünel" : ($(".active b", modeMenu) || {}).textContent || "Otomatik";
    if (url) setMenu(false);
  }
  $("#connTarget").addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); $("#connPass").value ? doConnect() : $("#connPass").focus(); } });
  $("#connPassShow").addEventListener("click", (e) => {
    const inp = $("#connPass"), show = inp.type === "password";
    inp.type = show ? "text" : "password"; e.currentTarget.setAttribute("aria-pressed", show);
    e.currentTarget.setAttribute("aria-label", show ? "Parolayı gizle" : "Parolayı göster");
  });
  $("#connectForm").addEventListener("submit", (e) => { e.preventDefault(); doConnect(); });
  $("#connCancel").addEventListener("click", () => {
    const wasFailed = $("#connProgress").classList.contains("failed");
    if (state.pending && !wasFailed) {
      // Arka uçtaki denemeyi durdur (soket kapanır); eski arka uç için bağlanırsa kes yedeği.
      cancelled.add(state.pending.target);
      bridge.send("client.cancel", { connectId: state.pending.connectId, target: state.pending.target }).catch(() => {});
    }
    endPending(); if (!wasFailed) toast("Bağlantı denemesi bırakıldı", "warn");
  });

  const STEPS = ["connecting", "handshake", "waiting-approval", "connected"];
  const STEP_TEXT = { connecting: "Adres çözülüyor…", handshake: "Şifreli kanal kuruluyor…", "waiting-approval": "Karşı tarafın onayı bekleniyor…", connected: "Bağlandı. Oturum açılıyor…" };
  function setStep(step, err) {
    const box = $("#connProgress"); box.hidden = false; box.classList.toggle("failed", !!err);
    const idx = STEPS.indexOf(step);
    $$("#connSteps li").forEach((li, i) => {
      li.className = err ? (i < Math.max(idx, 0) ? "done" : i === Math.max(idx, 0) ? "fail" : "") : (i < idx ? "done" : i === idx ? (step === "connected" ? "done" : "cur") : "");
    });
    $("#connProgressText").textContent = err ? err : (step === "connecting" && state.pending && state.pending.tunnel ? "Bağlantı adresine ulaşılıyor…" : STEP_TEXT[step] || step);
    $("#connCancel").textContent = err ? "Kapat" : "Vazgeç";
    $("#connCancel").hidden = step === "connected" && !err;
    scene.set(err ? "failed" : step);
  }
  function setBusy(on, label) {
    $("#connectBtn").disabled = on; $("#connectBtn").classList.toggle("busy", on);
    $("#connectBtnText").textContent = label; $("#connectBtn").title = label;
  }
  function endPending() {
    state.pending = null; $("#connProgress").hidden = true; $("#connProgress").classList.remove("failed");
    setBusy(false, "Bağlan");
    scene.set("idle");
  }
  async function doConnect() {
    const target = $("#connTarget").value.trim().replace(/^(\d{3}) (\d{3}) (\d{3})$/, "$1$2$3");
    const viaTunnel = isTunnelTarget(target);
    const password = $("#connPass").value;
    if (!target) { shake(); toast("Kimlik ya da adres yazın", "warn"); $("#connTarget").focus(); return; }
    if (state.pending) return;
    cancelled.delete(target);
    const connectId = "c" + Date.now().toString(36) + Math.random().toString(36).slice(2, 7);
    state.pending = { target, step: "connecting", connectId, tunnel: viaTunnel };
    setBusy(true, "Bağlanıyor…");
    setStep("connecting");
    try {
      const r = await bridge.send("client.connect", { target, password, mode: viaTunnel ? "tunnel" : connMode, connectId });
      const s = r && state.sessions.get(r.sessionId);
      if (s && state.pending) finishPending(s.info);
    } catch (e) {
      if (state.pending && state.pending.connectId === connectId) failPending(e.message);
    }
  }
  function shake() { const c = $("#connectForm"); c.classList.remove("shake"); void c.offsetWidth; c.classList.add("shake"); }
  function failPending(msg) {
    if (!state.pending) return;
    setStep(state.pending.step || "connecting", msg);
    setBusy(false, "Yeniden dene");
    shake();
    state.pending = null;
  }
  function finishPending(info) {
    if (!state.pending || state.pending.done) return;
    state.pending.done = true;
    setStep("connected");
    pushHistory(state.pending ? state.pending.target : info.target, info.remoteName, info.via);
    $("#connPass").value = "";
    // halka dalgası görünsün diye kısa bekleme; azaltılmış harekette hemen
    setTimeout(() => { endPending(); showSession(info.sessionId); }, Mo.reduced ? 250 : 950);
  }

  // ======================================================================
  // Oturum olayları
  // ======================================================================
  bridge.on("session.state", (s) => {
    if (!s || !s.sessionId) return;
    const p = state.pending;
    if (s.state !== "connected" && s.state !== "closed") {
      if (p && (s.target === p.target || !s.target)) {
        if (s.state === "failed") failPending(s.error || "bilinmeyen hata");
        else if (!p.done) { p.step = s.state; setStep(s.state); }
      }
      if (s.state === "failed" && state.sessions.has(s.sessionId)) dropSession(s.sessionId, s.error);
      return;
    }
    if (s.state === "closed") { dropSession(s.sessionId); return; }
    // connected
    if (cancelled.has(s.target)) { cancelled.delete(s.target); bridge.send("client.disconnect", { sessionId: s.sessionId }).catch(() => {}); return; }
    let rec = state.sessions.get(s.sessionId);
    if (!rec) { rec = { info: s, openedAt: Date.now(), stats: {}, statsAt: 0, ether: null, dev: null, tunnels: [], inventory: null }; state.sessions.set(s.sessionId, rec); }
    else rec.info = Object.assign(rec.info, s);
    renderSessionNav();
    if (p && !p.done) finishPending(s);
    else if (state.active === s.sessionId) renderSessionChrome();
  });
  bridge.on("session.closed", (d) => { if (state.sessions.has(d.sessionId)) { dropSession(d.sessionId, d.reason); } });
  bridge.on("session.stats", (d) => { if (d && state.sessions.has(d.sessionId)) applyStats(d.sessionId, d); });

  function dropSession(sid, reason) {
    const rec = state.sessions.get(sid); if (!rec) return;
    state.sessions.delete(sid);
    toast(`Oturum kapandı: ${rec.info.remoteName || rec.info.target}${reason ? " (" + reason + ")" : ""}`, "warn");
    if (state.active === sid) {
      closeScreen(); state.active = null;
      const next = [...state.sessions.keys()][0];
      if (next && !$("#session").hidden) showSession(next); else { hideSession(); showView(state.view === "session" ? "connect" : state.view); }
    }
    renderSessionNav();
  }
  function renderSessionNav() {
    const n = state.sessions.size;
    $("#navSession").disabled = n === 0;
    $("#sessCount").hidden = n === 0; $("#sessCount").textContent = n;
    $("#openSessionsBox").hidden = n === 0;
    const list = [...state.sessions.values()];
    Mo.paintList($("#openSessions"), list.map(({ info }) => `
      <li><button class="chip open" type="button" data-open="${esc(info.sessionId)}">${icon("i-session")}<b>${esc(info.remoteName || info.target)}</b><small>${esc(fmtTarget(info.target))}</small></button></li>`).join(""),
      list.map((x) => x.info.sessionId).join("|"));
    if (!$("#session").hidden) renderSessionTabs();
  }
  $("#openSessions").addEventListener("click", (e) => { const b = e.target.closest("[data-open]"); if (b) showSession(b.dataset.open); });

  // ======================================================================
  // Oturum görünümü
  // ======================================================================
  let screen = null;
  const sTabsSlider = Mo.slider($("#sTabs"), ".s-tab");
  function showSession(sid) {
    if (!sid || !state.sessions.has(sid)) return;
    const changed = state.active !== sid || !screen;
    state.active = sid;
    $("#session").hidden = false;
    $$(".nav-item").forEach((n) => n.classList.toggle("active", n.dataset.view === "session"));
    renderSessionTabs(); renderSessionChrome();
    if (changed) {
      openScreen(sid);
      loadEther(); loadDevices(); refreshTunnels();
      const rec = state.sessions.get(sid); renderInventory(rec.inventory);
    }
    setTimeout(() => $("#screen").focus(), 30);
  }
  function hideSession() {
    // Oturum açık kalır; yalnız görünüm gizlenir (ekran akışı durdurulur, dönüşte yeniden bağlanır)
    if ($("#session").hidden) return;
    $("#session").hidden = true; closeScreen();
    if (document.fullscreenElement) document.exitFullscreen?.();
    $$(".nav-item").forEach((n) => n.classList.toggle("active", n.dataset.view === state.view));
  }

  // İlk kare gelince (ipucu gizlenince) ekran tuvale çizilerek gelir
  let revealArmed = false;
  new MutationObserver(() => {
    if (revealArmed && $("#screenHint").style.display === "none") { revealArmed = false; Mo.drawIn($("#screen"), $("#scan")); }
  }).observe($("#screenHint"), { attributes: true, attributeFilter: ["style"] });

  function openScreen(sid) {
    closeScreen();
    const canvas = $("#screen"), hint = $("#screenHint");
    hint.style.display = ""; hint.textContent = "görüntü bekleniyor…";
    revealArmed = true;
    screen = mock || typeof RemoteScreen === "undefined" ? new DemoScreen(canvas, hint) : new RemoteScreen(canvas, hint);
    screen.onStats = (x) => applyStats(sid, typeof x === "number" ? { fps: x } : x || {});
    screen.connect(bridge.viewUrl(sid));
  }
  function closeScreen() { if (screen) { try { screen.close(); } catch {} screen = null; } }

  function renderSessionTabs() {
    $("#sTabs").innerHTML = [...state.sessions.values()].map(({ info }) => `
      <button class="s-tab" role="tab" type="button" data-sid="${esc(info.sessionId)}" aria-selected="${info.sessionId === state.active}" tabindex="${info.sessionId === state.active ? 0 : -1}" title="${esc(viaText(info.via))}">
        ${icon(viaIcon(info.via))}<span>${esc(info.remoteName || info.target)}</span><small>${esc(fmtTarget(info.target))}</small></button>`).join("");
    sTabsSlider.update();
  }
  $("#sTabs").addEventListener("click", (e) => { const b = e.target.closest("[data-sid]"); if (b && b.dataset.sid !== state.active) showSession(b.dataset.sid); });

  function renderSessionChrome() {
    const rec = state.sessions.get(state.active); if (!rec) return;
    const s = rec.info;
    $("#sBandWho").textContent = `${s.remoteName || "Uzak bilgisayar"} kontrol ediliyor`;
    $("#sBandPerms").innerHTML = permList(s.perms).map((x) => `<span>${x}</span>`).join("");
    renderMonitors(s.monitors || [], s.monitorIndex || 0);
    renderSessionInfo();
    renderGauges();
    // İzin yoksa ilgili sekmeleri kapat
    const can = (k) => permVal(s.perms, k) || !s.perms;
    $("#pt-ether").disabled = !can("ether"); $("#pt-devices").disabled = !can("devices"); $("#pt-tunnels").disabled = !can("tunnel");
    $("#pt-ether").title = can("ether") ? "" : "Karşı taraf ağ köprüsü izni vermedi";
    $("#pt-devices").title = can("devices") ? "" : "Karşı taraf USB/seri izni vermedi";
    $("#pt-tunnels").title = can("tunnel") ? "" : "Karşı taraf tünel izni vermedi";
    const sel = $('#pTabs [aria-selected="true"]'); if (sel && sel.disabled) selectPanelTab($("#pt-screen"));
  }

  // Canlı göstergeler
  function applyStats(sid, d) {
    const rec = state.sessions.get(sid); if (!rec) return;
    for (const k of ["fps", "rttMs", "kbps", "codec", "hw", "frameMs"]) if (d[k] !== undefined && d[k] !== null) rec.stats[k] = d[k];
    rec.statsAt = Date.now();
    if (sid === state.active) renderGauges();
  }
  function renderGauges() {
    const rec = state.sessions.get(state.active); if (!rec) return;
    const st = rec.stats, fresh = Date.now() - rec.statsAt < 3000;
    const num = (x) => (fresh && typeof x === "number" ? x : null);
    Mo.count($("#gFps"), num(st.fps));
    Mo.count($("#gRtt"), num(st.rttMs));
    Mo.count($("#gKbps"), num(st.kbps), (v) => Math.round(v).toLocaleString("tr-TR"));
    $("#gCodec").textContent = st.codec ? st.codec + (st.hw === true ? " · donanım" : st.hw === false ? " · yazılım" : "") : "—";
    const q = fresh && st.rttMs !== undefined ? (st.rttMs < 60 ? "ok" : st.rttMs < 150 ? "warn" : "err") : "";
    const box = $("#gRttBox"); box.classList.remove("ok", "warn", "err"); if (q) box.classList.add(q);
    $("#liveDot").className = "live-dot " + (fresh ? q || "ok" : "");
  }

  $("#sBack").addEventListener("click", () => { hideSession(); showView(state.view === "session" ? "connect" : state.view); });
  $("#sDisconnect").addEventListener("click", () => {
    const sid = state.active; if (!sid) return;
    call("client.disconnect", { sessionId: sid }).then(() => { if (state.sessions.has(sid)) dropSession(sid); }).catch(() => {});
  });
  $("#sFull").addEventListener("click", () => { if (!document.fullscreenElement) $("#session").requestFullscreen?.(); else document.exitFullscreen?.(); });
  $("#sCad").addEventListener("click", () => sendActive("client.cad"));
  $("#sPanelBtn").addEventListener("click", togglePanel);
  function setPanel(open) {
    $("#sBody").classList.toggle("no-panel", !open);
    $("#sPanelBtn").setAttribute("aria-pressed", open);
    try { localStorage.setItem("tme-drawer", open ? "1" : "0"); } catch {}
  }
  function togglePanel() { setPanel($("#sBody").classList.contains("no-panel")); }
  function sendActive(cmd, extra) {
    if (!state.active) return Promise.resolve();
    return call(cmd, Object.assign({ sessionId: state.active }, extra || {})).catch(() => {});
  }

  // Çekmece sekmeleri (ARIA tabs, ok tuşlarıyla; alt çizgi kayar)
  const ptabs = $$("#pTabs [role=tab]");
  Mo.slider($("#pTabs"), "[role=tab]");
  function selectPanelTab(t, focus) {
    ptabs.forEach((x) => { const on = x === t; x.setAttribute("aria-selected", on); x.tabIndex = on ? 0 : -1; $("#" + x.getAttribute("aria-controls")).hidden = !on; });
    if (focus) t.focus();
    if (t.id === "pt-tunnels") refreshTunnels();
    if (t.id === "pt-ether") loadEther();
    if (t.id === "pt-devices") loadDevices();
  }
  ptabs.forEach((t) => {
    t.addEventListener("click", () => selectPanelTab(t));
    t.addEventListener("keydown", (e) => {
      const en = ptabs.filter((x) => !x.disabled), i = en.indexOf(t);
      let n = null;
      if (e.key === "ArrowRight") n = en[(i + 1) % en.length]; else if (e.key === "ArrowLeft") n = en[(i - 1 + en.length) % en.length];
      else if (e.key === "Home") n = en[0]; else if (e.key === "End") n = en[en.length - 1];
      if (n) { e.preventDefault(); selectPanelTab(n, true); }
    });
  });

  // ---------- Ekran sekmesi ----------
  function renderMonitors(mons, idx) {
    const map = $("#monMap");
    if (!mons.length) { map.innerHTML = `<button class="mon" type="button" role="radio" aria-checked="true" style="left:10px;top:10px;right:10px;bottom:10px">1</button>`; $("#monMeta").textContent = ""; return; }
    const minX = Math.min(...mons.map((m) => m.x)), minY = Math.min(...mons.map((m) => m.y));
    const maxX = Math.max(...mons.map((m) => m.x + m.w)), maxY = Math.max(...mons.map((m) => m.y + m.h));
    const W = map.clientWidth || 318, H = map.clientHeight || 104, pad = 12;
    const k = Math.min((W - pad * 2) / (maxX - minX), (H - pad * 2) / (maxY - minY));
    const ox = (W - (maxX - minX) * k) / 2, oy = (H - (maxY - minY) * k) / 2;
    map.innerHTML = mons.map((m) => `
      <button class="mon" type="button" role="radio" aria-checked="${m.index === idx}" data-mon="${m.index}" tabindex="${m.index === idx ? 0 : -1}"
        aria-label="Monitör ${m.index + 1}, ${m.w}×${m.h}${m.primary ? ", birincil" : ""}"
        style="left:${ox + (m.x - minX) * k + 3}px;top:${oy + (m.y - minY) * k + 3}px;width:${m.w * k - 6}px;height:${m.h * k - 6}px">
        <span>${m.index + 1}${m.primary ? " · ana" : ""}<small>${m.w}×${m.h}</small></span></button>`).join("");
    $("#monMeta").textContent = mons.length + " ekran";
  }
  $("#monMap").addEventListener("click", (e) => {
    const b = e.target.closest("[data-mon]"); if (!b) return;
    const rec = state.sessions.get(state.active); if (!rec) return;
    rec.info.monitorIndex = +b.dataset.mon;
    renderMonitors(rec.info.monitors || [], rec.info.monitorIndex);
    sendActive("client.selectMonitor", { index: rec.info.monitorIndex });
  });
  $("#monMap").addEventListener("keydown", (e) => {
    const bs = $$("[data-mon]", $("#monMap")); const i = bs.indexOf(document.activeElement);
    const d = e.key === "ArrowRight" || e.key === "ArrowDown" ? 1 : e.key === "ArrowLeft" || e.key === "ArrowUp" ? -1 : 0;
    if (d && i >= 0) { e.preventDefault(); const n = bs[(i + d + bs.length) % bs.length]; n.click(); $(`[data-mon="${n.dataset.mon}"]`).focus(); }
  });
  // Monitör haritası çekmece açılınca doğru ölçülsün
  if (window.ResizeObserver) new ResizeObserver(() => { const rec = state.sessions.get(state.active); if (rec && $("#monMap").clientWidth) renderMonitors(rec.info.monitors || [], rec.info.monitorIndex || 0); }).observe($("#monMap"));

  // Kalite: hazır ayar + azami bit hızı (maxKbps)
  const QUALITY = {
    fast: { jpeg: 55, maxFps: 30, scale: 0.6, mbps: 5 },
    balanced: { jpeg: 72, maxFps: 30, scale: 0.85, mbps: 10 },
    high: { jpeg: 85, maxFps: 60, scale: 1, mbps: 20 },
  };
  let qPreset = "balanced";
  Mo.slider($("#qualitySeg"));
  segRadio($("#qualitySeg"), "q", (v) => {
    qPreset = v; const q = QUALITY[v];
    $("#qFps").value = String(q.maxFps); $("#qScale").value = String(q.scale); $("#qKbps").value = String(q.mbps); showKbps();
    sendQuality();
  });
  function showKbps() { const v = +$("#qKbps").value; $("#qKbpsOut").textContent = v; $("#qKbps").setAttribute("aria-valuetext", v + " Mbps"); }
  $("#qKbps").addEventListener("input", showKbps);
  ["qFps", "qScale", "qKbps"].forEach((id) => $("#" + id).addEventListener("change", sendQuality));
  function sendQuality() {
    return sendActive("client.quality", { jpeg: QUALITY[qPreset].jpeg, maxFps: +$("#qFps").value, scale: +$("#qScale").value, maxKbps: Math.round(+$("#qKbps").value * 1000) });
  }
  $("#sKeyframe").addEventListener("click", () => { sendQuality(); toast("Tam kare istendi", "info"); });
  $("#sTypeText").addEventListener("click", () => { const t = $("#sText").value; if (t) sendActive("client.sendText", { text: t }).then(() => toast("Metin gönderildi", "success")); });
  $("#sClip").addEventListener("click", () => { const t = $("#sText").value; if (t) sendActive("client.clipboard", { text: t }).then(() => toast("Uzak panoya kondu", "success")); });
  bridge.on("clipboard", (d) => { if (d && d.text) { $("#sText").value = d.text; toast("Uzak panodan metin geldi", "info"); } });

  // ---------- Sürücü listesi (köprü + cihaz ortak) ----------
  const DRV = {
    ok: ["Kurulu", "ok"], missing: ["Kurulu değil", "err"], outdated: ["Güncel değil", "warn"],
    installing: ["Kuruluyor…", "accent"], error: ["Hata", "err"], unsupported: ["Desteklenmiyor", "warn"],
  };
  const drvHelp = {}; // driverId -> device.installDriver sonucu (elle kurulum yönergesi)
  function renderDrivers(ul, drivers) {
    const list = drivers || [];
    ul._drivers = list;
    Mo.paintList(ul, list.map((d) => {
      const [txt, cls] = DRV[d.status] || [d.status, ""];
      const canInstall = (d.status === "missing" || d.status === "outdated" || d.status === "error") && d.side === "local";
      return `<li><b>${esc(d.name)}</b><span class="st ${cls}">${txt}</span>
        <small>${d.side === "remote" ? "uzak bilgisayar" : "bu bilgisayar"}${d.version ? " · v" + esc(d.version) : ""}${d.detail ? " · " + esc(d.detail) : ""}
        ${canInstall ? ` · <button class="text-btn" type="button" data-install="${esc(d.id)}" aria-expanded="${drvHelp[d.id] ? "true" : "false"}">Kurulum yardımı</button>` : ""}
        ${d.status === "missing" && d.side === "remote" ? " · uzak tarafta kurulmalı" : ""}</small>${canInstall && drvHelp[d.id] ? drvHelpHtml(drvHelp[d.id]) : ""}</li>`;
    }).join("") || `<li><span class="empty">Bilgi yok</span></li>`, list.map((d) => d.id).join("|"));
  }
  document.addEventListener("click", (e) => {
    const b = e.target.closest("[data-install]"); if (!b) return;
    const id = b.dataset.install;
    if (drvHelp[id]) { delete drvHelp[id]; rerenderDrivers(); return; }
    b.disabled = true;
    call("device.installDriver", { driverId: id }).then((r) => {
      drvHelp[id] = r || {}; rerenderDrivers();
      toast((r && (r.message || r.installHint)) || "Bu sürücü elle kurulmalı", "info");
    }).catch(() => { b.disabled = false; });
  });
  function drvHelpHtml(r) {
    const hint = r.installHint && !(r.message || "").includes(r.installHint) ? r.installHint : "";
    return `<div class="drv-help">${r.message ? `<p>${esc(r.message)}</p>` : ""}${hint ? `<p>${esc(hint)}</p>` : ""}
      ${r.installUrl ? `<p class="drv-url">${(r.message || "").includes(r.installUrl) ? "" : `<span class="num">${esc(r.installUrl)}</span>`}<button class="text-btn" type="button" data-copy-url="${esc(r.installUrl)}">Bağlantıyı kopyala</button></p>` : ""}</div>`;
  }
  function rerenderDrivers() { ["#etherDrivers", "#devDrivers"].forEach((q) => { const ul = $(q); if (ul && ul._drivers) renderDrivers(ul, ul._drivers); }); }
  document.addEventListener("click", (e) => {
    const b = e.target.closest("[data-copy-url]"); if (!b) return;
    const url = b.dataset.copyUrl, done = () => toast("Bağlantı kopyalandı; tarayıcınıza yapıştırın", "success");
    const fallback = () => {
      const t = document.createElement("textarea"); t.value = url; t.style.position = "fixed"; t.style.opacity = "0";
      document.body.appendChild(t); t.select(); try { document.execCommand("copy"); done(); } catch { toast("Kopyalanamadı", "error"); } t.remove();
    };
    if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(url).then(done, fallback); else fallback();
  });
  const unsupported = (e) => /bilinmeyen|unknown|desteklen/i.test(e && e.message || "");

  // ---------- Ağ köprüsü ----------
  let etherPickNic = null;
  async function loadEther() {
    const sid = state.active; if (!sid || $("#pt-ether").disabled) return;
    try { const e = await bridge.send("ether.getState", { sessionId: sid }); onEther(e); }
    catch (err) { renderEtherUnavailable(unsupported(err) ? "Arka uç bu sürümde ağ köprüsünü desteklemiyor." : err.message); }
  }
  function renderEtherUnavailable(msg) {
    $("#etherState").className = "state-line err"; $("#etherState").innerHTML = `<span class="dot err"></span><b>Kullanılamıyor</b><span class="state-sub">${esc(msg)}</span>`;
    $("#etherToggle").disabled = true; $("#etherNics").innerHTML = ""; $("#etherDrivers").innerHTML = ""; $("#etherStatsSec").hidden = true;
    $("#etherFlow").dataset.state = "err";
  }
  bridge.on("ether.update", onEther);
  function onEther(e) {
    if (!e) return;
    const rec = state.sessions.get(e.sessionId || state.active); if (!rec) return;
    rec.ether = e;
    if ((e.sessionId || state.active) === state.active) renderEther();
  }
  const ETHER_TXT = { off: ["Kapalı", ""], starting: ["Açılıyor…", "busy"], on: ["Açık", "ok"], stopping: ["Kapatılıyor…", "busy"], error: ["Hata", "err"] };
  function renderEther() {
    const rec = state.sessions.get(state.active); const e = rec && rec.ether; if (!e) return;
    const [txt, cls] = ETHER_TXT[e.state] || [e.state, ""];
    const nic = (e.nics || []).find((n) => n.id === e.remoteNicId);
    const missing = (e.drivers || []).find((d) => d.status !== "ok");
    const sub = e.state === "on" && nic ? `${esc(e.localAdapter || "TME Uzak Ağ")} ⇄ ${esc(nic.name)}` : e.state === "error" ? esc(e.error || "") : missing ? `${esc(missing.name)}: ${DRV[missing.status]?.[0] || missing.status}` : "";
    $("#etherState").className = "state-line" + (e.state === "error" ? " err" : "");
    $("#etherState").innerHTML = `<span class="dot ${cls}"></span><b>${txt}</b><span class="state-sub">${sub}</span>`;
    $("#etherLed").className = "tab-dot " + (e.state === "on" ? "ok" : e.state === "starting" || e.state === "stopping" ? "busy" : e.state === "error" ? "err" : "");
    $("#etherFlow").dataset.state = e.state === "on" ? "on" : e.state === "starting" || e.state === "stopping" ? "busy" : e.state === "error" ? "err" : "off";
    $("#etherFlowR").textContent = nic ? nic.name : "Uzak ağ";
    const tog = $("#etherToggle");
    tog.checked = e.state === "on" || e.state === "starting";
    tog.disabled = e.state === "starting" || e.state === "stopping" || (!!missing && e.state === "off");
    if (missing && !$("#etherMore").dataset.auto) { $("#etherMore").open = true; $("#etherMore").dataset.auto = "1"; }
    if (!etherPickNic || e.state !== "off") etherPickNic = e.remoteNicId;
    const locked = e.state !== "off";
    const nics = e.nics || [];
    Mo.paintList($("#etherNics"), nics.map((n) => `
      <button class="opt" type="button" role="radio" data-nic="${esc(n.id)}" aria-checked="${n.id === etherPickNic}" ${locked || !n.bridgeable ? "disabled" : ""}
        tabindex="${n.id === etherPickNic ? 0 : -1}">
        <span class="radio"></span><b>${esc(n.name)}</b>
        <span class="side-note">${n.up ? (n.speedMbps >= 1000 ? n.speedMbps / 1000 + " Gb/s" : n.speedMbps + " Mb/s") : "bağlı değil"}</span>
        <small>${esc(n.description)}${n.ipv4 && n.ipv4.length ? " · " + esc(n.ipv4.join(", ")) : ""}${n.bridgeable === false ? " · " + esc(n.reason || "köprülenemez") : ""}</small>
      </button>`).join("") || `<p class="empty">Uzak ağ kartı bulunamadı.</p>`, nics.map((n) => n.id).join("|"));
    renderDrivers($("#etherDrivers"), e.drivers);
    const s = e.stats || {};
    $("#etherStatsSec").hidden = e.state !== "on";
    $("#etherStats").innerHTML = `
      <div><dt>Gönderilen</dt><dd class="num">${fmtBytes(s.bytesUp)} · ${(s.framesUp || 0).toLocaleString("tr-TR")} çerçeve</dd></div>
      <div><dt>Alınan</dt><dd class="num">${fmtBytes(s.bytesDown)} · ${(s.framesDown || 0).toLocaleString("tr-TR")} çerçeve</dd></div>
      <div><dt>Öğrenilen MAC</dt><dd class="num">${s.macsLearned || 0}</dd></div>`;
  }
  $("#etherNics").addEventListener("click", (e) => {
    const b = e.target.closest("[data-nic]"); if (!b || b.disabled) return;
    etherPickNic = b.dataset.nic; renderEther();
  });
  $("#etherToggle").addEventListener("change", (e) => {
    const sid = state.active, on = e.target.checked;
    e.target.disabled = true;
    call(on ? "ether.enable" : "ether.disable", on ? { sessionId: sid, remoteNicId: etherPickNic } : { sessionId: sid })
      .then(onEther).catch(() => loadEther());
  });
  $("#etherRefresh").addEventListener("click", loadEther);

  // ---------- Cihazlar ----------
  async function loadDevices() {
    const sid = state.active; if (!sid || $("#pt-devices").disabled) return;
    try { onDevices(await bridge.send("device.list", { sessionId: sid })); }
    catch (err) {
      $("#devList").innerHTML = `<li class="dev"><span></span><span class="dev-err">${esc(unsupported(err) ? "Arka uç bu sürümde USB/seri aktarımı desteklemiyor." : err.message)}</span></li>`;
      $("#devDrivers").innerHTML = ""; $("#devFlow").dataset.state = "err"; $("#devFlowR").textContent = "Kullanılamıyor";
    }
  }
  bridge.on("device.update", onDevices);
  function onDevices(d) {
    if (!d) return;
    const sid = d.sessionId || state.active, rec = state.sessions.get(sid); if (!rec) return;
    rec.dev = d;
    if (sid === state.active) renderDevices();
  }
  const COM_CHOICES = Array.from({ length: 20 }, (_, i) => "COM" + (10 + i));
  function renderDevices() {
    const rec = state.sessions.get(state.active); const d = rec && rec.dev; if (!d) return;
    const drv = (id) => (d.drivers || []).find((x) => x.id === id);
    const ready = (kind) => kind === "serial" ? (drv("vcom") || {}).status === "ok" : (drv("usbip") || {}).status === "ok" && (!drv("usbip-host") || drv("usbip-host").status === "ok");
    const devs = d.devices || [];
    const used = new Set(devs.map((x) => x.localPort).filter(Boolean));
    const keepSel = {}; $$("#devList [data-com]").forEach((s) => (keepSel[s.dataset.com] = s.value));
    Mo.paintList($("#devList"), devs.map((x) => {
      const busy = x.state === "attaching" || x.state === "detaching";
      const ok = ready(x.kind);
      let side = "";
      if (x.state === "attached") side = `<button class="btn sm" type="button" data-detach="${esc(x.deviceId)}">${icon("i-unlink")}Bırak</button>`;
      else if (busy) side = `<span class="st accent">${x.state === "attaching" ? "Bağlanıyor…" : "Bırakılıyor…"}</span>`;
      else if (x.state === "busy") side = `<span class="st warn">Meşgul</span>`;
      else if (x.state === "unsupported") side = `<span class="st">Desteklenmiyor</span>`;
      else if (!ok) side = `<span class="st err">Sürücü yok</span>`;
      else side = `${x.kind === "serial" ? `<select class="input" data-com="${esc(x.deviceId)}" aria-label="${esc(x.name)} için yerel COM numarası"><option value="">COM otomatik</option>${COM_CHOICES.filter((c) => !used.has(c)).map((c) => `<option${keepSel[x.deviceId] === c ? " selected" : ""}>${c}</option>`).join("")}</select>` : ""}
        <button class="btn sm primary" type="button" data-attach="${esc(x.deviceId)}">${icon("i-link")}Bağla</button>`;
      const where = x.state === "attached" ? `<div class="dev-state">${icon("i-check")}Bu bilgisayarda <span class="num">${esc(x.localPort || "")}</span></div>` : "";
      return `<li class="dev ${x.state === "attached" ? "attached" : ""}">
        ${icon(x.kind === "usb" ? "i-usb" : "i-serial")}
        <div class="dev-main"><b>${esc(x.name)}</b><small>${x.kind === "usb" ? "USB" : "Seri"} · ${esc(x.description || x.port || "")}</small>${where}
          ${x.error && x.state !== "attached" ? `<span class="dev-err">${esc(x.error)}</span>` : ""}</div>
        <div class="dev-side">${side}</div>
        ${busy ? `<span class="bar"></span>` : ""}
      </li>`;
    }).join("") || `<li class="dev"><span></span><span class="empty">Uzak bilgisayarda paylaşılabilir cihaz yok.</span></li>`, devs.map((x) => x.deviceId).join("|"));
    renderDrivers($("#devDrivers"), d.drivers);
    if ((d.drivers || []).some((x) => x.status !== "ok") && !$("#devMore").dataset.auto) { $("#devMore").open = true; $("#devMore").dataset.auto = "1"; }
    const att = devs.filter((x) => x.state === "attached");
    const anyBusy = devs.some((x) => x.state === "attaching" || x.state === "detaching");
    $("#devLed").className = "tab-dot " + (anyBusy ? "busy" : att.length ? "ok" : "");
    $("#devFlow").dataset.state = anyBusy ? "busy" : att.length ? "on" : "off";
    $("#devFlowR").textContent = att.length ? `${att.length} cihaz · ${att.map((x) => x.localPort).filter(Boolean).join(", ")}` : anyBusy ? "Bağlanıyor…" : "Bağlı cihaz yok";
  }
  $("#devList").addEventListener("click", (e) => {
    const a = e.target.closest("[data-attach]"), r = e.target.closest("[data-detach]");
    if (a) {
      a.disabled = true;
      const sel = $(`[data-com="${a.dataset.attach}"]`);
      call("device.attach", { sessionId: state.active, deviceId: a.dataset.attach, localPort: sel && sel.value ? sel.value : null })
        .then((dev) => patchDevice(dev)).catch(() => (a.disabled = false));
    } else if (r) {
      r.disabled = true;
      call("device.detach", { sessionId: state.active, deviceId: r.dataset.detach }).then((dev) => patchDevice(dev)).catch(() => (r.disabled = false));
    }
  });
  function patchDevice(dev) {
    const rec = state.sessions.get(state.active); if (!rec || !rec.dev || !dev || !dev.deviceId) return;
    const i = rec.dev.devices.findIndex((x) => x.deviceId === dev.deviceId);
    if (i >= 0) { rec.dev.devices[i] = Object.assign(rec.dev.devices[i], dev); renderDevices(); }
  }
  $("#devRefresh").addEventListener("click", loadDevices);

  // ---------- Tüneller ----------
  let tunKind = "tcp";
  Mo.slider($("#tunKind"));
  segRadio($("#tunKind"), "kind", (v) => { tunKind = v; $("#tunForm").classList.toggle("socks", v === "socks"); if (v === "socks" && !$("#tunLocal").value) $("#tunLocal").value = "1080"; });
  $("#tunForm").addEventListener("submit", async (e) => {
    e.preventDefault(); if (!state.active) return;
    const spec = { sessionId: state.active, kind: tunKind, localPort: +($("#tunLocal").value || 0) };
    if (tunKind !== "socks") {
      spec.remoteHost = $("#tunRHost").value.trim(); spec.remotePort = +$("#tunRPort").value;
      if (!spec.remoteHost || !spec.remotePort) { toast("Uzak host ve port yazın", "warn"); return; }
    }
    try { await call("tunnel.create", spec); toast("Tünel açıldı", "success"); $("#tunRPort").value = ""; refreshTunnels(); } catch {}
  });
  bridge.on("tunnel.update", () => refreshTunnels());
  bridge.on("tunnel.removed", () => refreshTunnels());
  async function refreshTunnels() {
    const sid = state.active; if (!sid) return;
    let list = []; try { list = await bridge.send("tunnel.list", { sessionId: sid }); } catch {}
    list = Array.isArray(list) ? list : [];
    $("#tunMeta").textContent = list.length || "";
    Mo.paintList($("#tunnelList"), list.length ? list.map((t) => {
      const route = t.kind === "serial" ? `:${t.localPort} → ${t.serialPort} @${t.baud || ""}` : t.kind === "socks" ? `:${t.localPort} → SOCKS5` : `:${t.localPort} → ${t.remoteHost}:${t.remotePort}`;
      return `<li><span class="kind ${t.state === "error" ? "err" : ""}">${esc(String(t.kind).toUpperCase())}</span>
        <span class="route" title="${esc(route)}">${esc(route)}</span>
        <button class="icon-btn sm" type="button" data-rm="${esc(t.tunnelId)}" aria-label="Tüneli kapat" title="Kapat">${icon("i-x")}</button>
        <span class="meta"><span>↑ ${fmtBytes(t.bytesUp)}</span><span>↓ ${fmtBytes(t.bytesDown)}</span><span>${t.connections || 0} bağlantı</span><span>${t.state === "listening" ? "dinliyor" : esc(t.state)}${t.error ? ": " + esc(t.error) : ""}</span></span></li>`;
    }).join("") : `<li><span class="empty">Açık tünel yok. Örnek: yerel 1502 → 10.10.0.20:502 (Modbus TCP).</span></li>`, list.map((t) => t.tunnelId).join("|") || "0");
  }
  $("#tunnelList").addEventListener("click", (e) => {
    const b = e.target.closest("[data-rm]"); if (!b) return;
    call("tunnel.remove", { sessionId: state.active, tunnelId: b.dataset.rm }).then(refreshTunnels).catch(() => {});
  });
  setInterval(() => { if (state.active && !$("#session").hidden && !$("#pp-tunnels").hidden && !$("#sBody").classList.contains("no-panel")) refreshTunnels(); }, 2000);

  // ---------- Bilgi ----------
  function renderSessionInfo() {
    const rec = state.sessions.get(state.active); if (!rec) return;
    const s = rec.info;
    const row = (k, v) => `<div><dt>${k}</dt><dd>${v}</dd></div>`;
    $("#sessKv").innerHTML =
      row("Uzak ad", esc(s.remoteName || "—")) + row("Hedef", `<span class="num">${esc(fmtTarget(s.target))}</span>`) +
      row("İşletim sistemi", esc(s.os || "—")) + row("Yol", esc(viaText(s.via))) +
      row("Süre", `<span class="num" data-open="${rec.openedAt}">${fmtDur(Date.now() - rec.openedAt)}</span>`) +
      row("İzinler", esc(permText(s.perms))) +
      row("Oturum kimliği", `<span class="num">${esc(String(s.sessionId).slice(0, 18))}</span>`);
  }
  $("#invRefresh").addEventListener("click", () => { $("#invBox").innerHTML = `<p class="empty">Getiriliyor…</p>`; sendActive("remote.inventory"); });
  bridge.on("inventory", (d) => { const rec = state.sessions.get(state.active); if (rec) { rec.inventory = d; renderInventory(d); } });
  function renderInventory(d) {
    const box = $("#invBox");
    if (!d) { box.innerHTML = `<p class="empty">Henüz getirilmedi.</p>`; return; }
    const t = (rows) => `<table class="inv-t"><tbody>${rows.map(([a, b]) => `<tr><td>${esc(a)}</td><td>${esc(b)}</td></tr>`).join("")}</tbody></table>`;
    const m = d.machine || {};
    let h = `<div class="inv-h">Makine</div>` + t([["Ad", m.name], ["İşletim sistemi", m.os], ["Kullanıcı", m.user], ["İşlemci", m.cpu], ["Bellek", m.ramMb ? (m.ramMb / 1024).toFixed(0) + " GB" : "—"], ["Açık kalma", m.uptimeSec ? `${m.uptimeSec / 86400 | 0} gün ${(m.uptimeSec % 86400) / 3600 | 0} sa` : "—"]]);
    if (d.adapters?.length) h += `<div class="inv-h">Ağ kartları</div>` + t(d.adapters.map((a) => [a.name, (a.ipv4 && a.ipv4.join(", ")) || (a.up ? "IP yok" : "bağlı değil")]));
    if (d.serialPorts?.length) h += `<div class="inv-h">Seri portlar</div>` + t(d.serialPorts.map((s) => [s.name, s.description]));
    if (d.listening?.length) h += `<div class="inv-h">Dinlenen portlar</div>` + t(d.listening.slice(0, 30).map((p) => [`${p.proto} ${p.port}`, `${p.process || ""} ${p.address}`]));
    if (d.neighbors?.length) h += `<div class="inv-h">Uzak ağdaki cihazlar (ARP)</div>` + t(d.neighbors.slice(0, 30).map((n) => [n.ip, n.mac]));
    box.innerHTML = h;
  }

  // ======================================================================
  // Gelen bağlantı onayı (host)
  // ======================================================================
  const incomingQueue = [];
  let lastFocus = null;
  bridge.on("host.incoming", (d) => { incomingQueue.push(d); if ($("#incoming").hidden) nextIncoming(); });
  // Onay süresi doldu / karşı taraf vazgeçti (reason) ya da istek geçersizleşti: pencere açık kalmasın.
  bridge.on("host.incoming.cancelled", (d) => {
    const i = incomingQueue.findIndex((x) => x.requestId === (d && d.requestId)); if (i < 0) return;
    const shown = i === 0 && !$("#incoming").hidden;
    const req = incomingQueue.splice(i, 1)[0];
    if (!shown) return;
    $("#incoming").hidden = true;
    const who = req.remoteName || req.remoteAddress || "bilinmeyen";
    toast(d.reason === "peer-cancelled" ? `Karşı taraf vazgeçti: ${who}` : `Bağlantı isteğinin süresi doldu: ${who}`, "warn");
    if (incomingQueue.length) nextIncoming(); else lastFocus && lastFocus.focus && lastFocus.focus();
  });
  function nextIncoming() {
    const d = incomingQueue[0]; if (!d) return;
    lastFocus = document.activeElement;
    const row = (k, v) => `<div><dt>${k}</dt><dd>${v}</dd></div>`;
    $("#inWho").innerHTML = row("Bağlanan", `<b>${esc(d.remoteName || "Bilinmeyen")}</b>`) + row("Adres", `<span class="num">${esc(d.remoteAddress || "—")}</span>`) + row("Yol", d.via === "tunnel" ? `${icon("i-cloud")}<span>Tünel · genel bağlantı adresi</span>` : esc(viaText(d.via)));
    renderPermChecks($("#inPerms"), "ip", d.permissions || (state.host && state.host.settings && state.host.settings.defaultPerms) || { view: true, input: true });
    $("#incoming").hidden = false;
    $("#rejectBtn").focus();
  }
  function respond(accept) {
    const d = incomingQueue.shift(); if (!d) return;
    call("host.respond", { requestId: d.requestId, accept, permissions: accept ? readPermChecks("ip") : {} })
      .then(() => toast(accept ? "Bağlantıya izin verildi" : "Bağlantı reddedildi", accept ? "success" : "info")).catch(() => {});
    $("#incoming").hidden = true;
    if (incomingQueue.length) nextIncoming(); else lastFocus && lastFocus.focus && lastFocus.focus();
  }
  $("#acceptBtn").addEventListener("click", () => respond(true));
  $("#rejectBtn").addEventListener("click", () => respond(false));
  $("#incoming").addEventListener("keydown", (e) => {
    if (e.key === "Escape") { e.preventDefault(); respond(false); return; }
    if (e.key !== "Tab") return;
    const f = $$("button, input", $("#incoming .dialog")).filter((x) => !x.disabled);
    const i = f.indexOf(document.activeElement);
    if (e.shiftKey && i <= 0) { e.preventDefault(); f[f.length - 1].focus(); }
    else if (!e.shiftKey && i === f.length - 1) { e.preventDefault(); f[0].focus(); }
  });

  // ======================================================================
  // Ayarlar
  // ======================================================================
  let curTheme = "system";
  Mo.slider($("#themeSeg"));
  const themeSeg = segRadio($("#themeSeg"), "theme", (v) => { curTheme = v; applyTheme(v); });
  function applyTheme(t) {
    if (t === "system") document.documentElement.removeAttribute("data-theme"); else document.documentElement.setAttribute("data-theme", t);
    try { localStorage.setItem("tme-theme", t); } catch {}
  }
  $("#settingsForm").addEventListener("submit", (e) => {
    e.preventDefault();
    call("settings.set", { displayName: $("#setDisplayName").value.trim(), relayAddress: $("#setRelayAddr").value.trim(), theme: curTheme })
      .then(() => toast("Ayarlar kaydedildi", "success")).catch(() => {});
  });

  // ======================================================================
  // Saat: süreler, göstergelerin bayatlaması
  // ======================================================================
  function tick() {
    tickInvite();
    const hs = (state.host && state.host.sessions) || [];
    if (hs.length) {
      const first = Math.min(...hs.map((x) => new Date(x.since || Date.now()).getTime()));
      $("#hostBandTime").textContent = fmtDur(Date.now() - first);
    }
    $$("#hostSessions [data-since], #dKv [data-since]").forEach((td) => (td.textContent = fmtDur(Date.now() - new Date(td.dataset.since || Date.now()))));
    const rec = state.sessions.get(state.active);
    if (rec) {
      $("#sBandTime").textContent = fmtDur(Date.now() - rec.openedAt);
      const o = $("#sessKv [data-open]"); if (o) o.textContent = fmtDur(Date.now() - rec.openedAt);
      if (Date.now() - rec.statsAt > 3000) renderGauges();
    }
  }
  setInterval(tick, 1000);
  setInterval(greet, 60000);

  // ======================================================================
  // Başlat
  // ======================================================================
  try { const t = localStorage.getItem("tme-theme"); if (t) { curTheme = t; applyTheme(t); themeSeg.set(t); } } catch {}
  try { if (localStorage.getItem("tme-drawer") === "1") setPanel(true); } catch {}
  greet(); showKbps();
  bridge.on("host.state", renderHost);
  bridge.on("share.update", renderShare);
  bridge.on("invite.update", renderInvite);
  bridge.on("destek.update", renderDestek);
  bridge.on("discovery.update", renderDiscovery);
  bridge.on("toast", (d) => d && toast(d.text, d.kind));
  renderDiscovery([]); renderHistory(); renderSessionNav();

  if (mock) {
    $("#mockFlag").hidden = false;
    const b = $("#mockIncoming"); b.hidden = false; b.addEventListener("click", () => bridge.simulateIncoming());
  }

  bridge.ready.then(async () => {
    if (destekMode) {
      try { renderHost(await bridge.send("host.getState")); } catch {}
      try { renderDestek(await bridge.send("destek.getState")); } catch {}
      return;
    }
    try { renderInvite(await bridge.send("invite.getState")); } catch {}
    try { renderHost(await bridge.send("host.getState")); } catch {}
    try { renderShare(await bridge.send("share.getState")); } catch {}
    try { renderDiscovery(await bridge.send("discovery.list")); } catch {}
    loadHistory();
    try {
      const st = await bridge.send("settings.get");
      $("#setDisplayName").value = st.displayName || ""; $("#setRelayAddr").value = st.relayAddress || "";
      if (st.theme) { curTheme = st.theme; applyTheme(curTheme); themeSeg.set(curTheme); }
    } catch {}
    try {
      const info = await bridge.send("app.info");
      $("#appKv").innerHTML = `<div><dt>Sürüm</dt><dd class="num">${esc(info.version || "—")}</dd></div>
        <div><dt>Makine</dt><dd>${esc(info.machineName || "—")}</dd></div><div><dt>İşletim sistemi</dt><dd>${esc(info.os || "—")}</dd></div>
        <div><dt>Mod</dt><dd>${mock ? "Önizleme (sahte veri)" : "Canlı"}</dd></div>`;
    } catch {}
  });
})();
