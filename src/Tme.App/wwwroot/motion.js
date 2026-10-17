/* TME Kontrol — hareket yardımcıları (kütüphanesiz).
   - linkScene: Bağlan ekranındaki iki düğüm arasında akan paketler (rAF, yalnız görünürken çalışır)
   - slider:    segment / sekme altındaki kayan gösterge
   - count:     sayıların yumuşak geçişi
   - paintList: liste ilk kez (ya da içerik kimliği değişince) kademeli girer
   - drawIn:    uzak ekranın tuvale "çizilerek" gelmesi
   prefers-reduced-motion açıksa hepsi durağan karşılığına düşer. */
(function () {
  "use strict";
  const mq = matchMedia("(prefers-reduced-motion: reduce)");
  const M = { reduced: mq.matches };
  const listeners = [];
  const onMq = () => { M.reduced = mq.matches; listeners.forEach((f) => f(M.reduced)); };
  if (mq.addEventListener) mq.addEventListener("change", onMq); else if (mq.addListener) mq.addListener(onMq);
  M.onReducedChange = (f) => listeners.push(f);

  const SVGNS = "http://www.w3.org/2000/svg";
  const approach = (cur, target, rate, dt) => cur + (target - cur) * (1 - Math.exp(-rate * dt));

  // ------------------------------------------------------------------
  // Bağlantı sahnesi
  // ------------------------------------------------------------------
  // hız: yol uzunluğunun saniyedeki kesri; menzil: paketlerin gidebildiği yol kesri
  const SCENE = {
    idle:               { speed: 0.07, range: 1.00, fwd: 0.45, back: 0.00 },
    connecting:         { speed: 0.55, range: 0.28, fwd: 1.00, back: 0.00 },
    handshake:          { speed: 0.70, range: 0.58, fwd: 1.00, back: 0.00 },
    "waiting-approval": { speed: 0.45, range: 0.90, fwd: 0.90, back: 0.00 },
    connected:          { speed: 0.42, range: 1.00, fwd: 1.00, back: 0.80 },
    failed:             { speed: 0.00, range: 0.50, fwd: 0.00, back: 0.00 },
  };
  M.linkScene = function (root) {
    const svg = root.querySelector("svg"), path = root.querySelector(".la-track"), layer = root.querySelector("#laPackets");
    const L = path.getTotalLength();
    const NF = 4, NB = 3;
    const mk = (cls) => { const c = document.createElementNS(SVGNS, "circle"); c.setAttribute("r", "3"); c.setAttribute("class", cls); layer.appendChild(c); return c; };
    const fwd = Array.from({ length: NF }, () => mk("la-pk"));
    const back = Array.from({ length: NB }, () => mk("la-pk back"));
    const cur = Object.assign({}, SCENE.idle);
    let state = "idle", target = SCENE.idle, pos = 0, last = 0, raf = 0, visible = false;

    function place(c, along, alpha) {
      const p = path.getPointAtLength(Math.max(0, Math.min(1, along)) * L);
      c.setAttribute("cx", p.x.toFixed(2)); c.setAttribute("cy", p.y.toFixed(2));
      c.setAttribute("opacity", alpha.toFixed(3));
    }
    function render() {
      fwd.forEach((c, i) => {
        const u = (pos + i / NF) % 1;
        place(c, u * cur.range, Math.sin(Math.PI * u) * cur.fwd);
      });
      back.forEach((c, i) => {
        const u = (pos * 0.8 + i / NB + 0.17) % 1;
        place(c, 1 - u, Math.sin(Math.PI * u) * cur.back);
      });
    }
    function renderStatic() {
      Object.assign(cur, target);
      fwd.forEach((c, i) => place(c, ((i + 0.5) / NF) * cur.range, cur.fwd * (state === "idle" ? 0.6 : 0.9)));
      back.forEach((c) => place(c, 0, 0));
    }
    function frame(t) {
      raf = 0;
      if (!visible || M.reduced) return;
      const dt = last ? Math.min(0.05, (t - last) / 1000) : 0.016; last = t;
      cur.speed = approach(cur.speed, target.speed, 3, dt);
      cur.range = approach(cur.range, target.range, 2.2, dt);
      cur.fwd = approach(cur.fwd, target.fwd, state === "failed" ? 6 : 3, dt);
      cur.back = approach(cur.back, target.back, 2, dt);
      pos = (pos + cur.speed * dt) % 1;
      render();
      raf = requestAnimationFrame(frame);
    }
    function kick() { if (!raf && visible && !M.reduced) { last = 0; raf = requestAnimationFrame(frame); } }
    new IntersectionObserver((es) => {
      visible = es.some((e) => e.isIntersecting);
      if (visible) { if (M.reduced) renderStatic(); else kick(); }
    }).observe(svg);
    M.onReducedChange((r) => { if (r) renderStatic(); else kick(); });

    return {
      get state() { return state; },
      set(s) {
        if (!SCENE[s]) s = "idle";
        if (s === state) return;
        state = s; target = SCENE[s]; root.dataset.state = s;
        if (M.reduced) renderStatic(); else kick();
      },
    };
  };

  // ------------------------------------------------------------------
  // Kayan gösterge (segment / sekme)
  // ------------------------------------------------------------------
  const isOn = (el) => el.classList.contains("active") || el.getAttribute("aria-selected") === "true";
  M.slider = function (box, itemSel = "button") {
    let ind = null, placed = false, queued = false;
    function update() {
      queued = false;
      if (!ind || !ind.isConnected) { ind = document.createElement("span"); ind.className = "ind"; box.prepend(ind); placed = false; }
      const items = [...box.querySelectorAll(itemSel)].filter((x) => x !== ind);
      const a = items.find(isOn);
      if (!a || !a.offsetWidth) { ind.style.opacity = "0"; placed = false; return; }
      if (!placed) ind.style.transition = "none";
      ind.style.opacity = "1";
      ind.style.width = a.offsetWidth + "px";
      ind.style.transform = `translateX(${a.offsetLeft}px)`;
      if (!placed) { void ind.offsetWidth; ind.style.transition = ""; placed = true; }
    }
    const schedule = () => { if (!queued) { queued = true; requestAnimationFrame(update); } };
    new MutationObserver(schedule).observe(box, { subtree: true, childList: true, attributes: true, attributeFilter: ["class", "aria-selected", "aria-checked"] });
    if (window.ResizeObserver) new ResizeObserver(schedule).observe(box);
    update();
    return { update: schedule };
  };

  // ------------------------------------------------------------------
  // Sayı geçişi
  // ------------------------------------------------------------------
  M.count = function (el, value, fmt = (v) => String(Math.round(v))) {
    if (typeof value !== "number" || !isFinite(value)) { cancelAnimationFrame(el._cRaf); el._cV = undefined; el.textContent = value == null ? "—" : String(value); return; }
    const from = typeof el._cV === "number" ? el._cV : null;
    el._cV = value;
    cancelAnimationFrame(el._cRaf);
    if (from === null || M.reduced || from === value) { el.textContent = fmt(value); return; }
    const t0 = performance.now(), dur = 520;
    const step = (t) => {
      const k = Math.min(1, (t - t0) / dur), e = 1 - Math.pow(1 - k, 3);
      el.textContent = fmt(from + (value - from) * e);
      if (k < 1) el._cRaf = requestAnimationFrame(step);
    };
    el._cRaf = requestAnimationFrame(step);
  };

  // ------------------------------------------------------------------
  // Kademeli liste
  // ------------------------------------------------------------------
  M.paintList = function (el, html, key) {
    const fresh = el.dataset.k !== key;
    el.dataset.k = key;
    el.classList.remove("stagger");
    el.innerHTML = html;
    if (fresh && !M.reduced) {
      [...el.children].forEach((c, i) => c.style.setProperty("--i", i));
      void el.offsetWidth; el.classList.add("stagger");
    }
  };

  // ------------------------------------------------------------------
  // Uzak ekranın çizilerek gelmesi
  // ------------------------------------------------------------------
  M.drawIn = function (canvas, scan) {
    if (M.reduced) return;
    canvas.classList.remove("drawing"); scan && scan.classList.remove("run");
    void canvas.offsetWidth;
    canvas.classList.add("drawing"); scan && scan.classList.add("run");
    setTimeout(() => { canvas.classList.remove("drawing"); scan && scan.classList.remove("run"); }, 1000);
  };

  window.Motion = M;
})();
