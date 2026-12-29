// Draws the face model's landmarks straight over the camera view, about five times a second, so the
// reading is something you can see rather than infer. It also follows each face from frame to frame
// (a slot number per face) and hands .NET two things, both kept in memory for the session only
// (SensingSession.Faces):
//   - every half second, each face's 478 points, which .NET scores for traditional beauty;
//   - every 1.5 s, one face's reading from face-reader-worker.js (age band, presentation, emotion mix,
//     and a descriptor for its temporary "Person N" label), read from a crop cut around its landmarks;
//   - blinks counted on every landmarker frame (5 a second, so short blinks are not missed between
//     the half-second hand-overs), and for the experimental heart rate the mean colour of the forehead
//     and cheeks about 15 times a second. Only the colour means go to .NET, never pixels.
// .NET hands back each face's label, and this paints one chip per face on the hairline (Person 1,
// Person 2 …), so the picture itself says who is who. Nothing is stored or posted to the server.
//
// The <video> is fixed in the layout and docked over Live's .live-feed slot by feed-dock.js, so the
// canvas copies the video's box and clip (ensureCanvas) and is drawn with the same object-fit: cover
// crop. When Live is not on screen the video is hidden, and so are the points and the chips.
(function () {
  'use strict';

  const WORKER_PATH = 'sensing/landmark-worker.js';
  const CAPTURE_WIDTH = 480;
  const EVERY_MS = 200;
  const SEND_EVERY_MS = 500;
  const READ_EVERY_MS = 1500;
  const READ_RETRY_MS = 30000;
  const CROP_SIZE = 224;
  // The crop is this many times the landmarks' box, so it holds the hairline and jaw the classifiers expect.
  const CROP_MARGIN = 1.4;
  // A face this close (share of frame width) to where a slot was last frame is the same face.
  const FOLLOW_DISTANCE = 0.12;
  // Faint on purpose: the picture stays the picture, and the points only say "your face is being read".
  const DOT_RADIUS = 1;
  const DOT_COLOR = 'rgba(94, 234, 212, 0.25)';
  // MediaPipe's eyeBlink weight above this is a closed eye; a closed-after-open frame is one blink.
  const BLINK_CLOSED = 0.45;
  // Skin colour samples for the optical pulse: frame-locked up to ~30 fps, from three independent patches per face.
  const PULSE_MIN_MS = 30;
  const PULSE_SEND_MS = 300;
  const PULSE_STRIDE = 15;
  const PULSE_PATCH = 10;
  const PULSE_MIN_PX = 4;
  // Forehead (between landmarks 108/337 across, 10 down to 9) and cheek centres (50, 280).
  const FOREHEAD_L = 108, FOREHEAD_R = 337, FOREHEAD_TOP = 10, FOREHEAD_BOTTOM = 9;
  const CHEEK_L = 50, CHEEK_R = 280, FACE_L = 234, FACE_R = 454, NOSE_TIP = 1;

  let _worker = null;
  let _reader = null;
  let _video = null;
  let _canvas = null;
  let _tags = null;
  let _busy = false;
  let _reading = false;
  let _readPausedUntil = 0;
  let _timer = null;
  let _readTimer = null;
  let _pulseTimer = null;
  let _pulseFlushTimer = null;
  let _vfcId = null;
  let _lastPulseAt = 0;
  let _sampleFps = 0;
  let _pulseCtx = null;
  let _appCtx = null;
  let _lastSent = 0;
  let _exports = null;
  let _nextSlot = 1;
  /** The faces in view: { slot, cx, cy, prevCx, prevCy, points, reads, blinks, closed, pulseMulti, gFast, gSlow, localDeltaG, glowPhase }. */
  let _slots = [];
  /** Each face's temporary label, by slot, as .NET last handed it over. */
  let _labels = new Map();
  /** Latest .NET optical pulse visuals by slot: { bpm, deltaG, phase, state }. */
  let _pulseVisuals = new Map();
  /** The label chips on screen, by slot, reused rather than rebuilt every frame. */
  const _chips = new Map();
  let _aspect = 9 / 16;
  let _visible = true;
  let _hudOverlay = true;
  let _debugRoi = false;
  let _pulseGlow = false;
  let _lockedSlot = null;
  let _activeSlot = null;
  let _highlightedSlot = null;
  let _blendshapes = [];

  /** The client assembly's [JSExport] methods, as detector-bridge.js gets them. */
  function dotnetExports() {
    _exports ??= Promise.resolve(globalThis.getDotnetRuntime(0))
      .then((runtime) => runtime.getAssemblyExports('PoWatch.Client.dll'))
      .catch((err) => { _exports = null; throw err; });
    return _exports;
  }

  /**
   * The canvas, laid exactly over the video. The video is fixed in the layout and moved over Live's
   * feed slot by feed-dock.js, so a canvas inside the slot would be painted under it; this one copies
   * the video's box and clip instead, and hides with it when Live is not on screen.
   */
  let _lastCanvasStyle = '';
  let _lastTagsStyle = '';

  function ensureCanvas() {
    if (!_canvas?.isConnected) {
      _canvas = document.querySelector('canvas.live-face-mesh');
      if (!_canvas) {
        _canvas = document.createElement('canvas');
        _canvas.className = 'live-face-mesh';
        _canvas.setAttribute('aria-hidden', 'true');
        document.body.appendChild(_canvas);
      }
      _lastCanvasStyle = '';
    }
    const { left, top, width, height, clipPath, visibility } = _video.style;
    const shown = _visible && visibility === 'visible';
    const vis = shown ? 'visible' : 'hidden';
    const key = `${left}|${top}|${width}|${height}|${clipPath}|${vis}`;
    if (key !== _lastCanvasStyle) {
      _lastCanvasStyle = key;
      Object.assign(_canvas.style, { left, top, width, height, clipPath, visibility: vis });
    }
    return shown ? _canvas : null;
  }

  function size(canvas) {
    const w = Math.max(1, Math.round(parseFloat(canvas.style.width) || 1));
    const h = Math.max(1, Math.round(parseFloat(canvas.style.height) || 1));
    if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
    return { w, h };
  }

  /** Normalised model points to canvas pixels, through the video's cover crop. */
  function placer(w, h) {
    const vw = _video.videoWidth || 16;
    const vh = _video.videoHeight || 9;
    const scale = Math.max(w / vw, h / vh);
    const ox = (w - (vw * scale)) / 2;
    const oy = (h - (vh * scale)) / 2;
    return (point) => [ox + (point[0] * vw * scale), oy + (point[1] * vh * scale)];
  }

  /**
   * The chip layer: the video's own box and clip, so a label lands on the face it names through the
   * same cover crop as the points, and hides with the video when Live is not on screen.
   */
  function ensureTags() {
    if (!_tags?.isConnected) {
      _tags = document.querySelector('.live-face-tags');
      if (!_tags) {
        _tags = document.createElement('div');
        _tags.className = 'live-face-tags';
        _tags.setAttribute('aria-hidden', 'true');
        document.body.appendChild(_tags);
      }
      _lastTagsStyle = '';
    }
    const { left, top, width, height, clipPath, visibility } = _video.style;
    const shown = _visible && visibility === 'visible';
    const vis = shown ? 'visible' : 'hidden';
    const key = `${left}|${top}|${width}|${height}|${clipPath}|${vis}`;
    if (key !== _lastTagsStyle) {
      _lastTagsStyle = key;
      Object.assign(_tags.style, { left, top, width, height, clipPath, visibility: vis });
    }
    return shown ? _tags : null;
  }

  /** Each face's label, by slot, as .NET knows them (SensingSession.PushFaceLabels). */
  function labels(slots, names) {
    _labels = new Map((slots ?? []).map((slot, i) => [Math.round(slot), names?.[i] || '']));
  }

  /**
   * One chip per face on its hairline, saying which person it is; a face no model has read yet wears a
   * "…" chip instead, so it is still visibly one of the counted faces. Chips for faces that have left
   * go with them.
   */
  function paintTags(place) {
    const layer = ensureTags();
    if (!layer) return;
    for (const face of _slots) {
      let x0 = 1, x1 = 0, y0 = 1;
      for (const [x, y] of face.points) {
        if (x < x0) x0 = x;
        if (x > x1) x1 = x;
        if (y < y0) y0 = y;
      }
      const [x, y] = place([(x0 + x1) / 2, y0]);
      let chip = _chips.get(face.slot);
      if (!chip) {
        chip = document.createElement('button');
        chip.type = 'button';
        chip.className = 'live-face-tag';
        chip.title = 'Click to lock Optical Pulse onto this face';
        chip.addEventListener('click', (ev) => {
          ev.stopPropagation();
          selectFaceSlot(face.slot);
        });
        layer.appendChild(chip);
        _chips.set(face.slot, chip);
      }
      const name = _labels.get(face.slot);
      const pv = _pulseVisuals.get(face.slot);
      const bpmText = pv && pv.bpm > 0 ? ` · ${Math.round(pv.bpm)} BPM` : '';
      const isLockedTarget = (_lockedSlot ?? _activeSlot) === face.slot;
      chip.textContent = `${name || '…'}${bpmText}`;
      chip.dataset.reading = name ? 'false' : 'true';
      chip.classList.toggle('is-highlighted', _highlightedSlot === face.slot);
      chip.classList.toggle('is-locked', isLockedTarget);
      chip.style.left = `${Math.round(x)}px`;
      // On the hairline, but never off the top of the picture (the chip is drawn 19px tall above its point).
      chip.style.top = `${Math.max(20, Math.round(y) - 4)}px`;
    }
    const here = new Set(_slots.map((face) => face.slot));
    for (const [slot, chip] of _chips) {
      if (!here.has(slot)) {
        chip.remove();
        _chips.delete(slot);
      }
    }
  }

  async function selectFaceSlot(slot) {
    _lockedSlot = _lockedSlot === slot ? null : slot;
    draw();
    try {
      const exp = (await dotnetExports()).PoWatch.Client.Services.SensingSession;
      exp.OnFaceSelected(slot);
    } catch (err) {
      console.warn('Face select failed:', err);
    }
  }

  function clearTags() {
    for (const chip of _chips.values()) chip.remove();
    _chips.clear();
    _labels = new Map();
    _pulseVisuals = new Map();
    if (_tags) {
      _tags.replaceChildren();
      _tags.style.visibility = 'hidden';
    }
  }

  /** Computes normalized [x0, y0, x1, y1] ROI boxes for forehead and both cheeks on a 478-point face mesh. */
  function faceRois(points) {
    if (points.length < 478) return null;
    const fx0 = Math.min(points[FOREHEAD_L][0], points[FOREHEAD_R][0]);
    const fx1 = Math.max(points[FOREHEAD_L][0], points[FOREHEAD_R][0]);
    const fyTop = points[FOREHEAD_TOP][1];
    const fyBot = points[FOREHEAD_BOTTOM][1];
    const fhSpan = Math.max(0.01, fyBot - fyTop);
    const fh = [fx0, fyTop + (fhSpan * 0.14), fx1, fyBot - (fhSpan * 0.10)];

    const faceW = Math.abs(points[FACE_R][0] - points[FACE_L][0]);
    const cheekW = faceW * 0.13;
    const cheekH = cheekW / Math.max(0.3, _aspect);
    const lc = [
      points[CHEEK_L][0] - (cheekW * 0.5), points[CHEEK_L][1] - (cheekH * 0.5),
      points[CHEEK_L][0] + (cheekW * 0.5), points[CHEEK_L][1] + (cheekH * 0.5),
    ];
    const rc = [
      points[CHEEK_R][0] - (cheekW * 0.5), points[CHEEK_R][1] - (cheekH * 0.5),
      points[CHEEK_R][0] + (cheekW * 0.5), points[CHEEK_R][1] + (cheekH * 0.5),
    ];
    return { fh, lc, rc };
  }

  function drawCornerBrackets(ctx, x0, y0, x1, y1, color, len, lineWidth) {
    ctx.save();
    ctx.strokeStyle = color;
    ctx.lineWidth = lineWidth;
    ctx.beginPath();
    // Top-left
    ctx.moveTo(x0, y0 + len); ctx.lineTo(x0, y0); ctx.lineTo(x0 + len, y0);
    // Top-right
    ctx.moveTo(x1 - len, y0); ctx.lineTo(x1, y0); ctx.lineTo(x1, y0 + len);
    // Bottom-left
    ctx.moveTo(x0, y1 - len); ctx.lineTo(x0, y1); ctx.lineTo(x0 + len, y1);
    // Bottom-right
    ctx.moveTo(x1 - len, y1); ctx.lineTo(x1, y1); ctx.lineTo(x1, y1 - len);
    ctx.stroke();
    ctx.restore();
  }

  function drawPulseGlow(ctx, place, rois, phase) {
    const intensity = Math.min(1, Math.abs(phase));
    if (intensity < 0.04) return;
    // Positive capillary reflectance surge -> emerald/mint pulse glow; diastole dip -> subtle warm tint.
    const rgb = phase >= 0 ? '52, 211, 153' : '244, 63, 94';
    const alpha = 0.10 + (intensity * 0.36);
    ctx.save();
    ctx.globalCompositeOperation = 'screen';
    for (const box of [rois.fh, rois.lc, rois.rc]) {
      const [ax, ay] = place([box[0], box[1]]);
      const [bx, by] = place([box[2], box[3]]);
      const cx = (ax + bx) * 0.5;
      const cy = (ay + by) * 0.5;
      const rx = Math.max(8, (bx - ax) * 0.72);
      const ry = Math.max(8, (by - ay) * 0.72);
      const grad = ctx.createRadialGradient(cx, cy, 1, cx, cy, Math.max(rx, ry));
      grad.addColorStop(0, `rgba(${rgb}, ${alpha.toFixed(3)})`);
      grad.addColorStop(1, `rgba(${rgb}, 0)`);
      ctx.fillStyle = grad;
      ctx.beginPath();
      ctx.ellipse(cx, cy, rx, ry, 0, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.restore();
  }

  function drawOpticalHud(ctx, w, place, face, isTarget) {
    let x0 = 1, y0 = 1, x1 = 0, y1 = 0;
    for (const [x, y] of face.points) {
      if (x < x0) x0 = x;
      if (x > x1) x1 = x;
      if (y < y0) y0 = y;
      if (y > y1) y1 = y;
    }
    const padX = (x1 - x0) * 0.18;
    const padY = (y1 - y0) * 0.16;
    const [bx0, by0] = place([Math.max(0, x0 - padX), Math.max(0, y0 - padY)]);
    const [bx1, by1] = place([Math.min(1, x1 + padX), Math.min(1, y1 + padY)]);
    const bracketLen = Math.max(12, Math.min(24, (bx1 - bx0) * 0.14));
    const bracketColor = isTarget ? 'rgba(236, 253, 245, 0.88)' : 'rgba(94, 234, 212, 0.45)';
    drawCornerBrackets(ctx, bx0, by0, bx1, by1, bracketColor, bracketLen, isTarget ? 1.8 : 1.2);

    const rois = faceRois(face.points);
    if (!rois) return;

    if (_pulseGlow) {
      const pv = _pulseVisuals.get(face.slot);
      const phase = face.glowPhase || pv?.phase || 0;
      drawPulseGlow(ctx, place, rois, phase);
    }

    if (!isTarget || !_debugRoi) return;

    const roiStroke = 'rgba(74, 222, 160, 0.92)';
    const roiFill = 'rgba(74, 222, 160, 0.12)';
    const [fhX0, fhY0] = place([rois.fh[0], rois.fh[1]]);
    const [fhX1, fhY1] = place([rois.fh[2], rois.fh[3]]);
    const [lcX0, lcY0] = place([rois.lc[0], rois.lc[1]]);
    const [lcX1, lcY1] = place([rois.lc[2], rois.lc[3]]);
    const [rcX0, rcY0] = place([rois.rc[0], rois.rc[1]]);
    const [rcX1, rcY1] = place([rois.rc[2], rois.rc[3]]);

    ctx.save();
    ctx.strokeStyle = roiStroke;
    ctx.fillStyle = roiFill;
    ctx.lineWidth = 1.4;
    for (const [rx0, ry0, rx1, ry1] of [[fhX0, fhY0, fhX1, fhY1], [lcX0, lcY0, lcX1, lcY1], [rcX0, rcY0, rcX1, rcY1]]) {
      const rw = Math.max(2, rx1 - rx0);
      const rh = Math.max(2, ry1 - ry0);
      ctx.fillRect(rx0, ry0, rw, rh);
      ctx.strokeRect(rx0, ry0, rw, rh);
    }

    // Crisp micro-tag above FOREHEAD ROI.
    ctx.font = '600 10px ui-monospace, "Cascadia Mono", Consolas, monospace';
    const fhLabel = 'FOREHEAD ROI';
    const fhTw = ctx.measureText(fhLabel).width + 8;
    const fhTagY = Math.max(16, fhY0 - 15);
    ctx.fillStyle = 'rgba(10, 22, 18, 0.84)';
    ctx.fillRect(fhX0, fhTagY, fhTw, 14);
    ctx.strokeStyle = 'rgba(74, 222, 160, 0.75)';
    ctx.lineWidth = 1;
    ctx.strokeRect(fhX0, fhTagY, fhTw, 14);
    ctx.fillStyle = '#5eead4';
    ctx.fillText(fhLabel, fhX0 + 4, fhTagY + 10.5);

    // Subtle SKIN ROI label under left cheek.
    ctx.fillStyle = 'rgba(94, 234, 212, 0.88)';
    ctx.fillText('SKIN ROI', lcX0, lcY1 + 11);

    // Leader line + ΔG reflectance badge to the right (or left if near right edge).
    const pv = _pulseVisuals.get(face.slot);
    const dg = Number.isFinite(face.localDeltaG) && Math.abs(face.localDeltaG) > 0.001
      ? face.localDeltaG
      : (pv?.deltaG ?? 0);
    const sign = dg >= 0 ? '+' : '';
    const dgText = `ΔG ${sign}${dg.toFixed(2)}%`;
    ctx.font = '600 11px ui-monospace, "Cascadia Mono", Consolas, monospace';
    const badgeW = ctx.measureText(dgText).width + 14;
    const badgeH = 22;
    const placeRight = fhX1 + 26 + badgeW < w - 8;
    const badgeX = placeRight ? fhX1 + 26 : Math.max(8, fhX0 - 26 - badgeW);
    const badgeY = Math.max(14, fhY0 - 4);
    const anchorX = placeRight ? fhX1 : fhX0;
    const elbowX = placeRight ? badgeX : badgeX + badgeW;

    ctx.strokeStyle = 'rgba(94, 234, 212, 0.75)';
    ctx.lineWidth = 1.2;
    ctx.beginPath();
    ctx.moveTo(anchorX, fhY0 + 6);
    ctx.lineTo(elbowX, badgeY + (badgeH * 0.5));
    ctx.stroke();

    ctx.fillStyle = 'rgba(10, 18, 16, 0.88)';
    ctx.fillRect(badgeX, badgeY, badgeW, badgeH);
    ctx.strokeStyle = dg >= 0 ? 'rgba(74, 222, 160, 0.85)' : 'rgba(251, 113, 133, 0.85)';
    ctx.strokeRect(badgeX, badgeY, badgeW, badgeH);
    ctx.fillStyle = '#f0fdf4';
    ctx.fillText(dgText, badgeX + 7, badgeY + 14.5);
    ctx.restore();
  }

  function draw() {
    const canvas = ensureCanvas();
    if (!canvas) {
      ensureTags();
      return;
    }
    const { w, h } = size(canvas);
    const ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, w, h);
    if (!_slots.length) {
      clearTags();
      return;
    }

    const place = placer(w, h);
    const targetSlot = _lockedSlot ?? _activeSlot ?? _slots[0].slot;

    if (!_hudOverlay) {
      ctx.fillStyle = DOT_COLOR;
      for (const face of _slots) {
        for (const point of face.points) {
          const [x, y] = place(point);
          ctx.beginPath();
          ctx.arc(x, y, DOT_RADIUS, 0, Math.PI * 2);
          ctx.fill();
        }
      }
    } else {
      for (const face of _slots) {
        drawOpticalHud(ctx, w, place, face, face.slot === targetSlot);
      }
    }
    paintTags(place);
  }

  function centre(points) {
    let x = 0, y = 0;
    for (const p of points) { x += p[0]; y += p[1]; }
    return [x / points.length, (y / points.length) * _aspect];
  }

  // Sticky grace cache (#14): remember recently lost face slots for 2.5s so brief occlusions / head turns
  // don't drop the person's name back to "…" and force a fresh identity read.
  const STICKY_GRACE_MS = 2500;
  let _recentGone = [];

  /** Gives each face the slot of the nearest face last frame (or recently lost), or a new one. */
  function follow(faces) {
    const nowMs = performance.now();
    _recentGone = _recentGone.filter((g) => nowMs - g.atMs <= STICKY_GRACE_MS);
    const free = [..._slots];
    _slots = faces.map((points) => {
      const [cx, cy] = centre(points);
      let best = -1, bestDistance = FOLLOW_DISTANCE;
      free.forEach((s, i) => {
        const d = Math.hypot(s.cx - cx, s.cy - cy);
        if (d < bestDistance) { best = i; bestDistance = d; }
      });
      let known = best >= 0 ? free.splice(best, 1)[0] : null;
      if (!known && _recentGone.length > 0) {
        let gBest = -1, gDist = FOLLOW_DISTANCE * 1.6;
        _recentGone.forEach((g, i) => {
          const d = Math.hypot(g.cx - cx, g.cy - cy);
          if (d < gDist) { gBest = i; gDist = d; }
        });
        if (gBest >= 0) known = _recentGone.splice(gBest, 1)[0].face;
      }
      return {
        slot: known?.slot ?? _nextSlot++,
        reads: known?.reads ?? 0,
        blinks: known?.blinks ?? 0,
        closed: known?.closed ?? false,
        pulseMulti: known?.pulseMulti ?? [],
        gFast: known?.gFast ?? 0,
        gSlow: known?.gSlow ?? 0,
        localDeltaG: known?.localDeltaG ?? 0,
        glowPhase: known?.glowPhase ?? 0,
        prevCx: known?.cx ?? cx,
        prevCy: known?.cy ?? cy,
        cx, cy, points,
      };
    });
    for (const left of free) {
      _recentGone.push({ cx: left.cx, cy: left.cy, atMs: nowMs, face: left });
    }
  }

  /** Counts a blink on each face whose eyes closed this frame after being open the last. */
  function countBlinks() {
    _slots.forEach((face, i) => {
      const blink = _blendshapes[i]?.[2];
      if (blink == null) return;
      const closed = blink > BLINK_CLOSED;
      if (closed && !face.closed) face.blinks++;
      face.closed = closed;
    });
  }

  function readRoiRgbGlare(sx, sy, sw, sh, slotIdx) {
    const vw = _video.videoWidth, vh = _video.videoHeight;
    if (sw < PULSE_MIN_PX || sh < PULSE_MIN_PX || sx < 0 || sy < 0 || sx + sw > vw || sy + sh > vh) {
      return [0, 0, 0, 1];
    }
    _pulseCtx.drawImage(_video, sx, sy, sw, sh, slotIdx * PULSE_PATCH, 0, PULSE_PATCH, PULSE_PATCH);
    const data = _pulseCtx.getImageData(slotIdx * PULSE_PATCH, 0, PULSE_PATCH, PULSE_PATCH).data;
    let r = 0, g = 0, b = 0, glare = 0, n = 0;
    for (let i = 0; i < data.length; i += 4) {
      const pr = data[i], pg = data[i + 1], pb = data[i + 2];
      r += pr; g += pg; b += pb;
      const y = (0.2126 * pr) + (0.7152 * pg) + (0.0722 * pb);
      const mx = Math.max(pr, pg, pb), mn = Math.min(pr, pg, pb);
      const sat = mx > 0 ? (mx - mn) / mx : 0;
      if (y > 232 && sat < 0.16) glare++;
      n++;
    }
    return n > 0 ? [r / n, g / n, b / n, glare / n] : [0, 0, 0, 1];
  }

  /**
   * Adds one 15-value multi-ROI sample per face (forehead + left cheek + right cheek RGB & glare,
   * head motion, and approximate yaw) at camera frame cadence (up to ~30 fps).
   */
  function samplePulse(atSec) {
    if (!_video || !_slots.length || _video.readyState < 2 || !_video.videoWidth) return;
    const nowMs = atSec * 1000;
    if (nowMs - _lastPulseAt < PULSE_MIN_MS) return;
    if (_lastPulseAt > 0) {
      const instFps = 1000 / Math.max(1, nowMs - _lastPulseAt);
      _sampleFps = _sampleFps > 0 ? (_sampleFps * 0.85) + (instFps * 0.15) : instFps;
    }
    _lastPulseAt = nowMs;

    const vw = _video.videoWidth, vh = _video.videoHeight;
    if (!_pulseCtx) {
      const canvas = new OffscreenCanvas(PULSE_PATCH * 3, PULSE_PATCH);
      _pulseCtx = canvas.getContext('2d', { willReadFrequently: true });
    }

    for (const face of _slots) {
      const rois = faceRois(face.points);
      if (!rois) continue;
      const fh = readRoiRgbGlare(rois.fh[0] * vw, rois.fh[1] * vh, (rois.fh[2] - rois.fh[0]) * vw, (rois.fh[3] - rois.fh[1]) * vh, 0);
      const lc = readRoiRgbGlare(rois.lc[0] * vw, rois.lc[1] * vh, (rois.lc[2] - rois.lc[0]) * vw, (rois.lc[3] - rois.lc[1]) * vh, 1);
      const rc = readRoiRgbGlare(rois.rc[0] * vw, rois.rc[1] * vh, (rois.rc[2] - rois.rc[0]) * vw, (rois.rc[3] - rois.rc[1]) * vh, 2);
      if (fh[1] <= 1 && lc[1] <= 1 && rc[1] <= 1) continue;

      const motion = Math.min(1, Math.hypot(face.cx - face.prevCx, face.cy - face.prevCy) * 28);
      const p = face.points;
      const midX = (p[FACE_L][0] + p[FACE_R][0]) * 0.5;
      const halfW = Math.max(0.01, Math.abs(p[FACE_R][0] - p[FACE_L][0]) * 0.5);
      const yawDeg = Math.max(-60, Math.min(60, ((p[NOSE_TIP][0] - midX) / halfW) * 45));

      face.pulseMulti.push(
        atSec,
        fh[0], fh[1], fh[2], fh[3],
        lc[0], lc[1], lc[2], lc[3],
        rc[0], rc[1], rc[2], rc[3],
        motion, yawDeg,
      );
      // Never buffer more than ~15 s at 30 fps if .NET is busy.
      if (face.pulseMulti.length > PULSE_STRIDE * 480) {
        face.pulseMulti.splice(0, face.pulseMulti.length - (PULSE_STRIDE * 480));
      }

      // Fast 30 fps local green-channel bandpass for live ΔG callout and Eulerian Pulse-Glow.
      const gVals = [fh[1], lc[1], rc[1]].filter((v) => v > 1);
      if (gVals.length > 0) {
        const gNow = gVals.reduce((a, b) => a + b, 0) / gVals.length;
        if (face.gSlow <= 1) {
          face.gSlow = gNow;
          face.gFast = gNow;
        } else {
          face.gSlow = (face.gSlow * 0.94) + (gNow * 0.06);
          face.gFast = (face.gFast * 0.60) + (gNow * 0.40);
        }
        const dgPct = face.gSlow > 1 ? ((face.gFast - face.gSlow) / face.gSlow) * 100 : 0;
        face.localDeltaG = Math.max(-2.5, Math.min(2.5, dgPct));
        face.glowPhase = Math.max(-1, Math.min(1, dgPct * 3.2));
      }
    }

    if (_pulseGlow && _hudOverlay && _visible) draw();
  }

  async function flushPulse() {
    if (!_slots.length) return;
    const total = _slots.reduce((sum, s) => sum + s.pulseMulti.length, 0);
    if (total === 0) return;
    const slots = new Float64Array(_slots.length);
    const counts = new Float64Array(_slots.length);
    const samples = new Float64Array(total);
    let k = 0;
    _slots.forEach((s, i) => {
      slots[i] = s.slot;
      counts[i] = s.pulseMulti.length / PULSE_STRIDE;
      samples.set(s.pulseMulti, k);
      k += s.pulseMulti.length;
      s.pulseMulti.length = 0;
    });
    try {
      const exp = (await dotnetExports()).PoWatch.Client.Services.SensingSession;
      exp.OnFacePulseMultiRoi(slots, counts, samples);
    } catch (err) {
      console.warn('Pulse batch handover failed:', err);
    }
  }

  function scheduleVideoFrame() {
    if (!_video || typeof _video.requestVideoFrameCallback !== 'function') return;
    _vfcId = _video.requestVideoFrameCallback((now, metadata) => {
      _vfcId = null;
      if (!_video) return;
      const atSec = (metadata?.presentationTime ?? now) / 1000;
      samplePulse(Number.isFinite(atSec) && atSec > 0 ? atSec : performance.now() / 1000);
      scheduleVideoFrame();
    });
  }

  const APP_PATCH = 12;
  const APP_STRIDE = 20;

  /** Reads an APP_PATCH×APP_PATCH region from _video into _appCtx and returns its RGBA bytes, or null if out of bounds. */
  function readPatch(sx, sy, sw, sh) {
    const vw = _video.videoWidth, vh = _video.videoHeight;
    if (sw < 3 || sh < 3) return null;
    const x = Math.max(0, Math.min(vw - sw, sx));
    const y = Math.max(0, Math.min(vh - sh, sy));
    const w = Math.min(sw, vw - x);
    const h = Math.min(sh, vh - y);
    if (w < 3 || h < 3) return null;
    if (!_appCtx) {
      _appCtx = new OffscreenCanvas(APP_PATCH, APP_PATCH).getContext('2d', { willReadFrequently: true });
    }
    _appCtx.drawImage(_video, x, y, w, h, 0, 0, APP_PATCH, APP_PATCH);
    return _appCtx.getImageData(0, 0, APP_PATCH, APP_PATCH).data;
  }

  function patchStats(data) {
    let r = 0, g = 0, b = 0, lumaSum = 0, lumaSq = 0, glare = 0, edge = 0, n = 0;
    const lumas = new Float32Array(APP_PATCH * APP_PATCH);
    for (let i = 0, px = 0; i < data.length; i += 4, px++) {
      const pr = data[i], pg = data[i + 1], pb = data[i + 2];
      const y = (0.2126 * pr) + (0.7152 * pg) + (0.0722 * pb);
      lumas[px] = y;
      r += pr; g += pg; b += pb;
      lumaSum += y; lumaSq += y * y;
      const mx = Math.max(pr, pg, pb), mn = Math.min(pr, pg, pb);
      const sat = mx > 0 ? (mx - mn) / mx : 0;
      if (y > 230 && sat < 0.16) glare++;
      n++;
    }
    for (let row = 1; row < APP_PATCH - 1; row++) {
      for (let col = 1; col < APP_PATCH - 1; col++) {
        const idx = (row * APP_PATCH) + col;
        const gx = Math.abs(lumas[idx + 1] - lumas[idx - 1]);
        const gy = Math.abs(lumas[idx + APP_PATCH] - lumas[idx - APP_PATCH]);
        edge += gx + gy;
      }
    }
    const meanLuma = n > 0 ? lumaSum / n : 0;
    const variance = n > 0 ? Math.max(0, (lumaSq / n) - (meanLuma * meanLuma)) : 0;
    const edgeMean = edge / ((APP_PATCH - 2) * (APP_PATCH - 2) * 2);
    return {
      r: n > 0 ? r / n : -1,
      g: n > 0 ? g / n : -1,
      b: n > 0 ? b / n : -1,
      luma: meanLuma,
      std: Math.sqrt(variance),
      glare: n > 0 ? glare / n : 0,
      edge: edgeMean,
    };
  }

  /**
   * Samples 20 visual/colorimetric features for one face directly from the full-res video frame:
   * iris color & limbal ring, hair color/fringe/volume, skin swatch, lighting EV delta & glare,
   * and fast fallback heuristics for facial hair, eyewear, headwear, and headphones.
   */
  function sampleAppearance(face) {
    const out = new Float64Array(APP_STRIDE);
    out.fill(-1);
    if (!_video || _video.readyState < 2 || !_video.videoWidth || face.points.length < 478) return out;
    const vw = _video.videoWidth, vh = _video.videoHeight;
    const p = face.points;
    const faceW = Math.hypot((p[FACE_R][0] - p[FACE_L][0]) * vw, (p[FACE_R][1] - p[FACE_L][1]) * vh);
    const faceH = Math.hypot((p[152][0] - p[10][0]) * vw, (p[152][1] - p[10][1]) * vh);
    if (faceW < 28 || faceH < 28) return out;

    const patchBox = (idx, scaleW, scaleH = scaleW, dy = 0, dx = 0) => {
      const w = faceW * scaleW, h = faceH * scaleH;
      const d = readPatch((p[idx][0] * vw) + (dx * faceW) - (w * 0.5), (p[idx][1] * vh) + (dy * faceH) - (h * 0.5), w, h);
      return d ? patchStats(d) : null;
    };

    const forehead = patchBox(151, 0.16, 0.08);
    const cheekL = patchBox(CHEEK_L, 0.14, 0.12);
    const cheekR = patchBox(CHEEK_R, 0.14, 0.12);
    const noseBridge = patchBox(6, 0.12, 0.08);
    const chin = patchBox(199, 0.22, 0.12);
    const upperLip = patchBox(164, 0.18, 0.05);

    // Mean skin swatch & lighting balance / glare.
    const skinPatches = [forehead, cheekL, cheekR].filter(Boolean);
    const skinR = skinPatches.length ? skinPatches.reduce((s, x) => s + x.r, 0) / skinPatches.length : -1;
    const skinG = skinPatches.length ? skinPatches.reduce((s, x) => s + x.g, 0) / skinPatches.length : -1;
    const skinB = skinPatches.length ? skinPatches.reduce((s, x) => s + x.b, 0) / skinPatches.length : -1;
    const skinLuma = skinPatches.length ? skinPatches.reduce((s, x) => s + x.luma, 0) / skinPatches.length : 120;
    out[9] = skinR; out[10] = skinG; out[11] = skinB;
    if (cheekL && cheekR) {
      out[12] = Math.max(-3, Math.min(3, Math.log2((cheekR.luma + 8) / (cheekL.luma + 8))));
    } else {
      out[12] = 0;
    }
    const glarePatches = [forehead, noseBridge].filter(Boolean);
    out[13] = glarePatches.length ? glarePatches.reduce((s, x) => s + x.glare, 0) / glarePatches.length : 0;

    // Iris annulus sampling (left 468, right 473) with specular drop & limbal ring contrast.
    let irR = 0, irG = 0, irB = 0, irN = 0, innerL = 0, innerN = 0, outerL = 0, outerN = 0;
    const irisPairs = [[468, 469, 471], [473, 474, 476]];
    for (const [center, r1, r2] of irisPairs) {
      const rad = Math.max(3, Math.hypot((p[r1][0] - p[r2][0]) * vw, (p[r1][1] - p[r2][1]) * vh) * 0.55);
      const data = readPatch((p[center][0] * vw) - rad, (p[center][1] * vh) - rad, rad * 2, rad * 2);
      if (!data) continue;
      const half = (APP_PATCH - 1) * 0.5;
      for (let row = 0; row < APP_PATCH; row++) {
        for (let col = 0; col < APP_PATCH; col++) {
          const dist = Math.hypot(col - half, row - half) / half;
          if (dist < 0.36 || dist > 0.96) continue;
          const idx = ((row * APP_PATCH) + col) * 4;
          const pr = data[idx], pg = data[idx + 1], pb = data[idx + 2];
          const y = (0.2126 * pr) + (0.7152 * pg) + (0.0722 * pb);
          if (y > 220) continue; // drop specular glint
          if (dist <= 0.72) {
            irR += pr; irG += pg; irB += pb; irN++;
            innerL += y; innerN++;
          } else {
            outerL += y; outerN++;
          }
        }
      }
    }
    if (irN >= 6) {
      out[0] = irR / irN; out[1] = irG / irN; out[2] = irB / irN;
      const inMean = innerN > 0 ? innerL / innerN : 0;
      const outMean = outerN > 0 ? outerL / outerN : inMean;
      out[3] = Math.max(0, Math.min(1, (inMean - outMean) / Math.max(24, inMean + 12)));
    }

    // Hair swatch above forehead, fringe contrast on upper forehead, and side volume.
    const hairTop = patchBox(10, 0.24, 0.12, -0.14);
    const upperForehead = patchBox(10, 0.20, 0.08, 0.04);
    const sideL = patchBox(234, 0.16, 0.26, 0.08, -0.14);
    const sideR = patchBox(454, 0.16, 0.26, 0.08, 0.14);
    if (hairTop) {
      out[4] = hairTop.r; out[5] = hairTop.g; out[6] = hairTop.b;
      if (upperForehead && forehead) {
        const diffFore = Math.hypot(upperForehead.r - forehead.r, upperForehead.g - forehead.g, upperForehead.b - forehead.b);
        out[7] = Math.max(0, Math.min(1, (diffFore - 18) / 70));
      } else {
        out[7] = 0;
      }
      const sides = [sideL, sideR].filter(Boolean);
      if (sides.length) {
        const match = sides.reduce((acc, s) => {
          const d = Math.hypot(s.r - hairTop.r, s.g - hairTop.g, s.b - hairTop.b);
          return acc + Math.max(0, 1 - (d / 90));
        }, 0) / sides.length;
        out[8] = Math.max(0, Math.min(1, match));
      } else {
        out[8] = 0;
      }
    }

    // Fast fallback heuristics for facial hair, eyewear, headwear, and headphones.
    if (chin && forehead) {
      const darkDrop = Math.max(0, (skinLuma - chin.luma) / Math.max(40, skinLuma));
      const tex = Math.max(0, (chin.std - forehead.std) / 30);
      out[14] = Math.max(0, Math.min(1, (darkDrop * 1.4) + (tex * 0.45)));
    } else {
      out[14] = 0;
    }
    if (upperLip && forehead) {
      const darkDrop = Math.max(0, (skinLuma - upperLip.luma) / Math.max(40, skinLuma));
      out[15] = Math.max(0, Math.min(1, darkDrop * 1.6));
    } else {
      out[15] = 0;
    }
    const eyeBoxL = patchBox(159, 0.20, 0.14);
    const eyeBoxR = patchBox(386, 0.20, 0.14);
    if (noseBridge && forehead) {
      const bridgeEdge = Math.max(0, (noseBridge.edge - forehead.edge - 4) / 28);
      out[16] = Math.max(0, Math.min(1, bridgeEdge));
    } else {
      out[16] = 0;
    }
    if (eyeBoxL && eyeBoxR && skinLuma > 35) {
      const eyeLuma = (eyeBoxL.luma + eyeBoxR.luma) * 0.5;
      const drop = (skinLuma - eyeLuma) / Math.max(40, skinLuma);
      out[17] = Math.max(0, Math.min(1, (drop - 0.38) / 0.32));
    } else {
      out[17] = 0;
    }
    if (hairTop && forehead) {
      const brim = patchBox(10, 0.28, 0.06, -0.04);
      const brimEdge = brim ? Math.max(0, (brim.edge - forehead.edge - 8) / 30) : 0;
      out[18] = Math.max(0, Math.min(1, brimEdge));
    } else {
      out[18] = 0;
    }
    const earL = patchBox(234, 0.14, 0.18, -0.02, -0.15);
    const earR = patchBox(454, 0.14, 0.18, -0.02, 0.15);
    if (earL && earR && forehead) {
      const earEdge = ((earL.edge + earR.edge) * 0.5) - forehead.edge;
      const earSym = 1 - Math.min(1, Math.hypot(earL.r - earR.r, earL.g - earR.g, earL.b - earR.b) / 90);
      out[19] = Math.max(0, Math.min(1, ((earEdge - 10) / 32) * earSym));
    } else {
      out[19] = 0;
    }
    return out;
  }

  /** Every slot's points to .NET: x, then y in units of the frame's width, 478 per face. */
  async function send() {
    const now = performance.now();
    if (now - _lastSent < SEND_EVERY_MS) return;
    _lastSent = now;
    const slots = new Float64Array(_slots.length);
    const meshes = new Float64Array(_slots.reduce((n, s) => n + (s.points.length * 2), 0));
    const depths = new Float64Array(_slots.reduce((n, s) => n + s.points.length, 0));
    const appearance = new Float64Array(_slots.length * APP_STRIDE);
    let at = 0;
    let dz = 0;
    _slots.forEach((s, i) => {
      slots[i] = s.slot;
      for (const p of s.points) {
        meshes[at++] = p[0];
        meshes[at++] = p[1] * _aspect;
        depths[dz++] = p[2] ?? 0;
      }
      appearance.set(sampleAppearance(s), i * APP_STRIDE);
    });
    try {
      const exp = (await dotnetExports()).PoWatch.Client.Services.SensingSession;
      exp.OnFaceLandmarks(slots, meshes);
      if (_slots.length > 0) {
        exp.OnFaceDepths(slots, depths);
        exp.OnFaceAppearance(slots, appearance);
      }
      if (_blendshapes.length === _slots.length && _slots.length > 0) {
        // Indices 0..4 core blendshapes, 5 counted blinks, 6..16 extended blendshape signals,
        // 17..28 gaze + full observable FACS action-unit channels.
        const stride = 29;
        const bs = new Float64Array(_slots.length * stride);
        for (let i = 0; i < _slots.length; i++) {
          const row = _blendshapes[i] ?? [];
          for (let j = 0; j < 5; j++) bs[(i * stride) + j] = row[j] ?? 0;
          bs[(i * stride) + 5] = _slots[i].blinks;
          for (let j = 5; j < 28; j++) bs[(i * stride) + j + 1] = row[j] ?? 0;
        }
        exp.OnFaceBlendshapes(slots, bs);
      }
    } catch (err) {
      console.warn('Face landmarks were not handed over:', err);
    }
  }

  /** A square crop around one face's landmarks, from the full-size video, resized for the classifiers. */
  function crop(points) {
    const vw = _video.videoWidth, vh = _video.videoHeight;
    let x0 = 1, y0 = 1, x1 = 0, y1 = 0;
    for (const [x, y] of points) {
      x0 = Math.min(x0, x); x1 = Math.max(x1, x);
      y0 = Math.min(y0, y); y1 = Math.max(y1, y);
    }
    const side = Math.min(vw, vh, Math.max((x1 - x0) * vw, (y1 - y0) * vh) * CROP_MARGIN);
    if (side < 16) return null;
    const sx = Math.min(Math.max(0, (((x0 + x1) / 2) * vw) - (side / 2)), vw - side);
    const sy = Math.min(Math.max(0, (((y0 + y1) / 2) * vh) - (side / 2)), vh - side);
    return createImageBitmap(_video, sx, sy, side, side, { resizeWidth: CROP_SIZE, resizeHeight: CROP_SIZE });
  }

  /** Small 96×96 JPEG portrait data URL of a face crop, taken once when a slot is first read. */
  function faceThumbnail(bitmap) {
    try {
      const c = document.createElement('canvas');
      c.width = 96;
      c.height = 96;
      c.getContext('2d')?.drawImage(bitmap, 0, 0, 96, 96);
      return c.toDataURL('image/jpeg', 0.72);
    } catch {
      return '';
    }
  }

  /** Reads the face read least so far (a new face first). */
  async function readOne() {
    if (_reading || !_reader || !_video || !_slots.length || performance.now() < _readPausedUntil) return;
    const face = _slots.reduce((a, b) => (b.reads < a.reads ? b : a));
    _reading = true;
    try {
      const bitmap = await crop(face.points);
      if (!bitmap) return;
      const thumb = face.reads === 0 ? faceThumbnail(bitmap) : '';
      let r;
      try {
        r = await _reader({ type: 'READ', bitmap }, [bitmap]);
      } catch (err) {
        // A transferred crop is the worker's to close; one that never left (the worker could not start) is ours.
        bitmap.close();
        throw err;
      }
      // follow() rebuilds the slots every frame, so the count goes on the face as it is now.
      const now = _slots.find((s) => s.slot === face.slot);
      if (now) now.reads++;
      (await dotnetExports()).PoWatch.Client.Services.SensingSession.OnFaceReading(
        face.slot, new Float64Array(r.age), new Float64Array(r.presentation), new Float64Array(r.descriptor),
        new Float64Array(r.emotion ?? []), new Float64Array(r.style ?? []), thumb);
    } catch (err) {
      // A model that could not load is not asked again every 1.5 s; the Live models strip shows why.
      console.warn('Face reading failed:', err);
      _readPausedUntil = performance.now() + READ_RETRY_MS;
    } finally {
      _reading = false;
    }
  }

  function tick() {
    if (!_video || !_worker || _busy) return;
    if (!window.powatchFrame.hasFrame(_video)) return;
    _busy = true;
    window.powatchFrame.bitmap(_video, CAPTURE_WIDTH)
      .then((bitmap) => {
        // Stopped while the frame was taken: nothing will close it but us.
        if (!_worker) { bitmap.close(); _busy = false; return; }
        _worker.postMessage({ bitmap, at: Math.round(performance.now()), task: 'face' }, [bitmap]);
      })
      .catch(() => { _busy = false; });
  }

  function start(video) {
    stop();
    if (!video) return;
    _video = video;
    _worker = new Worker(window.powatchWorkerRpc.url(WORKER_PATH), { type: 'module' });
    _worker.onmessage = (event) => {
      _busy = false;
      if (event.data?.error) console.warn('Face landmarker error:', event.data.error);
      const faces = event.data?.faces;
      if (!faces) return;
      if (event.data.aspect) _aspect = event.data.aspect;
      _blendshapes = event.data.blendshapes ?? [];
      // Slot numbers first: both the points and their chips are drawn for the faces they now name.
      follow(faces);
      countBlinks();
      draw();
      send();
    };
    _worker.onerror = () => { _busy = false; };
    _reader ??= window.powatchWorkerRpc?.('sensing/face-reader-worker.js', 'faces') ?? null;
    _reader?.keep();
    _timer = setInterval(tick, EVERY_MS);
    _readTimer = setInterval(readOne, READ_EVERY_MS);
    _pulseFlushTimer = setInterval(flushPulse, PULSE_SEND_MS);
    _lastPulseAt = 0;
    _sampleFps = 0;
    if (typeof video.requestVideoFrameCallback === 'function') {
      scheduleVideoFrame();
    } else {
      _pulseTimer = setInterval(() => samplePulse(performance.now() / 1000), 33);
    }
    tick();
  }

  function stop() {
    if (_timer) { clearInterval(_timer); _timer = null; }
    if (_readTimer) { clearInterval(_readTimer); _readTimer = null; }
    if (_pulseTimer) { clearInterval(_pulseTimer); _pulseTimer = null; }
    if (_pulseFlushTimer) { clearInterval(_pulseFlushTimer); _pulseFlushTimer = null; }
    if (_vfcId != null && _video && typeof _video.cancelVideoFrameCallback === 'function') {
      try { _video.cancelVideoFrameCallback(_vfcId); } catch { /* ignore */ }
      _vfcId = null;
    }
    if (_worker) { _worker.terminate(); _worker = null; }
    // The face models stay loaded for a quick restart, then their worker is let go (worker-rpc.js).
    _reader?.releaseAfter(window.powatchWorkerRpc.IDLE_MS);
    _busy = false;
    _video = null;
    _slots = [];
    _recentGone = [];
    _lockedSlot = null;
    _activeSlot = null;
    _sampleFps = 0;
    _readPausedUntil = 0;
    clearTags();
    if (_canvas) {
      _canvas.getContext('2d')?.clearRect(0, 0, _canvas.width, _canvas.height);
      _canvas.style.visibility = 'hidden';
    }
  }

  function setVisible(visible) {
    _visible = Boolean(visible);
    if (!_visible) {
      if (_canvas) _canvas.style.visibility = 'hidden';
      if (_tags) _tags.style.visibility = 'hidden';
    } else if (_video) {
      draw();
    }
  }

  function setHudMode(enabled) {
    _hudOverlay = Boolean(enabled);
    if (_video && _visible) draw();
  }

  function setDebugRoi(enabled) {
    _debugRoi = Boolean(enabled);
    if (_video && _visible) draw();
  }

  function setPulseGlow(enabled) {
    _pulseGlow = Boolean(enabled);
    if (_video && _visible) draw();
  }

  function setLockedSlot(slot) {
    _lockedSlot = slot == null ? null : Math.round(slot);
    if (_video && _visible) draw();
  }

  function setPulseVisuals(slots, bpms, deltaGs, phases, states, activeSlot) {
    const next = new Map();
    for (let i = 0; i < (slots?.length ?? 0); i++) {
      next.set(Math.round(slots[i]), {
        bpm: bpms?.[i] ?? -1,
        deltaG: deltaGs?.[i] ?? 0,
        phase: phases?.[i] ?? 0,
        state: states?.[i] ?? 'SEARCHING',
      });
    }
    _pulseVisuals = next;
    _activeSlot = activeSlot == null ? null : Math.round(activeSlot);
    if (_video && _visible) draw();
  }

  function highlight(slot) {
    _highlightedSlot = slot == null ? null : Math.round(slot);
    for (const [s, chip] of _chips) {
      chip.classList.toggle('is-highlighted', _highlightedSlot === s);
    }
  }

  function retryModels() {
    _readPausedUntil = 0;
    _reading = false;
    _reader?.restart?.();
    if (_video && _slots.length) readOne();
  }

  function getFps() { return Math.round(_sampleFps); }

  window.powatchFaces = {
    start, stop, labels, setVisible, highlight,
    setHudMode, setDebugRoi, setPulseGlow, setLockedSlot, setPulseVisuals, getFps, retryModels,
  };
})();
