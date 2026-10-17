/* Uzak ekran: VideoFrame çözme (docs/PROTOKOL.md §5) + girdi (docs/UI-API.md §5). */
(function () {
  "use strict";

  class RemoteScreen {
    constructor(canvas, hint) {
      this.canvas = canvas;
      this.ctx = canvas.getContext("2d", { alpha: false });
      this.hint = hint;
      this.ws = null;
      this.w = 0; this.h = 0;
      this.pendingAck = null;
      this.frames = 0; this.lastFpsT = performance.now(); this.fps = 0;
      this.onStats = null;
      this._bound = false;
    }

    connect(url) {
      this.ws = new WebSocket(url);
      this.ws.binaryType = "arraybuffer";
      this.ws.onmessage = (e) => {
        if (typeof e.data === "string") return;
        this._onFrame(new DataView(e.data));
      };
      this.ws.onopen = () => this._bindInput();
      this.ws.onclose = () => { if (this.hint) { this.hint.textContent = "bağlantı kapandı"; this.hint.style.display = ""; } };
    }

    close() { try { this.ws && this.ws.close(); } catch {} }

    _send(obj) { if (this.ws && this.ws.readyState === 1) this.ws.send(JSON.stringify(obj)); }

    async _onFrame(dv) {
      let p = 0;
      const frameNo = dv.getUint32(p, true); p += 4;
      const W = dv.getUint16(p, true); p += 2;
      const H = dv.getUint16(p, true); p += 2;
      const flags = dv.getUint8(p); p += 1;
      const n = dv.getUint16(p, true); p += 2;

      if (W !== this.w || H !== this.h) {
        this.w = W; this.h = H;
        this.canvas.width = W; this.canvas.height = H;
      }
      if (this.hint) this.hint.style.display = "none";

      const buf = dv.buffer;
      for (let i = 0; i < n; i++) {
        const x = dv.getUint16(p, true); p += 2;
        const y = dv.getUint16(p, true); p += 2;
        const w = dv.getUint16(p, true); p += 2;
        const h = dv.getUint16(p, true); p += 2;
        const fmt = dv.getUint8(p); p += 1;
        const len = dv.getUint32(p, true); p += 4;
        const data = new Uint8Array(buf, p, len); p += len;

        if (fmt === 3) {
          const b = data[0], g = data[1], r = data[2];
          this.ctx.fillStyle = `rgb(${r},${g},${b})`;
          this.ctx.fillRect(x, y, w, h);
        } else {
          const type = fmt === 2 ? "image/png" : "image/jpeg";
          try {
            const bmp = await createImageBitmap(new Blob([data], { type }));
            this.ctx.drawImage(bmp, x, y, w, h);
            bmp.close && bmp.close();
          } catch {}
        }
      }

      if (flags & 2) { // son parça → onayla
        this._send({ t: "ack", f: frameNo });
        this.frames++;
        const now = performance.now();
        if (now - this.lastFpsT >= 1000) {
          this.fps = Math.round(this.frames * 1000 / (now - this.lastFpsT));
          this.frames = 0; this.lastFpsT = now;
          this.onStats && this.onStats(this.fps);
        }
      }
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

    _bindInput() {
      if (this._bound) return; this._bound = true;
      const c = this.canvas;
      c.tabIndex = 0;
      const btn = (b) => (b === 0 ? 0 : b === 1 ? 1 : b === 2 ? 2 : b === 3 ? 3 : 4);

      c.addEventListener("mousemove", (e) => { const n = this._norm(e); this._send({ t: "mm", x: n.x, y: n.y }); });
      c.addEventListener("mousedown", (e) => { e.preventDefault(); c.focus(); const n = this._norm(e); this._send({ t: "mm", x: n.x, y: n.y }); this._send({ t: "mb", b: btn(e.button), d: 1 }); });
      c.addEventListener("mouseup", (e) => { e.preventDefault(); this._send({ t: "mb", b: btn(e.button), d: 0 }); });
      c.addEventListener("contextmenu", (e) => e.preventDefault());
      c.addEventListener("wheel", (e) => { e.preventDefault(); this._send({ t: "wh", dx: -Math.sign(e.deltaX) * 120, dy: -Math.sign(e.deltaY) * 120 }); }, { passive: false });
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
        this.onStats && this.onStats(30);
        this._raf = requestAnimationFrame(draw);
      };
      this._raf = requestAnimationFrame(draw);
    }
    close() { cancelAnimationFrame(this._raf); }
  }

  window.RemoteScreen = RemoteScreen;
  window.MockScreen = MockScreen;
})();
