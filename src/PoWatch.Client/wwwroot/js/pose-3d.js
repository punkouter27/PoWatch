// Real-time 3D ergonomic pose mannequin rendered from MediaPipe's 33 metre-scale world landmarks.
// Depth-sorted optical glass capsules, volumetric floor halo, bounded kinetic wrist smoke trails,
// and zero DOM layout reads during updates (canvas size cached via ResizeObserver).
(() => {
  'use strict';
  const BONES = [
    [11, 12], [11, 13], [13, 15], [12, 14], [14, 16],
    [11, 23], [12, 24], [23, 24], [23, 25], [25, 27], [24, 26], [26, 28],
    [0, 11], [0, 12],
  ];
  const JOINTS = [11, 12, 13, 14, 15, 16, 23, 24, 25, 26];
  const TRAIL_MAX = 16;
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  let _canvas = null, _resize = null, _cssW = 180, _cssH = 110;
  let _angle = 0.28;
  const _leftTrail = [];
  const _rightTrail = [];

  function mount(canvas) {
    release();
    if (!canvas) return;
    _canvas = canvas;
    _cssW = canvas.clientWidth || 180;
    _cssH = canvas.clientHeight || 110;
    if (typeof ResizeObserver === 'function') {
      _resize = new ResizeObserver((entries) => {
        const box = entries[0]?.contentRect;
        if (box && box.width > 0 && box.height > 0) { _cssW = box.width; _cssH = box.height; }
      });
      _resize.observe(canvas);
    }
  }

  function release() {
    _resize?.disconnect();
    _resize = null;
    _canvas = null;
    _leftTrail.length = 0;
    _rightTrail.length = 0;
  }

  function pushTrail(trail, pt) {
    trail.push([pt[0], pt[1]]);
    if (trail.length > TRAIL_MAX) trail.shift();
  }

  function drawTrail(ctx, trail, colorRgb) {
    if (trail.length < 2 || reduced.matches) return;
    for (let i = 1; i < trail.length; i++) {
      const ratio = i / trail.length;
      ctx.strokeStyle = `rgba(${colorRgb}, ${(ratio * 0.28).toFixed(3)})`;
      ctx.lineWidth = 1 + ratio * 3.5;
      ctx.beginPath();
      ctx.moveTo(trail[i - 1][0], trail[i - 1][1]);
      ctx.lineTo(trail[i][0], trail[i][1]);
      ctx.stroke();
    }
  }

  function update(worldPoints) {
    if (!_canvas || !worldPoints || worldPoints.length < 29 || document.hidden) return;
    const dpr = Math.min(devicePixelRatio || 1, 2) * (window.powatchVisual?.quality ?? 1);
    const w = Math.max(120, _cssW);
    const h = Math.max(84, _cssH);
    const pxW = Math.round(w * dpr);
    const pxH = Math.round(h * dpr);
    if (_canvas.width !== pxW || _canvas.height !== pxH) { _canvas.width = pxW; _canvas.height = pxH; }
    const ctx = _canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    // Subtle slow orbit to convey 3D depth (static angle under reduced motion).
    _angle = reduced.matches ? 0.28 : Math.sin(performance.now() / 3200) * 0.42;
    const cos = Math.cos(_angle), sin = Math.sin(_angle);
    const scale = h * 0.62;
    const project = (pt) => {
      const rx = (pt[0] * cos) - (pt[2] * sin);
      const rz = (pt[0] * sin) + (pt[2] * cos) + 2.2;
      const persp = 2.2 / Math.max(0.6, rz);
      return [w * 0.5 + rx * scale * persp, h * 0.52 + pt[1] * scale * persp, rz];
    };

    // Volumetric floor halo + grounding ellipse.
    const floorGrad = ctx.createRadialGradient(w * 0.5, h * 0.88, 2, w * 0.5, h * 0.88, w * 0.3);
    floorGrad.addColorStop(0, 'rgba(99, 102, 241, 0.16)');
    floorGrad.addColorStop(1, 'transparent');
    ctx.fillStyle = floorGrad;
    ctx.beginPath();
    ctx.ellipse(w * 0.5, h * 0.88, w * 0.3, h * 0.1, 0, 0, Math.PI * 2);
    ctx.fill();

    ctx.strokeStyle = 'rgba(148, 163, 184, 0.25)';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.ellipse(w * 0.5, h * 0.88, w * 0.28, h * 0.08, 0, 0, Math.PI * 2);
    ctx.stroke();

    // Project once and record bounded wrist kinetic smoke trails.
    const projected = new Array(29);
    for (let i = 0; i < 29; i++) projected[i] = project(worldPoints[i]);
    pushTrail(_leftTrail, projected[15]);
    pushTrail(_rightTrail, projected[16]);
    ctx.lineCap = 'round';
    drawTrail(ctx, _leftTrail, '56, 189, 248');
    drawTrail(ctx, _rightTrail, '129, 140, 248');

    // Depth-sorted bones (painter's order) with optical glass highlight pass.
    const sortedBones = BONES.map(([a, b]) => {
      const pa = projected[a], pb = projected[b];
      return { a, pa, pb, z: (pa[2] + pb[2]) * 0.5 };
    }).sort((u, v) => v.z - u.z);

    for (const { a, pa, pb, z } of sortedBones) {
      const depth = Math.max(0.35, Math.min(1, 2.6 - z));
      ctx.strokeStyle = a === 0 ? `rgba(56, 189, 248, ${depth.toFixed(2)})` : `rgba(99, 102, 241, ${depth.toFixed(2)})`;
      ctx.lineWidth = 2.8 * depth;
      ctx.beginPath();
      ctx.moveTo(pa[0], pa[1]);
      ctx.lineTo(pb[0], pb[1]);
      ctx.stroke();

      // Thin Fresnel specular core inside each capsule.
      ctx.strokeStyle = `rgba(224, 242, 254, ${(depth * 0.35).toFixed(2)})`;
      ctx.lineWidth = 0.8 * depth;
      ctx.beginPath();
      ctx.moveTo(pa[0], pa[1]);
      ctx.lineTo(pb[0], pb[1]);
      ctx.stroke();
    }

    // Specular optical joint nodes.
    for (const idx of JOINTS) {
      const pt = projected[idx];
      const depth = Math.max(0.4, Math.min(1, 2.6 - pt[2]));
      ctx.fillStyle = `rgba(186, 230, 253, ${(depth * 0.85).toFixed(2)})`;
      ctx.beginPath();
      ctx.arc(pt[0], pt[1], 1.8 * depth, 0, Math.PI * 2);
      ctx.fill();
    }

    // Specular head sphere.
    const head = projected[0];
    const headGrad = ctx.createRadialGradient(head[0] - 1.5, head[1] - 1.5, 0.8, head[0], head[1], 5.5);
    headGrad.addColorStop(0, '#e0f2fe');
    headGrad.addColorStop(0.55, '#38bdf8');
    headGrad.addColorStop(1, '#4f46e5');
    ctx.fillStyle = headGrad;
    ctx.beginPath();
    ctx.arc(head[0], head[1], 5.2, 0, Math.PI * 2);
    ctx.fill();
  }

  window.powatchPose3d = { mount, update, release };
})();
