// Draws a faint stick figure over each person the Pose Landmarker finds (js/sensing/landmark-worker.js, task=body),
// about five times a second, follows each body from frame to frame (a slot number per body) and every
// half second hands .NET each body's 33 points: x, y (units of the frame's width), visibility, then the
// world point in metres (x, y, z). .NET turns them into activity, posture, energy, left/right balance
// and body language for this session only (SensingSession.Bodies). Nothing is posted
// to the server.
//
// Full-body capture (setCapture, a Settings switch that is off by default) swaps in the larger pose model
// for one person, reads as often as the model keeps up with (up to ~30 a second), and keeps every frame
// in which the whole body (shoulders to ankles) is in view in this browser (mocap-store.js) for the
// Journal to export as BVH or GLB. A label over the picture says whether it is capturing or what is
// out of view. Frames never leave the device.
//
// The canvas copies the docked video's box and clip, as face-overlay.js does.
(function () {
  'use strict';

  const WORKER_PATH = 'sensing/landmark-worker.js';
  const CAPTURE_WIDTH = 480;
  const EVERY_MS = 200;
  const SEND_EVERY_MS = 500;
  // Full-body capture: as often as the model keeps up with, from a sharper frame.
  const CAPTURE_EVERY_MS = 33;
  const CAPTURE_FRAME_WIDTH = 640;
  // What must be seen for a frame to be kept: shoulders, hips, knees, ankles.
  const WHOLE_BODY = [11, 12, 23, 24, 25, 26, 27, 28];
  // Pairs whose length in metres over their length in the picture gives the scale (trunk sides, legs).
  const SCALE_PAIRS = [[11, 23], [12, 24], [23, 25], [24, 26], [25, 27], [26, 28]];
  const CAPTURE_ON = 'rgba(74, 222, 128, 0.95)';
  const CAPTURE_WAIT = 'rgba(251, 191, 36, 0.95)';
  // A body whose hips are this close (share of frame width) to where a slot was last frame is the same body.
  const FOLLOW_DISTANCE = 0.15;
  // A joint the model is less sure of than this is not drawn.
  const MIN_VISIBILITY = 0.5;
  // Faint on purpose, like the face dots: the picture stays the picture.
  const LINE_COLOR = 'rgba(251, 191, 36, 0.35)';
  const LINE_WIDTH = 1.5;
  // MediaPipe's 33-point skeleton: arms, trunk, legs and feet (the face is the face overlay's job).
  const BONES = [
    [11, 12], [11, 13], [13, 15], [12, 14], [14, 16], [15, 19], [16, 20],
    [11, 23], [12, 24], [23, 24], [23, 25], [25, 27], [24, 26], [26, 28],
    [27, 29], [29, 31], [27, 31], [28, 30], [30, 32], [28, 32],
  ];
  const POINTS = 33;
  const VALUES = 6;

  let _worker = null;
  let _video = null;
  let _canvas = null;
  let _busy = false;
  let _warned = false;
  let _timer = null;
  let _lastSent = 0;
  let _exports = null;
  let _nextSlot = 1;
  /** The bodies in view: { slot, cx, cy, body }. */
  let _slots = [];
  let _aspect = 9 / 16;
  let _visible = true;
  let _capture = false;
  /** What the capture label says, or '' when capture is off. */
  let _captureState = '';

  function dotnetExports() {
    _exports ??= Promise.resolve(globalThis.getDotnetRuntime(0))
      .then((runtime) => runtime.getAssemblyExports('PoWatch.Client.dll'))
      .catch((err) => { _exports = null; throw err; });
    return _exports;
  }

  let _lastCanvasStyle = '';

  function ensureCanvas() {
    if (!_canvas?.isConnected) {
      _canvas = document.querySelector('canvas.live-body-skeleton');
      if (!_canvas) {
        _canvas = document.createElement('canvas');
        _canvas.className = 'live-body-skeleton';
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

  function placer(w, h) {
    const vw = _video.videoWidth || 16;
    const vh = _video.videoHeight || 9;
    const scale = Math.max(w / vw, h / vh);
    const ox = (w - (vw * scale)) / 2;
    const oy = (h - (vh * scale)) / 2;
    return (point) => [ox + (point[0] * vw * scale), oy + (point[1] * vh * scale)];
  }

  function draw(bodies) {
    const canvas = ensureCanvas();
    if (!canvas) return;
    const { w, h } = size(canvas);
    const ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, w, h);

    if (_captureState) label(ctx, w, _captureState);
    if (!bodies?.length) return;

    const place = placer(w, h);
    ctx.strokeStyle = _captureState === 'capturing' ? CAPTURE_ON : LINE_COLOR;
    ctx.lineWidth = LINE_WIDTH;
    ctx.lineCap = 'round';
    ctx.beginPath();
    for (const { points } of bodies) {
      for (const [a, b] of BONES) {
        if (points[a][2] < MIN_VISIBILITY || points[b][2] < MIN_VISIBILITY) continue;
        const [x0, y0] = place(points[a]);
        const [x1, y1] = place(points[b]);
        ctx.moveTo(x0, y0);
        ctx.lineTo(x1, y1);
      }
    }
    ctx.stroke();
  }

  /** The capture label, top left: recording, or what to do to be recorded. */
  function label(ctx, w, state) {
    const text = state === 'capturing' ? '● MOCAP · capturing' : state === 'nobody' ? 'MOCAP · step into view' : 'MOCAP · step back: shoulders to feet must be in view';
    const size = Math.max(11, Math.round(w / 60));
    ctx.font = `600 ${size}px system-ui, sans-serif`;
    const pad = Math.round(size / 2);
    const width = ctx.measureText(text).width + (pad * 2);
    ctx.fillStyle = 'rgba(0, 0, 0, 0.6)';
    ctx.fillRect(pad, pad, width, size + pad * 2);
    ctx.fillStyle = state === 'capturing' ? CAPTURE_ON : CAPTURE_WAIT;
    ctx.textBaseline = 'top';
    ctx.fillText(text, pad * 2, pad * 2);
  }

  /** Whether the whole body is in view: every WHOLE_BODY point seen and inside the picture. */
  function wholeBody(points) {
    return WHOLE_BODY.every((i) => points[i] && points[i][2] >= MIN_VISIBILITY && points[i][1] >= 0 && points[i][1] <= 1 && points[i][0] >= 0 && points[i][0] <= 1);
  }

  /**
   * Keeps the frame for full-body capture: hips in the picture (frame-width units), metres per frame
   * width (world over picture lengths), then the 33 world points with visibility (mocap-store.js).
   */
  function capture(bodies) {
    if (!_capture) return;
    const body = bodies.find((b) => wholeBody(b.points));
    _captureState = body ? 'capturing' : bodies.length ? 'partial' : 'nobody';
    if (!body || body.world.length < POINTS) return;
    const { points, world } = body;
    let metres = 0, picture = 0;
    for (const [a, b] of SCALE_PAIRS) {
      metres += Math.hypot(world[a][0] - world[b][0], world[a][1] - world[b][1], world[a][2] - world[b][2]);
      picture += Math.hypot(points[a][0] - points[b][0], (points[a][1] - points[b][1]) * _aspect);
    }
    if (picture <= 0) return;
    const values = new Array(3 + (POINTS * 4));
    values[0] = (points[23][0] + points[24][0]) / 2;
    values[1] = ((points[23][1] + points[24][1]) / 2) * _aspect;
    values[2] = metres / picture;
    for (let p = 0; p < POINTS; p++) {
      const o = 3 + (p * 4);
      values[o] = world[p][0];
      values[o + 1] = world[p][1];
      values[o + 2] = world[p][2];
      values[o + 3] = points[p][2];
    }
    window.powatchMocapStore?.push(Date.now(), values);
  }

  /** Where a body is: between its hips, or its shoulders when the hips are out of frame. */
  function centre(points) {
    const [a, b] = points[23][2] >= MIN_VISIBILITY && points[24][2] >= MIN_VISIBILITY ? [23, 24] : [11, 12];
    return [(points[a][0] + points[b][0]) / 2, ((points[a][1] + points[b][1]) / 2) * _aspect];
  }

  // #16: Lightweight EMA smoothing on 33 pose keypoints so Neck°/Trunk°/slouch never jitter near 18°.
  const SMOOTH_ALPHA = 0.35;

  function smoothArr(prev, curr) {
    if (!prev || prev.length !== curr.length) return curr;
    return curr.map((pt, i) => [
      prev[i][0] + (SMOOTH_ALPHA * (pt[0] - prev[i][0])),
      prev[i][1] + (SMOOTH_ALPHA * (pt[1] - prev[i][1])),
      pt[2],
    ]);
  }

  function follow(bodies) {
    const free = [..._slots];
    _slots = bodies.map((body) => {
      const [cx, cy] = centre(body.points);
      let best = -1, bestDistance = FOLLOW_DISTANCE;
      free.forEach((s, i) => {
        const d = Math.hypot(s.cx - cx, s.cy - cy);
        if (d < bestDistance) { best = i; bestDistance = d; }
      });
      const known = best >= 0 ? free.splice(best, 1)[0] : null;
      const smoothed = known
        ? { points: smoothArr(known.body.points, body.points), world: smoothArr(known.body.world, body.world) }
        : body;
      return { slot: known?.slot ?? _nextSlot++, cx, cy, body: smoothed };
    });
  }

  /** Every slot to .NET: per point x, y (frame-width units), visibility, world x, y, z. */
  async function send() {
    const now = performance.now();
    if (now - _lastSent < SEND_EVERY_MS) return;
    _lastSent = now;
    const slots = new Float64Array(_slots.length);
    const values = new Float64Array(_slots.length * POINTS * VALUES);
    let at = 0;
    _slots.forEach((s, i) => {
      slots[i] = s.slot;
      for (let p = 0; p < POINTS; p++) {
        const point = s.body.points[p] ?? [0, 0, 0];
        const world = s.body.world[p] ?? [0, 0, 0];
        values[at++] = point[0];
        values[at++] = point[1] * _aspect;
        values[at++] = point[2];
        values[at++] = world[0];
        values[at++] = world[1];
        values[at++] = world[2];
      }
    });
    try {
      (await dotnetExports()).PoWatch.Client.Services.SensingSession.OnBodyLandmarks(slots, values, now / 1000);
    } catch (err) {
      console.warn('Body landmarks were not handed over:', err);
    }
  }

  function tick() {
    if (!_video || !_worker || _busy) return;
    if (!window.powatchFrame.hasFrame(_video)) return;
    _busy = true;
    window.powatchFrame.bitmap(_video, _capture ? CAPTURE_FRAME_WIDTH : CAPTURE_WIDTH)
      .then((bitmap) => {
        // Stopped while the frame was taken: nothing will close it but us.
        if (!_worker) { bitmap.close(); _busy = false; return; }
        _worker.postMessage({ bitmap, at: Math.round(performance.now()), task: 'body', model: _capture ? 'full' : 'lite' }, [bitmap]);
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
      const bodies = event.data?.bodies;
      if (!bodies) return;
      // Said once per session: a model that cannot load fails every frame.
      if (event.data.error && !_warned) { _warned = true; console.warn('Body landmarks failed:', event.data.error); }
      if (event.data.aspect) _aspect = event.data.aspect;
      capture(bodies);
      draw(bodies);
      follow(bodies);
      send();
    };
    _worker.onerror = () => { _busy = false; };
    _captureState = _capture ? 'nobody' : '';
    _timer = setInterval(tick, _capture ? CAPTURE_EVERY_MS : EVERY_MS);
    tick();
  }

  function stop() {
    if (_timer) { clearInterval(_timer); _timer = null; }
    if (_worker) { _worker.terminate(); _worker = null; }
    _busy = false;
    _warned = false;
    _video = null;
    _captureState = '';
    window.powatchMocapStore?.flush();
    _slots = [];
    if (_canvas) {
      _canvas.getContext('2d')?.clearRect(0, 0, _canvas.width, _canvas.height);
      _canvas.style.visibility = 'hidden';
    }
  }

  function setVisible(visible) {
    _visible = Boolean(visible);
    if (!_visible && _canvas) {
      _canvas.style.visibility = 'hidden';
    }
  }

  /**
   * Turns full-body capture on or off. While a session runs the worker is started again, since the
   * model differs; otherwise it applies to the next start.
   */
  function setCapture(on) {
    const next = Boolean(on);
    if (next === _capture) return;
    _capture = next;
    if (_video) start(_video);
  }

  window.powatchBodies = { start, stop, setVisible, setCapture };
})();
