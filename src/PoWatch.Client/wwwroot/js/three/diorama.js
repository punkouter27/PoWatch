// diorama.js
// Replays a day in a little room (models/room-diorama.glb):
// the sun through the window follows the clock, the lamp and a presence glow follow what was seen,
// little figures stand for people and sparkles mark moments. Drag to look around.
// Uses gl-lite.js (loaded on first use).
(() => {
    'use strict';

    const MODEL = 'models/room-diorama.glb';
    const MINUTES_PER_SECOND = 24; // a whole day in one minute
    const NEAR_MINUTES = 20;
    const MOMENT_MINUTES = 45;
    const TARGET = [-0.1, 0.3, 0];
    const HOME = { yaw: Math.PI / 4, pitch: 0.56 };
    const TINTS = ['#ff7a90', '#4cc9f0', '#ffd166', '#80ed99', '#c77dff', '#ff9f1c'];
    // Which way the figure at each spot looks (yaw 0 faces +Z, out of the room).
    const FACING = [Math.PI, Math.PI / 2, 0.6, Math.PI - 0.25, Math.PI / 2, -0.9];
    const SPARKLES = 60;

    const scenes = new Map();
    const withGl = (fn) => (window.powatchGL3 ? fn() : window.powatchLoader.ensure(['js/three/gl-lite.js']).then(fn));

    const clamp01 = (v) => Math.max(0, Math.min(1, Number(v) || 0));
    const smooth = (a, b, x) => { const t = clamp01((x - a) / (b - a)); return t * t * (3 - 2 * t); };
    const lin = (hex) => [1, 3, 5].map((i) => Math.pow(parseInt(hex.slice(i, i + 2), 16) / 255, 2.2));
    const daylight = (m) => smooth(330, 450, m) * (1 - smooth(1080, 1200, m));

    function parse(json) {
        let data = {};
        try { data = typeof json === 'string' ? JSON.parse(json) : json ?? {}; } catch { data = {}; }
        const points = (Array.isArray(data.points) ? data.points : [])
            .filter((p) => Number.isFinite(Number(p?.m)))
            .map((p) => ({ m: Number(p.m), occ: clamp01(p.occ), motion: clamp01(p.motion), people: Math.max(0, Math.round(p.people || 0)), light: clamp01(p.light) }))
            .sort((a, b) => a.m - b.m);
        const moments = (Array.isArray(data.moments) ? data.moments : []).map(Number).filter(Number.isFinite);
        let start = 0, end = 1439;
        if (points.length) {
            start = Math.max(0, points[0].m - 30);
            end = Math.min(1439, points[points.length - 1].m + 30);
            if (end - start < 120) end = Math.min(1439, start + 120);
        }
        return { points, moments, start, end };
    }

    /** What the room was like at minute m; quiet and empty where nothing was recorded nearby. */
    function sample(data, m) {
        const { points } = data;
        let lo = 0, hi = points.length;
        while (lo < hi) { const mid = (lo + hi) >> 1; if (points[mid].m <= m) lo = mid + 1; else hi = mid; }
        const a = points[lo - 1], b = points[lo];
        if (a && b && b.m - a.m <= NEAR_MINUTES) {
            const t = (m - a.m) / Math.max(1e-6, b.m - a.m);
            const mix = (k) => a[k] + (b[k] - a[k]) * t;
            return { occ: mix('occ'), motion: mix('motion'), people: t < 0.5 ? a.people : b.people, light: mix('light') };
        }
        const near = [a, b].find((p) => p && Math.abs(p.m - m) <= NEAR_MINUTES / 2);
        return near ?? { occ: 0, motion: 0, people: 0, light: null };
    }

    function skyFor(m) {
        const day = daylight(m);
        const dusk = Math.max(0, 1 - Math.abs(m - 390) / 90) + Math.max(0, 1 - Math.abs(m - 1140) / 90);
        const mix = window.powatchGL3.V.mix;
        const sky = mix(mix([0.012, 0.02, 0.07], [0.34, 0.55, 0.9], day), [0.95, 0.36, 0.22], Math.min(1, dusk) * 0.75);
        const sunColor = mix(mix([0.1, 0.15, 0.34], [1.25, 1.1, 0.9], day), [1.5, 0.62, 0.25], Math.min(1, dusk));
        // The sun swings from one side of the window to the other; at night a low moon takes its place.
        const phase = day > 0.02 ? (m - 360) / 840 : ((m + 1440 - 1140) % 1440) / 660;
        const height = 0.35 + Math.sin(clamp01(phase) * Math.PI) * 0.75;
        const sunDir = window.powatchGL3.V.norm([(0.5 - clamp01(phase)) * 1.7, height, -0.75]);
        return { sky, sunColor, sunDir, day };
    }

    const timeText = (m) => `${String(Math.floor(m / 60) % 24).padStart(2, '0')}:${String(Math.floor(m) % 60).padStart(2, '0')}`;

    // ---------------------------------------------------------------- scene

    function build(state) {
        const gl3 = window.powatchGL3;
        const r = state.r;
        state.lit = r.lit();
        state.points = r.glowPoints(SPARKLES * 4);
        state.clock = r.sprite();
        state.bar = r.sprite();
        state.status = r.sprite();
        const disc = [0, 0, 0], discN = [0, 1, 0], discI = [];
        for (let i = 0; i <= 28; i++) {
            const a = i / 28 * Math.PI * 2;
            disc.push(Math.cos(a), 0, Math.sin(a));
            discN.push(0, 1, 0);
            if (i < 28) discI.push(0, i + 2, i + 1);
        }
        state.disc = r.litMesh({ positions: new Float32Array(disc), normals: new Float32Array(discN), indices: new Uint32Array(discI) });
        state.parts = null;
        gl3.loadGlb(MODEL).then((model) => {
            if (state.released || state.r !== r) return;
            state.parts = model.nodes.flatMap((node) => node.primitives.map((p) => ({ name: node.name, ...p, mesh: r.litMesh(p) })));
            const at = (name, fallbackAt) => model.byName[name]?.position ?? fallbackAt;
            state.anchors = {
                lamp: at('Light_Lamp', [-2.45, 1.8, 2.35]),
                presence: at('Light_Presence', [0, 1.6, 0.2]),
                windowMin: at('Window_Min', [-1.6, 1.1, -3]),
                windowMax: at('Window_Max', [0.1, 2.4, -3]),
                figures: [1, 2, 3, 4, 5, 6].map((i) => at(`Figure_${i}`, [i * 0.6 - 2, 0, 0.5])),
            };
            state.loop?.invalidate();
        }).catch((err) => {
            console.warn('diorama: room model did not load', err);
            state.failed = true;
            state.loop?.invalidate();
        });
    }

    function paintStatus(state, text) {
        const r = state.r, w = Math.min(r.width - 16, 250);
        state.status.paint(text, w, 30, (ctx) => {
            window.powatchGL3.pill(ctx, 0, 0, w, 30);
            ctx.fillStyle = '#ffffff';
            ctx.font = '13px system-ui, sans-serif';
            ctx.textAlign = 'center';
            ctx.textBaseline = 'middle';
            ctx.fillText(text, w / 2, 16, w - 12);
        });
        state.status.draw((r.width - w) / 2, r.height / 2 - 15);
    }

    const ROOM_BOUND = 2.35;
    const MIN_PEER_DIST = 0.65;
    const OBSTACLES = [
        // Central desk/table footprint kept clear by walking agents.
        { x: -0.05, z: -0.45, r: 0.72 },
    ];
    const WRAP_ANGLE = (a) => Math.atan2(Math.sin(a), Math.cos(a));
    const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));

    function initAgents(anchors) {
        return anchors.figures.map((spot, i) => ({
            x: spot[0], y: spot[1], z: spot[2],
            vx: 0, vz: 0,
            yaw: FACING[i % FACING.length],
            targetIdx: i,
            stride: i * 1.7,
            present: 0,
            seated: spot[1] > 0.3,
        }));
    }

    function pickWaypoint(index, minute, total) {
        if (total <= 0) return 0;
        const bucket = Math.floor(Math.max(0, minute) / 18);
        return (index + bucket * 2 + Math.floor(index / 2)) % total;
    }

    function stepAgents(state, dt, minute, now, ease, reduced) {
        const a = state.anchors;
        const count = a.figures.length;
        const occupied = Math.min(count, now.people);
        if (!state.agents || state.agents.length !== count) state.agents = initAgents(a);

        const movingAllowed = !reduced && state.playing && !state.snap && now.motion > 0.12;
        const stepDt = Math.min(0.05, Math.max(0.001, dt));
        for (let i = 0; i < count; i++) {
            const ag = state.agents[i];
            const wanted = i < occupied ? 1 : 0;
            ag.present += (wanted - ag.present) * ease;
            const home = a.figures[i];
            const targetIdx = pickWaypoint(i, minute, count);
            const target = movingAllowed && !ag.seated ? a.figures[targetIdx] : home;

            if (state.snap || reduced || ag.seated || !movingAllowed) {
                if (state.snap || ag.present < 0.05) {
                    ag.x = home[0];
                    ag.y = home[1];
                    ag.z = home[2];
                    ag.vx = 0;
                    ag.vz = 0;
                    ag.yaw = FACING[i % FACING.length];
                } else {
                    ag.vx *= Math.exp(-stepDt * 8);
                    ag.vz *= Math.exp(-stepDt * 8);
                    ag.x += ag.vx * stepDt;
                    ag.z += ag.vz * stepDt;
                }
                continue;
            }

            // Desired steering velocity toward waypoint (capped by motion energy).
            let dx = target[0] - ag.x;
            let dz = target[2] - ag.z;
            const dist = Math.hypot(dx, dz);
            const maxSpeed = 0.25 + now.motion * 0.65;
            let desiredVx = 0, desiredVz = 0;
            if (dist > 0.08) {
                const s = Math.min(maxSpeed, dist * 1.6);
                desiredVx = (dx / dist) * s;
                desiredVz = (dz / dist) * s;
            }

            // Tangential repulsion around room obstacles.
            for (const obs of OBSTACLES) {
                const ox = ag.x - obs.x;
                const oz = ag.z - obs.z;
                const od = Math.hypot(ox, oz) || 1e-4;
                if (od < obs.r + 0.35) {
                    const push = ((obs.r + 0.35 - od) / 0.35) * 0.9;
                    desiredVx += (ox / od) * push;
                    desiredVz += (oz / od) * push;
                }
            }

            // Pairwise peer separation so agents never clip into each other.
            for (let j = 0; j < count; j++) {
                if (j === i) continue;
                const other = state.agents[j];
                if (other.present < 0.1 || other.seated) continue;
                const px = ag.x - other.x;
                const pz = ag.z - other.z;
                const pd = Math.hypot(px, pz) || 1e-4;
                if (pd < MIN_PEER_DIST) {
                    const push = ((MIN_PEER_DIST - pd) / MIN_PEER_DIST) * 1.1;
                    desiredVx += (px / pd) * push;
                    desiredVz += (pz / pd) * push;
                }
            }

            const steer = 1 - Math.exp(-stepDt * 5);
            ag.vx += (desiredVx - ag.vx) * steer;
            ag.vz += (desiredVz - ag.vz) * steer;
            const speed = Math.hypot(ag.vx, ag.vz);
            if (speed > maxSpeed) {
                ag.vx = (ag.vx / speed) * maxSpeed;
                ag.vz = (ag.vz / speed) * maxSpeed;
            }
            ag.x = clamp(ag.x + ag.vx * stepDt, -ROOM_BOUND, ROOM_BOUND);
            ag.z = clamp(ag.z + ag.vz * stepDt, -ROOM_BOUND, ROOM_BOUND);
            ag.y = home[1];

            if (speed > 0.04) {
                const wantYaw = Math.atan2(ag.vx, ag.vz);
                ag.yaw += WRAP_ANGLE(wantYaw - ag.yaw) * (1 - Math.exp(-stepDt * 7));
                ag.stride += stepDt * (4 + speed * 8);
            } else {
                const restYaw = FACING[i % FACING.length];
                ag.yaw += WRAP_ANGLE(restYaw - ag.yaw) * (1 - Math.exp(-stepDt * 3));
            }
        }
        return occupied;
    }

    function notifyMinute(state) {
        const whole = Math.floor(state.minute);
        if (whole === state.lastReportedMinute) return;
        state.lastReportedMinute = whole;
        state.dotnetRef?.invokeMethodAsync('OnDioramaMinute', whole, Boolean(state.playing)).catch(() => { });
    }

    function scrubAtPointer(state, x) {
        const width = Math.max(120, state.r.width - 16);
        const t = clamp01((x - 14) / Math.max(1, width - 12));
        state.minute = Math.round(t * 1439);
        state.playing = false;
        state.snap = true;
        notifyMinute(state);
        state.loop?.invalidate();
    }

    function paintOverlay(state, minute, now) {
        const r = state.r, gl3 = window.powatchGL3;
        const moment = state.data.moments.some((m) => minute >= m && minute < m + MOMENT_MINUTES);
        const label = moment ? '✦ moment' : now.people > 0 ? `${now.people} ${now.people === 1 ? 'person' : 'people'}` : 'quiet';
        const time = timeText(minute);
        state.clock.paint(`${time}|${label}`, 118, 46, (ctx) => {
            gl3.pill(ctx, 0, 0, 118, 46);
            ctx.fillStyle = '#ffffff';
            ctx.font = '600 22px "Space Grotesk", system-ui, sans-serif';
            ctx.textBaseline = 'alphabetic';
            ctx.fillText(time, 12, 25);
            ctx.fillStyle = moment ? '#ffd166' : '#c9cde0';
            ctx.font = '12px system-ui, sans-serif';
            ctx.fillText(label, 12, 40);
        });
        state.clock.draw(8, 8);
        if (r.height < 150) return; // no room for the day bar under a short canvas's clock

        const width = Math.max(120, r.width - 16);
        const head = Math.round(clamp01(minute / 1439) * (width - 12)) + 6;
        state.bar.paint(`${head}|${width}|${state.data.points.length}`, width, 24, (ctx) => {
            gl3.pill(ctx, 0, 0, width, 24);
            const x = (m) => 6 + m / 1439 * (width - 12);
            ctx.fillStyle = '#7c74ff';
            for (const p of state.data.points) ctx.fillRect(x(p.m), 20 - p.occ * 16, Math.max(1, width / 700), Math.max(1, p.occ * 16));
            ctx.fillStyle = '#ffd166';
            for (const m of state.data.moments) ctx.fillRect(x(m) - 1, 3, 2, 5);
            ctx.fillStyle = '#ffffff';
            ctx.fillRect(head - 1, 2, 2, 20);
        });
        state.bar.draw(8, r.height - 32);
    }

    function draw(state, dt, seconds) {
        const gl3 = window.powatchGL3, { V, M } = gl3;
        const r = state.r, gl = r.gl;
        if (!r.resize()) return false;
        const reduced = state.loop.reduced();
        const data = state.data;
        if (state.playing && state.parts) {
            const before = state.minute;
            state.minute += dt * MINUTES_PER_SECOND;
            if ((before < data.end && state.minute >= data.end) || state.minute >= 1440) state.minute = data.start;
            notifyMinute(state);
        }
        const minute = state.minute;
        const now = sample(data, minute);
        r.begin();
        if (!state.parts) {
            paintStatus(state, state.failed ? 'The room model could not be loaded.' : 'Building the room…');
            return !state.failed;
        }

        // Ease the things that would otherwise pop when samples change.
        const ease = state.snap ? 1 : 1 - Math.exp(-dt * 6);
        const { sky, sunColor, sunDir, day } = skyFor(minute);
        const roomLight = now.light ?? day * 0.7;
        const lampWanted = (now.occ > 0.15 || now.people > 0) && (day < 0.45 || roomLight < 0.3) ? 1 : 0;
        state.lamp += (lampWanted - state.lamp) * ease;
        state.glow += (now.occ - state.glow) * ease;
        state.motion += (now.motion - state.motion) * ease;

        const aspect = r.width / r.height;
        const fovy = 0.52;
        const distance = gl3.fitDistance(4.3, 4.05, fovy, aspect);
        const sway = !reduced && state.playing && !state.dragging ? Math.sin(seconds * 0.25) * 0.07 : 0;
        const eye = gl3.orbitEye(TARGET, state.yaw + sway, state.pitch, distance);
        const viewProj = M.mul(M.perspective(fovy, aspect, 0.5, distance + 20), M.lookAt(eye, TARGET));

        const glowColor = V.mix([0.15, 0.75, 0.85], [1.0, 0.25, 0.75], clamp01(state.motion * 1.6));
        const lampColor = [1.0, 0.56, 0.22];
        const a = state.anchors;
        const occupied = stepAgents(state, dt, minute, now, ease, reduced);
        state.snap = false;
        for (let i = 0; i < a.figures.length; i++) state.present[i] = state.agents[i].present;

        const ambient = 0.3 + roomLight * 0.7;
        const points = new Float32Array(9), colors = new Float32Array(9), ranges = new Float32Array([5.5, 4.6, 2.4]);
        points.set(a.lamp, 0);
        colors.set(V.scale(lampColor, state.lamp * 1.9), 0);
        points.set(a.presence, 3);
        colors.set(V.scale(glowColor, state.glow * 0.9), 3);
        points.set([(a.windowMin[0] + a.windowMax[0]) / 2, (a.windowMin[1] + a.windowMax[1]) / 2, a.windowMin[2] + 0.5], 6);
        colors.set(V.scale(sky, 0.6), 6);

        state.lit.use({
            uViewProj: viewProj, uCamPos: eye, uSunDir: sunDir, uSunColor: V.scale(sunColor, 0.55 + 0.45 * Math.max(day, 0.4)),
            uSky: V.scale(V.mix([0.3, 0.34, 0.55], [0.62, 0.64, 0.72], day), ambient),
            uGround: V.scale(V.mix([0.14, 0.12, 0.22], [0.34, 0.27, 0.24], day), ambient),
            uPointPos: points, uPointColor: colors, uPointRange: ranges,
            uWindow: [a.windowMin[0], a.windowMax[0], a.windowMin[1], a.windowMax[1]], uWindowZ: a.windowMin[2],
        });
        const identity = M.identity();
        const figure = [];
        for (const part of state.parts) {
            if (part.name === 'Figure') { figure.push(part); continue; }
            let emissive = [0, 0, 0];
            let color = part.color;
            if (part.material === 'WindowGlass') {
                color = [0.02, 0.02, 0.03];
                emissive = V.add(V.scale(sky, 0.85), [0.02, 0.025, 0.06]);
            } else if (part.material === 'LampShade') {
                emissive = V.scale([1.0, 0.6, 0.25], 0.04 + state.lamp * 0.85);
            } else if (part.material === 'Screen') {
                emissive = V.scale(part.emissive, 0.1 + state.present[0] * 1.2);
            }
            state.lit.set({ uModel: identity, uColor: color, uEmissive: emissive });
            part.mesh.draw();
        }

        // Contact shadows, then the people themselves.
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
        gl.depthMask(false);
        state.agents.forEach((ag) => {
            const p = ag.present;
            if (p < 0.02 || ag.seated) return;
            state.lit.set({ uModel: M.place([ag.x, 0.045, ag.z], 0, 0.32 * p), uColor: [0, 0, 0], uEmissive: [0, 0, 0], uOpacity: 0.35 * p });
            state.disc.draw();
        });
        if (state.glow > 0.02) {
            const pulse = reduced ? 1 : 1 + Math.sin(seconds * 3) * 0.05 * state.motion;
            state.lit.set({ uModel: M.place([-0.05, 0.05, 0.35], 0, 1.35 * pulse), uColor: [0, 0, 0], uEmissive: glowColor, uOpacity: state.glow * 0.16 });
            state.disc.draw();
        }
        gl.depthMask(true);
        gl.disable(gl.BLEND);
        state.lit.set({ uOpacity: 1 });

        state.agents.forEach((ag, i) => {
            const p = ag.present;
            if (p < 0.02) return;
            const pop = 1 + Math.sin(clamp01(p) * Math.PI) * 0.18;
            const scale = (ag.seated ? 0.95 : 1.12) * clamp01(p) * pop;
            const speed = Math.hypot(ag.vx, ag.vz);
            const bob = reduced || ag.seated ? 0 : Math.abs(Math.sin(ag.stride)) * Math.min(0.06, speed * 0.075);
            const y = ag.seated ? ag.y - 0.14 : ag.y;
            const model = M.place([ag.x, y + bob, ag.z], ag.yaw, scale);
            for (const part of figure) {
                const body = part.material === 'Figure';
                const tint = lin(TINTS[i % TINTS.length]);
                state.lit.set({ uModel: model, uColor: body ? tint : part.color, uEmissive: body ? V.scale(tint, 0.18) : [0, 0, 0] });
                part.mesh.draw();
            }
        });

        sparkles(state, viewProj, minute, seconds, fovy, reduced);
        paintOverlay(state, minute, now);

        // Keep going while playing, dragging, agents still moving/settling; otherwise sleep until something changes.
        const agentMoving = state.agents.some((ag) => Math.hypot(ag.vx, ag.vz) > 0.01);
        const settling = agentMoving || Math.abs(lampWanted - state.lamp) > 0.01 || Math.abs(now.occ - state.glow) > 0.01
            || state.present.some((p, i) => Math.abs((i < occupied ? 1 : 0) - p) > 0.01);
        return state.playing || settling;
    }

    function sparkles(state, viewProj, minute, seconds, fovy, reduced) {
        const positions = new Float32Array(SPARKLES * 4 * 3), sizes = new Float32Array(SPARKLES * 4), colors = new Float32Array(SPARKLES * 4 * 4);
        let count = 0;
        const add = (p, size, rgb, alpha) => {
            positions.set(p, count * 3);
            sizes[count] = size;
            colors.set([rgb[0], rgb[1], rgb[2], alpha], count * 4);
            count++;
        };
        const a = state.anchors;
        if (state.lamp > 0.05) add([a.lamp[0], a.lamp[1], a.lamp[2]], 2.0, [1, 0.7, 0.35], state.lamp * 0.28);
        let active = 0;
        state.data.moments.forEach((m, index) => {
            const age = (minute - m) / MOMENT_MINUTES;
            if (age < 0 || age >= 1 || active >= 3) return;
            active++;
            const spot = a.figures[index % a.figures.length];
            const centre = [spot[0] * 0.7, Math.max(spot[1], 0) + 1.55, spot[2] * 0.7];
            add(centre, 1.5 * (1 - age), [1, 0.85, 0.45], (1 - age) * 0.8);
            for (let i = 0; i < SPARKLES; i++) {
                const u = ((i * 0.618034) % 1) * 2 - 1, th = i * 2.39996;
                const ring = Math.sqrt(1 - u * u), reach = 0.25 + Math.sqrt(age) * (0.8 + (i % 5) * 0.12);
                const twinkle = reduced ? 1 : 0.55 + 0.45 * Math.sin(seconds * 9 + i);
                add([centre[0] + Math.cos(th) * ring * reach, centre[1] + u * reach * 0.7 - age * age * 0.5, centre[2] + Math.sin(th) * ring * reach],
                    0.16, i % 3 === 0 ? [0.5, 0.95, 1] : [1, 0.82, 0.35], (1 - age) * twinkle);
            }
        });
        const scale = state.r.gl.drawingBufferHeight / (2 * Math.tan(fovy / 2));
        state.points.draw(viewProj, scale, positions, sizes, colors, count);
    }

    // ---------------------------------------------------------------- API

    function release(canvas) {
        const state = scenes.get(canvas);
        if (!state) return;
        scenes.delete(canvas);
        state.released = true;
        state.loop?.stop();
        state.detach?.();
        canvas.removeEventListener('webglcontextlost', state.onLost);
        canvas.removeEventListener('webglcontextrestored', state.onRestored);
        state.r?.dispose();
    }

    function mount(canvas, json, dotnetRef) {
        if (!canvas) return false;
        release(canvas);
        const gl3 = window.powatchGL3;
        const r = gl3.createRenderer(canvas);
        if (!r) {
            gl3.fallback(canvas, 'The 3D room needs WebGL2, which this browser does not offer.');
            return false;
        }
        const data = parse(json);
        // Paused on the first recorded minute until toggle() starts the replay.
        const initialMinute = data.points.length ? data.points[0].m : 720;
        const state = {
            r, data, dotnetRef: dotnetRef ?? null, released: false, failed: false, snap: true,
            minute: initialMinute, lastReportedMinute: Math.floor(initialMinute),
            playing: false, yaw: HOME.yaw, pitch: HOME.pitch, dragging: false, scrubbingBar: false,
            lamp: 0, glow: 0, motion: 0, present: [0, 0, 0, 0, 0, 0], agents: null,
        };
        scenes.set(canvas, state);
        build(state);
        state.detach = gl3.pointer(canvas, {
            down: (pt) => {
                if (state.r.height >= 150 && pt.y >= state.r.height - 36) {
                    state.scrubbingBar = true;
                    scrubAtPointer(state, pt.x);
                } else {
                    state.dragging = true;
                }
            },
            drag: (pt, dx, dy) => {
                if (state.scrubbingBar) {
                    scrubAtPointer(state, pt.x);
                    return;
                }
                state.yaw = Math.max(HOME.yaw - 0.7, Math.min(HOME.yaw + 0.7, state.yaw - dx * 0.008));
                state.pitch = Math.max(0.2, Math.min(1.15, state.pitch + dy * 0.006));
                state.loop.invalidate();
            },
            up: () => { state.dragging = false; state.scrubbingBar = false; },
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
        return true;
    }

    function toggle(canvas) {
        const state = scenes.get(canvas);
        if (!state) return false;
        state.playing = !state.playing;
        state.loop.invalidate();
        return state.playing;
    }

    function seek(canvas, minute) {
        const state = scenes.get(canvas);
        if (!state || !Number.isFinite(Number(minute))) return;
        state.minute = Math.max(0, Math.min(1439, Number(minute)));
        state.lastReportedMinute = Math.floor(state.minute);
        state.playing = false;
        state.snap = true;
        state.loop.invalidate();
    }

    window.powatchDiorama = {
        mount: (canvas, json, dotnetRef) => withGl(() => mount(canvas, json, dotnetRef)),
        toggle: (canvas) => withGl(() => toggle(canvas)),
        seek: (canvas, minute) => withGl(() => seek(canvas, minute)),
        release: (canvas) => withGl(() => release(canvas)),
    };
})();
