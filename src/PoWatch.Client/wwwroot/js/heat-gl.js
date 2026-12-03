// The replay's motion grid as a single-pass WebGL2 fragment shader: the 16x9 grid is uploaded as a
// tiny R8 texture, bilinearly smoothed with analytic curl-gradient fluid advection, bounded two-ring
// thermal glow, volumetric rising heat-wisps, and physically plausible Fresnel glass refraction.
// Strictly bounded instruction & pass budget (1 draw call; adaptive tap count via u_quality), zero
// DOM layout reads inside rAF (size cached via ResizeObserver), and settles cleanly with no permanent
// render loop once springs converge.
(function () {
    'use strict';

    const VERTEX = `#version 300 es
in vec2 a_pos;
out vec2 v_uv;
void main() {
  v_uv = vec2(a_pos.x * 0.5 + 0.5, 0.5 - a_pos.y * 0.5);
  gl_Position = vec4(a_pos, 0.0, 1.0);
}`;

    const FRAGMENT = `#version 300 es
precision highp float;
uniform sampler2D u_heat;
uniform vec2 u_grid;
uniform vec2 u_size;
uniform float u_time;
uniform vec3 u_hot;
uniform vec3 u_cold;
uniform float u_quality;
uniform float u_reduced;
in vec2 v_uv;
out vec4 o_color;

float hash21(vec2 p) {
  p = fract(p * vec2(123.34, 456.21));
  p += dot(p, p + 34.23);
  return fract(p.x * p.y);
}

float vnoise(vec2 p) {
  vec2 i = floor(p);
  vec2 f = fract(p);
  f = f * f * (3.0 - 2.0 * f);
  float a = hash21(i);
  float b = hash21(i + vec2(1.0, 0.0));
  float c = hash21(i + vec2(0.0, 1.0));
  float d = hash21(i + vec2(1.0, 1.0));
  return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

// Smoothstepped bilinear fetch rounds off cell creases without diamond artefacts.
float heat(vec2 uv) {
  vec2 p = clamp(uv, 0.0, 1.0) * u_grid - 0.5;
  vec2 f = fract(p);
  f = f * f * (3.0 - 2.0 * f);
  return texture(u_heat, (floor(p) + f + 0.5) / u_grid).r;
}

// Bounded multi-ring glow: 8 taps at high quality, 4 taps at medium, direct sample at low.
float glow(vec2 uv) {
  if (u_quality < 0.4) return heat(uv);
  vec2 cell = 1.0 / u_grid;
  float nearSum = 0.0;
  float farSum = 0.0;
  if (u_quality < 0.6) {
    for (int k = 0; k < 4; k++) {
      float a = float(k) * 1.5707963 + 0.7853982;
      vec2 d = vec2(cos(a), sin(a)) * cell;
      nearSum += heat(uv + d * 1.1);
    }
    return nearSum * 0.25;
  }
  for (int k = 0; k < 8; k++) {
    float a = float(k) * 0.7853982 + 0.3926991;
    vec2 d = vec2(cos(a), sin(a)) * cell;
    nearSum += heat(uv + d * 0.9);
    farSum += heat(uv + d * 2.0);
  }
  return (nearSum * 0.65 + farSum * 0.35) / 8.0;
}

void main() {
  vec2 texel = 1.0 / u_grid;

  // Divergence-free fluid advection: curl of local heat gradient warps thermal streamlines.
  float hx = heat(v_uv + vec2(texel.x, 0.0)) - heat(v_uv - vec2(texel.x, 0.0));
  float hy = heat(v_uv + vec2(0.0, texel.y)) - heat(v_uv - vec2(0.0, texel.y));
  vec2 grad = vec2(hx, hy);
  vec2 curl = vec2(-hy, hx);
  float motionScale = (1.0 - u_reduced) * smoothstep(0.35, 0.85, u_quality);
  vec2 advectedUv = v_uv + curl * (0.018 * motionScale) + vec2(0.0, -0.008 * motionScale) * sin(u_time * 1.4 + v_uv.x * 6.0);

  // Physically plausible micro-refraction through curved lens glass (subtle chromatic dispersion).
  vec2 refractShift = grad * (0.012 * motionScale);
  float h = heat(advectedUv);
  float hR = u_quality >= 0.6 ? heat(advectedUv + refractShift) : h;
  float hB = u_quality >= 0.6 ? heat(advectedUv - refractShift) : h;
  float g = glow(advectedUv);

  float v = clamp(pow(h, 1.45) * 0.84 + g * 0.22, 0.0, 1.0);
  vec3 hotCore = mix(u_hot, vec3(1.0, 0.96, 0.84), smoothstep(0.8, 1.0, v) * 0.58);
  vec3 color = mix(u_cold, hotCore, smoothstep(0.02, 1.0, v));

  // Subtle refractive spectral edge on steep thermal fluid ridges.
  color.r += clamp(hR - h, 0.0, 0.4) * 0.32 * u_quality;
  color.b += clamp(hB - h, 0.0, 0.4) * 0.36 * u_quality;

  // Volumetric rising thermal mist/smoke wisps (bounded 2-octave value noise).
  if (u_quality >= 0.5 && u_reduced < 0.5) {
    vec2 smokeUv = v_uv * vec2(5.5, 3.8) + vec2(curl.x * 2.2, u_time * 0.28);
    float wisp = vnoise(smokeUv) * 0.65 + vnoise(smokeUv * 2.1 - vec2(u_time * 0.14, -u_time * 0.22)) * 0.35;
    float smokeMask = smoothstep(0.18, 0.88, g) * smoothstep(0.45, 0.92, wisp);
    color += mix(u_hot, vec3(0.86, 0.95, 1.0), 0.35) * smokeMask * 0.14;
  }

  color += u_hot * smoothstep(0.05, 0.9, g) * 0.14;

  // Iso-thermal contour lines.
  float band = abs(fract(h * 6.0) - 0.5);
  float contour = (1.0 - smoothstep(0.025, 0.065, band)) * smoothstep(0.08, 0.25, h);
  color += hotCore * contour * 0.15;

  // Optical glass Fresnel rim & faint top-left specular sheen.
  vec2 centered = v_uv * 2.0 - 1.0;
  float rim = pow(clamp(dot(centered, centered) * 0.5, 0.0, 1.0), 2.4);
  float spec = smoothstep(0.85, 0.0, length(v_uv - vec2(0.18, 0.14))) * 0.055;
  color += mix(u_hot, vec3(1.0), 0.6) * (rim * 0.08 + spec);

  // Subtle calibration grid & crisp micro-scanline texture.
  vec2 cell = abs(fract(v_uv * u_grid) - 0.5);
  color = mix(color, color * 0.82 + 0.02, smoothstep(0.47, 0.5, max(cell.x, cell.y)) * 0.18);
  color *= 0.94 + 0.06 * sin(v_uv.y * max(1.0, u_size.y) * 3.14159);
  o_color = vec4(color, 1.0);
}`;

    const states = new WeakMap();
    const reduced = matchMedia('(prefers-reduced-motion: reduce)');
    const darkScheme = matchMedia('(prefers-color-scheme: dark)');

    function compile(gl, type, source) {
        const shader = gl.createShader(type);
        gl.shaderSource(shader, source);
        gl.compileShader(shader);
        if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(shader));
        return shader;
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

        gl.bindTexture(gl.TEXTURE_2D, gl.createTexture());
        gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
        for (const [name, value] of [[gl.TEXTURE_MIN_FILTER, gl.LINEAR], [gl.TEXTURE_MAG_FILTER, gl.LINEAR], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE]])
            gl.texParameteri(gl.TEXTURE_2D, name, value);

        const uniform = (name) => gl.getUniformLocation(program, name);
        return {
            grid: uniform('u_grid'), size: uniform('u_size'), time: uniform('u_time'),
            hot: uniform('u_hot'), cold: uniform('u_cold'), quality: uniform('u_quality'),
            reduced: uniform('u_reduced'),
        };
    }

    function create(canvas, cols, rows) {
        const gl = canvas.getContext('webgl2', { antialias: false, alpha: false });
        if (!gl) return null;
        const state = {
            gl, cols, rows, raf: 0, lost: false, theme: null, colors: null,
            cssW: canvas.clientWidth || 320,
            cssH: canvas.clientHeight || 180,
            shown: new Float32Array(cols * rows),
            target: new Float32Array(cols * rows),
            pixels: new Uint8Array(cols * rows),
            u: initGl(gl),
            previous: 0, velocity: new Float32Array(cols * rows), observer: null, resize: null, resume: null,
            onLost: null, onRestored: null,
        };
        state.onLost = (e) => {
            e.preventDefault();
            cancelAnimationFrame(state.raf);
            state.raf = 0;
            state.lost = true;
        };
        state.onRestored = () => {
            try {
                state.u = initGl(gl);
                state.lost = false;
                if (reduced.matches) render(canvas, state);
                else if (!state.raf) loop(canvas, state);
            } catch (error) {
                console.warn('Heatmap context restoration failed.', error);
                release(canvas);
            }
        };
        canvas.addEventListener('webglcontextlost', state.onLost);
        canvas.addEventListener('webglcontextrestored', state.onRestored);
        state.resume = () => {
            state.previous = 0;
            if (!state.raf && !state.lost && window.powatchVisual.visible(canvas)) {
                state.previous = 0;
                loop(canvas, state);
            }
        };
        state.observer = new IntersectionObserver(state.resume);
        state.observer.observe(canvas);
        state.resize = new ResizeObserver((entries) => {
            const box = entries[0]?.contentRect;
            if (box && box.width > 0 && box.height > 0) {
                state.cssW = box.width;
                state.cssH = box.height;
            }
            state.resume();
        });
        state.resize.observe(canvas);
        document.addEventListener('visibilitychange', state.resume);
        reduced.addEventListener('change', state.resume);
        // Light or dark follows the device: redraw with the new palette when it flips.
        darkScheme.addEventListener('change', state.resume);
        return state;
    }

    function rgb(canvas, variable, fallback) {
        const hex = getComputedStyle(canvas).getPropertyValue(variable).trim() || fallback;
        const n = parseInt(hex.slice(1), 16);
        return [(n >> 16 & 255) / 255, (n >> 8 & 255) / 255, (n & 255) / 255];
    }

    function colorsFor(canvas, state) {
        const theme = darkScheme.matches ? 'dark' : 'light';
        if (state.colors && state.theme === theme) return state.colors;
        state.theme = theme;
        state.colors = {
            hot: rgb(canvas, '--term-accent', '#8fdcff'),
            cold: rgb(canvas, '--term-bg', '#030a12'),
        };
        return state.colors;
    }

    function render(canvas, state, dt = 1 / 60) {
        if (state.lost) return false;
        const { gl, shown, target, pixels, u } = state;
        let moving = false;
        for (let i = 0; i < shown.length; i++) {
            if (reduced.matches) { shown[i] = target[i]; state.velocity[i] = 0; }
            else {
                [shown[i], state.velocity[i]] = window.powatchVisual.spring(shown[i], state.velocity[i], target[i], dt);
                if (Math.abs(target[i] - shown[i]) > 0.001 || Math.abs(state.velocity[i]) > 0.01) moving = true;
                else { shown[i] = target[i]; state.velocity[i] = 0; }
            }
            pixels[i] = Math.round(shown[i] * 255);
        }

        // Use ResizeObserver-cached CSS dimensions (zero DOM layout reads inside rAF).
        const dpr = Math.min(devicePixelRatio || 1, 2) * window.powatchVisual.quality;
        const width = Math.max(1, Math.round(state.cssW * dpr));
        const height = Math.max(1, Math.round(state.cssH * dpr));
        if (canvas.width !== width || canvas.height !== height) {
            canvas.width = width;
            canvas.height = height;
        }
        const c = colorsFor(canvas, state);
        gl.viewport(0, 0, width, height);
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.R8, state.cols, state.rows, 0, gl.RED, gl.UNSIGNED_BYTE, pixels);
        gl.uniform2f(u.grid, state.cols, state.rows);
        gl.uniform2f(u.size, state.cssW, state.cssH);
        gl.uniform1f(u.time, reduced.matches ? 0 : performance.now() / 1000);
        gl.uniform3fv(u.hot, c.hot);
        gl.uniform3fv(u.cold, c.cold);
        gl.uniform1f(u.quality, window.powatchVisual.quality);
        gl.uniform1f(u.reduced, reduced.matches ? 1 : 0);
        gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
        return moving;
    }

    function release(canvas) {
        const state = canvas && states.get(canvas);
        if (!state) return;
        cancelAnimationFrame(state.raf);
        state.raf = 0;
        if (state.onLost) canvas.removeEventListener('webglcontextlost', state.onLost);
        if (state.onRestored) canvas.removeEventListener('webglcontextrestored', state.onRestored);
        state.observer?.disconnect();
        state.resize?.disconnect();
        darkScheme.removeEventListener('change', state.resume);
        document.removeEventListener('visibilitychange', state.resume);
        reduced.removeEventListener('change', state.resume);
        state.gl.getExtension('WEBGL_lose_context')?.loseContext();
        states.delete(canvas);
    }

    function loop(canvas, state, now = performance.now()) {
        state.raf = 0;
        if (!canvas.isConnected) {
            release(canvas);
            return;
        }
        if (!window.powatchVisual.visible(canvas) || state.lost) return;
        const elapsed = state.previous ? now - state.previous : 16.7;
        window.powatchVisual.budget(now, elapsed);
        state.previous = now;
        if (render(canvas, state, Math.min(elapsed / 1000, 0.05))) state.raf = requestAnimationFrame(time => loop(canvas, state, time));
    }

    /** Sets the grid's values (row-major, any non-negative scale) and draws. False when WebGL2 is unavailable. */
    function draw(canvas, values, cols, rows) {
        if (!canvas) return false;
        let state = states.get(canvas);
        if (state === undefined) {
            try { state = create(canvas, cols, rows); } catch (error) { console.warn('Heatmap shader unavailable; using the plain grid.', error); state = null; }
            states.set(canvas, state);
        }
        if (!state) return false;

        let max = 0;
        for (const v of values) if (v > max) max = v;
        for (let i = 0; i < state.target.length; i++) state.target[i] = max > 0 ? (values[i] || 0) / max : 0;

        if (!state.raf && !state.lost && window.powatchVisual.visible(canvas)) loop(canvas, state);
        return true;
    }

    window.powatchHeat = { draw, release };
})();
