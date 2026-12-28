// hologram.js
// Turns one snapshot into a little hologram: depth is estimated on this device (sensing/depth-worker.js)
// and the picture becomes a point cloud pushed out by that depth, to look around by dragging. The
// picture is only fetched and read here; nothing is sent anywhere. Uses gl-lite.js.
(() => {
    'use strict';

    const GRID = 360; // points along the longer side
    const INPUT = 768; // longest side handed to the model
    const DEPTH = 0.95;
    const DISTANCE = 4;

    const scenes = new Map();
    const withGl = (fn) => (window.powatchGL3 ? fn() : window.powatchLoader.ensure(['js/three/gl-lite.js']).then(fn));
    let depthCall = null;
    let measureCtx = null;

    const VS = `#version 300 es
layout(location=0) in vec3 aPos;
layout(location=1) in vec3 aColor;
uniform mat4 uViewProj;
uniform float uSize, uScale, uReveal;
out vec3 vColor;
out float vHeight;
void main() {
    float z = aPos.z * uReveal;
    float flatten = (${DISTANCE.toFixed(1)} - z) / (${DISTANCE.toFixed(1)} - aPos.z);
    gl_Position = uViewProj * vec4(aPos.xy * flatten, z, 1.0);
    gl_PointSize = clamp(uSize * uScale / gl_Position.w, 1.0, 24.0);
    vColor = aColor;
    vHeight = aPos.y;
}`;

    const FS = `#version 300 es
precision mediump float;
uniform float uTime;
in vec3 vColor;
in float vHeight;
out vec4 fragColor;
void main() {
    if (length(gl_PointCoord - 0.5) > 0.56) discard;
    float scan = 0.93 + 0.07 * sin(vHeight * 150.0 - uTime * 4.0);
    float sweep = smoothstep(0.08, 0.0, abs(vHeight - (fract(uTime * 0.12) * 3.0 - 1.5))) * 0.25;
    vec3 color = mix(vColor, vColor * vec3(0.7, 1.05, 1.2) + vec3(0.0, 0.03, 0.07), 0.55) * scan + vec3(0.1, 0.5, 0.7) * sweep;
    fragColor = vec4(color, 1.0);
}`;

    // ---------------------------------------------------------------- picture and depth

    const fail = (reason) => Object.assign(new Error(reason), { plain: true });

    async function loadPicture(url) {
        let response;
        try {
            // Same-origin API reads reuse the BFF session cookie; cross-origin SAS reads bypass cached no-CORS <img> entries.
            const sameOrigin = new URL(url, location.href).origin === location.origin;
            response = await fetch(url, sameOrigin
                ? { credentials: 'same-origin', cache: 'no-store' }
                : { mode: 'cors', credentials: 'omit', cache: 'no-store' });
        } catch {
            throw fail('The snapshot could not be downloaded. Its storage may not allow this page to read it (CORS), or you are offline.');
        }
        if (!response.ok) throw fail(`The snapshot could not be downloaded (HTTP ${response.status}). Its link may have expired.`);
        try {
            return await createImageBitmap(await response.blob());
        } catch {
            throw fail('The snapshot is not a picture this browser can read.');
        }
    }

    const sized = (width, height, longest) => {
        const k = longest / Math.max(width, height);
        return [Math.max(2, Math.round(width * k)), Math.max(2, Math.round(height * k))];
    };

    async function estimate(bitmap) {
        if (!window.powatchWorkerRpc) await window.powatchLoader.ensure(['js/worker-rpc.js']);
        depthCall ??= window.powatchWorkerRpc('sensing/depth-worker.js', 'depth');
        depthCall.keep();
        try {
            const run = () => depthCall({ type: 'depth', bitmap }, [bitmap]);
            return await (window.powatchWorkerRpc.gpu ? window.powatchWorkerRpc.gpu.run(run) : run());
        } finally {
            depthCall.releaseAfter(window.powatchWorkerRpc.IDLE_MS);
        }
    }

    /** Points for a w×h grid: colour from the picture, distance from the depth map (larger is nearer). */
    function cloud(picture, depth) {
        const [w, h] = sized(picture.width, picture.height, GRID);
        const surface = document.createElement('canvas');
        surface.width = w;
        surface.height = h;
        const ctx = surface.getContext('2d', { willReadFrequently: true });
        ctx.drawImage(picture, 0, 0, w, h);
        const pixels = ctx.getImageData(0, 0, w, h).data;

        const sorted = depth.depth.filter((_, i) => i % 17 === 0).sort();
        const low = sorted[Math.floor(sorted.length * 0.02)], high = sorted[Math.floor(sorted.length * 0.98)];
        const range = Math.max(1e-6, high - low);

        const positions = new Float32Array(w * h * 3), colors = new Float32Array(w * h * 3);
        const halfW = w / h;
        for (let y = 0, n = 0; y < h; y++) {
            const row = Math.min(depth.height - 1, Math.floor((y + 0.5) / h * depth.height));
            for (let x = 0; x < w; x++, n += 3) {
                const column = Math.min(depth.width - 1, Math.floor((x + 0.5) / w * depth.width));
                const d = Math.max(0, Math.min(1, (depth.depth[row * depth.width + column] - low) / range));
                const z = (d - 0.45) * DEPTH;
                // Spread by distance so the view from the front is exactly the picture.
                const spread = (DISTANCE - z) / DISTANCE;
                positions[n] = ((x + 0.5) / w * 2 - 1) * halfW * spread;
                positions[n + 1] = (1 - (y + 0.5) / h * 2) * spread;
                positions[n + 2] = z;
                for (let k = 0; k < 3; k++) colors[n + k] = pixels[(y * w + x) * 4 + k] / 255;
            }
        }
        return { positions, colors, halfW, spacing: 2 / h };
    }

    // ---------------------------------------------------------------- scene

    function build(state) {
        const r = state.r, gl = r.gl;
        state.program = r.program(VS, FS);
        state.glow = r.glowPoints(96);
        state.label = r.sprite();
        state.mesh = state.cloud
            ? r.mesh({ position: [0, 3, state.cloud.positions], color: [1, 3, state.cloud.colors] }, null, gl.POINTS)
            : null;
    }

    function progressText() {
        const load = window.powatchModels?.snapshot().find((s) => s.name === 'depth');
        if (load?.phase === 'downloading') {
            return load.total ? `Downloading the depth model… ${Math.round(load.loaded / load.total * 100)}%` : 'Downloading the depth model…';
        }
        return load?.phase === 'ready' ? 'Measuring depth…' : 'Preparing the hologram…';
    }

    function paintMessage(state, text) {
        const r = state.r, width = Math.min(r.width - 16, 320);
        measureCtx ??= document.createElement('canvas').getContext('2d');
        measureCtx.font = '13px system-ui, sans-serif';
        const lines = [''];
        for (const word of text.split(' ')) {
            const next = `${lines[lines.length - 1]} ${word}`.trim();
            if (measureCtx.measureText(next).width > width - 20 && lines[lines.length - 1]) lines.push(word);
            else lines[lines.length - 1] = next;
        }
        const height = lines.length * 18 + 14;
        state.label.paint(text, width, height, (ctx) => {
            window.powatchGL3.pill(ctx, 0, 0, width, height);
            ctx.fillStyle = '#ffffff';
            ctx.font = '13px system-ui, sans-serif';
            ctx.textAlign = 'center';
            ctx.textBaseline = 'middle';
            lines.forEach((line, i) => ctx.fillText(line, width / 2, 16 + i * 18));
        });
        state.label.draw((r.width - width) / 2, (r.height - height) / 2);
    }

    function draw(state, dt, seconds) {
        const gl3 = window.powatchGL3, { M } = gl3;
        const r = state.r, gl = r.gl;
        if (!r.resize()) return false;
        const reduced = state.loop?.reduced() ?? false;
        // A dark stage in either theme: light shows as light, and gaps at depth edges stay quiet.
        r.begin([0.035, 0.05, 0.1, 1]);
        if (!state.mesh) {
            const msg = state.error ?? progressText();
            paintMessage(state, msg);
            if (state.error) return false;
            if (msg !== state.lastMsg) {
                state.lastMsg = msg;
                state.nextMsgCheck = seconds + 0.25;
            }
            if (!state.msgTimer) {
                state.msgTimer = setTimeout(() => {
                    state.msgTimer = 0;
                    state.loop?.invalidate();
                }, 250);
            }
            return false;
        }
        if (state.msgTimer) { clearTimeout(state.msgTimer); state.msgTimer = 0; }
        state.reveal = reduced ? 1 : Math.min(1, state.reveal + dt / 1.4);
        if (!reduced && !state.dragging) state.sway += dt;
        const { halfW, spacing } = state.cloud;
        const aspect = r.width / r.height;
        const fovy = 2 * Math.atan(Math.max(1.24, halfW * 1.08 / aspect) / DISTANCE);
        const yaw = state.yaw + (reduced ? 0 : Math.sin(state.sway * 0.7) * 0.22);
        const pitch = state.pitch + (reduced ? 0 : Math.sin(state.sway * 0.43) * 0.05);
        const eye = gl3.orbitEye([0, 0, 0], yaw, pitch, DISTANCE);
        const viewProj = M.mul(M.perspective(fovy, aspect, 0.2, 20), M.lookAt(eye, [0, 0, 0]));
        const scale = gl.drawingBufferHeight / (2 * Math.tan(fovy / 2));
        const eased = state.reveal * state.reveal * (3 - 2 * state.reveal);
        state.program.use({ uViewProj: viewProj, uScale: scale, uSize: spacing * 1.9, uReveal: eased, uTime: reduced ? 2 : seconds });
        state.mesh.draw();

        // The projector pad under the picture.
        const positions = new Float32Array(288), sizes = new Float32Array(96), colors = new Float32Array(384);
        for (let i = 0; i < 96; i++) {
            const a = i / 96 * Math.PI * 2 + (reduced ? 0 : seconds * 0.2);
            positions.set([Math.cos(a) * halfW * 0.85, -1.14, Math.sin(a) * 0.42], i * 3);
            sizes[i] = i % 8 === 0 ? 0.11 : 0.05;
            colors.set([0.25, 0.8, 1, 0.8], i * 4);
        }
        state.glow.draw(viewProj, scale, positions, sizes, colors, 96);
        return !reduced || state.dragging;
    }

    // ---------------------------------------------------------------- API

    function release(canvas) {
        const state = scenes.get(canvas);
        if (!state) return;
        scenes.delete(canvas);
        if (state.msgTimer) { clearTimeout(state.msgTimer); state.msgTimer = 0; }
        state.cancel();
        state.loop?.stop();
        state.detach?.();
        canvas.removeEventListener('webglcontextlost', state.onLost);
        canvas.removeEventListener('webglcontextrestored', state.onRestored);
        state.r?.dispose();
    }

    async function open(canvas, imageUrl) {
        if (!canvas) return { ok: false, reason: 'There is nowhere to draw the hologram.' };
        release(canvas);
        const gl3 = window.powatchGL3;
        const r = gl3.createRenderer(canvas);
        if (!r) {
            const reason = 'This browser cannot draw 3D (WebGL2 is not available).';
            gl3.fallback(canvas, reason);
            return { ok: false, reason };
        }
        let cancel;
        const cancelled = new Promise((_, reject) => { cancel = () => reject(fail('Closed before the hologram was ready.')); });
        cancelled.catch(() => { });
        const state = { r, cancel, cloud: null, error: null, reveal: 0, sway: 0, yaw: 0, pitch: 0, dragging: false };
        scenes.set(canvas, state);
        build(state);
        state.detach = gl3.pointer(canvas, {
            down: () => { state.dragging = true; },
            drag: (_, dx, dy) => {
                state.yaw = Math.max(-0.75, Math.min(0.75, state.yaw - dx * 0.007));
                state.pitch = Math.max(-0.45, Math.min(0.45, state.pitch + dy * 0.005));
                state.loop.invalidate();
            },
            up: () => { state.dragging = false; state.loop.invalidate(); },
        });
        state.onLost = (e) => e.preventDefault();
        state.onRestored = () => {
            const again = gl3.createRenderer(canvas);
            if (!again) return;
            state.r = again;
            build(state);
            state.loop.invalidate();
        };
        canvas.addEventListener('webglcontextlost', state.onLost);
        canvas.addEventListener('webglcontextrestored', state.onRestored);
        state.loop = gl3.createLoop(canvas, (dt, seconds) => draw(state, dt, seconds));

        let picture = null;
        try {
            picture = await Promise.race([loadPicture(imageUrl), cancelled]);
            const [w, h] = sized(picture.width, picture.height, Math.min(INPUT, Math.max(picture.width, picture.height)));
            const input = await createImageBitmap(picture, { resizeWidth: w, resizeHeight: h, resizeQuality: 'high' });
            const depth = await Promise.race([estimate(input), cancelled]);
            state.cloud = cloud(picture, depth);
            state.mesh = state.r.mesh({ position: [0, 3, state.cloud.positions], color: [1, 3, state.cloud.colors] }, null, state.r.gl.POINTS);
            state.loop.invalidate();
            return { ok: true, reason: '' };
        } catch (err) {
            const reason = err?.plain ? err.message : `The depth model could not run on this device (${err?.message ?? err}).`;
            if (scenes.get(canvas) === state) {
                state.error = reason;
                state.loop.invalidate();
            }
            return { ok: false, reason };
        } finally {
            picture?.close();
        }
    }

    window.powatchHologram = {
        open: (canvas, imageUrl) => withGl(() => open(canvas, imageUrl)),
        release: (canvas) => withGl(() => release(canvas)),
    };
})();
