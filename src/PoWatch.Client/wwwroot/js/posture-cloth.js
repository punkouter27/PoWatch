// Reactive 18x6 fluid-silk ribbon visualizer driven by session limb energy & posture score.
// Zero DOM layout reads inside rAF (size cached via ResizeObserver), honours prefers-reduced-motion
// and document.hidden, and renders translucent glass-like ribbon sheen + volumetric energy aura.
(() => {
  'use strict';
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  let _canvas = null, _raf = 0, _energy = [], _posture = 80, _cssW = 220, _cssH = 64, _resize = null, _last = 0;

  function drawFrame(now) {
    if (!_canvas) return;
    const dpr = Math.min(devicePixelRatio || 1, 2) * (window.powatchVisual?.quality ?? 1);
    const w = Math.max(140, _cssW);
    const h = Math.max(54, _cssH);
    const pxW = Math.round(w * dpr);
    const pxH = Math.round(h * dpr);
    if (_canvas.width !== pxW || _canvas.height !== pxH) { _canvas.width = pxW; _canvas.height = pxH; }
    const ctx = _canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const cols = 18, rows = 6;
    const slouch = Math.max(0, Math.min(1, (100 - _posture) / 60));
    const t = reduced.matches ? 0 : now * 0.0022;
    const pts = [];
    let meanEnergy = 0.15;
    if (_energy.length > 0) {
      let sum = 0;
      for (let i = 0; i < _energy.length; i++) sum += _energy[i];
      meanEnergy = sum / _energy.length;
    }

    for (let r = 0; r < rows; r++) {
      const row = [];
      for (let c = 0; c < cols; c++) {
        const u = c / (cols - 1);
        const v = r / (rows - 1);
        const eIdx = Math.min(_energy.length - 1, Math.floor(u * _energy.length));
        const amp = (_energy.length > 0 ? _energy[Math.max(0, eIdx)] : 0.15) * 12 + 2;
        // Dual-harmonic fluid advection ripple + ergonomic slouch sag.
        const wave = Math.sin((u * 7.2) + t + (v * 1.35)) * amp * (0.4 + 0.6 * v)
          + Math.cos((u * 13.5) - t * 1.3 + v * 2.1) * amp * 0.18 * v;
        const sag = slouch * 11 * Math.sin(u * Math.PI) * v;
        row.push([8 + u * (w - 16), 10 + v * (h - 22) + wave + sag]);
      }
      pts.push(row);
    }

    // Translucent frosted fluid-silk ribbon surface fill between top & bottom edge.
    const silkGrad = ctx.createLinearGradient(0, 6, 0, h - 6);
    silkGrad.addColorStop(0, `rgba(56, 189, 248, ${(0.18 + meanEnergy * 0.2).toFixed(2)})`);
    silkGrad.addColorStop(0.5, 'rgba(99, 102, 241, 0.14)');
    silkGrad.addColorStop(1, 'rgba(99, 102, 241, 0.03)');
    ctx.fillStyle = silkGrad;
    ctx.beginPath();
    for (let c = 0; c < cols; c++) {
      const [x, y] = pts[0][c];
      if (c === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
    }
    for (let c = cols - 1; c >= 0; c--) {
      const [x, y] = pts[rows - 1][c];
      ctx.lineTo(x, y);
    }
    ctx.closePath();
    ctx.fill();

    // Specular Fresnel crest + translucent weft strands.
    for (let r = 0; r < rows; r++) {
      ctx.lineWidth = r === 0 ? 1.6 : 1;
      ctx.strokeStyle = r === 0
        ? 'rgba(125, 211, 252, 0.92)'
        : `rgba(129, 140, 248, ${(0.22 + (r / rows) * 0.48).toFixed(2)})`;
      ctx.beginPath();
      for (let c = 0; c < cols; c++) {
        const [x, y] = pts[r][c];
        if (c === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
      }
      ctx.stroke();
    }
    ctx.lineWidth = 0.85;
    for (let c = 0; c < cols; c += 2) {
      ctx.strokeStyle = 'rgba(148, 163, 184, 0.22)';
      ctx.beginPath();
      for (let r = 0; r < rows; r++) {
        const [x, y] = pts[r][c];
        if (r === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
      }
      ctx.stroke();
    }
  }

  function render(now) {
    _raf = 0;
    if (!_canvas || !_canvas.isConnected) { release(); return; }
    if (document.hidden) return;
    const elapsed = _last ? now - _last : 16.7;
    if (elapsed >= 28) {
      window.powatchVisual?.budget(now, elapsed);
      _last = now;
      drawFrame(now);
    }
    if (!reduced.matches) _raf = requestAnimationFrame(render);
  }

  function onVisibility() {
    if (!_canvas) return;
    if (document.hidden) { if (_raf) { cancelAnimationFrame(_raf); _raf = 0; } }
    else if (!reduced.matches && !_raf) _raf = requestAnimationFrame(render);
  }

  function mount(canvas, energyHistory, postureScore) {
    release();
    if (!canvas) return;
    _canvas = canvas;
    _energy = Array.isArray(energyHistory) ? energyHistory : [];
    _posture = Number.isFinite(postureScore) ? postureScore : 80;
    _cssW = canvas.clientWidth || 220;
    _cssH = canvas.clientHeight || 64;
    if (typeof ResizeObserver === 'function') {
      _resize = new ResizeObserver((entries) => {
        const box = entries[0]?.contentRect;
        if (box && box.width > 0 && box.height > 0) { _cssW = box.width; _cssH = box.height; }
        if (reduced.matches) drawFrame(0);
      });
      _resize.observe(canvas);
    }
    document.addEventListener('visibilitychange', onVisibility);
    reduced.addEventListener('change', onVisibility);
    if (reduced.matches) drawFrame(0);
    else _raf = requestAnimationFrame(render);
  }

  function release() {
    if (_raf) { cancelAnimationFrame(_raf); _raf = 0; }
    _resize?.disconnect();
    _resize = null;
    document.removeEventListener('visibilitychange', onVisibility);
    reduced.removeEventListener('change', onVisibility);
    _canvas = null;
    _last = 0;
  }

  window.powatchCloth = { mount, release };
})();
