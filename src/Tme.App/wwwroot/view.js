/* Uzak ekran: VideoFrame (JPEG karo, PROTOKOL §5) ve VideoH264 (WebCodecs, §5b) çözme,
   ayrı imleç katmanı, girdi (UI-API §5). İkili mesajın ilk baytı mesaj türüdür. */
(function () {
  "use strict";

  const T_TILES = 0x20, T_H264 = 0x22;

  // Anahtar karedeki SPS'ten WebCodecs codec dizgesi: avc1.PPCCLL
  function codecFromSps(u8) {
    for (let i = 0; i + 4 < u8.length; i++) {
      if (u8[i] === 0 && u8[i + 1] === 0 && u8[i + 2] === 1 && (u8[i + 3] & 0x1f) === 7 && i + 6 < u8.length) {
        const h = (b) => b.toString(16).padStart(2, "0");
        return "avc1." + h(u8[i + 4]) + h(u8[i + 5]) + h(u8[i + 6]);
      }
    }
    return null;
  }

  class RemoteScreen {
    constructor(canvas, hint) {
      this.canvas = canvas;
      this.ctx = canvas.getContext("2d", { alpha: false });
      this.hint = hint;
      this.ws = null;
      this.w = 0; this.h = 0;
      this.onStats = null;
      this._bound = false;

      // video
      this.info = null;             // host "video" mesajı: codec, hw, encoder, srcW, srcH
      this.decoder = null;
      this.decCodec = null;
      this.waitKey = true;
      this.parts = null;            // parçalı H.264 karesi
      this.decErrors = [];
      this.hwPref = "prefer-hardware";
      this.lastKfReq = 0;

      // istatistik
      this.frames = 0; this.bytes = 0; this.lastT = performance.now();
      this.rtt = 0;

      // imleç
      this.cur = document.createElement("canvas");
      this.cur.id = "cursorLayer";
      this.cur.setAttribute("aria-hidden", "true");
      this.cur.style.pointerEvents = "none"; // yerleşim .stage canvas kuralından (üst üste, object-fit: contain)
      canvas.insertAdjacentElement("afterend", this.cur);
      this.curCtx = this.cur.getContext("2d");
      this.shape = null; this.curX = 0; this.curY = 0; this.curV = false;
      this.inside = false; this.lastSent = null;

      this.pendingMove = null; this.raf = 0;
      this.statTimer = setInterval(() => this._emitStats(), 1000);
    }

    connect(url) {
      this.ws = new WebSocket(url);
      this.ws.binaryType = "arraybuffer";
      this.ws.onmessage = (e) => {
        if (typeof e.data === "string") { try { this._onControl(JSON.parse(e.data)); } catch {} return; }
        this._onBinary(e.data);
      };
      this.ws.onopen = () => {
        this._bindInput();
        if (typeof VideoDecoder === "undefined") this._send({ t: "codec", c: ["jpeg"] });
        this._send({ t: "kf" }); // geç bağlandıysak tam kare iste
      };
      this.ws.onclose = () => { if (this.hint) { this.hint.textContent = "bağlantı kapandı"; this.hint.style.display = ""; } };
    }

    close() {
      clearInterval(this.statTimer);
      if (this.raf) cancelAnimationFrame(this.raf);
      try { this.ws && this.ws.close(); } catch {}
      try { this.decoder && this.decoder.state !== "closed" && this.decoder.close(); } catch {}
      this.cur.remove();
      this.canvas.style.cursor = "";
    }

    _send(obj) { if (this.ws && this.ws.readyState === 1) this.ws.send(JSON.stringify(obj)); }

    _resize(W, H) {
      if (W === this.w && H === this.h) return;
      this.w = W; this.h = H;
      this.canvas.width = W; this.canvas.height = H;
      this.cur.width = W; this.cur.height = H;
      this._drawCursor();
    }

    _shown() { if (this.hint) this.hint.style.display = "none"; }

    _onBinary(buf) {
      const type = new Uint8Array(buf, 0, 1)[0];
      this.bytes += buf.byteLength;
      if (type === T_TILES) this._onTiles(buf, 1);
      else if (type === T_H264) this._onH264(buf, 1);
    }

    // ---- JPEG karo ----
    async _onTiles(buf, base) {
      const dv = new DataView(buf, base);
      let p = 0;
      const frameNo = dv.getUint32(p, true); p += 4;
      const W = dv.getUint16(p, true); p += 2;
      const H = dv.getUint16(p, true); p += 2;
      const flags = dv.getUint8(p); p += 1;
      const n = dv.getUint16(p, true); p += 2;
      this._resize(W, H);
      this._shown();

      for (let i = 0; i < n; i++) {
        const x = dv.getUint16(p, true); p += 2;
        const y = dv.getUint16(p, true); p += 2;
        const w = dv.getUint16(p, true); p += 2;
        const h = dv.getUint16(p, true); p += 2;
        const fmt = dv.getUint8(p); p += 1;
        const len = dv.getUint32(p, true); p += 4;
        const data = new Uint8Array(buf, base + p, len); p += len;

        if (fmt === 3) {
          this.ctx.fillStyle = `rgb(${data[2]},${data[1]},${data[0]})`;
          this.ctx.fillRect(x, y, w, h);
        } else {
          try {
            const bmp = await createImageBitmap(new Blob([data], { type: fmt === 2 ? "image/png" : "image/jpeg" }));
            this.ctx.drawImage(bmp, x, y, w, h);
            bmp.close && bmp.close();
          } catch {}
        }
      }
      if (flags & 2) { this._send({ t: "ack", f: frameNo }); this.frames++; }
    }

    // ---- H.264 (WebCodecs) ----
    _onH264(buf, base) {
      const dv = new DataView(buf, base);
      const frameNo = dv.getUint32(0, true);
      const flags = dv.getUint8(8);
      let data = new Uint8Array(buf, base + 9);
      const key = (flags & 1) !== 0;

      if (!(flags & 2) || this.parts) { // parçalı kare: son parçaya kadar biriktir
        if (!this.parts || this.parts.no !== frameNo) this.parts = { no: frameNo, list: [], len: 0 };
        this.parts.list.push(data.slice()); this.parts.len += data.length;
        if (!(flags & 2)) return;
        data = new Uint8Array(this.parts.len);
        let o = 0; for (const c of this.parts.list) { data.set(c, o); o += c.length; }
        this.parts = null;
      }

      if (typeof VideoDecoder === "undefined") return;
      if (this.waitKey && !key) { this._needKey(); return; }

      if (key) {
        const codec = codecFromSps(data) || "avc1.4d0028";
        if (!this.decoder || this.decoder.state === "closed" || this.decCodec !== codec) this._configure(codec);
      }
      if (!this.decoder || this.decoder.state !== "configured") { this._needKey(); return; }
      try {
        this.decoder.decode(new EncodedVideoChunk({ type: key ? "key" : "delta", timestamp: frameNo, data }));
        this.waitKey = false;
      } catch (e) { this._decoderFailed(e); }
    }

    _configure(codec) {
      try { this.decoder && this.decoder.state !== "closed" && this.decoder.close(); } catch {}
      this.decoder = new VideoDecoder({
        output: (frame) => {
          this._resize(frame.displayWidth, frame.displayHeight);
          this.ctx.drawImage(frame, 0, 0);
          const no = frame.timestamp;
          frame.close();
          this._shown();
          this.frames++;
          this._send({ t: "ack", f: no });
        },
        error: (e) => this._decoderFailed(e),
      });
      this.decoder.configure({ codec, optimizeForLatency: true, hardwareAcceleration: this.hwPref });
      this.decCodec = codec;
    }

    _decoderFailed(e) {
      console.warn("H.264 çözücü hatası:", e);
      const now = performance.now();
      this.decErrors = this.decErrors.filter((t) => now - t < 10000); this.decErrors.push(now);
      if (this.hwPref === "prefer-hardware") this.hwPref = "no-preference"; // donanım çözücü yoksa yazılım
      try { this.decoder && this.decoder.state !== "closed" && this.decoder.close(); } catch {}
      this.decoder = null; this.decCodec = null; this.waitKey = true;
      if (this.decErrors.length >= 3) this._send({ t: "codec", c: ["jpeg"] }); // çözülemiyor → JPEG karo
      else this._needKey();
    }

    _needKey() {
      this.waitKey = true;
      const now = performance.now();
      if (now - this.lastKfReq > 500) { this.lastKfReq = now; this._send({ t: "kf" }); }
    }

    // ---- Host control mesajları ----
    _onControl(m) {
      switch (m.type) {
        case "video":
          this.info = m;
          if (m.codec !== "h264") { try { this.decoder && this.decoder.state !== "closed" && this.decoder.close(); } catch {} this.decoder = null; this.waitKey = true; }
          this._emitStats();
          break;
        case "vstats":
          this.rtt = m.rtt || 0;
          break;
        case "cursorShape": {
          const img = new Image();
          const src = "data:image/png;base64," + m.png;
          img.onload = () => this._drawCursor();
          img.src = src;
          this.shape = { img, hx: m.hx, hy: m.hy, w: m.w, h: m.h };
          // Yerel imleç uzak şekli taşır → gecikmesiz; uzak konum ayrıca katmanda çizilir.
          this.canvas.style.cursor = `url(${src}) ${Math.min(m.hx, m.w - 1)} ${Math.min(m.hy, m.h - 1)}, default`;
          break;
        }
        case "cursor":
          this.curX = m.x; this.curY = m.y; this.curV = !!m.v;
          this._drawCursor();
          break;
      }
    }

    _drawCursor() {
      const c = this.curCtx;
      c.clearRect(0, 0, this.cur.width, this.cur.height);
      if (!this.curV || !this.shape || !this.shape.img.complete || !this.w) return;
      const srcW = (this.info && this.info.srcW) || this.w, srcH = (this.info && this.info.srcH) || this.h;
      // Fare kanvas üzerindeyken ve uzak imleç gönderdiğimiz konumdaysa yalnız yerel (CSS) imleç görünsün.
      if (this.inside && this.lastSent) {
        const rx = this.curX / Math.max(1, srcW - 1) * 65535, ry = this.curY / Math.max(1, srcH - 1) * 65535;
        const tol = 65535 * 4 / srcW;
        if (Math.abs(rx - this.lastSent.x) <= tol && Math.abs(ry - this.lastSent.y) <= tol) return;
      }
      const sx = this.w / srcW, sy = this.h / srcH, s = this.shape;
      c.drawImage(s.img, (this.curX - s.hx) * sx, (this.curY - s.hy) * sy, s.w * sx, s.h * sy);
    }

    _emitStats() {
      const now = performance.now(), dt = (now - this.lastT) / 1000;
      if (dt <= 0) return;
      const fps = Math.round(this.frames / dt), kbps = Math.round(this.bytes * 8 / 1000 / dt);
      this.frames = 0; this.bytes = 0; this.lastT = now;
      const i = this.info;
      // app.js applyStats biçimi: fps, rttMs, kbps, codec, hw (+ bilgi amaçlı encoder/capture)
      this.onStats && this.onStats({
        fps, kbps, rttMs: Math.round(this.rtt),
        codec: !i ? undefined : i.codec === "h264" ? "H.264" : "JPEG",
        hw: i && i.codec === "h264" ? !!i.hw : undefined,
        encoder: i ? i.encoder : undefined, capture: i ? i.capture : undefined,
      });
    }

    // Ekran koordinatını 0..65535'e normalize et (letterbox payını hesaba kat)
    _norm(ev) {
      const r = this.canvas.getBoundingClientRect();
      const cw = r.width, ch = r.height;
      const ar = this.w / this.h, car = cw / ch;
      let dw = cw, dh = ch, ox = 0, oy = 0;
      if (ar > car) { dh = cw / ar; oy = (ch - dh) / 2; }
      else { dw = ch * ar; ox = (cw - dw) / 2; }
      let nx = (ev.clientX - r.left - ox) / dw;
      let ny = (ev.clientY - r.top - oy) / dh;
      nx = Math.max(0, Math.min(1, nx)); ny = Math.max(0, Math.min(1, ny));
      return { x: Math.round(nx * 65535), y: Math.round(ny * 65535) };
    }

    // Fare hareketi rAF başına tek mesaja birleştirilir; tık/teker öncesi bekleyen hareket hemen gönderilir.
    _flushMove() {
      if (this.raf) { cancelAnimationFrame(this.raf); this.raf = 0; }
      const n = this.pendingMove; if (!n) return;
      this.pendingMove = null;
      this.lastSent = n;
      this._send({ t: "mm", x: n.x, y: n.y });
    }

    _bindInput() {
      if (this._bound) return; this._bound = true;
      const c = this.canvas;
      c.tabIndex = 0;
      const btn = (b) => (b === 0 ? 0 : b === 1 ? 1 : b === 2 ? 2 : b === 3 ? 3 : 4);

      c.addEventListener("mousemove", (e) => {
        this.pendingMove = this._norm(e);
        if (!this.raf) this.raf = requestAnimationFrame(() => { this.raf = 0; this._flushMove(); this._drawCursor(); });
      });
      c.addEventListener("mouseenter", () => { this.inside = true; });
      c.addEventListener("mouseleave", () => { this.inside = false; this._drawCursor(); });
      c.addEventListener("mousedown", (e) => { e.preventDefault(); c.focus(); this.pendingMove = this._norm(e); this._flushMove(); this._send({ t: "mb", b: btn(e.button), d: 1 }); });
      c.addEventListener("mouseup", (e) => { e.preventDefault(); this._flushMove(); this._send({ t: "mb", b: btn(e.button), d: 0 }); });
      c.addEventListener("contextmenu", (e) => e.preventDefault());
      c.addEventListener("wheel", (e) => { e.preventDefault(); this._flushMove(); this._send({ t: "wh", dx: -Math.sign(e.deltaX) * 120, dy: -Math.sign(e.deltaY) * 120 }); }, { passive: false });
      c.addEventListener("keydown", (e) => { e.preventDefault(); this._send({ t: "k", code: e.code, d: 1 }); });
      c.addEventListener("keyup", (e) => { e.preventDefault(); this._send({ t: "k", code: e.code, d: 0 }); });
      c.addEventListener("blur", () => this._send({ t: "rel" }));
      window.addEventListener("blur", () => this._send({ t: "rel" }));
    }
  }

  // Mock: bağlantı yokken animasyonlu önizleme
  class MockScreen {
    constructor(canvas, hint) {
      this.canvas = canvas; this.ctx = canvas.getContext("2d");
      this.hint = hint; this.onStats = null; this._raf = 0;
    }
    connect() {
      this.canvas.width = 1280; this.canvas.height = 800;
      if (this.hint) this.hint.style.display = "none";
      const draw = (t) => {
        const ctx = this.ctx, W = 1280, H = 800;
        const g = ctx.createLinearGradient(0, 0, W, H);
        g.addColorStop(0, "#1b1812"); g.addColorStop(1, "#241c2e");
        ctx.fillStyle = g; ctx.fillRect(0, 0, W, H);
        ctx.strokeStyle = "rgba(217,119,87,.5)"; ctx.lineWidth = 2;
        for (let i = 0; i < 5; i++) {
          const r = 80 + i * 70 + Math.sin(t / 700 + i) * 10;
          ctx.globalAlpha = .5 - i * .08;
          ctx.beginPath(); ctx.arc(W / 2, H / 2, r, 0, Math.PI * 2); ctx.stroke();
        }
        ctx.globalAlpha = 1;
        ctx.fillStyle = "#f2ece0"; ctx.font = "600 26px Segoe UI, sans-serif"; ctx.textAlign = "center";
        ctx.fillText("Önizleme (mock) — gerçek oturumda uzak ekran burada", W / 2, H / 2 + 200);
        this.onStats && this.onStats({ fps: 30 });
        this._raf = requestAnimationFrame(draw);
      };
      this._raf = requestAnimationFrame(draw);
    }
    close() { cancelAnimationFrame(this._raf); }
  }

  window.RemoteScreen = RemoteScreen;
  window.MockScreen = MockScreen;
})();
