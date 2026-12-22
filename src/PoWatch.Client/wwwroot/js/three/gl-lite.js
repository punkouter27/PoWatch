// gl-lite.js
// The small WebGL2 toolkit shared by the 3D features in this folder (diorama, companion, terrarium,
// hologram): matrices, a tracked renderer (programs, meshes, text sprites), a GLB reader, an animation
// loop that sleeps off-screen or in a hidden tab, drag-to-orbit and a 2D fallback. No libraries.
(() => {
    'use strict';
    if (window.powatchGL3) return;

    // ---------------------------------------------------------------- maths (column-major, WebGL order)

    const V = {
        add: (a, b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2]],
        sub: (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]],
        scale: (a, s) => [a[0] * s, a[1] * s, a[2] * s],
        dot: (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2],
        cross: (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]],
        len: (a) => Math.hypot(a[0], a[1], a[2]),
        norm: (a) => { const l = Math.hypot(a[0], a[1], a[2]) || 1; return [a[0] / l, a[1] / l, a[2] / l]; },
        mix: (a, b, t) => [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t],
    };

    const M = {
        identity: () => new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]),
        mul(a, b) {
            const o = new Float32Array(16);
            for (let c = 0; c < 4; c++) {
                for (let r = 0; r < 4; r++) {
                    o[c * 4 + r] = a[r] * b[c * 4] + a[4 + r] * b[c * 4 + 1] + a[8 + r] * b[c * 4 + 2] + a[12 + r] * b[c * 4 + 3];
                }
            }
            return o;
        },
        perspective(fovy, aspect, near, far) {
            const f = 1 / Math.tan(fovy / 2);
            return new Float32Array([f / aspect, 0, 0, 0, 0, f, 0, 0, 0, 0, (far + near) / (near - far), -1, 0, 0, 2 * far * near / (near - far), 0]);
        },
        lookAt(eye, target, up = [0, 1, 0]) {
            const z = V.norm(V.sub(eye, target));
            const x = V.norm(V.cross(up, z));
            const y = V.cross(z, x);
            return new Float32Array([x[0], y[0], z[0], 0, x[1], y[1], z[1], 0, x[2], y[2], z[2], 0,
                -V.dot(x, eye), -V.dot(y, eye), -V.dot(z, eye), 1]);
        },
        /** Translation, Y rotation, uniform or per-axis scale. */
        place(t, yaw = 0, s = 1) {
            const [sx, sy, sz] = Array.isArray(s) ? s : [s, s, s];
            const c = Math.cos(yaw), n = Math.sin(yaw);
            return new Float32Array([c * sx, 0, -n * sx, 0, 0, sy, 0, 0, n * sz, 0, c * sz, 0, t[0], t[1], t[2], 1]);
        },
        fromTRS(t = [0, 0, 0], q = [0, 0, 0, 1], s = [1, 1, 1]) {
            const [x, y, z, w] = q;
            const x2 = x + x, y2 = y + y, z2 = z + z;
            const xx = x * x2, xy = x * y2, xz = x * z2, yy = y * y2, yz = y * z2, zz = z * z2;
            const wx = w * x2, wy = w * y2, wz = w * z2;
            return new Float32Array([
                (1 - (yy + zz)) * s[0], (xy + wz) * s[0], (xz - wy) * s[0], 0,
                (xy - wz) * s[1], (1 - (xx + zz)) * s[1], (yz + wx) * s[1], 0,
                (xz + wy) * s[2], (yz - wx) * s[2], (1 - (xx + yy)) * s[2], 0,
                t[0], t[1], t[2], 1]);
        },
        point(m, p) {
            return [m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12],
                m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13],
                m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14]];
        },
        /** World point to CSS pixels (y down) plus clip w. */
        project(viewProj, p, width, height) {
            const m = viewProj;
            const x = m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12];
            const y = m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13];
            const w = m[3] * p[0] + m[7] * p[1] + m[11] * p[2] + m[15];
            return [(x / w * 0.5 + 0.5) * width, (0.5 - y / w * 0.5) * height, w];
        },
    };

    /** Camera position on a sphere around `target`: yaw 0 looks along -Z, pitch raises it. */
    const orbitEye = (target, yaw, pitch, distance) => [
        target[0] + Math.sin(yaw) * Math.cos(pitch) * distance,
        target[1] + Math.sin(pitch) * distance,
        target[2] + Math.cos(yaw) * Math.cos(pitch) * distance,
    ];

    /** Distance at which a box of the given half width and height fills the view. */
    const fitDistance = (halfW, halfH, fovy, aspect) => {
        const t = Math.tan(fovy / 2);
        return Math.max(halfH / t, halfW / (t * aspect));
    };

    // ---------------------------------------------------------------- shaders

    const LIT_VS = `#version 300 es
layout(location=0) in vec3 aPos;
layout(location=1) in vec3 aNormal;
layout(location=2) in vec4 aColor;
uniform mat4 uViewProj;
uniform mat4 uModel;
out vec3 vPos;
out vec3 vNormal;
out vec4 vColor;
void main() {
    vec4 world = uModel * vec4(aPos, 1.0);
    vPos = world.xyz;
    vNormal = mat3(uModel) * aNormal;
    vColor = aColor;
    gl_Position = uViewProj * world;
}`;

    // Colours are linear; the output is gamma corrected and premultiplied. With uWindow.z < uWindow.w the
    // sun only reaches what a ray towards it finds through that rectangle in the plane z = uWindowZ.
    const LIT_FS = `#version 300 es
precision highp float;
in vec3 vPos;
in vec3 vNormal;
in vec4 vColor;
uniform vec3 uColor, uEmissive, uSky, uGround, uSunDir, uSunColor, uCamPos;
uniform vec3 uPointPos[3], uPointColor[3];
uniform float uPointRange[3];
uniform vec4 uWindow;
uniform float uWindowZ, uRim, uSpec, uOpacity, uVertexColor;
out vec4 fragColor;
float sunThroughWindow() {
    if (uWindow.y <= uWindow.x) return 1.0;
    if (uSunDir.z > -0.05) return 0.0;
    float t = (uWindowZ - vPos.z) / uSunDir.z;
    if (t < 0.08) return 0.0;
    vec2 hit = vPos.xy + uSunDir.xy * t;
    float e = 0.04;
    float inside = smoothstep(uWindow.x - e, uWindow.x + e, hit.x) * (1.0 - smoothstep(uWindow.y - e, uWindow.y + e, hit.x))
        * smoothstep(uWindow.z - e, uWindow.z + e, hit.y) * (1.0 - smoothstep(uWindow.w - e, uWindow.w + e, hit.y));
    vec2 mid = vec2(uWindow.x + uWindow.y, uWindow.z + uWindow.w) * 0.5;
    float bars = smoothstep(0.02, 0.07, abs(hit.x - mid.x)) * smoothstep(0.02, 0.07, abs(hit.y - mid.y));
    return inside * bars;
}
void main() {
    vec3 n = normalize(vNormal);
    if (!gl_FrontFacing) n = -n;
    vec3 v = normalize(uCamPos - vPos);
    vec3 base = uColor * mix(vec3(1.0), vColor.rgb, uVertexColor);
    vec3 light = mix(uGround, uSky, n.y * 0.5 + 0.5);
    float sunVis = sunThroughWindow();
    light += uSunColor * max(dot(n, uSunDir), 0.0) * sunVis;
    vec3 spec = uSunColor * pow(max(dot(n, normalize(uSunDir + v)), 0.0), 40.0) * sunVis;
    for (int i = 0; i < 3; i++) {
        vec3 d = uPointPos[i] - vPos;
        float dist = length(d);
        float fall = clamp(1.0 - dist / max(uPointRange[i], 0.001), 0.0, 1.0);
        vec3 l = d / max(dist, 0.001);
        light += uPointColor[i] * fall * fall * (max(dot(n, l), 0.0) * 0.85 + 0.15);
        spec += uPointColor[i] * fall * fall * pow(max(dot(n, normalize(l + v)), 0.0), 40.0);
    }
    float rim = pow(1.0 - max(dot(n, v), 0.0), 3.0) * uRim;
    vec3 c = base * light + spec * uSpec + rim * (uSky + 0.15) + uEmissive;
    c = c / (1.0 + max(max(max(c.r, c.g), c.b) - 0.8, 0.0) * 0.6);
    fragColor = vec4(pow(c, vec3(1.0 / 2.2)) * uOpacity, uOpacity);
}`;

    const POINT_VS = `#version 300 es
layout(location=0) in vec3 aPos;
layout(location=1) in float aSize;
layout(location=2) in vec4 aColor;
uniform mat4 uViewProj;
uniform float uScale;
out vec4 vColor;
void main() {
    gl_Position = uViewProj * vec4(aPos, 1.0);
    gl_PointSize = clamp(aSize * uScale / gl_Position.w, 1.0, 128.0);
    vColor = aColor;
}`;

    const GLOW_FS = `#version 300 es
precision mediump float;
in vec4 vColor;
out vec4 fragColor;
void main() {
    float d = length(gl_PointCoord - 0.5) * 2.0;
    if (d > 1.0) discard;
    float a = vColor.a * (pow(1.0 - d, 2.0) + 0.6 * (1.0 - smoothstep(0.12, 0.3, d)));
    fragColor = vec4(vColor.rgb * a, a * 0.8);
}`;

    const QUAD_VS = `#version 300 es
uniform vec4 uRect;
uniform vec2 uRes;
out vec2 vUv;
void main() {
    vec2 c = vec2(gl_VertexID & 1, gl_VertexID >> 1);
    vUv = c;
    vec2 p = (uRect.xy + c * uRect.zw) / uRes;
    gl_Position = vec4(p.x * 2.0 - 1.0, 1.0 - p.y * 2.0, 0.0, 1.0);
}`;

    const QUAD_FS = `#version 300 es
precision mediump float;
uniform sampler2D uTex;
uniform float uAlpha;
in vec2 vUv;
out vec4 fragColor;
void main() { fragColor = texture(uTex, vUv) * uAlpha; }`;

    // ---------------------------------------------------------------- renderer

    const dpr = () => Math.min(2, window.devicePixelRatio || 1);

    /** A WebGL2 context for `canvas` with everything it creates tracked, or null without WebGL2. */
    function createRenderer(canvas, options = {}) {
        let gl = null;
        try {
            gl = canvas.getContext('webgl2', { antialias: true, alpha: true, premultipliedAlpha: true, powerPreference: 'low-power', ...options });
        } catch { gl = null; }
        if (!gl || gl.isContextLost()) return null;

        const disposers = new Set();
        const track = (dispose) => { disposers.add(dispose); return () => { if (disposers.delete(dispose)) dispose(); }; };
        const r = { gl, canvas, width: 0, height: 0, dpr: 1, track };

        /** Sizes the drawing buffer to the CSS box (DPR at most 2). False while the canvas has no box. */
        r.resize = () => {
            const cw = canvas.clientWidth, ch = canvas.clientHeight;
            if (!cw || !ch) return false;
            const ratio = dpr();
            const w = Math.round(cw * ratio), h = Math.round(ch * ratio);
            if (canvas.width !== w || canvas.height !== h) {
                canvas.width = w;
                canvas.height = h;
                // A canvas sized by its attributes alone would grow with them: hold the CSS box.
                if (Math.abs(canvas.clientWidth - cw) > 1) canvas.style.width = '100%';
                if (Math.abs(canvas.clientHeight - ch) > 1) canvas.style.height = `${ch}px`;
            }
            r.width = canvas.clientWidth || cw;
            r.height = canvas.clientHeight || ch;
            r.dpr = ratio;
            return true;
        };

        r.program = (vs, fs) => {
            const program = gl.createProgram();
            for (const [type, source] of [[gl.VERTEX_SHADER, vs], [gl.FRAGMENT_SHADER, fs]]) {
                const shader = gl.createShader(type);
                gl.shaderSource(shader, source);
                gl.compileShader(shader);
                if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(shader));
                gl.attachShader(program, shader);
                gl.deleteShader(shader);
            }
            gl.linkProgram(program);
            if (!gl.getProgramParameter(program, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(program));
            track(() => gl.deleteProgram(program));
            const uniforms = {};
            const count = gl.getProgramParameter(program, gl.ACTIVE_UNIFORMS);
            for (let i = 0; i < count; i++) {
                const info = gl.getActiveUniform(program, i);
                const name = info.name.replace(/\[0\]$/, '');
                uniforms[name] = { location: gl.getUniformLocation(program, info.name), type: info.type };
            }
            const set = (values) => {
                for (const name in values) {
                    const u = uniforms[name];
                    if (!u) continue;
                    const v = values[name];
                    switch (u.type) {
                        case gl.FLOAT: typeof v === 'number' ? gl.uniform1f(u.location, v) : gl.uniform1fv(u.location, v); break;
                        case gl.FLOAT_VEC2: gl.uniform2fv(u.location, v); break;
                        case gl.FLOAT_VEC3: gl.uniform3fv(u.location, v); break;
                        case gl.FLOAT_VEC4: gl.uniform4fv(u.location, v); break;
                        case gl.FLOAT_MAT4: gl.uniformMatrix4fv(u.location, false, v); break;
                        default: gl.uniform1i(u.location, v);
                    }
                }
            };
            return { use: (values) => { gl.useProgram(program); if (values) set(values); }, set };
        };

        /**
         * Attributes: { name: [location, size, data] } plus optional indices. update(name, data) re-sends one
         * attribute, for meshes that move.
         */
        r.mesh = (attributes, indices, mode = gl.TRIANGLES) => {
            const vao = gl.createVertexArray();
            gl.bindVertexArray(vao);
            const buffers = {};
            let vertices = 0;
            for (const [name, [location, size, data]] of Object.entries(attributes)) {
                const buffer = gl.createBuffer();
                gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
                gl.bufferData(gl.ARRAY_BUFFER, data, gl.DYNAMIC_DRAW);
                gl.enableVertexAttribArray(location);
                gl.vertexAttribPointer(location, size, gl.FLOAT, false, 0, 0);
                buffers[name] = buffer;
                vertices = data.length / size;
            }
            let indexBuffer = null;
            if (indices) {
                indexBuffer = gl.createBuffer();
                gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, indexBuffer);
                gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, indices, gl.STATIC_DRAW);
            }
            gl.bindVertexArray(null);
            const dispose = track(() => {
                gl.deleteVertexArray(vao);
                for (const b of Object.values(buffers)) gl.deleteBuffer(b);
                if (indexBuffer) gl.deleteBuffer(indexBuffer);
            });
            return {
                update(name, data) {
                    gl.bindBuffer(gl.ARRAY_BUFFER, buffers[name]);
                    gl.bufferSubData(gl.ARRAY_BUFFER, 0, data);
                },
                draw(count) {
                    gl.bindVertexArray(vao);
                    if (indices) gl.drawElements(mode, count ?? indices.length, indices instanceof Uint32Array ? gl.UNSIGNED_INT : gl.UNSIGNED_SHORT, 0);
                    else gl.drawArrays(mode, 0, count ?? vertices);
                    gl.bindVertexArray(null);
                },
                dispose,
            };
        };

        /** A lit mesh from a GLB primitive or any { positions, normals, colors?, indices }. */
        r.litMesh = (part) => r.mesh({
            position: [0, 3, part.positions],
            normal: [1, 3, part.normals],
            color: [2, 4, part.colors ?? new Float32Array(part.positions.length / 3 * 4).fill(1)],
        }, part.indices);

        /** The standard lit shader with neutral defaults for everything a feature does not set. */
        r.lit = () => {
            const program = r.program(LIT_VS, LIT_FS);
            const defaults = {
                uModel: M.identity(), uColor: [1, 1, 1], uEmissive: [0, 0, 0], uSky: [0.5, 0.5, 0.55], uGround: [0.2, 0.18, 0.2],
                uSunDir: V.norm([0.4, 0.8, 0.5]), uSunColor: [0.7, 0.66, 0.6], uPointPos: new Float32Array(9),
                uPointColor: new Float32Array(9), uPointRange: new Float32Array(3), uWindow: [0, 0, 0, 0], uWindowZ: 0,
                uRim: 0, uSpec: 0.1, uOpacity: 1, uVertexColor: 1,
            };
            return { use: (values) => program.use({ ...defaults, ...values }), set: program.set };
        };

        /** Soft glowing dots, additive. data: positions (3), sizes in world units (1), colours (4). */
        r.glowPoints = (capacity) => {
            const program = r.program(POINT_VS, GLOW_FS);
            const mesh = r.mesh({
                position: [0, 3, new Float32Array(capacity * 3)],
                size: [1, 1, new Float32Array(capacity)],
                color: [2, 4, new Float32Array(capacity * 4)],
            }, null, gl.POINTS);
            return {
                draw(viewProj, scale, positions, sizes, colors, count) {
                    if (!count) return;
                    mesh.update('position', positions);
                    mesh.update('size', sizes);
                    mesh.update('color', colors);
                    program.use({ uViewProj: viewProj, uScale: scale });
                    gl.enable(gl.BLEND);
                    gl.blendFuncSeparate(gl.ONE, gl.ONE, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
                    gl.depthMask(false);
                    mesh.draw(count);
                    gl.depthMask(true);
                    gl.disable(gl.BLEND);
                },
            };
        };

        const emptyVao = gl.createVertexArray();
        track(() => gl.deleteVertexArray(emptyVao));
        let quad = null;

        /** Draws a premultiplied texture into a CSS-pixel rectangle over what is there. */
        r.drawTexture = (texture, x, y, w, h, alpha = 1) => {
            quad ??= r.program(QUAD_VS, QUAD_FS);
            quad.use({ uRect: [x, y, w, h], uRes: [r.width, r.height], uAlpha: alpha, uTex: 0 });
            gl.activeTexture(gl.TEXTURE0);
            gl.bindTexture(gl.TEXTURE_2D, texture);
            gl.disable(gl.DEPTH_TEST);
            gl.enable(gl.BLEND);
            gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
            gl.bindVertexArray(emptyVao);
            gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
            gl.bindVertexArray(null);
            gl.disable(gl.BLEND);
            gl.enable(gl.DEPTH_TEST);
        };

        /** A 2D-painted overlay: paint(ctx) in CSS pixels, repainted only when `key` changes. */
        r.sprite = () => {
            const surface = document.createElement('canvas');
            const texture = gl.createTexture();
            track(() => gl.deleteTexture(texture));
            let painted = null, width = 0, height = 0;
            return {
                paint(key, w, h, paint) {
                    const next = `${key}|${w}|${h}|${r.dpr}`;
                    if (next === painted) return;
                    painted = next;
                    width = w;
                    height = h;
                    surface.width = Math.max(1, Math.round(w * r.dpr));
                    surface.height = Math.max(1, Math.round(h * r.dpr));
                    const ctx = surface.getContext('2d');
                    ctx.setTransform(r.dpr, 0, 0, r.dpr, 0, 0);
                    paint(ctx, w, h);
                    gl.bindTexture(gl.TEXTURE_2D, texture);
                    gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, true);
                    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, surface);
                    gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
                    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
                    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
                    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
                },
                draw(x, y, alpha = 1, scale = 1) {
                    if (painted) r.drawTexture(texture, x, y, width * scale, height * scale, alpha);
                },
            };
        };

        /** Clears the frame and sets depth testing: the start of every draw. */
        r.begin = (color = [0, 0, 0, 0]) => {
            gl.bindFramebuffer(gl.FRAMEBUFFER, null);
            gl.viewport(0, 0, gl.drawingBufferWidth, gl.drawingBufferHeight);
            gl.clearColor(...color);
            gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
            gl.enable(gl.DEPTH_TEST);
            gl.disable(gl.BLEND);
        };

        r.dispose = () => {
            for (const d of disposers) d();
            disposers.clear();
            // A canvas leaving the page hands its context back now (browsers keep only a handful); one that
            // stays may be mounted again, which a lost context would not allow.
            setTimeout(() => { if (!canvas.isConnected) gl.getExtension('WEBGL_lose_context')?.loseContext(); }, 0);
        };
        return r;
    }

    // ---------------------------------------------------------------- loop and input

    /**
     * Calls frame(dt, seconds) on animation frames while the canvas is on screen and the tab visible; a frame
     * returning false sleeps until invalidate(). Resizes and reduced-motion changes wake it.
     */
    function createLoop(canvas, frame) {
        const media = window.matchMedia('(prefers-reduced-motion: reduce)');
        let raf = 0, last = 0, onScreen = true, stopped = false;
        const awake = () => !stopped && onScreen && !document.hidden;
        const schedule = () => { if (!raf && awake()) raf = requestAnimationFrame(tick); };
        function tick(now) {
            raf = 0;
            if (!awake()) { last = 0; return; }
            const dt = last ? Math.min(0.05, (now - last) / 1000) : 1 / 60;
            last = now;
            if (frame(dt, now / 1000) === false) last = 0;
            else schedule();
        }
        const pause = () => { if (raf) cancelAnimationFrame(raf); raf = 0; last = 0; };
        const onVisibility = () => { if (document.hidden) pause(); else schedule(); };
        const intersection = new IntersectionObserver((entries) => {
            onScreen = entries[entries.length - 1].isIntersecting;
            if (onScreen) schedule(); else pause();
        });
        const resize = new ResizeObserver(schedule);
        intersection.observe(canvas);
        resize.observe(canvas);
        document.addEventListener('visibilitychange', onVisibility);
        media.addEventListener('change', schedule);
        schedule();
        return {
            invalidate: schedule,
            reduced: () => media.matches,
            paused: () => !awake(),
            stop() {
                stopped = true;
                pause();
                intersection.disconnect();
                resize.disconnect();
                document.removeEventListener('visibilitychange', onVisibility);
                media.removeEventListener('change', schedule);
            },
        };
    }

    /** Pointer events on a canvas in CSS pixels; returns a detach function that restores its styles. */
    function pointer(canvas, handlers, { touchAction = 'pan-y', cursor = 'grab' } = {}) {
        const before = { touchAction: canvas.style.touchAction, cursor: canvas.style.cursor };
        // A stylesheet that already says how touches behave here wins.
        if (getComputedStyle(canvas).touchAction === 'auto') canvas.style.touchAction = touchAction;
        canvas.style.cursor = cursor;
        let active = null, lastX = 0, lastY = 0;
        const at = (e) => {
            const box = canvas.getBoundingClientRect();
            return { x: e.clientX - box.left, y: e.clientY - box.top, width: box.width, height: box.height };
        };
        const listeners = {
            pointerdown(e) {
                if (e.button > 0) return;
                active = e.pointerId;
                lastX = e.clientX;
                lastY = e.clientY;
                try { canvas.setPointerCapture(e.pointerId); } catch { /* already gone */ }
                canvas.style.cursor = 'grabbing';
                handlers.down?.(at(e));
            },
            pointermove(e) {
                if (e.pointerId === active) {
                    handlers.drag?.(at(e), e.clientX - lastX, e.clientY - lastY);
                    lastX = e.clientX;
                    lastY = e.clientY;
                } else if (active === null) handlers.hover?.(at(e));
            },
            pointerup(e) {
                if (e.pointerId !== active) return;
                active = null;
                canvas.style.cursor = cursor;
                handlers.up?.(at(e));
            },
            pointerleave() { if (active === null) handlers.leave?.(); },
        };
        listeners.pointercancel = listeners.pointerup;
        for (const [type, fn] of Object.entries(listeners)) canvas.addEventListener(type, fn);
        return () => {
            for (const [type, fn] of Object.entries(listeners)) canvas.removeEventListener(type, fn);
            Object.assign(canvas.style, before);
        };
    }

    /** Says why there is no 3D, in the canvas itself, when WebGL2 cannot be had. */
    function fallback(canvas, message) {
        const ctx = canvas.getContext?.('2d');
        if (!ctx) return;
        const w = canvas.clientWidth || 300, h = canvas.clientHeight || 150, ratio = dpr();
        canvas.width = w * ratio;
        canvas.height = h * ratio;
        ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
        ctx.clearRect(0, 0, w, h);
        ctx.font = '14px system-ui, sans-serif';
        ctx.fillStyle = getComputedStyle(canvas).color || '#596075';
        ctx.textAlign = 'center';
        const lines = [''];
        for (const word of message.split(' ')) {
            const next = `${lines[lines.length - 1]} ${word}`.trim();
            if (ctx.measureText(next).width > w - 24 && lines[lines.length - 1]) lines.push(word);
            else lines[lines.length - 1] = next;
        }
        lines.forEach((line, i) => ctx.fillText(line, w / 2, h / 2 + (i - (lines.length - 1) / 2) * 20));
    }

    /** A dark rounded label with light text, readable over any scene in either theme. */
    function pill(ctx, x, y, w, h) {
        ctx.fillStyle = 'rgba(16, 20, 38, 0.82)';
        ctx.beginPath();
        ctx.roundRect(x, y, w, h, Math.min(10, h / 2));
        ctx.fill();
    }

    // ---------------------------------------------------------------- GLB

    const COMPONENTS = {
        5120: [Int8Array, 127], 5121: [Uint8Array, 255], 5122: [Int16Array, 32767],
        5123: [Uint16Array, 65535], 5125: [Uint32Array, 0], 5126: [Float32Array, 0],
    };
    const TYPE_SIZE = { SCALAR: 1, VEC2: 2, VEC3: 3, VEC4: 4, MAT4: 16 };

    function parseGlb(buffer) {
        const view = new DataView(buffer);
        if (view.getUint32(0, true) !== 0x46546c67) throw new Error('Not a GLB file');
        let json = null, bin = null;
        for (let at = 12; at < view.getUint32(8, true);) {
            const length = view.getUint32(at, true), type = view.getUint32(at + 4, true);
            if (type === 0x4e4f534a) json = JSON.parse(new TextDecoder().decode(new Uint8Array(buffer, at + 8, length)));
            else if (type === 0x004e4942) bin = at + 8;
            at += 8 + length;
        }

        const read = (index, asIndex = false) => {
            const accessor = json.accessors[index];
            const bufferView = json.bufferViews[accessor.bufferView];
            const [Type, max] = COMPONENTS[accessor.componentType];
            const size = TYPE_SIZE[accessor.type];
            const stride = bufferView.byteStride || size * Type.BYTES_PER_ELEMENT;
            const start = bin + (bufferView.byteOffset || 0) + (accessor.byteOffset || 0);
            const out = asIndex ? new Uint32Array(accessor.count * size) : new Float32Array(accessor.count * size);
            for (let i = 0; i < accessor.count; i++) {
                const element = new Type(buffer, start + i * stride, size); // glTF aligns accessors to their type
                for (let k = 0; k < size; k++) {
                    out[i * size + k] = accessor.normalized && max ? Math.max(element[k] / max, -1) : element[k];
                }
            }
            return out;
        };

        const primitive = (p, world) => {
            const positions = read(p.attributes.POSITION);
            const normals = p.attributes.NORMAL === undefined ? new Float32Array(positions.length) : read(p.attributes.NORMAL);
            for (let i = 0; i < positions.length; i += 3) {
                positions.set(M.point(world, positions.subarray(i, i + 3)), i);
                const [x, y, z] = normals.subarray(i, i + 3);
                normals.set(V.norm([world[0] * x + world[4] * y + world[8] * z,
                    world[1] * x + world[5] * y + world[9] * z,
                    world[2] * x + world[6] * y + world[10] * z]), i);
            }
            const count = positions.length / 3;
            const colors = new Float32Array(count * 4).fill(1);
            if (p.attributes.COLOR_0 !== undefined) {
                const source = read(p.attributes.COLOR_0);
                const size = source.length / count;
                for (let i = 0; i < count; i++) colors.set(source.subarray(i * size, i * size + size), i * 4);
            }
            const indices = p.indices === undefined ? Uint32Array.from({ length: count }, (_, i) => i) : read(p.indices, true);
            const material = json.materials?.[p.material] ?? {};
            const strength = material.extensions?.KHR_materials_emissive_strength?.emissiveStrength ?? 1;
            return {
                positions, normals, colors, indices,
                color: (material.pbrMetallicRoughness?.baseColorFactor ?? [1, 1, 1, 1]).slice(0, 3),
                emissive: (material.emissiveFactor ?? [0, 0, 0]).map((v) => v * strength),
                material: material.name ?? '',
            };
        };

        const nodes = [], byName = {};
        const visit = (index, parent) => {
            const node = json.nodes[index];
            const local = node.matrix ? new Float32Array(node.matrix) : M.fromTRS(node.translation, node.rotation, node.scale);
            const world = M.mul(parent, local);
            const entry = {
                name: node.name ?? `node${index}`,
                position: [world[12], world[13], world[14]],
                primitives: node.mesh === undefined ? [] : json.meshes[node.mesh].primitives.map((p) => primitive(p, world)),
            };
            nodes.push(entry);
            byName[entry.name] = entry;
            for (const child of node.children ?? []) visit(child, world);
        };
        for (const root of json.scenes[json.scene ?? 0].nodes) visit(root, M.identity());
        return { nodes, byName };
    }

    const models = new Map();
    /** Fetches and reads a GLB once per URL; vertices come back in world space. */
    function loadGlb(url) {
        if (!models.has(url)) {
            const load = fetch(url)
                .then((response) => {
                    if (!response.ok) throw new Error(`HTTP ${response.status} for ${url}`);
                    return response.arrayBuffer();
                })
                .then(parseGlb);
            load.catch(() => models.delete(url));
            models.set(url, load);
        }
        return models.get(url);
    }

    window.powatchGL3 = { V, M, orbitEye, fitDistance, createRenderer, createLoop, pointer, fallback, pill, parseGlb, loadGlb };
})();
