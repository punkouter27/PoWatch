// Live camera effects drawn by one WebGL2 canvas laid over the camera <video class="term-feed">:
//   fluid    glowing smoke (stable-fluid simulation) stirred by the motion seen in the frames
//   ghost    hides the video behind a particle-smoke silhouette of people (camera-seg-worker.js)
//   glass    refracting lenses over the detector's boxes
//   curtain  a Verlet cloth that drapes over the picture; grab and tug it
// The canvas copies the docked video's box and clip each frame. ghost and curtain are privacy covers: a
// plain opaque <div> under the canvas hides the video before anything is drawn, whatever the GPU is doing
// (a canvas that lost its context paints nothing, not even its CSS background).
// Under load (object-detector latency, slow frames) resolution and step rate drop and the decorative
// effects pause; the covers stay. Everything stays on the device.
(function () {
  'use strict';

  const SCRIPT_URL = document.currentScript?.src || new URL('js/fx/camera-fx.js', document.baseURI).href;
  const COVER_COLOR = '#05070a';
  const COVER_RGB = [5 / 255, 7 / 255, 10 / 255];
  const PAUSE_BELOW = 0.2; // quality under which fluid and glass stop
  const MAX_LENSES = 24;
  const LENS_STALE_MS = 8000;

  const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)');

  let modes = { fluid: false, ghost: false, glass: false, curtain: false };
  let canvas = null;
  let cover = null;
  let gl = null;
  let lost = false;
  let floatTargets = false;
  let raf = 0;
  let video = null;
  let videoObserver = null;
  let videoTex = null;
  let videoTime = -1;
  let effects = {};
  let emptyVao = null;
  let programs = new Map();
  let placedKey = '';
  let dirty = true;
  let lastRender = 0;
  let lastTick = 0;

  // ── GPU budget ────────────────────────────────────────────────────────────
  let quality = 1;
  let latencyBaseline = 0;
  let latencyAverage = 0;
  const latencySamples = [];
  let frameAverage = 16.7;
  let lastBudgetCheck = 0;

  function median(values) {
    const sorted = [...values].sort((a, b) => a - b);
    return sorted[sorted.length >> 1];
  }

  function latency(ms) {
    ms = Number(ms);
    if (!Number.isFinite(ms) || ms <= 0) return;
    latencyAverage = latencyAverage ? latencyAverage * 0.6 + ms * 0.4 : ms;
    latencySamples.push(ms);
    if (latencySamples.length > 8) latencySamples.shift();
    if (latencySamples.length >= 3) {
      const now = median(latencySamples);
      // The first samples set the baseline; a warm-up spike in them is forgotten as faster ones arrive.
      latencyBaseline = latencyBaseline ? Math.min(latencyBaseline, now) : now;
    }
  }

  function budget(now) {
    if (now - lastBudgetCheck < 1000) return;
    lastBudgetCheck = now;
    const slowDetector = latencyBaseline > 0 && latencyAverage > Math.max(latencyBaseline * 1.5, latencyBaseline + 40);
    const calmDetector = !latencyBaseline || latencyAverage < latencyBaseline * 1.25 + 20;
    if (slowDetector || frameAverage > 24) quality = Math.max(0, quality - 0.2);
    else if (calmDetector && frameAverage < 20) quality = Math.min(1, quality + 0.05);
  }

  // ── WebGL helpers ─────────────────────────────────────────────────────────
  const QUAD_VS = `#version 300 es
  out vec2 vUv;
  void main() {
    vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
    vUv = p;
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
  }`;

  const HEAD = `#version 300 es
  precision highp float;
  precision highp sampler2D;
  in vec2 vUv;
  out vec4 o;
  `;

  const NOISE = `
  float hash(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
  float noise(vec2 p) {
    vec2 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash(i), hash(i + vec2(1, 0)), f.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), f.x), f.y);
  }
  float fbm(vec2 p) { return 0.55 * noise(p) + 0.3 * noise(p * 2.1 + 7.3) + 0.15 * noise(p * 4.3 + 3.1); }
  vec2 curl(vec2 p) {
    float e = 0.1;
    float dy = noise(p + vec2(0, e)) - noise(p - vec2(0, e));
    float dx = noise(p + vec2(e, 0)) - noise(p - vec2(e, 0));
    return vec2(dy, -dx) / (2.0 * e);
  }`;

  function compile(type, source) {
    const shader = gl.createShader(type);
    gl.shaderSource(shader, source);
    gl.compileShader(shader);
    if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS) && !gl.isContextLost()) {
      throw new Error(`camera-fx shader: ${gl.getShaderInfoLog(shader)}`);
    }
    return shader;
  }

  /** A linked program (cached by name) with a uniform lookup: u('uName'). */
  function program(name, fs, vs = QUAD_VS) {
    let found = programs.get(name);
    if (found) return found;
    const p = gl.createProgram();
    const a = compile(gl.VERTEX_SHADER, vs), b = compile(gl.FRAGMENT_SHADER, fs);
    gl.attachShader(p, a);
    gl.attachShader(p, b);
    gl.linkProgram(p);
    gl.deleteShader(a);
    gl.deleteShader(b);
    if (!gl.getProgramParameter(p, gl.LINK_STATUS) && !gl.isContextLost()) {
      throw new Error(`camera-fx link ${name}: ${gl.getProgramInfoLog(p)}`);
    }
    const locations = new Map();
    const u = (n) => {
      if (!locations.has(n)) locations.set(n, gl.getUniformLocation(p, n));
      return locations.get(n);
    };
    found = { p, u };
    programs.set(name, found);
    return found;
  }

  function texture(w, h, internal, format, type) {
    const tex = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    if (w) gl.texImage2D(gl.TEXTURE_2D, 0, internal, w, h, 0, format, type, null);
    return tex;
  }

  const FORMATS = {
    rgba8: () => [gl.RGBA8, gl.RGBA, gl.UNSIGNED_BYTE],
    r16f: () => [gl.R16F, gl.RED, gl.HALF_FLOAT],
    rg16f: () => [gl.RG16F, gl.RG, gl.HALF_FLOAT],
    rgba16f: () => [gl.RGBA16F, gl.RGBA, gl.HALF_FLOAT],
  };

  function target(w, h, format) {
    const tex = texture(w, h, ...FORMATS[format]());
    const fbo = gl.createFramebuffer();
    gl.bindFramebuffer(gl.FRAMEBUFFER, fbo);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex, 0);
    gl.clearColor(0, 0, 0, 0);
    gl.clear(gl.COLOR_BUFFER_BIT);
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    return { tex, fbo, w, h };
  }

  function ping(w, h, format) {
    return {
      read: target(w, h, format),
      write: target(w, h, format),
      swap() { const t = this.read; this.read = this.write; this.write = t; },
    };
  }

  function free(...items) {
    for (const item of items) {
      if (!item) continue;
      if (item.read) free(item.read, item.write);
      else { gl.deleteTexture(item.tex); gl.deleteFramebuffer(item.fbo); }
    }
  }

  function bindTextures(prog, textures) {
    let unit = 0;
    for (const [name, tex] of Object.entries(textures)) {
      gl.activeTexture(gl.TEXTURE0 + unit);
      gl.bindTexture(gl.TEXTURE_2D, tex);
      gl.uniform1i(prog.u(name), unit++);
    }
  }

  /** Draws a full-screen triangle into `out` (null = the screen). */
  function pass(prog, out, textures = {}, set) {
    gl.useProgram(prog.p);
    bindTextures(prog, textures);
    set?.(prog.u);
    gl.bindFramebuffer(gl.FRAMEBUFFER, out ? out.fbo : null);
    gl.viewport(0, 0, out ? out.w : canvas.width, out ? out.h : canvas.height);
    gl.bindVertexArray(emptyVao);
    gl.drawArrays(gl.TRIANGLES, 0, 3);
  }

  function uploadVideo() {
    if (!videoTex) videoTex = { tex: texture(0, 0), ready: false };
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, videoTex.tex);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 4);
    try {
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, video);
      videoTex.ready = true;
    } catch { videoTex.ready = false; }
  }

  // Four taps, so a large camera frame does not alias on the way down to a small grid.
  const DOWNSAMPLE = `uniform sampler2D uVideo; uniform vec2 uTexel;
    void main() {
      vec3 c = vec3(0);
      for (int i = 0; i < 4; i++) c += texture(uVideo, vUv + (vec2(i & 1, i >> 1) - 0.5) * uTexel * 0.5).rgb;
      c *= 0.25;
      o = vec4(c, dot(c, vec3(0.299, 0.587, 0.114)));
    }`;

  // ── fluid ─────────────────────────────────────────────────────────────────
  // Textures are in the video's space (row 0 = top of the picture). Velocity is in sim texels/second.
  const FLUID_SHADERS = {
    luma: DOWNSAMPLE,
    // Lucas-Kanade-style optical flow from two frames: it pushes the velocity field and marks where to inject dye.
    force: `uniform sampler2D uVel, uCur, uPrev; uniform vec2 uTexel;
      void main() {
        vec2 tx = vec2(uTexel.x, 0), ty = vec2(0, uTexel.y);
        float it = 0.0; vec2 g = vec2(0);
        for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
          vec2 p = vUv + vec2(x, y) * uTexel * 1.5;
          it += texture(uCur, p).a - texture(uPrev, p).a;
          g += 0.25 * vec2(texture(uCur, p + tx).a - texture(uCur, p - tx).a + texture(uPrev, p + tx).a - texture(uPrev, p - tx).a,
                           texture(uCur, p + ty).a - texture(uCur, p - ty).a + texture(uPrev, p + ty).a - texture(uPrev, p - ty).a);
        }
        it /= 9.0; g /= 9.0;
        float moved = abs(texture(uCur, vUv).a - texture(uPrev, vUv).a);
        float gate = smoothstep(0.025, 0.11, max(moved, abs(it) * 1.5));
        vec2 flow = -it * g / (dot(g, g) + 0.0015);
        float len = length(flow);
        if (len > 5.0) flow *= 5.0 / len;
        vec2 v = texture(uVel, vUv).xy;
        o = vec4(mix(v, flow * 30.0, gate * 0.55), gate, 1);
      }`,
    curl: `uniform sampler2D uVel; uniform vec2 uTexel;
      void main() {
        float l = texture(uVel, vUv - vec2(uTexel.x, 0)).y, r = texture(uVel, vUv + vec2(uTexel.x, 0)).y;
        float b = texture(uVel, vUv - vec2(0, uTexel.y)).x, t = texture(uVel, vUv + vec2(0, uTexel.y)).x;
        o = vec4(0.5 * (r - l - t + b), 0, 0, 1);
      }`,
    vorticity: `uniform sampler2D uVel, uCurl; uniform vec2 uTexel; uniform float uDt;
      void main() {
        float l = texture(uCurl, vUv - vec2(uTexel.x, 0)).x, r = texture(uCurl, vUv + vec2(uTexel.x, 0)).x;
        float b = texture(uCurl, vUv - vec2(0, uTexel.y)).x, t = texture(uCurl, vUv + vec2(0, uTexel.y)).x;
        float c = texture(uCurl, vUv).x;
        vec2 f = 0.5 * vec2(abs(t) - abs(b), abs(l) - abs(r));
        f = f / (length(f) + 1e-4) * c * 18.0;
        o = vec4(clamp(texture(uVel, vUv).xy + f * uDt, -300.0, 300.0), 0, 1);
      }`,
    divergence: `uniform sampler2D uVel; uniform vec2 uTexel;
      void main() {
        float l = texture(uVel, vUv - vec2(uTexel.x, 0)).x, r = texture(uVel, vUv + vec2(uTexel.x, 0)).x;
        float b = texture(uVel, vUv - vec2(0, uTexel.y)).y, t = texture(uVel, vUv + vec2(0, uTexel.y)).y;
        o = vec4(0.5 * (r - l + t - b), 0, 0, 1);
      }`,
    pressure: `uniform sampler2D uPrs, uDiv; uniform vec2 uTexel;
      void main() {
        float l = texture(uPrs, vUv - vec2(uTexel.x, 0)).x, r = texture(uPrs, vUv + vec2(uTexel.x, 0)).x;
        float b = texture(uPrs, vUv - vec2(0, uTexel.y)).x, t = texture(uPrs, vUv + vec2(0, uTexel.y)).x;
        o = vec4((l + r + b + t - texture(uDiv, vUv).x) * 0.25, 0, 0, 1);
      }`,
    gradient: `uniform sampler2D uPrs, uVel; uniform vec2 uTexel;
      void main() {
        float l = texture(uPrs, vUv - vec2(uTexel.x, 0)).x, r = texture(uPrs, vUv + vec2(uTexel.x, 0)).x;
        float b = texture(uPrs, vUv - vec2(0, uTexel.y)).x, t = texture(uPrs, vUv + vec2(0, uTexel.y)).x;
        o = vec4(texture(uVel, vUv).xy - 0.5 * vec2(r - l, t - b), 0, 1);
      }`,
    advect: `uniform sampler2D uVel; uniform vec2 uTexel; uniform float uDt, uKeep;
      void main() {
        o = texture(uVel, vUv - texture(uVel, vUv).xy * uTexel * uDt) * uKeep;
      }`,
    dye: `uniform sampler2D uVel, uSrc, uForce; uniform vec2 uTexel; uniform float uDt, uKeep, uTime;
      void main() {
        vec2 v = texture(uVel, vUv).xy;
        vec3 c = max(texture(uSrc, vUv - v * uTexel * uDt).rgb * uKeep - 0.002, 0.0);
        float gate = texture(uForce, vUv).z;
        float a = atan(v.y, v.x + 1e-5) + uTime * 0.4;
        vec3 ink = mix(vec3(0.18, 0.42, 1.0), vec3(0.3, 0.95, 1.0), 0.5 + 0.5 * sin(a));
        ink = mix(ink, vec3(0.72, 0.3, 1.0), smoothstep(0.2, 1.0, sin(a + 2.1)));
        o = vec4(min(c + ink * gate * uDt * 2.8, vec3(1.6)), 1);
      }`,
  };

  // No camera pixels here: only the dye, added over whatever is underneath.
  const FLUID_SHOW = `${HEAD}
    uniform sampler2D uDye; uniform vec2 uCover, uTexel;
    float dens(vec2 p) { return dot(texture(uDye, p).rgb, vec3(0.333)); }
    void main() {
      vec2 uv = (vec2(vUv.x, 1.0 - vUv.y) - 0.5) * uCover + 0.5;
      vec3 c = texture(uDye, uv).rgb;
      vec3 glow = vec3(0);
      for (int i = 0; i < 8; i++) {
        float a = float(i) * 0.785398;
        glow += texture(uDye, uv + vec2(cos(a), sin(a)) * uTexel * 5.0).rgb;
      }
      glow /= 8.0;
      // Volume: light from the upper left through the smoke, shaded by its own density.
      vec2 toLight = vec2(-0.7, -0.7) * uTexel * 3.0;
      float d = dens(uv);
      float shadow = dens(uv + toLight) + dens(uv + toLight * 2.0) + dens(uv + toLight * 3.0);
      vec3 n = normalize(vec3(dens(uv - vec2(uTexel.x * 2.0, 0)) - dens(uv + vec2(uTexel.x * 2.0, 0)),
                              dens(uv - vec2(0, uTexel.y * 2.0)) - dens(uv + vec2(0, uTexel.y * 2.0)), 0.25));
      float lit = max(dot(n, normalize(vec3(-0.6, -0.6, 0.5))), 0.0);
      vec3 col = c * (0.55 + 0.75 * lit) * exp(-shadow * 0.18) + glow * 0.55 + c * c * 0.25;
      col = 1.0 - exp(-col * 1.35);
      // Premultiplied with a low alpha: mostly additive over the video, a little body where it is dense.
      float m = max(col.r, max(col.g, col.b));
      o = vec4(col, clamp(m * 0.3 + d * 0.15, 0.0, 0.55));
    }`;

  function createFluid() {
    let size = null;
    let t = null;
    let frames = 0;
    let lastStep = 0;
    let primed = false;

    function allocate(w, h) {
      if (t) free(...Object.values(t));
      t = {
        vel: ping(w, h, 'rg16f'),
        force: target(w, h, 'rgba16f'),
        dye: ping(w * 2, h * 2, 'rgba16f'),
        prs: ping(w, h, 'r16f'),
        div: target(w, h, 'r16f'),
        curl: target(w, h, 'r16f'),
        luma: ping(w, h, 'rgba8'),
      };
      size = { w, h };
      primed = false;
    }

    const P = (name) => program(`fluid-${name}`, HEAD + FLUID_SHADERS[name]);

    return {
      step(f) {
        if (!floatTargets || !f.newFrame || !videoTex?.ready) return;
        const w = f.quality > 0.6 ? 128 : 96;
        const h = Math.max(32, Math.round(w * f.vh / f.vw));
        if (!size || size.w !== w || size.h !== h) allocate(w, h);
        // Low quality: every other camera frame.
        if (f.quality < 0.5 && (++frames & 1)) return;
        const dt = Math.min(0.1, Math.max(0.008, (f.now - lastStep) / 1000));
        lastStep = f.now;
        const set = (u) => { gl.uniform2f(u('uTexel'), 1 / w, 1 / h); gl.uniform1f(u('uDt'), dt); };
        gl.disable(gl.BLEND);

        t.luma.swap();
        pass(P('luma'), t.luma.read, { uVideo: videoTex.tex }, set);
        if (!primed) { primed = true; return; }

        pass(P('force'), t.force, { uVel: t.vel.read.tex, uCur: t.luma.read.tex, uPrev: t.luma.write.tex }, set);
        pass(P('curl'), t.curl, { uVel: t.force.tex }, set);
        pass(P('vorticity'), t.vel.write, { uVel: t.force.tex, uCurl: t.curl.tex }, set);
        t.vel.swap();
        pass(P('divergence'), t.div, { uVel: t.vel.read.tex }, set);
        const iterations = Math.round(6 + 14 * f.quality);
        for (let i = 0; i < iterations; i++) {
          pass(P('pressure'), t.prs.write, { uPrs: t.prs.read.tex, uDiv: t.div.tex }, set);
          t.prs.swap();
        }
        pass(P('gradient'), t.vel.write, { uPrs: t.prs.read.tex, uVel: t.vel.read.tex }, set);
        t.vel.swap();
        pass(P('advect'), t.vel.write, { uVel: t.vel.read.tex }, (u) => {
          set(u);
          gl.uniform1f(u('uKeep'), Math.exp(-dt * 1.1));
        });
        t.vel.swap();
        pass(P('dye'), t.dye.write, { uVel: t.vel.read.tex, uSrc: t.dye.read.tex, uForce: t.force.tex }, (u) => {
          set(u);
          gl.uniform1f(u('uKeep'), Math.exp(-dt * 0.9));
          gl.uniform1f(u('uTime'), f.time % 3600);
        });
        t.dye.swap();
      },
      draw(f) {
        if (!t) return;
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
        pass(program('fluid-show', FLUID_SHOW), null, { uDye: t.dye.read.tex }, (u) => {
          gl.uniform2f(u('uCover'), ...f.cover);
          gl.uniform2f(u('uTexel'), 1 / size.w, 1 / size.h);
        });
      },
      dispose() { if (t) free(...Object.values(t)); t = null; size = null; },
    };
  }

  // ── ghost ─────────────────────────────────────────────────────────────────
  const GHOST_SHADERS = {
    cur: DOWNSAMPLE,
    // Fallback without the model: a slowly learnt background, and motion, mark where someone is.
    background: `uniform sampler2D uCur, uBg, uMask; uniform float uRate;
      void main() {
        float here = texture(uMask, vUv).r;
        o = vec4(mix(texture(uBg, vUv).rgb, texture(uCur, vUv).rgb, uRate * (1.0 - 0.85 * here)), 1);
      }`,
    difference: `uniform sampler2D uCur, uBg, uPrev, uLast; uniform vec2 uTexel;
      void main() {
        float d = 0.0, m = 0.0;
        for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
          vec2 p = vUv + vec2(x, y) * uTexel * 1.5;
          d += length(texture(uCur, p).rgb - texture(uBg, p).rgb);
          m += length(texture(uCur, p).rgb - texture(uPrev, p).rgb);
        }
        float here = max(smoothstep(0.09, 0.26, d / 9.0), smoothstep(0.05, 0.18, m / 9.0));
        o = vec4(vec3(max(here, texture(uLast, vUv).r * 0.86)), 1);
      }`,
    smooth: `uniform sampler2D uSrc, uLast;
      void main() { o = vec4(vec3(mix(texture(uLast, vUv).r, texture(uSrc, vUv).r, 0.55)), 1); }`,
    // Smoke: the last picture, carried upwards and faded, fed by the silhouette.
    trail: `${NOISE}
      uniform sampler2D uLast, uMask; uniform float uTime, uMotion, uKeep;
      void main() {
        vec2 flow = curl(vUv * vec2(7.0, 5.0) + vec2(0, uTime * 0.35)) * uMotion;
        vec3 past = max(texture(uLast, vUv + flow * 0.0035 + vec2(0, 0.004 * uMotion)).rgb * uKeep - 0.006, 0.0);
        float m = texture(uMask, vUv + flow * 0.014).r;
        float n = fbm(vUv * vec2(9.0, 6.0) + flow * 0.6 + vec2(0, uTime * 0.6));
        vec3 tint = mix(vec3(0.16, 0.3, 0.85), vec3(0.45, 0.82, 1.0), smoothstep(0.35, 0.75, n));
        o = vec4(past + tint * smoothstep(0.25, 0.8, m) * (0.07 + 0.7 * n * n * n) * (1.0 - uKeep), 1);
      }`,
    scene: `${NOISE}
      uniform sampler2D uTrail, uMask; uniform float uTime; uniform vec2 uTexel;
      void main() {
        float n = fbm(vUv * vec2(3.0, 2.0) + vec2(uTime * 0.03, uTime * 0.05));
        vec3 bg = vec3(0.02, 0.027, 0.045) + vec3(0.02, 0.028, 0.06) * n * (1.0 - 0.5 * vUv.y);
        float m = texture(uMask, vUv).r;
        float edge = abs(texture(uMask, vUv + vec2(uTexel.x, 0)).r - texture(uMask, vUv - vec2(uTexel.x, 0)).r)
                   + abs(texture(uMask, vUv + vec2(0, uTexel.y)).r - texture(uMask, vUv - vec2(0, uTexel.y)).r);
        o = vec4(bg + texture(uTrail, vUv).rgb + vec3(0.04, 0.07, 0.16) * smoothstep(0.3, 0.8, m)
                 + vec3(0.25, 0.5, 0.9) * edge * 0.3, 1);
      }`,
    show: `uniform sampler2D uScene; uniform vec2 uCover;
      void main() { o = vec4(texture(uScene, (vec2(vUv.x, 1.0 - vUv.y) - 0.5) * uCover + 0.5).rgb, 1); }`,
  };

  // Stateless particles: each is born at a random point inside the silhouette, drifts up and fades.
  const PARTICLE_VS = `#version 300 es
    precision highp float;
    uniform sampler2D uMask; uniform float uTime, uMotion, uSize;
    out float vAlpha; out vec3 vColor;
    ${NOISE}
    void main() {
      float id = float(gl_VertexID);
      float seed = hash(vec2(id, 1.7));
      float life = mix(1.0, 2.6, hash(vec2(id, 9.2)));
      float t = uTime * uMotion / life + seed;
      float cycle = mod(floor(t), 997.0), age = uMotion > 0.0 ? fract(t) : 0.35;
      vec2 p = vec2(0); float m = 0.0;
      for (int i = 0; i < 4 && m < 0.55; i++) {
        p = vec2(hash(vec2(id * 0.37, cycle * 4.0 + float(i))), hash(vec2(id * 0.73 + 11.0, cycle * 4.0 + float(i) + 0.5)));
        m = texture(uMask, p).r;
      }
      if (m < 0.55) { gl_Position = vec4(2, 2, 0, 1); gl_PointSize = 0.0; vAlpha = 0.0; vColor = vec3(0); return; }
      p += curl(p * 8.0 + uTime * 0.25) * age * 0.028 * uMotion;
      p.y -= age * age * 0.09 * uMotion;
      gl_Position = vec4(p * 2.0 - 1.0, 0, 1);
      gl_PointSize = uSize * (0.5 + age * 1.6) * (0.6 + 0.8 * hash(vec2(id, 4.4)));
      vAlpha = smoothstep(0.0, 0.15, age) * (1.0 - age) * 0.3;
      vColor = mix(vec3(0.4, 0.62, 1.0), vec3(0.75, 0.95, 1.0), hash(vec2(id, 2.2)));
    }`;

  const PARTICLE_FS = `#version 300 es
    precision highp float;
    in float vAlpha; in vec3 vColor; out vec4 o;
    void main() {
      float r = length(gl_PointCoord - 0.5) * 2.0;
      o = vec4(vColor * vAlpha * smoothstep(1.0, 0.0, r), 1);
    }`;

  function createGhost() {
    let t = null;
    let size = null;
    let worker = null;
    let inFlight = 0;
    let lastSend = 0;
    let maskTex = null;
    let maskAt = -1e9;
    let pendingMask = null;
    let learned = 0;

    const failWorker = () => { worker?.terminate(); worker = null; inFlight = 0; };
    try {
      worker = new Worker(new URL('camera-seg-worker.js', SCRIPT_URL), { type: 'module' });
      worker.onerror = failWorker;
      worker.onmessage = ({ data }) => {
        inFlight = 0;
        if (data.fatal) { failWorker(); return; }
        if (data.mask) { pendingMask = data; maskAt = performance.now(); }
      };
    } catch { worker = null; }

    function send(f) {
      const every = 66 + 200 * (1 - f.quality);
      // One frame at a time; the first answer can take a while (model download).
      if (!worker || f.now - lastSend < every || (inFlight && f.now - inFlight < 30000)) return;
      lastSend = f.now;
      inFlight = f.now;
      const width = 256, height = Math.max(64, Math.round(256 * f.vh / f.vw));
      const to = worker;
      createImageBitmap(video, { resizeWidth: width, resizeHeight: height, resizeQuality: 'low' })
        .then((bitmap) => {
          if (worker !== to) { bitmap.close(); return; }
          to.postMessage({ bitmap, at: Math.round(performance.now()) }, [bitmap]);
        })
        .catch(() => { inFlight = 0; });
    }

    function allocate(w, h) {
      if (t) free(...Object.values(t));
      const lw = 128, lh = Math.max(32, Math.round(128 * h / w));
      t = {
        cur: ping(lw, lh, 'rgba8'),
        bg: ping(lw, lh, floatTargets ? 'rgba16f' : 'rgba8'),
        difference: ping(lw, lh, 'rgba8'),
        mask: ping(256, Math.round(256 * h / w), 'rgba8'),
        trail: ping(w, h, 'rgba8'),
        scene: target(w, h, 'rgba8'),
      };
      size = { w, h, lw, lh };
      learned = 0;
    }

    const P = (name) => program(`ghost-${name}`, HEAD + GHOST_SHADERS[name]);
    const usingModel = () => !!maskTex && performance.now() - maskAt < 4000;

    function updateMask(f) {
      send(f);
      if (pendingMask) {
        const { mask, width, height } = pendingMask;
        pendingMask = null;
        maskTex ??= texture(0, 0);
        gl.activeTexture(gl.TEXTURE0);
        gl.bindTexture(gl.TEXTURE_2D, maskTex);
        gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.R8, width, height, 0, gl.RED, gl.UNSIGNED_BYTE, mask);
      }
      const lowTexel = (u) => gl.uniform2f(u('uTexel'), 1 / size.lw, 1 / size.lh);
      t.cur.swap();
      pass(P('cur'), t.cur.read, { uVideo: videoTex.tex }, lowTexel);
      let source;
      if (usingModel()) {
        source = maskTex;
        learned = 0; // relearn the background if the model stops answering
      } else {
        const rate = learned++ < 2 ? 1 : floatTargets ? 0.02 : 0.08;
        pass(P('background'), t.bg.write, { uCur: t.cur.read.tex, uBg: t.bg.read.tex, uMask: t.difference.read.tex },
          (u) => gl.uniform1f(u('uRate'), rate));
        t.bg.swap();
        if (learned > 3) {
          pass(P('difference'), t.difference.write,
            { uCur: t.cur.read.tex, uBg: t.bg.read.tex, uPrev: t.cur.write.tex, uLast: t.difference.read.tex }, lowTexel);
          t.difference.swap();
        }
        source = t.difference.read.tex;
      }
      pass(P('smooth'), t.mask.write, { uSrc: source, uLast: t.mask.read.tex });
      t.mask.swap();
    }

    return {
      get scene() { return t?.scene.tex ?? null; },
      step(f) {
        const w = f.quality > 0.5 ? 640 : 384;
        const h = Math.max(64, Math.round(w * f.vh / f.vw));
        if (!size || size.w !== w || size.h !== h) allocate(w, h);
        gl.disable(gl.BLEND);
        const motion = f.reduced ? 0 : 1;
        const time = f.reduced ? 1 : f.time % 3600;

        if (f.newFrame && videoTex?.ready) updateMask(f);

        pass(P('trail'), t.trail.write, { uLast: t.trail.read.tex, uMask: t.mask.read.tex }, (u) => {
          gl.uniform1f(u('uTime'), time);
          gl.uniform1f(u('uMotion'), motion);
          gl.uniform1f(u('uKeep'), f.reduced ? 0.6 : 0.86);
        });
        t.trail.swap();
        pass(P('scene'), t.scene, { uTrail: t.trail.read.tex, uMask: t.mask.read.tex }, (u) => {
          gl.uniform1f(u('uTime'), time);
          gl.uniform2f(u('uTexel'), 2 / 256, 2 / 256);
        });
        // Particles go on top of the finished picture, so they stay grains rather than piling into the trail.
        const particles = program('ghost-particles', PARTICLE_FS, PARTICLE_VS);
        gl.useProgram(particles.p);
        bindTextures(particles, { uMask: t.mask.read.tex });
        gl.uniform1f(particles.u('uTime'), time);
        gl.uniform1f(particles.u('uMotion'), motion);
        gl.uniform1f(particles.u('uSize'), size.w / 110);
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.ONE, gl.ONE);
        gl.bindFramebuffer(gl.FRAMEBUFFER, t.scene.fbo);
        gl.viewport(0, 0, size.w, size.h);
        gl.bindVertexArray(emptyVao);
        gl.drawArrays(gl.POINTS, 0, Math.round(3000 + 11000 * f.quality));
        gl.disable(gl.BLEND);
      },
      draw(f) {
        if (!t) return;
        gl.disable(gl.BLEND);
        pass(P('show'), null, { uScene: t.scene.tex }, (u) => gl.uniform2f(u('uCover'), ...f.cover));
      },
      dispose() {
        failWorker();
        if (t) free(...Object.values(t));
        if (maskTex) gl.deleteTexture(maskTex);
        t = null;
        maskTex = null;
        size = null;
      },
    };
  }

  // ── glass ─────────────────────────────────────────────────────────────────
  let lenses = [];
  let boxesAt = 0;

  function boxes(numbers) {
    const list = [];
    for (let i = 0; numbers && i + 4 < numbers.length && list.length < MAX_LENSES; i += 5) {
      const [x0, y0, x1, y1] = [0, 1, 2, 3].map((k) => Math.min(1, Math.max(0, Number(numbers[i + k]) || 0)));
      if (x1 - x0 < 0.005 || y1 - y0 < 0.005) continue;
      list.push({ rect: [x0, y0, x1, y1], person: Number(numbers[i + 4]) === 1 });
    }
    boxesAt = performance.now();
    const unmatched = new Set(lenses);
    const centre = (r) => [(r[0] + r[2]) / 2, (r[1] + r[3]) / 2];
    for (const box of list) {
      const [cx, cy] = centre(box.rect);
      let best = null, bestDistance = 0.25;
      for (const lens of unmatched) {
        if (lens.person !== box.person) continue;
        const [lx, ly] = centre(lens.target);
        const distance = Math.hypot(lx - cx, ly - cy);
        if (distance < bestDistance) { best = lens; bestDistance = distance; }
      }
      if (best) {
        unmatched.delete(best);
        best.target = box.rect;
        best.gone = false;
      } else {
        lenses.push({ rect: [...box.rect], target: box.rect, person: box.person, fade: 0, gone: false });
      }
    }
    for (const lens of unmatched) lens.gone = true;
    lenses = lenses.slice(-MAX_LENSES * 2);
  }

  /** Eases every lens towards its latest box; true while something is still moving. */
  function moveLenses(now, dt) {
    const snap = reducedMotion.matches;
    const k = snap ? 1 : 1 - Math.exp(-dt / 0.2);
    let moving = false;
    for (const lens of lenses) {
      const gone = lens.gone || now - boxesAt > LENS_STALE_MS;
      const goal = gone ? 0 : 1;
      const fade = snap ? goal : lens.fade + (goal - lens.fade) * k;
      if (Math.abs(fade - lens.fade) > 0.002) moving = true;
      lens.fade = fade;
      for (let i = 0; i < 4; i++) {
        const d = (lens.target[i] - lens.rect[i]) * k;
        if (Math.abs(d) > 0.0003) moving = true;
        lens.rect[i] += d;
      }
    }
    lenses = lenses.filter((l) => !(l.gone && l.fade < 0.02));
    return moving;
  }

  const GLASS_VS = `#version 300 es
    uniform vec4 uRect; uniform vec2 uCanvas; uniform float uPad;
    out vec2 vPx;
    void main() {
      vec2 corner = vec2(gl_VertexID & 1, gl_VertexID >> 1);
      vPx = mix(uRect.xy - uPad, uRect.zw + uPad, corner);
      gl_Position = vec4(vPx.x / uCanvas.x * 2.0 - 1.0, 1.0 - vPx.y / uCanvas.y * 2.0, 0, 1);
    }`;

  const GLASS_FS = `#version 300 es
    precision highp float;
    uniform sampler2D uScene; uniform vec4 uRect; uniform vec2 uCanvas, uCover;
    uniform float uFade, uRadius, uScale, uChroma; uniform vec3 uTint;
    in vec2 vPx; out vec4 o;
    float box(vec2 q, vec2 halfSize, float r) {
      vec2 d = abs(q) - halfSize + r;
      return length(max(d, 0.0)) + min(max(d.x, d.y), 0.0) - r;
    }
    vec3 seen(vec2 px) { return texture(uScene, (px / uCanvas - 0.5) * uCover + 0.5).rgb; }
    void main() {
      vec2 c = (uRect.xy + uRect.zw) * 0.5, halfSize = (uRect.zw - uRect.xy) * 0.5, q = vPx - c;
      float r = min(uRadius, min(halfSize.x, halfSize.y));
      float d = box(q, halfSize, r);
      float cover = clamp(0.5 - d, 0.0, 1.0);
      if (cover <= 0.0) { o = vec4(0, 0, 0, 0.35 * exp(-max(d, 0.0) / (5.0 * uScale)) * uFade); return; }
      float bezel = max(4.0, min(30.0 * uScale, min(halfSize.x, halfSize.y) * 0.6));
      float depth = clamp(-d / bezel, 0.0, 1.0);
      // The outward normal, rounded over the whole bezel so the corners bend smoothly.
      float wide = max(r, min(bezel, min(halfSize.x, halfSize.y)));
      vec2 n = vec2(box(q + vec2(1, 0), halfSize, wide) - box(q - vec2(1, 0), halfSize, wide),
                    box(q + vec2(0, 1), halfSize, wide) - box(q - vec2(0, 1), halfSize, wide));
      n /= max(length(n), 1e-4);
      float slope = pow(1.0 - depth, 2.0);
      vec2 base = c + q * 0.93, bend = -n * slope * bezel * 1.25;
      vec3 col = vec3(seen(base + bend).r,
                      seen(base + bend * (1.0 + 0.18 * uChroma)).g,
                      seen(base + bend * (1.0 + 0.36 * uChroma)).b);
      vec2 light = normalize(vec2(-0.55, -0.83));
      float rim = smoothstep(2.6 * uScale, 0.0, -d);
      float spec = pow(max(dot(n, light), 0.0), 5.0) + 0.45 * pow(max(dot(n, -light), 0.0), 8.0);
      col = mix(col, uTint, 0.16 * slope) * (1.0 + 0.05 * depth);
      col += vec3(1.0) * spec * smoothstep(0.65, 0.0, depth) * 0.55;
      col += uTint * rim * (0.35 + 0.65 * abs(dot(n, light)));
      // A soft streak of reflected light across the upper part of the lens.
      vec2 uvl = q / halfSize;
      col += 0.07 * smoothstep(0.22, 0.0, abs(uvl.y + uvl.x * 0.35 + 0.55)) * depth;
      o = vec4(min(col, 1.0), 1.0) * cover * uFade;
    }`;

  function createGlass() {
    return {
      draw(f, scene) {
        if (!scene || !lenses.length) return;
        const prog = program('glass', GLASS_FS, GLASS_VS);
        gl.useProgram(prog.p);
        bindTextures(prog, { uScene: scene });
        gl.uniform2f(prog.u('uCanvas'), canvas.width, canvas.height);
        gl.uniform2f(prog.u('uCover'), ...f.cover);
        gl.uniform1f(prog.u('uScale'), f.scale);
        gl.uniform1f(prog.u('uRadius'), 22 * f.scale);
        gl.uniform1f(prog.u('uPad'), 14 * f.scale);
        gl.uniform1f(prog.u('uChroma'), f.quality > 0.4 ? 1 : 0);
        gl.bindFramebuffer(gl.FRAMEBUFFER, null);
        gl.viewport(0, 0, canvas.width, canvas.height);
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
        gl.bindVertexArray(emptyVao);
        // Video-normalised → canvas pixels under object-fit: cover.
        const px = (v, i) => ((v - 0.5) / f.cover[i] + 0.5) * (i ? canvas.height : canvas.width);
        for (const lens of lenses) {
          if (lens.fade < 0.02) continue;
          const [x0, y0, x1, y1] = lens.rect;
          gl.uniform4f(prog.u('uRect'), px(x0, 0), px(y0, 1), px(x1, 0), px(y1, 1));
          gl.uniform1f(prog.u('uFade'), lens.fade);
          gl.uniform3f(prog.u('uTint'), ...(lens.person ? [0.56, 0.86, 1.0] : [0.36, 0.61, 1.0]));
          gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
        }
      },
      dispose() { },
    };
  }

  // ── curtain ───────────────────────────────────────────────────────────────
  // Cloth space: y down, height 1, x in 0..aspect, z towards the viewer. The top row is pinned closer
  // together than the fabric's own width, so it hangs in folds.
  const BACKDROP_FS = `${HEAD}
    void main() {
      o = vec4(vec3(0.02, 0.027, 0.04) + vec3(0.02, 0.022, 0.05) * vUv.y, 1);
    }`;

  const ROD_FS = `${HEAD}
    uniform float uHeight;
    void main() {
      float y = (1.0 - vUv.y) * uHeight;
      float thick = max(5.0, uHeight * 0.022);
      if (y > thick) discard;
      float s = sin(y / thick * 3.14159);
      o = vec4(vec3(0.16, 0.13, 0.09) + vec3(0.62, 0.52, 0.32) * pow(max(s, 0.0), 3.0), 1);
    }`;

  const CLOTH_VS = `#version 300 es
    layout(location = 0) in vec3 aPos;
    layout(location = 1) in vec3 aNormal;
    layout(location = 2) in vec2 aUv;
    uniform float uAspect;
    out vec3 vNormal; out vec2 vUv; out float vDepth;
    void main() {
      float s = 2.0 / (2.0 - aPos.z);
      vec2 centre = vec2(uAspect * 0.5, 0.5);
      vec2 p = centre + (aPos.xy - centre) * s;
      gl_Position = vec4(p.x / uAspect * 2.0 - 1.0, 1.0 - p.y * 2.0, -aPos.z * 1.5, 1);
      vNormal = aNormal; vUv = aUv; vDepth = aPos.z;
    }`;

  const CLOTH_FS = `#version 300 es
    precision highp float;
    in vec3 vNormal; in vec2 vUv; in float vDepth; out vec4 o;
    ${NOISE}
    void main() {
      vec3 n = normalize(vNormal);
      if (n.z < 0.0) n = -n;
      vec3 key = normalize(vec3(-0.65, -0.45, 0.6)), fill = normalize(vec3(0.8, 0.1, 0.55));
      float weave = 0.93 + 0.07 * noise(vUv * vec2(420.0, 280.0)) + 0.05 * (noise(vUv * vec2(160.0, 3.0)) - 0.5);
      vec3 velvet = vec3(0.17, 0.16, 0.46);
      vec3 col = velvet * (0.2 + 1.05 * pow(max(dot(n, key), 0.0), 1.5)) + vec3(0.06, 0.14, 0.3) * max(dot(n, fill), 0.0);
      col += vec3(0.35, 0.5, 0.95) * pow(max(1.0 - n.z, 0.0), 2.0) * 0.55;
      col += vec3(0.5, 0.6, 1.0) * pow(max(dot(n, normalize(key + vec3(0, 0, 1))), 0.0), 18.0) * 0.18;
      col *= weave * clamp(0.85 + vDepth * 2.6, 0.45, 1.25);
      float hem = smoothstep(0.93, 0.937, vUv.y) - smoothstep(0.953, 0.96, vUv.y);
      col = mix(col, vec3(0.75, 0.62, 0.34) * (0.4 + 0.8 * max(dot(n, key), 0.0)), hem);
      o = vec4(col, 1);
    }`;

  function createCurtain() {
    let cloth = null;
    let grab = null; // { pointer, x, y, held: [[node, dx, dy, weight]] }
    let settle = 0;
    let clock = 0;
    let accumulator = 0;

    function build(aspect, cols, rows, drop) {
      const n = cols * rows;
      const pos = new Float32Array(n * 3), prev = new Float32Array(n * 3);
      const pinStep = aspect * 1.08 / (cols - 1);
      const restX = pinStep * 1.32, restY = 1.07 / (rows - 1);
      const pinX = (c) => -0.04 * aspect + c * pinStep;
      for (let r = 0; r < rows; r++) {
        for (let c = 0; c < cols; c++) {
          const i = (r * cols + c) * 3;
          pos[i] = pinX(c);
          // To drop into place it starts above the picture, already hanging.
          pos[i + 1] = -0.01 + r / (rows - 1) * 1.07 - (drop ? 1.1 : 0);
          pos[i + 2] = Math.sin(c / (cols - 1) * Math.PI * 17) * 0.045 * (1 + r / rows);
        }
      }
      prev.set(pos);
      const links = [], rest = [], stiff = [];
      const link = (a, b, length, k) => { links.push(a, b); rest.push(length); stiff.push(k); };
      for (let r = 0; r < rows; r++) {
        for (let c = 0; c < cols; c++) {
          const a = r * cols + c;
          if (c + 1 < cols && r > 0) link(a, a + 1, restX, 0.8);
          if (r + 1 < rows) link(a, a + cols, restY, 1);
          if (c + 1 < cols && r + 1 < rows) {
            link(a, a + cols + 1, Math.hypot(restX * 0.86, restY), 0.15);
            link(a + 1, a + cols, Math.hypot(restX * 0.86, restY), 0.15);
          }
          if (c + 2 < cols && r > 0) link(a, a + 2, restX * 1.8, 0.12);
          if (r + 2 < rows) link(a, a + cols * 2, restY * 2, 0.25);
        }
      }
      const index = [];
      for (let r = 0; r + 1 < rows; r++) {
        for (let c = 0; c + 1 < cols; c++) {
          const a = r * cols + c;
          index.push(a, a + cols, a + 1, a + 1, a + cols, a + cols + 1);
        }
      }
      const data = new Float32Array(n * 8);
      for (let r = 0; r < rows; r++) {
        for (let c = 0; c < cols; c++) {
          data[(r * cols + c) * 8 + 6] = c / (cols - 1);
          data[(r * cols + c) * 8 + 7] = r / (rows - 1);
        }
      }
      const vao = gl.createVertexArray();
      const vbo = gl.createBuffer(), ibo = gl.createBuffer();
      gl.bindVertexArray(vao);
      gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
      gl.bufferData(gl.ARRAY_BUFFER, data.byteLength, gl.DYNAMIC_DRAW);
      for (const [location, count, offset] of [[0, 3, 0], [1, 3, 12], [2, 2, 24]]) {
        gl.enableVertexAttribArray(location);
        gl.vertexAttribPointer(location, count, gl.FLOAT, false, 32, offset);
      }
      gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, ibo);
      gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, new Uint16Array(index), gl.STATIC_DRAW);
      gl.bindVertexArray(null);
      return {
        aspect, cols, rows, pos, prev, links: Int32Array.from(links), rest: Float32Array.from(rest),
        stiff: Float32Array.from(stiff), data, vao, vbo, ibo, count: index.length, pinX, lift: drop ? 1 : 0,
      };
    }

    function dropCloth() {
      if (!cloth) return;
      gl.deleteVertexArray(cloth.vao);
      gl.deleteBuffer(cloth.vbo);
      gl.deleteBuffer(cloth.ibo);
      cloth = null;
    }

    function hold() {
      if (!grab) return;
      const { pos, prev } = cloth;
      // The pointer is on screen; undo the perspective at the pulled depth.
      const z = 0.14, s = (2 - z) / 2, cx = cloth.aspect / 2;
      const x = cx + (grab.x - cx) * s, y = 0.5 + (grab.y - 0.5) * s;
      for (const [node, dx, dy, w] of grab.held) {
        const i = node * 3;
        pos[i] += (x + dx - pos[i]) * w;
        pos[i + 1] += (y + dy - pos[i + 1]) * w;
        pos[i + 2] += (z - pos[i + 2]) * w * 0.5;
        prev[i] = pos[i]; prev[i + 1] = pos[i + 1]; prev[i + 2] = pos[i + 2];
      }
    }

    function simulate(dt, breeze, iterations) {
      const { pos, prev, cols, rows, links, rest, stiff } = cloth;
      clock += dt;
      const g = 2.2 * dt * dt;
      for (let r = 1; r < rows; r++) {
        for (let c = 0; c < cols; c++) {
          const i = (r * cols + c) * 3;
          const x = pos[i], y = pos[i + 1], z = pos[i + 2];
          const wind = breeze
            ? (Math.sin(clock * 1.1 + x * 3.1 + y * 1.7) + 0.6 * Math.sin(clock * 2.3 - x * 5.3)) * 0.2 * (r / rows) * dt * dt
            : 0;
          pos[i] += (x - prev[i]) * 0.975 + wind * 0.2;
          pos[i + 1] += (y - prev[i + 1]) * 0.975 + g;
          pos[i + 2] += (z - prev[i + 2]) * 0.975 + wind;
          prev[i] = x; prev[i + 1] = y; prev[i + 2] = z;
        }
      }
      // The rail lowers the pinned row into place, slowing as it arrives.
      cloth.lift = Math.max(0, cloth.lift - dt / 1.1);
      const pinY = -0.01 - 1.1 * cloth.lift * cloth.lift;
      for (let c = 0; c < cols; c++) {
        pos[c * 3] = cloth.pinX(c);
        pos[c * 3 + 1] = pinY;
      }
      for (let k = 0; k < iterations; k++) {
        hold();
        for (let j = 0; j < rest.length; j++) {
          const a = links[j * 2], b = links[j * 2 + 1];
          // The pinned row does not move.
          const wa = a < cols ? 0 : 1, wb = b < cols ? 0 : 1;
          if (!(wa + wb)) continue;
          const i = a * 3, m = b * 3;
          const dx = pos[m] - pos[i], dy = pos[m + 1] - pos[i + 1], dz = pos[m + 2] - pos[i + 2];
          const len = Math.sqrt(dx * dx + dy * dy + dz * dz) || 1e-6;
          const f = (len - rest[j]) / len * stiff[j];
          const fa = f * wa / (wa + wb), fb = f * wb / (wa + wb);
          pos[i] += dx * fa; pos[i + 1] += dy * fa; pos[i + 2] += dz * fa;
          pos[m] -= dx * fb; pos[m + 1] -= dy * fb; pos[m + 2] -= dz * fb;
        }
      }
      for (let i = 2; i < pos.length; i += 3) pos[i] = Math.max(-0.16, Math.min(0.18, pos[i]));
    }

    function upload() {
      const { pos, data, cols, rows } = cloth;
      for (let r = 0; r < rows; r++) {
        for (let c = 0; c < cols; c++) {
          const l = (r * cols + Math.max(0, c - 1)) * 3, rt = (r * cols + Math.min(cols - 1, c + 1)) * 3;
          const u = (Math.max(0, r - 1) * cols + c) * 3, d = (Math.min(rows - 1, r + 1) * cols + c) * 3;
          const ax = pos[rt] - pos[l], ay = pos[rt + 1] - pos[l + 1], az = pos[rt + 2] - pos[l + 2];
          const bx = pos[d] - pos[u], by = pos[d + 1] - pos[u + 1], bz = pos[d + 2] - pos[u + 2];
          const nx = ay * bz - az * by, ny = az * bx - ax * bz, nz = ax * by - ay * bx;
          const len = Math.hypot(nx, ny, nz) || 1;
          const node = r * cols + c, o = node * 8, i = node * 3;
          data[o] = pos[i]; data[o + 1] = pos[i + 1]; data[o + 2] = pos[i + 2];
          data[o + 3] = nx / len; data[o + 4] = ny / len; data[o + 5] = nz / len;
        }
      }
      gl.bindVertexArray(null);
      gl.bindBuffer(gl.ARRAY_BUFFER, cloth.vbo);
      gl.bufferSubData(gl.ARRAY_BUFFER, 0, data);
    }

    const at = (e) => {
      const r = e.currentTarget.getBoundingClientRect();
      return [(e.clientX - r.left) / r.height, (e.clientY - r.top) / r.height];
    };

    function down(e) {
      if (!cloth || !e.isPrimary || e.button > 0) return;
      const [x, y] = at(e);
      const { pos, cols, rows, aspect } = cloth;
      const held = [];
      for (let node = cols; node < cols * rows; node++) {
        const i = node * 3, s = 2 / (2 - pos[i + 2]);
        const sx = aspect / 2 + (pos[i] - aspect / 2) * s, sy = 0.5 + (pos[i + 1] - 0.5) * s;
        const d = Math.hypot(sx - x, sy - y);
        if (d < 0.11) held.push([node, pos[i] - x, pos[i + 1] - y, 1 - (d / 0.11) ** 2]);
      }
      if (!held.length) return;
      e.preventDefault();
      try { e.currentTarget.setPointerCapture(e.pointerId); } catch { /* synthetic pointer */ }
      e.currentTarget.style.cursor = 'grabbing';
      grab = { pointer: e.pointerId, x, y, held };
    }

    function move(e) {
      if (grab?.pointer !== e.pointerId) return;
      [grab.x, grab.y] = at(e);
    }

    function up(e) {
      if (grab?.pointer !== e.pointerId) return;
      grab = null;
      settle = 0;
      e.currentTarget.style.cursor = 'grab';
    }

    const listeners = { pointerdown: down, pointermove: move, pointerup: up, pointercancel: up, lostpointercapture: up };
    const element = canvas;
    for (const [type, fn] of Object.entries(listeners)) element.addEventListener(type, fn);
    Object.assign(element.style, { pointerEvents: 'auto', touchAction: 'none', cursor: 'grab' });

    return {
      get grabbed() { return !!grab; },
      step(f, dt) {
        const aspect = f.cssWidth / f.cssHeight;
        const cols = f.quality > 0.5 ? 56 : 40, rows = f.quality > 0.5 ? 30 : 22;
        if (!cloth || cloth.cols !== cols || Math.abs(cloth.aspect - aspect) > 0.02) {
          const drop = !cloth && !f.reduced;
          grab = null;
          dropCloth();
          cloth = build(aspect, cols, rows, drop);
          // Already draped when there is no motion to show, or when only the mesh changed.
          if (!drop) for (let i = 0; i < 180; i++) simulate(1 / 60, false, 6);
          settle = 0;
          upload();
          return true;
        }
        // Reduced motion: no breeze, and nothing moves once it has settled.
        if (f.reduced && !grab && settle > 2) return false;
        settle += dt;
        accumulator = Math.min(accumulator + dt, 4 / 60);
        const iterations = f.quality > 0.5 ? 8 : 5;
        let moved = false;
        while (accumulator >= 1 / 60) {
          simulate(1 / 60, !f.reduced, iterations);
          accumulator -= 1 / 60;
          moved = true;
        }
        if (moved) upload();
        return moved;
      },
      draw() {
        if (!cloth) return;
        gl.disable(gl.BLEND);
        pass(program('curtain-backdrop', BACKDROP_FS), null);
        const prog = program('curtain-cloth', CLOTH_FS, CLOTH_VS);
        gl.useProgram(prog.p);
        gl.uniform1f(prog.u('uAspect'), cloth.aspect);
        gl.enable(gl.DEPTH_TEST);
        gl.clear(gl.DEPTH_BUFFER_BIT);
        gl.bindVertexArray(cloth.vao);
        gl.drawElements(gl.TRIANGLES, cloth.count, gl.UNSIGNED_SHORT, 0);
        gl.disable(gl.DEPTH_TEST);
        pass(program('curtain-rod', ROD_FS), null, {}, (u) => gl.uniform1f(u('uHeight'), canvas.height));
      },
      dispose() {
        grab = null;
        for (const [type, fn] of Object.entries(listeners)) element.removeEventListener(type, fn);
        Object.assign(element.style, { pointerEvents: 'none', touchAction: '', cursor: '' });
        dropCloth();
      },
    };
  }

  // ── canvas, placement and loop ────────────────────────────────────────────
  const FACTORIES = { fluid: createFluid, ghost: createGhost, glass: createGlass, curtain: createCurtain };
  const covering = () => modes.ghost || modes.curtain;

  function initGl() {
    programs = new Map();
    videoTex = null;
    videoTime = -1;
    effects = {};
    emptyVao = gl.createVertexArray();
    floatTargets = !!(gl.getExtension('EXT_color_buffer_float') || gl.getExtension('EXT_color_buffer_half_float'));
    gl.disable(gl.DITHER);
  }

  function disposeEffects() {
    for (const effect of Object.values(effects)) effect.dispose();
    effects = {};
  }

  function onLost(e) {
    e.preventDefault();
    lost = true;
    // Every GL object went with the context; workers and listeners still need letting go.
    disposeEffects();
    paintCover();
  }

  function onRestored() {
    initGl();
    lost = false;
    dirty = true;
  }

  function overlayElement(tag, className) {
    const element = document.createElement(tag);
    element.className = className;
    element.setAttribute('aria-hidden', 'true');
    element.style.cssText = 'position:fixed;z-index:2;margin:0;padding:0;border:0;display:block;pointer-events:none;visibility:hidden;';
    document.body.appendChild(element);
    return element;
  }

  function createCanvas() {
    cover = overlayElement('div', 'live-fx-cover');
    canvas = overlayElement('canvas', 'live-fx');
    paintCover();
    gl = canvas.getContext('webgl2', { alpha: true, premultipliedAlpha: true, antialias: true, depth: true, powerPreference: 'low-power' });
    lost = false;
    placedKey = '';
    if (gl) {
      canvas.addEventListener('webglcontextlost', onLost);
      canvas.addEventListener('webglcontextrestored', onRestored);
      initGl();
    }
  }

  function paintCover() {
    if (cover) cover.style.background = covering() ? COVER_COLOR : 'transparent';
  }

  // Covers sit above the face and body overlays; otherwise those stay on top of the effects.
  function stack() {
    if (!canvas.isConnected) document.body.appendChild(canvas);
    for (const overlay of document.querySelectorAll('body > canvas.live-face-mesh, body > canvas.live-body-skeleton')) {
      const overlayAfter = canvas.compareDocumentPosition(overlay) & Node.DOCUMENT_POSITION_FOLLOWING;
      if (covering() && overlayAfter) { document.body.appendChild(canvas); break; }
      if (!covering() && !overlayAfter) { document.body.insertBefore(canvas, overlay); break; }
    }
    if (cover.nextSibling !== canvas) canvas.before(cover);
  }

  /** Puts the canvas exactly over the video (same box and clip); false when the video is not showing. */
  function place() {
    const found = document.querySelector('video.term-feed');
    if (found !== video) {
      videoObserver?.disconnect();
      video = found;
      videoTime = -1;
      if (video) {
        // feed-dock moves the feed by writing its style; follow at once, before it is painted.
        videoObserver = new MutationObserver(place);
        videoObserver.observe(video, { attributes: true, attributeFilter: ['style', 'class', 'hidden'] });
      }
    }
    if (!canvas) return false;
    let key = 'hidden', box = null;
    if (video) {
      const style = getComputedStyle(video);
      const r = video.getBoundingClientRect();
      if (style.visibility === 'visible' && style.display !== 'none' && r.width > 1 && r.height > 1) {
        box = {
          left: `${r.left}px`, top: `${r.top}px`, width: `${r.width}px`, height: `${r.height}px`,
          clipPath: style.clipPath, visibility: 'visible',
        };
        key = Object.values(box).join('|');
      }
    }
    if (key !== placedKey) {
      placedKey = key;
      for (const element of [cover, canvas]) Object.assign(element.style, box ?? { visibility: 'hidden' });
    }
    return !!box;
  }

  function frameInfo(now) {
    const cssWidth = parseFloat(canvas.style.width) || 1;
    const cssHeight = parseFloat(canvas.style.height) || 1;
    // Resolution follows quality in steps, capped at about 1.3 megapixels.
    const step = Math.round((0.5 + 0.5 * quality) * 4) / 4;
    const scale = Math.min(Math.min(window.devicePixelRatio || 1, 1.5) * step, Math.sqrt(1_300_000 / (cssWidth * cssHeight)));
    const width = Math.max(1, Math.round(cssWidth * scale)), height = Math.max(1, Math.round(cssHeight * scale));
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height;
      dirty = true;
    }
    const vw = video.videoWidth || 16, vh = video.videoHeight || 9;
    const fit = Math.max(cssWidth / vw, cssHeight / vh);
    return {
      now, time: now / 1000, quality, reduced: reducedMotion.matches, scale, cssWidth, cssHeight, vw, vh,
      cover: [cssWidth / (vw * fit), cssHeight / (vh * fit)], newFrame: false,
    };
  }

  function syncEffects() {
    for (const name of Object.keys(FACTORIES)) {
      if (modes[name] && !effects[name]) effects[name] = FACTORIES[name]();
      else if (!modes[name] && effects[name]) { effects[name].dispose(); delete effects[name]; }
    }
  }

  function clearScreen() {
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    gl.viewport(0, 0, canvas.width, canvas.height);
    if (covering()) gl.clearColor(...COVER_RGB, 1);
    else gl.clearColor(0, 0, 0, 0);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
  }

  function render(now, dt) {
    syncEffects();
    const f = frameInfo(now);
    const ready = video.readyState >= 2 && video.videoWidth > 0;
    const moving = effects.glass ? moveLenses(now, dt) : false;
    // 30 pictures a second (20 when squeezed) is plenty; a held curtain follows the hand at full rate.
    const interval = effects.curtain?.grabbed ? 0 : quality < 0.5 ? 50 : 33;
    if (!dirty && now - lastRender < interval - 4) return;
    const elapsed = Math.min(0.1, (now - (lastRender || now - 33)) / 1000);

    if (modes.curtain) {
      // The curtain hides everything, so nothing under it is computed.
      lastRender = now;
      if (!effects.curtain.step(f, elapsed) && !dirty) return;
      dirty = false;
      clearScreen();
      effects.curtain.draw(f);
      return;
    }

    const paused = quality < PAUSE_BELOW;
    const fluid = !paused && !f.reduced ? effects.fluid : null;
    const glass = !paused ? effects.glass : null;
    f.newFrame = ready && video.currentTime !== videoTime;
    // Nothing new to show: keep the last picture.
    if (!dirty && !f.newFrame && !moving && !(modes.ghost && !f.reduced)) return;
    dirty = false;
    lastRender = now;
    if (f.newFrame && (fluid || glass || modes.ghost)) {
      videoTime = video.currentTime;
      uploadVideo();
    }

    effects.ghost?.step(f);
    fluid?.step(f);
    clearScreen();
    effects.ghost?.draw(f);
    // Lenses bend what is on screen: the ghost picture when the camera is hidden, never the raw frames.
    glass?.draw(f, modes.ghost ? effects.ghost.scene : videoTex?.ready ? videoTex.tex : null);
    fluid?.draw(f);
  }

  function tick(now) {
    raf = requestAnimationFrame(tick);
    const delta = now - lastTick;
    lastTick = now;
    if (delta > 0 && delta < 250) frameAverage = frameAverage * 0.92 + delta * 0.08;
    budget(now);
    stack();
    if (!place() || !gl || lost || gl.isContextLost()) { dirty = true; return; }
    try {
      render(now, Math.min(0.1, Math.max(0, delta / 1000)));
    } catch (err) {
      console.warn('camera-fx', err);
      if (!covering()) { stop(); return; }
      // Keep the cover: the opaque <div> stays when the drawing is thrown away.
      disposeEffects();
      canvas.removeEventListener('webglcontextrestored', onRestored);
      gl.getExtension('WEBGL_lose_context')?.loseContext();
      gl = null;
    }
  }

  function onMotionPreference() { dirty = true; }

  function stop() {
    modes = { fluid: false, ghost: false, glass: false, curtain: false };
    cancelAnimationFrame(raf);
    raf = 0;
    videoObserver?.disconnect();
    videoObserver = null;
    video = null;
    reducedMotion.removeEventListener('change', onMotionPreference);
    if (!canvas) return;
    disposeEffects();
    if (gl) {
      canvas.removeEventListener('webglcontextlost', onLost);
      canvas.removeEventListener('webglcontextrestored', onRestored);
      gl.getExtension('WEBGL_lose_context')?.loseContext();
    }
    canvas.remove();
    cover.remove();
    canvas = null;
    cover = null;
    gl = null;
    videoTex = null;
    programs = new Map();
  }

  function set(next) {
    const wanted = { fluid: !!next?.fluid, ghost: !!next?.ghost, glass: !!next?.glass, curtain: !!next?.curtain };
    if (!Object.values(wanted).some(Boolean)) {
      stop();
      return { supported: true, reason: '' };
    }
    modes = wanted;
    if (!canvas) createCanvas();
    dirty = true;
    paintCover();
    // Cover at once: whatever was drawn before (a lens showing the camera) goes now, not next frame.
    if (gl && !lost) {
      syncEffects(); // also lets go of what is no longer wanted, even while the feed is hidden
      if (covering()) clearScreen();
    }
    stack();
    place();
    if (!raf) {
      lastTick = lastBudgetCheck = performance.now();
      frameAverage = 16.7;
      reducedMotion.addEventListener('change', onMotionPreference);
      raf = requestAnimationFrame(tick);
    }
    if (!gl) {
      return { supported: false, reason: covering() ? 'WebGL2 is unavailable; the camera is covered with a plain panel.' : 'WebGL2 is unavailable.' };
    }
    if (modes.fluid && !floatTargets) return { supported: true, reason: 'Fluid smoke needs float render targets, which this GPU lacks.' };
    if (modes.fluid && reducedMotion.matches) return { supported: true, reason: 'Fluid smoke is paused while reduced motion is on.' };
    return { supported: true, reason: '' };
  }

  function state() {
    return { modes: { ...modes }, quality: Math.round(quality * 100) / 100 };
  }

  window.powatchFx = { set, boxes, latency, stop, state };
})();
