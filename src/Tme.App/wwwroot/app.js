/* TME Kontrol arayüz mantığı. Token varsa yerel köprüye bağlanır; yoksa mock modu. */
(function () {
  "use strict";
  const $ = (s, r = document) => r.querySelector(s);
  const $$ = (s, r = document) => [...r.querySelectorAll(s)];
  const token = new URLSearchParams(location.search).get("token");

  // ---------- Köprü ----------
  class WsBridge {
    constructor(token) {
      this.token = token; this.seq = 1; this.pending = new Map(); this.handlers = {};
      this.ready = new Promise((res) => (this._ready = res));
      this._open();
    }
    _open() {
      this.ws = new WebSocket(`ws://${location.host}/ws?token=${this.token}`);
      this.ws.onopen = () => this._ready();
      this.ws.onmessage = (e) => {
        const m = JSON.parse(e.data);
        if (m.id && this.pending.has(m.id)) {
          const { resolve, reject } = this.pending.get(m.id); this.pending.delete(m.id);
          m.ok ? resolve(m.result) : reject(new Error(m.error || "hata"));
        } else if (m.event) this._emit(m.event, m.data);
      };
      this.ws.onclose = () => setTimeout(() => this._open(), 1500);
    }
    send(cmd, args) {
      return new Promise((resolve, reject) => {
        const id = this.seq++; this.pending.set(id, { resolve, reject });
        this.ws.send(JSON.stringify({ id, cmd, args: args || {} }));
        setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); reject(new Error("zaman aşımı")); } }, 20000);
      });
    }
    on(ev, cb) { (this.handlers[ev] = this.handlers[ev] || []).push(cb); }
    _emit(ev, data) { (this.handlers[ev] || []).forEach((cb) => cb(data)); }
    viewUrl(sid) { return `ws://${location.host}/view?token=${this.token}&session=${sid}`; }
    isMock() { return false; }
  }

  // Mock: tasarım önizlemesi
  class MockBridge {
    constructor() { this.handlers = {}; this.ready = Promise.resolve(); this._mkState(); }
    _mkState() {
      this.host = {
        id: "482910375", password: "K7MXQ9PA", listening: true, port: 47800,
        relayConnected: true, relayAddress: "relay.ornek.com:47900",
        lanAddresses: ["192.168.1.24", "10.0.0.5"],
        settings: { enabled: true, port: 47800, requireConsent: true, permanentPassword: null,
          defaultPerms: { view: true, input: true, tunnel: true, serial: true }, allowLanDiscovery: true, useRelay: true },
        sessions: [],
      };
      setTimeout(() => this._emit("discovery.update", [
        { id: "111222333", name: "ATOLYE-PC", address: "192.168.1.31", port: 47800 },
        { id: "444555666", name: "SAHA-LAPTOP", address: "192.168.1.52", port: 47800 },
      ]), 400);
    }
    on(ev, cb) { (this.handlers[ev] = this.handlers[ev] || []).push(cb); }
    _emit(ev, d) { (this.handlers[ev] || []).forEach((cb) => cb(d)); }
    viewUrl() { return "mock"; }
    isMock() { return true; }
    async send(cmd, args) {
      switch (cmd) {
        case "host.getState": return this.host;
        case "host.newPassword": this.host.password = Math.random().toString(36).slice(2, 10).toUpperCase(); return this.host;
        case "host.setSettings": Object.assign(this.host.settings, args); return this.host;
        case "settings.get": return { relayAddress: this.host.relayAddress, theme: "system", displayName: "BENIM-PC" };
        case "settings.set": return args;
        case "discovery.list": return [];
        case "client.connect": {
          const sid = "mock" + Date.now();
          setTimeout(() => this._emit("session.state", {
            sessionId: sid, target: args.target, remoteName: "ATOLYE-PC", os: "Windows 11 Pro",
            state: "connected", via: "direct", perms: { view: true, input: true, tunnel: true, serial: true },
            monitors: [{ index: 0, name: "DISPLAY1", x: 0, y: 0, w: 1920, h: 1080, primary: true },
                       { index: 1, name: "DISPLAY2", x: 1920, y: 0, w: 1920, h: 1080, primary: false }], monitorIndex: 0,
          }), 600);
          return { sessionId: sid };
        }
        case "tunnel.create": return { tunnelId: "t" + Date.now(), ...args, state: "listening", connections: 0, bytesUp: 0, bytesDown: 0 };
        case "tunnel.list": return [];
        case "remote.inventory":
          setTimeout(() => this._emit("session.control", {}), 100);
          return {};
        default: return {};
      }
    }
  }

  const bridge = token ? new WsBridge(token) : new MockBridge();
  const mock = bridge.isMock();

  // ---------- Toast ----------
  function toast(text, kind = "info") {
    const el = document.createElement("div");
    el.className = "toast " + kind; el.textContent = text;
    $("#toasts").appendChild(el);
    setTimeout(() => { el.classList.add("out"); setTimeout(() => el.remove(), 320); }, 3200);
  }

  // ---------- Navigasyon ----------
  $$(".nav-item").forEach((b) => b.addEventListener("click", () => showView(b.dataset.view)));
  function showView(name) {
    $$(".nav-item").forEach((n) => n.classList.toggle("active", n.dataset.view === name));
    $$(".view").forEach((v) => v.classList.toggle("active", v.id === "view-" + name));
  }

  // ---------- Host durumu ----------
  function renderHost(s) {
    if (!s) return;
    state.host = s;
    $("#hostId").textContent = formatId(s.id);
    $("#hostPass").textContent = s.password || "••••••••";
    setDot($("#hostDot"), s.listening || s.relayConnected);
    $("#hostPillText").textContent = s.listening ? "hazır · bağlantı bekleniyor" : "kapalı";
    toggleChip($("#chipListen"), s.listening, "dinleniyor", "kapalı");
    toggleChip($("#chipRelay"), s.relayConnected, "relay bağlı", "relay yok");
    $("#lanAddrs").innerHTML = (s.lanAddresses || []).map((a) => `<span>${a}:${s.port}</span>`).join("");
    const st = s.settings || {};
    $("#setEnabled").checked = st.enabled; $("#setConsent").checked = st.requireConsent;
    $("#setDiscovery").checked = st.allowLanDiscovery; $("#setRelay").checked = st.useRelay;
    const dp = st.defaultPerms || {};
    $("#permView").checked = dp.view; $("#permInput").checked = dp.input;
    $("#permTunnel").checked = dp.tunnel; $("#permSerial").checked = dp.serial;
    renderHostSessions(s.sessions || []);
  }
  function renderHostSessions(list) {
    const ul = $("#hostSessions");
    if (!list.length) { ul.innerHTML = `<li class="empty">bağlı kimse yok</li>`; updateBadge(); return; }
    ul.innerHTML = list.map((x) => `
      <li data-kick="${x.sessionId}">
        <div class="li-ava">${(x.remoteName || "?")[0] || "?"}</div>
        <div class="li-main"><b>${esc(x.remoteName || "Bilinmeyen")}</b><span>${esc(x.remoteAddress || "")}</span></div>
        <button class="icon-btn" title="Sonlandır" style="width:34px;height:34px">✕</button>
      </li>`).join("");
    $$("#hostSessions li").forEach((li) => li.querySelector("button").addEventListener("click", (e) => {
      e.stopPropagation(); bridge.send("host.kick", { sessionId: li.dataset.kick }).catch(() => {});
    }));
    updateBadge();
  }
  function updateBadge() {
    const n = (state.host?.sessions?.length || 0) + state.clients.size;
    const b = $("#sessBadge"); b.textContent = n; b.hidden = n === 0;
  }

  // ---------- Keşif / geçmiş ----------
  function renderDiscovery(peers) {
    const ul = $("#discoveryList");
    if (!peers || !peers.length) { ul.innerHTML = `<li class="empty">bulunan yok</li>`; return; }
    ul.innerHTML = peers.map((p) => `
      <li data-target="${esc(p.address)}">
        <div class="li-ava">${esc((p.name || "?")[0])}</div>
        <div class="li-main"><b>${esc(p.name)}</b><span>${esc(p.address)} · ${formatId(p.id)}</span></div>
        <span class="li-end">bağlan →</span></li>`).join("");
    $$("#discoveryList li[data-target]").forEach((li) => li.addEventListener("click", () => {
      $("#connTarget").value = li.dataset.target; showView("connect"); $("#connPass").focus();
    }));
  }
  function renderHistory() {
    const ul = $("#historyList");
    const h = JSON.parse(localStorage.getItem("tme-history") || "[]");
    if (!h.length) { ul.innerHTML = `<li class="empty">henüz yok</li>`; return; }
    ul.innerHTML = h.map((x) => `
      <li data-target="${esc(x.target)}">
        <div class="li-ava">${esc((x.name || x.target)[0] || "?")}</div>
        <div class="li-main"><b>${esc(x.name || x.target)}</b><span>${esc(x.target)}</span></div>
        <span class="li-end">↻</span></li>`).join("");
    $$("#historyList li").forEach((li) => li.addEventListener("click", () => {
      $("#connTarget").value = li.dataset.target; $("#connPass").focus();
    }));
  }
  function pushHistory(target, name) {
    let h = JSON.parse(localStorage.getItem("tme-history") || "[]");
    h = h.filter((x) => x.target !== target); h.unshift({ target, name, t: Date.now() });
    localStorage.setItem("tme-history", JSON.stringify(h.slice(0, 6))); renderHistory();
  }

  // ---------- Bağlanma ----------
  let connMode = "auto";
  $$("#connMode .seg-btn").forEach((b) => b.addEventListener("click", () => {
    $$("#connMode .seg-btn").forEach((x) => x.classList.remove("active")); b.classList.add("active"); connMode = b.dataset.mode;
  }));
  $("#connectBtn").addEventListener("click", doConnect);
  $("#connPass").addEventListener("keydown", (e) => { if (e.key === "Enter") doConnect(); });
  async function doConnect() {
    const target = $("#connTarget").value.trim();
    const password = $("#connPass").value;
    if (!target) { toast("Kimlik veya adres girin", "warn"); return; }
    const btn = $("#connectBtn"); btn.disabled = true; btn.querySelector("span").textContent = "bağlanıyor…";
    try {
      const { sessionId } = await bridge.send("client.connect", { target, password, mode: connMode });
      pushHistory(target, null);
      toast("Bağlantı isteği gönderildi", "success");
      if (mock) openRemote({ sessionId, remoteName: "ATOLYE-PC", monitors: [], monitorIndex: 0, perms: { tunnel: true, serial: true } });
    } catch (e) { toast(e.message, "error"); }
    finally { btn.disabled = false; btn.querySelector("span").textContent = "Bağlan"; }
  }

  // ---------- Oturum durumu (controller) ----------
  const state = { host: null, clients: new Map(), active: null };
  bridge.on && bridge.on("session.state", onSessionState);
  function onSessionState(s) {
    if (!s || !s.sessionId) return;
    state.clients.set(s.sessionId, s);
    renderClientSessions();
    if (s.state === "connected" && (!state.active || state.active === s.sessionId)) openRemote(s);
    else if (s.state === "waiting-approval") toast("Karşı taraf onay bekliyor…", "info");
    else if (s.state === "failed") toast("Bağlantı başarısız: " + (s.error || ""), "error");
  }
  function renderClientSessions() {
    const ul = $("#clientSessions");
    const list = [...state.clients.values()].filter((s) => s.state !== "closed");
    if (!list.length) { ul.innerHTML = `<li class="empty">aktif oturum yok</li>`; updateBadge(); return; }
    ul.innerHTML = list.map((s) => `
      <li data-open="${s.sessionId}">
        <div class="li-ava">${esc((s.remoteName || s.target || "?")[0] || "?")}</div>
        <div class="li-main"><b>${esc(s.remoteName || s.target)}</b><span>${esc(s.state)} · ${esc(s.via)}</span></div>
        <span class="li-end">aç →</span></li>`).join("");
    $$("#clientSessions li").forEach((li) => li.addEventListener("click", () => {
      const s = state.clients.get(li.dataset.open); if (s) openRemote(s);
    }));
    updateBadge();
  }
  bridge.on && bridge.on("session.closed", (d) => {
    state.clients.delete(d.sessionId); renderClientSessions();
    if (state.active === d.sessionId) closeRemote();
    toast("Oturum kapandı", "warn");
  });

  // ---------- Gelen istek (host) ----------
  bridge.on && bridge.on("host.incoming", (d) => {
    $("#incomingText").textContent = `${d.remoteAddress} bağlanmak istiyor (${d.via}).`;
    $("#incomingModal").hidden = false;
    const close = () => ($("#incomingModal").hidden = true);
    $("#acceptBtn").onclick = () => {
      bridge.send("host.respond", { requestId: d.requestId, accept: true, permissions: {
        view: $("#inPermView").checked, input: $("#inPermInput").checked,
        tunnel: $("#inPermTunnel").checked, serial: $("#inPermSerial").checked } });
      close(); toast("Bağlantıya izin verildi", "success");
    };
    $("#rejectBtn").onclick = () => { bridge.send("host.respond", { requestId: d.requestId, accept: false, permissions: {} }); close(); };
  });

  bridge.on && bridge.on("host.state", renderHost);
  bridge.on && bridge.on("discovery.update", renderDiscovery);
  bridge.on && bridge.on("toast", (d) => toast(d.text, d.kind));

  // ---------- Uzak sahne ----------
  let screen = null;
  function openRemote(s) {
    state.active = s.sessionId;
    $("#remoteStage").hidden = false;
    $("#remoteName").textContent = s.remoteName || s.target || "Uzak masaüstü";
    $("#screenHint").style.display = ""; $("#screenHint").textContent = "bağlanıyor…";
    fillMonitors(s.monitors || [], s.monitorIndex || 0);
    buildTunnelFields();
    refreshTunnels();
    const canvas = $("#screen");
    screen && screen.close();
    screen = mock ? new MockScreen(canvas, $("#screenHint")) : new RemoteScreen(canvas, $("#screenHint"));
    screen.onStats = (fps) => { $("#remoteStat").textContent = `${fps} fps`; };
    screen.connect(bridge.viewUrl(s.sessionId));
  }
  function closeRemote() {
    $("#remoteStage").hidden = true; screen && screen.close(); screen = null; state.active = null;
  }
  $("#remoteBack").addEventListener("click", () => {
    if (state.active && !mock) bridge.send("client.disconnect", { sessionId: state.active }).catch(() => {});
    closeRemote();
  });
  $("#btnFull").addEventListener("click", () => {
    const el = $("#remoteStage"); if (!document.fullscreenElement) el.requestFullscreen?.(); else document.exitFullscreen?.();
  });
  $("#btnKeyframe").addEventListener("click", () => sendActive("client.quality", qualityArgs()));
  $("#btnCad").addEventListener("click", () => sendActive("client.cad", {}));
  $("#btnPorts").addEventListener("click", () => { const p = $("#portsPanel"); p.hidden = !p.hidden; });
  $("#monitorSel").addEventListener("change", (e) => sendActive("client.selectMonitor", { index: +e.target.value }));
  $("#qualitySel").addEventListener("change", () => sendActive("client.quality", qualityArgs()));
  function qualityArgs() {
    const v = $("#qualitySel").value;
    return v === "high" ? { jpeg: 85, maxFps: 30, scale: 1.0 } : v === "fast" ? { jpeg: 55, maxFps: 20, scale: 0.6 } : { jpeg: 72, maxFps: 30, scale: 0.85 };
  }
  function fillMonitors(mons, idx) {
    const sel = $("#monitorSel");
    sel.innerHTML = mons.map((m) => `<option value="${m.index}">Ekran ${m.index + 1} (${m.w}×${m.h})${m.primary ? " ★" : ""}</option>`).join("") || `<option>Ekran 1</option>`;
    sel.value = idx;
  }
  function sendActive(cmd, extra) {
    if (!state.active) return;
    bridge.send(cmd, Object.assign({ sessionId: state.active }, extra)).catch((e) => toast(e.message, "error"));
  }

  // ---------- Tüneller ----------
  $$(".tab").forEach((t) => t.addEventListener("click", () => {
    $$(".tab").forEach((x) => x.classList.remove("active")); t.classList.add("active");
    $("#tab-tunnels").hidden = t.dataset.tab !== "tunnels";
    $("#tab-inventory").hidden = t.dataset.tab !== "inventory";
  }));
  $("#tunKind").addEventListener("change", buildTunnelFields);
  function buildTunnelFields() {
    const k = $("#tunKind").value, box = $("#tunFields");
    const f = (id, ph, val = "") => `<input id="${id}" placeholder="${ph}" value="${val}">`;
    if (k === "tcp" || k === "udp") box.innerHTML = f("tunLocal", "yerel port", "0") + f("tunRHost", "uzak host (192.168.0.10)") + f("tunRPort", "uzak port") + "";
    else if (k === "socks") box.innerHTML = f("tunLocal", "yerel port", "1080");
    else box.innerHTML = f("tunLocal", "yerel TCP port", "0") + f("tunSerial", "COM4") + f("tunBaud", "baud", "9600");
  }
  $("#tunAdd").addEventListener("click", async () => {
    if (!state.active) return;
    const k = $("#tunKind").value;
    const spec = { sessionId: state.active, kind: k, localPort: +($("#tunLocal")?.value || 0) };
    if (k === "tcp" || k === "udp") { spec.remoteHost = $("#tunRHost").value; spec.remotePort = +$("#tunRPort").value; }
    if (k === "serial") { spec.serialPort = $("#tunSerial").value; spec.baud = +$("#tunBaud").value; }
    try { await bridge.send("tunnel.create", spec); toast("Tünel eklendi", "success"); refreshTunnels(); }
    catch (e) { toast(e.message, "error"); }
  });
  bridge.on && bridge.on("tunnel.update", () => refreshTunnels());
  async function refreshTunnels() {
    if (!state.active) return;
    let list = []; try { list = await bridge.send("tunnel.list", { sessionId: state.active }); } catch {}
    const ul = $("#tunnelList");
    if (!list || !list.length) { ul.innerHTML = `<li class="empty">tünel yok</li>`; return; }
    ul.innerHTML = list.map((t) => {
      const meta = t.kind === "serial" ? `:${t.localPort} → ${t.serialPort}@${t.baud || ""}` :
        t.kind === "socks" ? `:${t.localPort} SOCKS5` : `:${t.localPort} → ${t.remoteHost}:${t.remotePort}`;
      return `<li>
        <div class="tun-row"><span class="tun-kind">${t.kind}</span>
          <b>${t.name || meta.split(" ")[0]}</b>
          <button class="tun-x" data-rm="${t.tunnelId}">✕</button></div>
        <div class="tun-meta">${esc(meta)}</div>
        <div class="tun-bytes"><span>↑ <b>${fmtBytes(t.bytesUp)}</b></span><span>↓ <b>${fmtBytes(t.bytesDown)}</b></span><span>${t.connections || 0} bağlantı</span><span>${t.state}</span></div>
      </li>`; }).join("");
    $$("#tunnelList [data-rm]").forEach((b) => b.addEventListener("click", () => {
      bridge.send("tunnel.remove", { sessionId: state.active, tunnelId: b.dataset.rm }).then(() => refreshTunnels());
    }));
  }
  setInterval(() => { if (state.active && !$("#portsPanel").hidden && !mock) refreshTunnels(); }, 1500);

  // Envanter
  $("#invRefresh").addEventListener("click", () => sendActive("remote.inventory", {}));
  bridge.on && bridge.on("session.control", () => {});
  // Envanter verisi control olayı olarak gelir; ControllerSession → bridge forward etmiyorsak /ws üzerinden session.state'e benzer.
  // Basitlik için host inventory'yi ayrı event ile yayınlayalım:
  bridge.on && bridge.on("inventory", renderInventory);
  function renderInventory(d) {
    if (!d) return;
    const box = $("#inventoryBox");
    const kv = (k, v) => `<div class="inv-kv"><span>${esc(k)}</span><span>${esc(v)}</span></div>`;
    const m = d.machine || {};
    let html = `<div class="inv-sec"><h4>Makine</h4>${kv("Ad", m.name)}${kv("OS", m.os)}${kv("CPU", m.cpu)}${kv("RAM", (m.ramMb || 0) + " MB")}</div>`;
    if (d.serialPorts?.length) html += `<div class="inv-sec"><h4>Seri portlar</h4>${d.serialPorts.map((s) => kv(s.name, s.description)).join("")}</div>`;
    if (d.adapters?.length) html += `<div class="inv-sec"><h4>Ağ adaptörleri</h4>${d.adapters.filter(a => a.ipv4?.length).map((a) => kv(a.name, a.ipv4.join(", "))).join("")}</div>`;
    if (d.listening?.length) html += `<div class="inv-sec"><h4>Dinlenen portlar</h4>${d.listening.slice(0, 20).map((p) => kv(p.proto + " :" + p.port, p.address)).join("")}</div>`;
    if (d.neighbors?.length) html += `<div class="inv-sec"><h4>Ağ komşuları (ARP)</h4>${d.neighbors.slice(0, 20).map((n) => kv(n.ip, n.mac)).join("")}</div>`;
    box.innerHTML = html;
  }

  // ---------- Host ayarları ----------
  ["setEnabled", "setConsent", "setDiscovery", "setRelay", "permView", "permInput", "permTunnel", "permSerial"].forEach((id) =>
    $("#" + id).addEventListener("change", saveHostSettings));
  function saveHostSettings() {
    bridge.send("host.setSettings", {
      enabled: $("#setEnabled").checked, requireConsent: $("#setConsent").checked,
      allowLanDiscovery: $("#setDiscovery").checked, useRelay: $("#setRelay").checked,
      defaultPerms: { view: $("#permView").checked, input: $("#permInput").checked, tunnel: $("#permTunnel").checked, serial: $("#permSerial").checked },
    }).then(renderHost).catch((e) => toast(e.message, "error"));
  }
  $("#newPass").addEventListener("click", () => bridge.send("host.newPassword").then(renderHost));
  $("#copyId").addEventListener("click", () => {
    navigator.clipboard?.writeText((state.host?.id || "").replace(/\s/g, "")); toast("Kimlik kopyalandı", "success");
  });

  // ---------- Genel ayarlar ----------
  $("#saveSettings").addEventListener("click", async () => {
    await bridge.send("settings.set", {
      displayName: $("#setDisplayName").value, relayAddress: $("#setRelayAddr").value, theme: curTheme,
    });
    toast("Ayarlar kaydedildi", "success");
  });
  let curTheme = "system";
  $$("#themeSeg .seg-btn").forEach((b) => b.addEventListener("click", () => {
    $$("#themeSeg .seg-btn").forEach((x) => x.classList.remove("active")); b.classList.add("active");
    curTheme = b.dataset.theme; applyTheme(curTheme);
  }));
  function applyTheme(t) {
    if (t === "system") document.documentElement.removeAttribute("data-theme");
    else document.documentElement.setAttribute("data-theme", t);
  }

  // ---------- Yardımcılar ----------
  function formatId(id) { id = (id || "").replace(/\D/g, ""); return id.length === 9 ? `${id.slice(0,3)} ${id.slice(3,6)} ${id.slice(6)}` : (id || "— — —"); }
  function setDot(el, on) { el.classList.toggle("on", !!on); }
  function toggleChip(el, on, onText, offText) { el.classList.toggle("on", !!on); el.lastChild.textContent = on ? onText : offText; el.querySelector(".dot").className = "dot" + (on ? " on" : ""); }
  function esc(s) { return String(s ?? "").replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c])); }
  function fmtBytes(n) { n = n || 0; if (n < 1024) return n + " B"; if (n < 1048576) return (n / 1024).toFixed(1) + " KB"; if (n < 1073741824) return (n / 1048576).toFixed(1) + " MB"; return (n / 1073741824).toFixed(2) + " GB"; }

  // ---------- Başlat ----------
  bridge.ready.then(async () => {
    try { renderHost(await bridge.send("host.getState")); } catch {}
    try {
      const st = await bridge.send("settings.get");
      $("#setDisplayName").value = st.displayName || ""; $("#setRelayAddr").value = st.relayAddress || "";
      curTheme = st.theme || "system"; applyTheme(curTheme);
      $$("#themeSeg .seg-btn").forEach((x) => x.classList.toggle("active", x.dataset.theme === curTheme));
    } catch {}
    renderHistory(); buildTunnelFields();
    if (mock) { renderClientSessions(); toast("Mock modu — tasarım önizlemesi", "info"); }
  });
})();
