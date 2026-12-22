// Motion heatmap for replay grids: a glowing smoke field (WebGL2) that drifts towards each new set of
// values, settles, then stops drawing. One hidden WebGL context renders every heatmap and the result is
// copied into the target's 2D canvas, so any number of canvases never runs out of contexts. Without WebGL2
// (or after losing it) the same values are drawn as plain Canvas2D cells.
(function () {
    'use strict';

    const SETTLE_MS = 900;
    const FRAME_MS = 33;
    const MAX_STATES = 32;
    const FIELD_W = 128;
    const FIELD_H = 72;

    const VS = `#version 300 es
    out vec2 vUv;
    void main() {
        vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
        vUv = p;
        gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
    }`;

    const NOISE = `
    float hash(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
    float noise(vec2 p) {
        vec2 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
        return mix(mix(hash(i), hash(i + vec2(1, 0)), f.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), f.x), f.y);
    }
    vec2 curl(vec2 p) {
        float e = 0.1;
        return vec2(noise(p + vec2(0, e)) - noise(p - vec2(0, e)), noise(p - vec2(e, 0)) - noise(p + vec2(e, 0))) / (2.0 * e);
    }`;

    // Textures keep row 0 = top row of the grid.
    const STEP_FS = `#version 300 es
    precision highp float;
    uniform sampler2D uField, uValues; uniform vec2 uCells; uniform float uTime, uAmp, uPull;
    in vec2 vUv; out vec4 o;
    ${NOISE}
    float values(vec2 p) {
        vec2 d = 0.3 / uCells;
        return 0.25 * (texture(uValues, p + d).r + texture(uValues, p - d).r
            + texture(uValues, p + vec2(d.x, -d.y)).r + texture(uValues, p - vec2(d.x, -d.y)).r);
    }
    void main() {
        vec2 aspect = vec2(1.0, 16.0 / 9.0);
        vec2 warp = curl(vUv * vec2(9.0, 5.0)) * 0.014 * aspect;
        float n = 0.65 * noise(vUv * vec2(14.0, 8.0) + warp * 40.0) + 0.35 * noise(vUv * vec2(31.0, 18.0));
        float goal = values(vUv + warp) * (0.78 + 0.44 * n);
        vec2 flow = curl(vUv * vec2(5.0, 3.0) + uTime * 0.7) * aspect;
        float carried = texture(uField, vUv - flow * 0.016 * uAmp + vec2(0, 0.008 * uAmp)).r;
        o = vec4(vec3(mix(carried, goal, uPull)), 1);
    }`;

    const SHOW_FS = `#version 300 es
    precision highp float;
    uniform sampler2D uField;
    in vec2 vUv; out vec4 o;
    void main() {
        vec2 uv = vec2(vUv.x, 1.0 - vUv.y), t = 1.0 / vec2(textureSize(uField, 0));
        float v = texture(uField, uv).r;
        float halo = 0.0;
        for (int i = 0; i < 12; i++) {
            float a = float(i) * 0.5236;
            halo += texture(uField, uv + vec2(cos(a), sin(a)) * t * (i < 6 ? 4.0 : 9.0)).r;
        }
        halo /= 12.0;
        float slope = (texture(uField, uv - t * 2.0).r - texture(uField, uv + t * 2.0).r);
        float heat = clamp(v, 0.0, 1.0);
        vec3 colour = vec3(60.0 + heat * 195.0, 140.0 + (1.0 - abs(heat - 0.5) * 2.0) * 80.0, 255.0 * (1.0 - heat * 0.85)) / 255.0;
        colour = clamp(colour * (1.0 - slope * 0.9) + pow(heat, 3.0) * 0.25, 0.0, 1.0);
        float body = smoothstep(0.02, 0.22, v) * (0.12 + heat * 0.65);
        float alpha = clamp(body + smoothstep(0.02, 0.5, halo) * 0.28, 0.0, 0.9);
        o = vec4(colour * alpha, alpha);
    }`;

    const states = new Map(); // target canvas → state
    const reducedMotion = window.matchMedia?.('(prefers-reduced-motion: reduce)');
    let shared = null; // { canvas, gl, step, show }
    let unavailable = false;
    let raf = 0;
    let lastFrame = 0;

    function program(gl, fs) {
        const p = gl.createProgram();
        for (const [type, source] of [[gl.VERTEX_SHADER, VS], [gl.FRAGMENT_SHADER, fs]]) {
            const shader = gl.createShader(type);
            gl.shaderSource(shader, source);
            gl.compileShader(shader);
            gl.attachShader(p, shader);
            gl.deleteShader(shader);
        }
        gl.linkProgram(p);
        if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw new Error(`heat-gl: ${gl.getProgramInfoLog(p)}`);
        const u = {};
        for (const name of ['uField', 'uValues', 'uCells', 'uTime', 'uAmp', 'uPull']) u[name] = gl.getUniformLocation(p, name);
        return { p, u };
    }

    function context() {
        if (shared || unavailable) return shared;
        try {
            const canvas = document.createElement('canvas');
            const gl = canvas.getContext('webgl2', { premultipliedAlpha: true, antialias: false, depth: false, powerPreference: 'low-power' });
            if (!gl) throw new Error('no WebGL2');
            shared = { canvas, gl, step: program(gl, STEP_FS), show: program(gl, SHOW_FS) };
            canvas.addEventListener('webglcontextlost', () => {
                // Textures died with the context; draw what is on screen as cells and build anew next time.
                shared = null;
                for (const [target, state] of states) cells(target, state.values, state.cols, state.rows);
                states.clear();
            });
        } catch (err) {
            console.warn(err);
            unavailable = true;
        }
        return shared;
    }

    function texture(gl, w, h, internal, format, data) {
        const tex = gl.createTexture();
        gl.bindTexture(gl.TEXTURE_2D, tex);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
        gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
        gl.texImage2D(gl.TEXTURE_2D, 0, internal, w, h, 0, format, gl.UNSIGNED_BYTE, data);
        return tex;
    }

    function fieldTarget(gl) {
        const tex = texture(gl, FIELD_W, FIELD_H, gl.RGBA8, gl.RGBA, null);
        const fbo = gl.createFramebuffer();
        gl.bindFramebuffer(gl.FRAMEBUFFER, fbo);
        gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex, 0);
        return { tex, fbo };
    }

    function destroy(state) {
        const gl = shared?.gl;
        if (!gl) return;
        for (const field of state.field) {
            gl.deleteTexture(field.tex);
            gl.deleteFramebuffer(field.fbo);
        }
        gl.deleteTexture(state.tex);
    }

    /** One step of the field towards its values, then the picture copied to the target; false once settled. */
    function render(target, state, now) {
        const { gl, canvas, step, show } = shared;
        const progress = reducedMotion?.matches ? 1 : Math.min(1, (now - state.since) / SETTLE_MS);
        const ramp = Math.max(0, (progress - 0.7) / 0.3);
        const [from, to] = state.field;

        gl.useProgram(step.p);
        gl.activeTexture(gl.TEXTURE1);
        gl.bindTexture(gl.TEXTURE_2D, state.tex);
        gl.uniform1i(step.u.uValues, 1);
        gl.activeTexture(gl.TEXTURE0);
        gl.bindTexture(gl.TEXTURE_2D, from.tex);
        gl.uniform1i(step.u.uField, 0);
        gl.uniform2f(step.u.uCells, state.cols, state.rows);
        gl.uniform1f(step.u.uTime, (now / 1000) % 1000);
        gl.uniform1f(step.u.uAmp, 1 - progress);
        gl.uniform1f(step.u.uPull, progress >= 1 ? 1 : 0.16 + 0.84 * ramp * ramp);
        gl.bindFramebuffer(gl.FRAMEBUFFER, to.fbo);
        gl.viewport(0, 0, FIELD_W, FIELD_H);
        gl.drawArrays(gl.TRIANGLES, 0, 3);
        state.field.reverse();

        const { width, height } = target;
        if (canvas.width !== width || canvas.height !== height) {
            canvas.width = width;
            canvas.height = height;
        }
        gl.useProgram(show.p);
        gl.bindTexture(gl.TEXTURE_2D, to.tex);
        gl.uniform1i(show.u.uField, 0);
        gl.bindFramebuffer(gl.FRAMEBUFFER, null);
        gl.viewport(0, 0, width, height);
        gl.drawArrays(gl.TRIANGLES, 0, 3);
        state.ctx.clearRect(0, 0, width, height);
        state.ctx.drawImage(canvas, 0, 0);
        return progress < 1;
    }

    function tick(now) {
        raf = 0;
        if (!shared || shared.gl.isContextLost()) return;
        let again = false;
        if (now - lastFrame >= FRAME_MS - 4) {
            lastFrame = now;
            for (const [target, state] of states) {
                if (!state.active) continue;
                if (!target.isConnected) { destroy(state); states.delete(target); continue; }
                state.active = render(target, state, now);
                again ||= state.active;
            }
        } else {
            again = true;
        }
        if (again) raf = requestAnimationFrame(tick);
    }

    function cells(canvas, values, cols, rows) {
        const ctx = canvas.getContext('2d');
        if (!ctx) return;
        const w = canvas.width, h = canvas.height;
        ctx.clearRect(0, 0, w, h);
        const cw = w / cols;
        const ch = h / rows;
        for (let r = 0; r < rows; r++) {
            for (let c = 0; c < cols; c++) {
                const v = values[r * cols + c] / 255;
                if (v < 0.02) continue;
                const red = Math.round(60 + v * 195);
                const green = Math.round(140 + (1 - Math.abs(v - 0.5) * 2) * 80);
                const blue = Math.round(255 * (1 - v * 0.85));
                ctx.fillStyle = `rgba(${red}, ${green}, ${blue}, ${(0.12 + v * 0.65).toFixed(3)})`;
                ctx.fillRect(c * cw, r * ch, Math.ceil(cw), Math.ceil(ch));
            }
        }
    }

    function draw(canvas, values, cols = 16, rows = 9) {
        if (!canvas || !values) return;
        const ctx = canvas.getContext('2d');
        if (!ctx) return;
        const w = canvas.clientWidth || 320;
        const h = canvas.clientHeight || 180;
        if (canvas.width !== w) canvas.width = w;
        if (canvas.height !== h) canvas.height = h;

        // Values are fractions 0..1; a replay's grids arrive as bytes, 0..255.
        const scale = values instanceof Uint8Array ? 1 : 255;
        const bytes = new Uint8Array(cols * rows);
        for (let i = 0; i < bytes.length; i++) bytes[i] = Math.max(0, Math.min(255, Math.round((Number(values[i]) || 0) * scale)));

        if (!context() || shared.gl.isContextLost()) {
            cells(canvas, bytes, cols, rows);
            return;
        }
        const gl = shared.gl;
        let state = states.get(canvas);
        if (state && (state.cols !== cols || state.rows !== rows)) {
            destroy(state);
            state = undefined;
        }
        states.delete(canvas); // re-inserted last: the first entry is the least recently drawn
        gl.activeTexture(gl.TEXTURE0);
        if (!state) {
            while (states.size >= MAX_STATES) {
                const [oldest, old] = states.entries().next().value;
                if (old.active) render(oldest, old, old.since + SETTLE_MS); // leave it showing its settled picture
                destroy(old);
                states.delete(oldest);
            }
            gl.activeTexture(gl.TEXTURE0);
            state = { field: [fieldTarget(gl), fieldTarget(gl)], tex: texture(gl, cols, rows, gl.R8, gl.RED, bytes), cols, rows };
        } else {
            gl.bindTexture(gl.TEXTURE_2D, state.tex);
            gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
            gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, cols, rows, gl.RED, gl.UNSIGNED_BYTE, bytes);
        }
        const now = performance.now();
        Object.assign(state, { ctx, values: bytes, since: now, active: true });
        states.set(canvas, state);
        // Drawn at once, so the canvas is never blank while waiting for a frame (or in a hidden tab).
        state.active = render(canvas, state, now);
        if (state.active && !raf) raf = requestAnimationFrame(tick);
    }

    function release(canvas) {
        if (!canvas) return;
        const state = states.get(canvas);
        if (state) {
            destroy(state);
            states.delete(canvas);
        }
        canvas.getContext('2d')?.clearRect(0, 0, canvas.width, canvas.height);
    }

    window.powatchHeat = { draw, release };
})();
