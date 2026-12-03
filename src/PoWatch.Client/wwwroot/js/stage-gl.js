// Optical glass, fluid-surface advection, and bounded 3-octave volumetric mist shader for the
// camera standby stage (auto-releases as soon as sensing starts or the element unmounts).
// Single pass, capped at 30 fps, zero DOM layout reads during rAF, and reduced-motion safe.
(function () {
    'use strict';

    const VERTEX = `#version 300 es
in vec2 a_pos;
out vec2 v_uv;
void main() {
  v_uv = a_pos * 0.5 + 0.5;
  gl_Position = vec4(a_pos, 0.0, 1.0);
}`;

    const FRAGMENT = `#version 300 es
precision mediump float;
uniform vec2 u_size;
uniform float u_time;
uniform float u_quality;
uniform vec3 u_accent;
uniform vec3 u_cyan;
in vec2 v_uv;
out vec4 o_color;

float hash(vec2 p) {
  p = fract(p * vec2(127.1, 311.7));
  p += dot(p, p + 34.5);
  return fract(p.x * p.y);
}

float noise(vec2 p) {
  vec2 i = floor(p);
  vec2 f = fract(p);
  f = f * f * (3.0 - 2.0 * f);
  return mix(
    mix(hash(i), hash(i + vec2(1.0, 0.0)), f.x),
    mix(hash(i + vec2(0.0, 1.0)), hash(i + vec2(1.0, 1.0)), f.x),
    f.y
  );
}

// Bounded 3-octave volumetric mist fBM (drops to 2 octaves under load).
float fbm(vec2 p) {
  float sum = 0.0;
  float amp = 0.55;
  sum += noise(p) * amp; p = p * 2.03 + vec2(1.7, 9.2); amp *= 0.5;
  sum += noise(p) * amp;
  if (u_quality >= 0.55) {
    p = p * 2.01 + vec2(8.3, 2.8); amp *= 0.5;
    sum += noise(p) * amp;
  }
  return sum;
}

void main() {
  vec2 aspect = vec2(u_size.x / max(1.0, u_size.y), 1.0);
  vec2 p = (v_uv - 0.5) * aspect;
  float t = u_time * 0.22;

  // Fluid velocity curl advection for liquid surface flow.
  vec2 q = vec2(fbm(p * 2.2 + vec2(t, -t * 0.6)), fbm(p * 2.2 + vec2(-t * 0.7, t * 0.8) + 4.1));
  float mist = fbm(p * 2.8 + q * 1.15 - vec2(0.0, t * 0.9));

  // Curved optical lens glass refraction & Fresnel rim specular.
  float r2 = dot(p * 1.15, p * 1.15);
  vec2 refractUv = p * (1.0 - 0.14 * r2) + q * 0.08;
  float caustic = smoothstep(0.42, 0.88, fbm(refractUv * 4.0 + vec2(t * 0.4, -t * 0.5)));
  float fresnel = pow(clamp(r2, 0.0, 1.0), 2.2);

  vec3 base = vec3(0.02, 0.032, 0.05);
  vec3 col = base;
  col += u_accent * mist * 0.16;
  col += u_cyan * caustic * 0.14;
  col += mix(u_accent, u_cyan, 0.5) * fresnel * 0.18;

  // Soft chromatic glass specular band near upper lens arc.
  float spec = exp(-pow(length(p - vec2(-0.28, 0.24)) * 2.3, 2.0));
  col += vec3(0.75, 0.88, 1.0) * spec * 0.09;

  // Vignette keeps the standby instructions crisp and high-contrast.
  col *= 1.0 - smoothstep(0.35, 1.35, r2) * 0.45;
  o_color = vec4(col, 1.0);
}`;

    const states = new WeakMap();
    const reduced = matchMedia('(prefers-reduced-motion: reduce)');
    const MIN_FRAME_MS = 33; // 30 fps ceiling keeps GPU headroom open for live sensing.

    function compile(gl, type, source) {
        const shader = gl.createShader(type);
        gl.shaderSource(shader, source);
        gl.compileShader(shader);
        if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(shader));
        return shader;
    }

    function rgb(canvas, variable, fallback) {
        const hex = getComputedStyle(canvas).getPropertyValue(variable).trim() || fallback;
        const n = parseInt(hex.slice(1), 16);
        return Number.isNaN(n) ? [0.31, 0.27, 0.9] : [(n >> 16 & 255) / 255, (n >> 8 & 255) / 255, (n & 255) / 255];
    }

    function initGl(gl) {
        const program = gl.createProgram();
        gl.attachShader(program, compile(gl, gl.VERTEX_SHADER, VERTEX));
        gl.attachShader(program, compile(gl, gl.FRAGMENT_SHADER, FRAGMENT));
        gl.linkProgram(program);
        if (!gl.getProgramParameter(program, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(program));
        gl.useProgram(program);
        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
        const pos = gl.getAttribLocation(program, 'a_pos');
        gl.enableVertexAttribArray(pos);
        gl.vertexAttribPointer(pos, 2, gl.FLOAT, false, 0, 0);
        const u = (name) => gl.getUniformLocation(program, name);
        return { size: u('u_size'), time: u('u_time'), quality: u('u_quality'), accent: u('u_accent'), cyan: u('u_cyan') };
    }

    function render(canvas, state, now) {
        const quality = window.powatchVisual?.quality ?? 1;
        const dpr = Math.min(devicePixelRatio || 1, 1.5) * quality;
        const w = Math.max(1, Math.round(state.cssW * dpr));
        const h = Math.max(1, Math.round(state.cssH * dpr));
        if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
        const { gl, u } = state;
        gl.viewport(0, 0, w, h);
        gl.uniform2f(u.size, state.cssW, state.cssH);
        gl.uniform1f(u.time, reduced.matches ? 0 : now / 1000);
        gl.uniform1f(u.quality, quality);
        gl.uniform3fv(u.accent, state.accent);
        gl.uniform3fv(u.cyan, state.cyan);
        gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
    }

    function loop(canvas, state, now) {
        state.raf = 0;
        if (!canvas.isConnected || state.lost) { release(canvas); return; }
        if (document.hidden || (window.powatchVisual && !window.powatchVisual.visible(canvas))) return;
        const elapsed = state.last ? now - state.last : MIN_FRAME_MS;
        if (elapsed >= MIN_FRAME_MS) {
            window.powatchVisual?.budget(now, elapsed);
            state.last = now;
            render(canvas, state, now);
        }
        if (!reduced.matches) state.raf = requestAnimationFrame(t => loop(canvas, state, t));
    }

    function mount(canvas) {
        if (!canvas || states.has(canvas)) return;
        const gl = canvas.getContext('webgl2', { antialias: false, alpha: false, powerPreference: 'low-power' });
        if (!gl) return;
        let u;
        try { u = initGl(gl); } catch (error) { console.warn('Standby optical shader unavailable.', error); return; }
        const state = {
            gl, u, raf: 0, last: 0, lost: false,
            cssW: canvas.clientWidth || 320,
            cssH: canvas.clientHeight || 180,
            accent: rgb(canvas, '--term-accent', '#4f46e5'),
            cyan: rgb(canvas, '--term-cyan', '#1d5fbf'),
            resize: null, onVis: null, onLost: null,
        };
        state.onLost = (e) => { e.preventDefault(); cancelAnimationFrame(state.raf); state.raf = 0; state.lost = true; };
        state.onVis = () => {
            if (document.hidden) { cancelAnimationFrame(state.raf); state.raf = 0; }
            else if (!state.raf && !state.lost) state.raf = requestAnimationFrame(t => loop(canvas, state, t));
        };
        canvas.addEventListener('webglcontextlost', state.onLost);
        document.addEventListener('visibilitychange', state.onVis);
        reduced.addEventListener('change', state.onVis);
        state.resize = new ResizeObserver((entries) => {
            const box = entries[0]?.contentRect;
            if (box && box.width > 0 && box.height > 0) { state.cssW = box.width; state.cssH = box.height; }
            if (reduced.matches && !state.lost) render(canvas, state, 0);
        });
        state.resize.observe(canvas);
        states.set(canvas, state);
        if (reduced.matches) render(canvas, state, 0);
        else state.raf = requestAnimationFrame(t => loop(canvas, state, t));
    }

    function release(canvas) {
        const state = canvas && states.get(canvas);
        if (!state) return;
        cancelAnimationFrame(state.raf);
        state.raf = 0;
        canvas.removeEventListener('webglcontextlost', state.onLost);
        document.removeEventListener('visibilitychange', state.onVis);
        reduced.removeEventListener('change', state.onVis);
        state.resize?.disconnect();
        state.gl.getExtension('WEBGL_lose_context')?.loseContext();
        states.delete(canvas);
    }

    window.powatchStageGl = { mount, release };
})();
