// companion.js
// A soft-bodied creature (models/companion.glb, built by scripts/blender/build_assets.py) that lives on
// the room's motion: it wobbles (shape matching plus edge springs), hops and looks about when there is
// movement, naps after half a minute of quiet and squishes when poked or dragged. Uses gl-lite.js.
(() => {
    'use strict';

    const MODEL = 'models/companion.glb';
    const NAP_AFTER = 30; // seconds of quiet
    const QUIET = 0.08;
    const STIR = 0.15;
    const STEP = 1 / 120;
    const GRAVITY = 9;
    const TARGET = [0, 1.12, 0];
    const FOVY = 0.5;
    const PITCH = 0.17;

    const scenes = new Map();
    const withGl = (fn) => (window.powatchGL3 ? fn() : window.powatchLoader.ensure(['js/three/gl-lite.js']).then(fn));
    const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));
    const clock = () => performance.now() / 1000;

    // ---------------------------------------------------------------- rotation extraction

    /** Turns quaternion q towards the rotation part of the column matrix a (Mueller et al. 2016). */
    function rotationFrom(a, q, iterations) {
        for (let i = 0; i < iterations; i++) {
            const m = matrixOf(q);
            let ox = 0, oy = 0, oz = 0, dot = 0;
            for (let c = 0; c < 9; c += 3) {
                ox += m[c + 1] * a[c + 2] - m[c + 2] * a[c + 1];
                oy += m[c + 2] * a[c] - m[c] * a[c + 2];
                oz += m[c] * a[c + 1] - m[c + 1] * a[c];
                dot += m[c] * a[c] + m[c + 1] * a[c + 1] + m[c + 2] * a[c + 2];
            }
            const s = 1 / (Math.abs(dot) + 1e-9);
            ox *= s; oy *= s; oz *= s;
            const w = Math.hypot(ox, oy, oz);
            if (w < 1e-7) break;
            const h = Math.sin(w / 2) / w, ax = ox * h, ay = oy * h, az = oz * h, aw = Math.cos(w / 2);
            const [x, y, z, r] = q;
            q[0] = aw * x + ax * r + ay * z - az * y;
            q[1] = aw * y - ax * z + ay * r + az * x;
            q[2] = aw * z + ax * y - ay * x + az * r;
            q[3] = aw * r - ax * x - ay * y - az * z;
            normalise(q);
        }
        return q;
    }

    function normalise(q) {
        const l = Math.hypot(q[0], q[1], q[2], q[3]) || 1;
        q[0] /= l; q[1] /= l; q[2] /= l; q[3] /= l;
    }

    /** Column-major 3x3. */
    function matrixOf([x, y, z, w]) {
        return [1 - 2 * (y * y + z * z), 2 * (x * y + z * w), 2 * (x * z - y * w),
            2 * (x * y - z * w), 1 - 2 * (x * x + z * z), 2 * (y * z + x * w),
            2 * (x * z + y * w), 2 * (y * z - x * w), 1 - 2 * (x * x + y * y)];
    }

    // ---------------------------------------------------------------- soft body

    function softBody(part) {
        const vertices = part.positions.length / 3;
        const particleOf = new Uint32Array(vertices);
        const seen = new Map(), rest = [];
        for (let i = 0; i < vertices; i++) {
            const p = part.positions.subarray(i * 3, i * 3 + 3);
            const key = `${Math.round(p[0] * 1e4)},${Math.round(p[1] * 1e4)},${Math.round(p[2] * 1e4)}`;
            let n = seen.get(key);
            if (n === undefined) {
                n = rest.length / 3;
                seen.set(key, n);
                rest.push(p[0], p[1], p[2]);
            }
            particleOf[i] = n;
        }
        const count = rest.length / 3;
        const edgeSet = new Set(), edges = [], lengths = [];
        for (let t = 0; t < part.indices.length; t += 3) {
            for (let k = 0; k < 3; k++) {
                const a = particleOf[part.indices[t + k]], b = particleOf[part.indices[t + (k + 1) % 3]];
                const key = a < b ? a * count + b : b * count + a;
                if (a === b || edgeSet.has(key)) continue;
                edgeSet.add(key);
                edges.push(a, b);
                lengths.push(Math.hypot(rest[a * 3] - rest[b * 3], rest[a * 3 + 1] - rest[b * 3 + 1], rest[a * 3 + 2] - rest[b * 3 + 2]));
            }
        }
        const centre = [0, 0, 0];
        for (let i = 0; i < count; i++) for (let k = 0; k < 3; k++) centre[k] += rest[i * 3 + k] / count;
        const shape = new Float32Array(count * 3), pull = new Float32Array(count);
        let top = 0;
        for (let i = 0; i < count; i++) top = Math.max(top, rest[i * 3 + 1]);
        for (let i = 0; i < count; i++) {
            for (let k = 0; k < 3; k++) shape[i * 3 + k] = rest[i * 3 + k] - centre[k];
            const ear = clamp((rest[i * 3 + 1] / top - 0.7) / 0.25, 0, 1);
            pull[i] = 0.1 - ear * 0.065; // ears hold their shape less, so they flop
        }
        return {
            count, particleOf, edges: Uint32Array.from(edges), lengths: Float32Array.from(lengths), shape, pull, centre,
            x: Float32Array.from(rest), prev: Float32Array.from(rest), v: new Float32Array(count * 3),
            q: [0, 0, 0, 1], c: centre.slice(), grounded: true, height: 0, energy: 0,
        };
    }

    function step(state, h) {
        const body = state.body, { count, x, prev, v, shape, pull } = body;
        const damping = Math.exp(-(state.loop.reduced() ? 9 : 2.2) * h);
        let cx = 0, cz = 0;
        for (let i = 0; i < count; i++) { cx += x[i * 3]; cz += x[i * 3 + 2]; }
        const homeX = -cx / count * 16 * h, homeZ = -cz / count * 16 * h;
        for (let i = 0; i < count * 3; i += 3) {
            v[i] = (v[i] + homeX) * damping;
            v[i + 1] = (v[i + 1] - GRAVITY * h) * damping;
            v[i + 2] = (v[i + 2] + homeZ) * damping;
            for (let k = 0; k < 3; k++) { prev[i + k] = x[i + k]; x[i + k] += v[i + k] * h; }
        }

        // Shape matching: the best rigid fit of the rest shape, steered upright towards where it looks.
        const c = [0, 0, 0];
        for (let i = 0; i < count; i++) for (let k = 0; k < 3; k++) c[k] += x[i * 3 + k];
        for (let k = 0; k < 3; k++) c[k] /= count;
        const a = [0, 0, 0, 0, 0, 0, 0, 0, 0];
        for (let i = 0; i < count * 3; i += 3) {
            const px = x[i] - c[0], py = x[i + 1] - c[1], pz = x[i + 2] - c[2];
            const qx = shape[i], qy = shape[i + 1], qz = shape[i + 2];
            a[0] += px * qx; a[1] += py * qx; a[2] += pz * qx;
            a[3] += px * qy; a[4] += py * qy; a[5] += pz * qy;
            a[6] += px * qz; a[7] += py * qz; a[8] += pz * qz;
        }
        rotationFrom(a, body.q, 3);
        const hy = state.yaw / 2, hp = state.tilt / 2;
        const want = [Math.cos(hy) * Math.sin(hp), Math.sin(hy) * Math.cos(hp), -Math.sin(hy) * Math.sin(hp), Math.cos(hy) * Math.cos(hp)];
        const sign = body.q[0] * want[0] + body.q[1] * want[1] + body.q[2] * want[2] + body.q[3] * want[3] < 0 ? -1 : 1;
        for (let k = 0; k < 4; k++) body.q[k] += (want[k] * sign - body.q[k]) * 0.12;
        normalise(body.q);
        const m = matrixOf(body.q);
        const sy = clamp(1 + state.squash, 0.65, 1.4), sxz = 1 / Math.sqrt(sy);
        for (let i = 0, p = 0; i < count; i++, p += 3) {
            const qx = shape[p] * sxz, qy = shape[p + 1] * sy, qz = shape[p + 2] * sxz;
            const s = pull[i];
            x[p] += (c[0] + m[0] * qx + m[3] * qy + m[6] * qz - x[p]) * s;
            x[p + 1] += (c[1] + m[1] * qx + m[4] * qy + m[7] * qz - x[p + 1]) * s;
            x[p + 2] += (c[2] + m[2] * qx + m[5] * qy + m[8] * qz - x[p + 2]) * s;
        }

        // Springs keep the skin smooth and carry ripples.
        const { edges, lengths } = body;
        for (let e = 0; e < lengths.length; e++) {
            const i = edges[e * 2] * 3, j = edges[e * 2 + 1] * 3;
            const dx = x[j] - x[i], dy = x[j + 1] - x[i + 1], dz = x[j + 2] - x[i + 2];
            const d = Math.sqrt(dx * dx + dy * dy + dz * dz);
            if (d < 1e-6) continue;
            const k = (d - lengths[e] * (dy * dy > 0.5 * d * d ? sy : sxz)) / d * 0.22;
            x[i] += dx * k; x[i + 1] += dy * k; x[i + 2] += dz * k;
            x[j] -= dx * k; x[j + 1] -= dy * k; x[j + 2] -= dz * k;
        }

        const grab = state.grab;
        if (grab) {
            for (let n = 0; n < grab.ids.length; n++) {
                const p = grab.ids[n] * 3, w = grab.weights[n] * 0.14;
                for (let k = 0; k < 3; k++) x[p + k] += (grab.from[n * 3 + k] + grab.delta[k] - x[p + k]) * w;
            }
            // Its seat sticks to the floor while held, so a drag stretches it rather than sliding it.
            for (let p = 0; p < count * 3; p += 3) {
                const w = (0.45 - shape[p + 1] - body.centre[1]) * 0.25;
                if (w <= 0) continue;
                for (let k = 0; k < 3; k++) x[p + k] += (shape[p + k] + body.centre[k] - x[p + k]) * w;
            }
        }

        let lowest = Infinity, energy = 0, landing = 0;
        for (let p = 0; p < count * 3; p += 3) {
            if (x[p + 1] < 0) {
                landing = Math.min(landing, v[p + 1]);
                x[p + 1] = 0;
                x[p] += (prev[p] - x[p]) * 0.5;
                x[p + 2] += (prev[p + 2] - x[p + 2]) * 0.5;
            }
            lowest = Math.min(lowest, x[p + 1]);
            for (let k = 0; k < 3; k++) v[p + k] = clamp((x[p + k] - prev[p + k]) / h, -12, 12);
            energy += v[p] * v[p] + v[p + 1] * v[p + 1] + v[p + 2] * v[p + 2];
        }
        const grounded = lowest < 0.02;
        if (grounded && !body.grounded && landing < -0.6) state.squashSpeed += Math.max(landing, -3.5) * 0.8;
        body.grounded = grounded;
        body.height = lowest;
        body.energy = energy / count;
        body.c = c;
    }

    function impulse(body, velocity) {
        for (let p = 0; p < body.count * 3; p += 3) for (let k = 0; k < 3; k++) body.v[p + k] += velocity[k];
    }

    // ---------------------------------------------------------------- features that ride on the skin

    /** Binds a rigid part (eye, mouth, foot…) to the skin around it. */
    function bind(body, parts) {
        const at = [0, 0, 0];
        let n = 0;
        for (const part of parts) {
            for (let i = 0; i < part.positions.length; i += 3, n++) for (let k = 0; k < 3; k++) at[k] += part.positions[i + k];
        }
        for (let k = 0; k < 3; k++) at[k] /= n;
        const rest = body.x;
        const distance = (i) => (rest[i * 3] - at[0]) ** 2 + (rest[i * 3 + 1] - at[1]) ** 2 + (rest[i * 3 + 2] - at[2]) ** 2;
        const ids = Array.from({ length: body.count }, (_, i) => i).sort((a, b) => distance(a) - distance(b)).slice(0, 36);
        const origin = [0, 0, 0];
        for (const i of ids) for (let k = 0; k < 3; k++) origin[k] += rest[i * 3 + k] / ids.length;
        const offsets = new Float32Array(ids.length * 3);
        ids.forEach((i, j) => { for (let k = 0; k < 3; k++) offsets[j * 3 + k] = rest[i * 3 + k] - origin[k]; });
        return { ids, origin, offsets, q: [0, 0, 0, 1] };
    }

    function follow(body, feature, extra) {
        const { ids, offsets, origin } = feature.binding;
        const c = [0, 0, 0], a = [0, 0, 0, 0, 0, 0, 0, 0, 0];
        for (const i of ids) for (let k = 0; k < 3; k++) c[k] += body.x[i * 3 + k] / ids.length;
        for (let j = 0; j < ids.length; j++) {
            const i = ids[j];
            for (let col = 0; col < 3; col++) {
                for (let k = 0; k < 3; k++) a[col * 3 + k] += (body.x[i * 3 + k] - c[k]) * offsets[j * 3 + col];
            }
        }
        const m = matrixOf(rotationFrom(a, feature.binding.q, 4));
        const shift = [0, 1, 2].map((k) => c[k] + m[k] * extra[0] + m[3 + k] * extra[1] + m[6 + k] * extra[2]);
        feature.model = new Float32Array([
            m[0], m[1], m[2], 0, m[3], m[4], m[5], 0, m[6], m[7], m[8], 0,
            shift[0] - (m[0] * origin[0] + m[3] * origin[1] + m[6] * origin[2]),
            shift[1] - (m[1] * origin[0] + m[4] * origin[1] + m[7] * origin[2]),
            shift[2] - (m[2] * origin[0] + m[5] * origin[1] + m[8] * origin[2]), 1]);
    }

    function skin(state) {
        const body = state.body, { positions, normals, part } = state.skin;
        for (let i = 0; i < body.particleOf.length; i++) {
            const p = body.particleOf[i] * 3;
            positions[i * 3] = body.x[p];
            positions[i * 3 + 1] = body.x[p + 1];
            positions[i * 3 + 2] = body.x[p + 2];
        }
        const n = state.particleNormals.fill(0), x = body.x;
        for (let t = 0; t < part.indices.length; t += 3) {
            const a = body.particleOf[part.indices[t]] * 3, b = body.particleOf[part.indices[t + 1]] * 3, c = body.particleOf[part.indices[t + 2]] * 3;
            const ux = x[b] - x[a], uy = x[b + 1] - x[a + 1], uz = x[b + 2] - x[a + 2];
            const vx = x[c] - x[a], vy = x[c + 1] - x[a + 1], vz = x[c + 2] - x[a + 2];
            const nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
            for (const p of [a, b, c]) { n[p] += nx; n[p + 1] += ny; n[p + 2] += nz; }
        }
        for (let i = 0; i < body.particleOf.length; i++) {
            const p = body.particleOf[i] * 3;
            const l = Math.hypot(n[p], n[p + 1], n[p + 2]) || 1;
            normals[i * 3] = n[p] / l;
            normals[i * 3 + 1] = n[p + 1] / l;
            normals[i * 3 + 2] = n[p + 2] / l;
        }
        state.mesh.update('position', positions);
        state.mesh.update('normal', normals);
    }

    // ---------------------------------------------------------------- behaviour

    function cue(pan, energy) {
        window.powatchCues?.play('animal:creature', clamp(pan, -1, 1), 0.3, clamp(energy, 0, 1));
    }

    function hop(state, strength) {
        if (!state.body || state.loop.reduced()) return;
        impulse(state.body, [0, strength, 0]);
        state.squashSpeed += 1.6;
    }

    function scheduleNap(state) {
        clearTimeout(state.napTimer);
        // Wakes a sleeping loop (reduced motion) when the nap is due.
        state.napTimer = setTimeout(() => state.loop.invalidate(), Math.max(0, state.lastActive + NAP_AFTER - clock()) * 1000 + 100);
    }

    function stir(state, energy, pan = 0) {
        state.lastActive = clock();
        scheduleNap(state);
        if (!state.asleep) return false;
        state.asleep = false;
        cue(pan, energy);
        hop(state, 2.6);
        return true;
    }

    function update(state, dt, now) {
        const reduced = state.loop.reduced();
        const body = state.body;
        if (!state.asleep && now - state.lastActive > NAP_AFTER && !state.grab) state.asleep = true;
        state.motion *= Math.exp(-dt / 5);

        if (!state.asleep && !reduced && body.grounded && state.motion > 0.3 && now > state.nextHop) {
            hop(state, 1.7 + state.motion * 1.9);
            state.nextHop = now + 1.9 - state.motion;
        }
        if (!state.asleep && state.motion > 0.2 && now > state.nextLook) {
            state.lookSide = -(state.lookSide || 1);
            state.lookAt = state.lookSide * (0.35 + Math.random() * 0.65);
            state.nextLook = now + 1.1 + Math.random() * 1.6;
        } else if (!state.asleep && state.motion <= 0.2 && now > state.nextLook) {
            state.lookAt = state.people > 0 ? (Math.random() - 0.5) * 0.8 : 0;
            state.nextLook = now + 2.5 + Math.random() * 3;
        }
        const gaze = state.asleep ? 0 : state.hover ?? state.lookAt;
        const ease = reduced ? 1 : 1 - Math.exp(-dt * 5);
        state.gaze += (gaze - state.gaze) * ease;
        state.yaw = state.gaze * 0.42;
        state.tilt += ((state.asleep ? 0.12 : 0) - state.tilt) * ease;

        const breathing = reduced ? 0 : Math.sin(now * (state.asleep ? 1.7 : 2.6)) * (state.asleep ? 0.04 : 0.012);
        const rest = (state.asleep ? -0.07 : 0) + breathing;
        const steps = Math.max(1, Math.round(dt / STEP));
        for (let i = 0; i < steps; i++) {
            state.squashSpeed += ((rest - state.squash) * 190 - state.squashSpeed * (reduced ? 22 : 8)) * STEP;
            state.squash += state.squashSpeed * STEP;
            step(state, STEP);
        }
        if (now > state.nextBlink) { state.blinkUntil = now + 0.13; state.nextBlink = now + 2.5 + Math.random() * 4; }
    }

    // ---------------------------------------------------------------- scene

    function build(state) {
        const gl3 = window.powatchGL3, r = state.r;
        state.lit = r.lit();
        state.zzz = r.sprite();
        state.status = r.sprite();
        const positions = [0, 0, 0], normals = [0, 1, 0], colors = [0, 0, 0, 1], indices = [];
        for (let i = 0; i <= 32; i++) {
            const a = i / 32 * Math.PI * 2;
            positions.push(Math.cos(a), 0, Math.sin(a));
            normals.push(0, 1, 0);
            colors.push(0, 0, 0, 1);
            if (i < 32) indices.push(0, i + 2, i + 1);
        }
        state.disc = r.litMesh({ positions: new Float32Array(positions), normals: new Float32Array(normals), indices: new Uint32Array(indices) });
        state.body = null;
        gl3.loadGlb(MODEL).then((model) => {
            if (state.released || state.r !== r) return;
            const part = model.byName.Body.primitives[0];
            state.body = softBody(part);
            state.skin = { part, positions: part.positions.slice(), normals: part.normals.slice() };
            state.particleNormals = new Float32Array(state.body.count * 3);
            state.mesh = r.litMesh(part);
            state.features = model.nodes.filter((n) => n.name !== 'Body' && n.primitives.length).map((n) => ({
                name: n.name,
                binding: bind(state.body, n.primitives),
                parts: n.primitives.map((p) => ({ ...p, mesh: r.litMesh(p) })),
                model: null,
            }));
            state.loop?.invalidate();
        }).catch((err) => {
            console.warn('companion: model did not load', err);
            state.failed = true;
            state.loop?.invalidate();
        });
    }

    function camera(state) {
        const gl3 = window.powatchGL3, { M } = gl3, r = state.r;
        const aspect = r.width / r.height;
        const distance = gl3.fitDistance(1.6, 1.42, FOVY, aspect) + 0.9;
        const eye = gl3.orbitEye(TARGET, 0, PITCH, distance);
        const viewProj = M.mul(M.perspective(FOVY, aspect, 0.3, distance + 12), M.lookAt(eye, TARGET));
        state.camera = { eye, viewProj, aspect, distance };
        return state.camera;
    }

    function draw(state, dt) {
        const gl3 = window.powatchGL3, { M } = gl3;
        const r = state.r, gl = r.gl, now = clock();
        if (!r.resize()) return false;
        r.begin();
        if (!state.body) {
            const text = state.failed ? 'The companion could not be loaded.' : 'Waking up…';
            const w = Math.min(r.width - 16, 250);
            state.status.paint(text, w, 30, (ctx) => {
                gl3.pill(ctx, 0, 0, w, 30);
                ctx.fillStyle = '#ffffff';
                ctx.font = '13px system-ui, sans-serif';
                ctx.textAlign = 'center';
                ctx.textBaseline = 'middle';
                ctx.fillText(text, w / 2, 16, w - 12);
            });
            state.status.draw((r.width - w) / 2, r.height / 2 - 15);
            return !state.failed;
        }

        update(state, dt, now);
        skin(state);
        const { eye, viewProj } = camera(state);
        state.lit.use({
            uViewProj: viewProj, uCamPos: eye, uSunDir: gl3.V.norm([-0.45, 0.8, 0.6]), uSunColor: [0.72, 0.68, 0.66],
            uSky: [0.5, 0.52, 0.66], uGround: [0.24, 0.18, 0.26], uRim: 0.35, uSpec: 0.12,
        });

        const body = state.body, lift = clamp(body.height, 0, 1.5);
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
        gl.depthMask(false);
        for (const [radius, alpha] of [[1.25, 0.13], [0.95, 0.17]]) {
            const s = radius * (1 - lift * 0.3);
            state.lit.set({ uModel: M.place([body.c[0], 0, body.c[2]], 0, [s, 1, s * 0.8]), uColor: [0, 0, 0], uRim: 0, uSpec: 0, uOpacity: alpha * (1 - lift * 0.4) });
            state.disc.draw();
        }
        gl.depthMask(true);
        gl.disable(gl.BLEND);

        state.lit.set({ uModel: M.identity(), uColor: state.skin.part.color, uEmissive: [0.012, 0.008, 0.03], uRim: 0.35, uSpec: 0.12, uOpacity: 1 });
        state.mesh.draw();

        const closed = state.asleep || now < state.blinkUntil;
        const gazeX = clamp(state.gaze, -1, 1) * 0.04;
        for (const feature of state.features) {
            const eyeball = feature.name.startsWith('Eye') || feature.name.startsWith('Glint');
            const lid = feature.name.startsWith('Lid');
            if ((eyeball && closed) || (lid && !closed)) continue;
            follow(body, feature, eyeball ? [gazeX, 0, 0] : [0, 0, 0]);
            for (const p of feature.parts) {
                state.lit.set({ uModel: feature.model, uColor: p.color, uEmissive: p.emissive, uSpec: p.material === 'Eye' ? 0.6 : 0.12, uRim: p.material === 'Eye' ? 0.08 : 0.2 });
                p.mesh.draw();
            }
        }

        if (state.asleep) snore(state, now, viewProj);
        if (!state.loop.reduced()) return true;
        return Boolean(state.grab) || body.energy > 0.002 || Math.abs(state.squashSpeed) > 0.05 || now < state.blinkUntil;
    }

    function snore(state, now, viewProj) {
        const r = state.r, body = state.body;
        const head = window.powatchGL3.M.project(viewProj, [body.c[0] + 0.85, body.c[1] + 0.8, body.c[2]], r.width, r.height);
        state.zzz.paint('z', 28, 28, (ctx) => {
            ctx.font = '700 22px "Space Grotesk", system-ui, sans-serif';
            ctx.textAlign = 'center';
            ctx.textBaseline = 'middle';
            ctx.lineWidth = 4;
            ctx.lineJoin = 'round';
            ctx.strokeStyle = 'rgba(16, 20, 38, 0.85)';
            ctx.strokeText('z', 14, 13);
            ctx.fillStyle = '#ffffff';
            ctx.fillText('z', 14, 13);
        });
        const still = state.loop.reduced();
        for (let i = 0; i < 3; i++) {
            const t = still ? (i + 0.6) / 3.2 : (now * 0.35 + i / 3) % 1;
            const x = clamp(head[0] + t * 34 + Math.sin(t * 6) * 4, 0, r.width - 30);
            const y = clamp(head[1] - t * 62, 0, r.height - 30);
            state.zzz.draw(x, y, still ? 1 : Math.sin(t * Math.PI), 0.6 + t * 0.6);
        }
    }

    // ---------------------------------------------------------------- pointer

    function ray(state, point) {
        const { V } = window.powatchGL3;
        const { eye, aspect } = state.camera;
        const forward = V.norm(V.sub(TARGET, eye)), right = V.norm(V.cross(forward, [0, 1, 0])), up = V.cross(right, forward);
        const t = Math.tan(FOVY / 2);
        const nx = (point.x / point.width * 2 - 1) * t * aspect, ny = (1 - point.y / point.height * 2) * t;
        return { origin: eye, direction: V.norm(V.add(forward, V.add(V.scale(right, nx), V.scale(up, ny)))), forward };
    }

    function poke(state, point) {
        if (!state.body || !state.camera) return;
        const { V } = window.powatchGL3;
        const { origin, direction } = ray(state, point);
        const body = state.body;
        let best = -1, bestAlong = Infinity;
        for (let i = 0; i < body.count; i++) {
            const d = V.sub(body.x.subarray(i * 3, i * 3 + 3), origin);
            const along = V.dot(d, direction);
            if (along < bestAlong && V.dot(d, d) - along * along < 0.02) { best = i; bestAlong = along; }
        }
        if (best < 0) return;
        const hit = Array.from(body.x.subarray(best * 3, best * 3 + 3));
        const ids = [], weights = [], from = [];
        for (let i = 0; i < body.count; i++) {
            const p = body.x.subarray(i * 3, i * 3 + 3);
            const d = Math.hypot(p[0] - hit[0], p[1] - hit[1], p[2] - hit[2]);
            if (d > 0.62) continue;
            const w = (1 - d / 0.62) ** 2;
            ids.push(i);
            weights.push(w);
            from.push(p[0], p[1], p[2]);
            const push = state.loop.reduced() ? 2 : 6;
            for (let k = 0; k < 3; k++) body.v[i * 3 + k] += direction[k] * w * push;
        }
        state.grab = { ids, weights, from, delta: [0, 0, 0], hit, depth: bestAlong };
        const pan = point.x / point.width * 2 - 1;
        if (!stir(state, 0.8, pan)) cue(pan, 0.7);
        state.squashSpeed -= state.loop.reduced() ? 0.5 : 1.4;
        state.loop.invalidate();
    }

    function dragTo(state, point) {
        const grab = state.grab;
        if (!grab) return;
        const { V } = window.powatchGL3;
        const { origin, direction, forward } = ray(state, point);
        const depth = V.dot(V.sub(grab.hit, origin), forward) / V.dot(direction, forward);
        const delta = V.sub(V.add(origin, V.scale(direction, depth)), grab.hit);
        const length = V.len(delta);
        grab.delta = length > 0.75 ? V.scale(delta, 0.75 / length) : delta;
        grab.delta[1] = Math.max(grab.delta[1], -0.28); // further down would fold it through the floor
        state.lastActive = clock();
        state.loop.invalidate();
    }

    // ---------------------------------------------------------------- API

    function release(canvas) {
        const state = scenes.get(canvas);
        if (!state) return;
        scenes.delete(canvas);
        state.released = true;
        clearTimeout(state.napTimer);
        state.loop?.stop();
        state.detach?.();
        canvas.removeEventListener('webglcontextlost', state.onLost);
        canvas.removeEventListener('webglcontextrestored', state.onRestored);
        state.r?.dispose();
    }

    function mount(canvas) {
        if (!canvas) return false;
        release(canvas);
        const gl3 = window.powatchGL3;
        const r = gl3.createRenderer(canvas);
        if (!r) {
            gl3.fallback(canvas, 'The companion needs WebGL2, which this browser does not offer.');
            return false;
        }
        const now = clock();
        const state = {
            r, released: false, failed: false, motion: 0, people: 0, asleep: false, lastActive: now,
            yaw: 0, tilt: 0, gaze: 0, lookAt: 0, lookSide: 1, hover: null, nextLook: now + 3, nextHop: now,
            nextBlink: now + 2, blinkUntil: 0, squash: 0, squashSpeed: 0, grab: null,
        };
        scenes.set(canvas, state);
        build(state);
        state.detach = gl3.pointer(canvas, {
            down: (p) => poke(state, p),
            drag: (p) => dragTo(state, p),
            up: () => { state.grab = null; state.loop.invalidate(); },
            hover: (p) => { state.hover = clamp(p.x / p.width * 2 - 1, -1, 1); },
            leave: () => { state.hover = null; },
        }, { cursor: 'pointer' });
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
        state.loop = gl3.createLoop(canvas, (dt) => draw(state, dt));
        scheduleNap(state);
        return true;
    }

    function mood(canvas, motion, people) {
        const state = scenes.get(canvas);
        if (!state) return;
        const level = clamp(Number(motion) || 0, 0, 1);
        const count = Math.max(0, Math.round(Number(people) || 0));
        const arrived = count > state.people;
        state.people = count;
        state.motion = level;
        if (level >= STIR || arrived) {
            if (!stir(state, Math.max(level, 0.5)) && arrived && state.body?.grounded) hop(state, 1.8);
        } else if (level >= QUIET) {
            state.lastActive = clock();
            scheduleNap(state);
        }
        state.loop.invalidate();
    }

    window.powatchCompanion = {
        mount: (canvas) => withGl(() => mount(canvas)),
        mood: (canvas, motion, people) => withGl(() => mood(canvas, motion, people)),
        release: (canvas) => withGl(() => release(canvas)),
    };
})();
