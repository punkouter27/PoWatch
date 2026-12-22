// terrarium.js
// A day grown into a glass-domed terrarium, the same stats always growing the same plants: moss for
// presence, crystals for visits, fronds for motion, mushrooms for the busiest moment, fireflies for
// moments and a ring of 24 stones for the hours (the one with a white pip is midnight). Drag to turn it;
// exportGlb saves it as a binary glTF with vertex colours. Uses gl-lite.js.
(() => {
    'use strict';

    const FOVY = 0.5;
    const TARGET = [0, 0.72, 0];
    const DOME = 1.5;
    const DOME_WALL = 0.42;

    const scenes = new Map();
    const withGl = (fn) => (window.powatchGL3 ? fn() : window.powatchLoader.ensure(['js/three/gl-lite.js']).then(fn));
    const clamp01 = (v) => Math.max(0, Math.min(1, Number(v) || 0));
    const whole = (v) => Math.max(0, Math.round(Number(v) || 0));

    /** sRGB hex to the linear RGB that glTF vertex colours use. */
    const lin = (hex) => [1, 3, 5].map((i) => {
        const c = parseInt(hex.slice(i, i + 2), 16) / 255;
        return c <= 0.04045 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
    });
    const blend = (a, b, t) => a.map((v, i) => v + (b[i] - v) * t);

    /** A named stream of random numbers: more visits add crystals without moving the moss. */
    function random(text) {
        let h = 2166136261;
        for (let i = 0; i < text.length; i++) h = Math.imul(h ^ text.charCodeAt(i), 16777619);
        let a = h >>> 0;
        return () => {
            a = (a + 0x6d2b79f5) | 0;
            let t = Math.imul(a ^ (a >>> 15), 1 | a);
            t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
            return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
        };
    }

    // ---------------------------------------------------------------- geometry

    const geometry = () => ({ positions: [], normals: [], colors: [], indices: [] });

    function vertex(g, p, n, c) {
        g.positions.push(p[0], p[1], p[2]);
        g.normals.push(n[0], n[1], n[2]);
        g.colors.push(c[0], c[1], c[2], 1);
        return g.positions.length / 3 - 1;
    }

    /** A flat-shaded triangle facing the way its corners turn. */
    function triangle(g, a, b, c, color) {
        const { V } = window.powatchGL3;
        const n = V.norm(V.cross(V.sub(b, a), V.sub(c, a)));
        g.indices.push(vertex(g, a, n, color), vertex(g, b, n, color), vertex(g, c, n, color));
    }

    const quad = (g, a, b, c, d, color) => { triangle(g, a, b, c, color); triangle(g, a, c, d, color); };

    const ICO_POINTS = (() => {
        const t = (1 + Math.sqrt(5)) / 2;
        return [[-1, t, 0], [1, t, 0], [-1, -t, 0], [1, -t, 0], [0, -1, t], [0, 1, t], [0, -1, -t], [0, 1, -t], [t, 0, -1], [t, 0, 1], [-t, 0, -1], [-t, 0, 1]];
    })();
    const ICO_FACES = [[0, 11, 5], [0, 5, 1], [0, 1, 7], [0, 7, 10], [0, 10, 11], [1, 5, 9], [5, 11, 4], [11, 10, 2], [10, 7, 6], [7, 1, 8],
        [3, 9, 4], [3, 4, 2], [3, 2, 6], [3, 6, 8], [3, 8, 9], [4, 9, 5], [2, 4, 11], [6, 2, 10], [8, 6, 7], [9, 8, 1]];

    /** A lumpy faceted ball: moss tufts, stones, pebbles. */
    function lump(g, centre, size, color, rng, jitter = 0.25) {
        const { V } = window.powatchGL3;
        const points = ICO_POINTS.map((p) => {
            const d = V.norm(p), r = 1 + (rng() - 0.5) * jitter * 2;
            return [centre[0] + d[0] * size[0] * r, centre[1] + d[1] * size[1] * r, centre[2] + d[2] * size[2] * r];
        });
        for (const [a, b, c] of ICO_FACES) triangle(g, points[a], points[b], points[c], color);
    }

    function ring(centre, axis, radius, sides, turn = 0) {
        const { V } = window.powatchGL3;
        const u = V.norm(V.cross(Math.abs(axis[1]) < 0.9 ? [0, 1, 0] : [1, 0, 0], axis));
        const w = V.cross(axis, u);
        return Array.from({ length: sides }, (_, i) => {
            const a = i / sides * Math.PI * 2 + turn;
            return V.add(centre, V.add(V.scale(u, Math.cos(a) * radius), V.scale(w, Math.sin(a) * radius)));
        });
    }

    /** A tapered prism from `base` along `axis`, closed by a point `tip` above its end. */
    function prism(g, base, axis, length, r0, r1, tip, sides, color, turn = 0) {
        const { V } = window.powatchGL3;
        const end = V.add(base, V.scale(axis, length));
        const a = ring(base, axis, r0, sides, turn), b = ring(end, axis, r1, sides, turn);
        const point = V.add(end, V.scale(axis, tip));
        for (let i = 0; i < sides; i++) {
            const j = (i + 1) % sides;
            quad(g, a[i], a[j], b[j], b[i], color);
            triangle(g, b[i], b[j], point, color);
        }
    }

    function soilHeight(x, z, phase) {
        const r = Math.hypot(x, z) / DOME;
        return Math.max(0, 0.24 * (1 - r * r)) + 0.035 * Math.sin(3.1 * x + phase) * Math.cos(2.7 * z + phase * 1.7) * (1 - r * r) + 0.012;
    }

    function parse(json) {
        let data = {};
        try { data = typeof json === 'string' ? JSON.parse(json) : json ?? {}; } catch { data = {}; }
        return {
            seed: String(data.seed ?? ''),
            occupancy: clamp01(data.occupancy),
            visits: whole(data.visits),
            motion: clamp01(data.motion),
            peak: whole(data.peak),
            light: clamp01(data.light),
            hours: Array.from({ length: 24 }, (_, i) => clamp01(data.hours?.[i])),
            moments: whole(data.moments),
        };
    }

    function grow(stats) {
        const { V } = window.powatchGL3;
        const solid = geometry(), glow = geometry(), knob = geometry();
        const stream = (name) => random(`${stats.seed}:${name}`);
        const phase = stream('soil')() * 7;
        const ground = (x, z) => soilHeight(x, z, phase);
        const inDisc = (rng, radius) => {
            const a = rng() * Math.PI * 2, r = Math.sqrt(rng()) * radius;
            return [Math.cos(a) * r, Math.sin(a) * r];
        };

        // Pedestal and brass collar.
        const wood = lin('#7a4b32'), woodDark = lin('#5a3524'), brass = lin('#c9a25a');
        const band = (y0, y1, r0, r1, color) => {
            const a = ring([0, y0, 0], [0, 1, 0], r0, 48), b = ring([0, y1, 0], [0, 1, 0], r1, 48);
            for (let i = 0; i < 48; i++) quad(solid, a[i], a[(i + 1) % 48], b[(i + 1) % 48], b[i], color);
            return b;
        };
        band(-0.38, -0.27, 1.5, 1.5, woodDark);
        band(-0.27, -0.07, 1.62, 1.62, wood);
        const under = ring([0, -0.27, 0], [0, 1, 0], 1.62, 48), collar = band(-0.07, 0, 1.63, 1.57, brass);
        for (let i = 0; i < 48; i++) {
            triangle(solid, [0, -0.27, 0], under[(i + 1) % 48], under[i], woodDark);
            triangle(solid, [0, 0, 0], collar[i], collar[(i + 1) % 48], woodDark);
        }

        // Soil mound.
        const soil = lin('#4a3326'), soilLight = lin('#6a4a32');
        const soilRng = stream('grain');
        const at = (i, j) => {
            const r = i / 7 * 1.42, a = j / 36 * Math.PI * 2;
            const x = Math.cos(a) * r, z = Math.sin(a) * r;
            return [x, i === 7 ? 0.004 : ground(x, z), z];
        };
        for (let i = 0; i < 7; i++) {
            for (let j = 0; j < 36; j++) {
                const color = blend(soil, soilLight, soilRng());
                if (i > 0) triangle(solid, at(i, j), at(i, j + 1), at(i + 1, j + 1), color);
                triangle(solid, at(i, j), at(i + 1, j + 1), at(i + 1, j), color);
            }
        }

        // Moss: presence. Grows in patches.
        const moss = stream('moss');
        const patches = Array.from({ length: 6 }, () => inDisc(moss, 0.95));
        const greens = ['#3f8f4a', '#5aab4f', '#7cc35a', '#2f7a55', '#9ccc65'].map(lin);
        const tufts = Math.round(6 + stats.occupancy * 190);
        for (let n = 0; n < tufts; n++) {
            const patch = patches[n % patches.length];
            const spread = inDisc(moss, 0.12 + stats.occupancy * 0.34);
            let x = patch[0] + spread[0], z = patch[1] + spread[1];
            const r = Math.hypot(x, z);
            if (r > 1.17) { x *= 1.17 / r; z *= 1.17 / r; }
            const s = 0.04 + moss() * 0.055;
            lump(solid, [x, ground(x, z) + s * 0.25, z], [s, s * 0.65, s], greens[Math.floor(moss() * greens.length)], moss);
        }

        // Crystals: visits.
        const crystal = stream('crystals');
        const hues = ['#62d9e8', '#8f7bff', '#d77bff', '#66f0c0', '#ff8fc8', '#7fb2ff'].map(lin);
        const clusters = Array.from({ length: 3 }, (_, i) => {
            const a = i * 2.1 + crystal() * 1.2;
            return [Math.cos(a) * 0.62, Math.sin(a) * 0.62];
        });
        const shards = Math.min(30, stats.visits);
        for (let n = 0; n < shards; n++) {
            const which = shards <= 6 ? 0 : n % Math.min(3, Math.ceil(shards / 6));
            const centre = clusters[which], offset = inDisc(crystal, 0.2);
            const x = centre[0] + offset[0], z = centre[1] + offset[1];
            const axis = V.norm([offset[0] * 2.2, 1, offset[1] * 2.2]);
            const length = 0.14 + crystal() * 0.34 + Math.min(stats.peak, 8) * 0.012;
            const width = 0.03 + crystal() * 0.035;
            const color = blend(hues[(which * 2 + (n % 2)) % hues.length], [1, 1, 1], crystal() * 0.18);
            prism(solid, [x, ground(x, z) - 0.03, z], axis, length, width, width * 0.92, width * 2, 6, color, crystal() * 6);
        }

        // Fronds: motion.
        const fern = stream('fronds');
        const leaves = ['#4fbf6b', '#79d65f', '#2fa37a', '#a8e063'].map(lin);
        const fronds = 1 + Math.round(stats.motion * 11);
        for (let n = 0; n < fronds; n++) {
            const a = n * 2.39996 + fern() * 0.5, start = 0.12 + fern() * 0.55;
            const x = Math.cos(a) * start, z = Math.sin(a) * start;
            const base = [x, ground(x, z), z];
            const out = [Math.cos(a), 0, Math.sin(a)], side = [-out[2], 0, out[0]];
            const height = 0.35 + stats.motion * 0.6 + fern() * 0.3, reach = 0.22 + fern() * 0.32;
            const curve = (t) => V.add(base, V.add(V.scale(out, reach * t), [0, Math.sin(t * Math.PI * 0.68) * height, 0]));
            const color = leaves[Math.floor(fern() * leaves.length)];
            for (let i = 0; i < 8; i++) {
                const from = curve(i / 8), to = curve((i + 1) / 8);
                prism(solid, from, V.norm(V.sub(to, from)), V.len(V.sub(to, from)), 0.017 * (1 - i / 11), 0.017 * (1 - (i + 1) / 11), 0, 4, blend(color, [0, 0, 0], 0.3));
                if (i === 0) continue;
                const length = 0.19 * (1 - i / 10), forward = V.norm(V.sub(to, from));
                for (const s of [-1, 1]) {
                    const tip = V.add(to, V.add(V.scale(side, s * length), V.add(V.scale(forward, length * 0.45), [0, -length * 0.15, 0])));
                    const mid = V.mix(to, tip, 0.5);
                    quad(solid, to, V.add(mid, V.scale(forward, length * 0.24)), tip, V.add(mid, V.scale(forward, -length * 0.22)), color);
                }
            }
        }

        // Mushrooms: the most people seen at once.
        const cap = stream('mushrooms');
        const caps = ['#ff6b5e', '#ffa63d', '#ff8fa3'].map(lin), stalk = lin('#f4ead7');
        for (let n = 0; n < Math.min(9, stats.peak); n++) {
            const a = n * 2.39996 + 1.3, r = 0.45 + cap() * 0.6;
            const x = Math.cos(a) * r, z = Math.sin(a) * r, y = ground(x, z);
            const h = 0.1 + cap() * 0.14, w = 0.07 + cap() * 0.05;
            prism(solid, [x, y - 0.02, z], [0, 1, 0], h, w * 0.34, w * 0.28, 0, 7, stalk);
            const rim = ring([x, y + h - 0.02, z], [0, 1, 0], w, 10), crown = ring([x, y + h + w * 0.38, z], [0, 1, 0], w * 0.62, 10);
            const color = caps[n % caps.length];
            for (let i = 0; i < 10; i++) {
                const j = (i + 1) % 10;
                quad(solid, rim[i], crown[i], crown[j], rim[j], color);
                triangle(solid, crown[i], [x, y + h + w * 0.62, z], crown[j], color);
                triangle(solid, rim[i], rim[j], [x, y + h - 0.02, z], stalk);
            }
            lump(solid, [x + w * 0.35, y + h + w * 0.48, z + w * 0.2], [w * 0.13, w * 0.09, w * 0.13], stalk, cap, 0.1);
        }

        // The hours: 24 stones clockwise from midnight at the back.
        const stone = stream('stones');
        const dull = lin('#6b7085'), warm = lin('#ffc857');
        stats.hours.forEach((value, hour) => {
            const a = hour / 24 * Math.PI * 2;
            const x = Math.sin(a) * 1.3, z = -Math.cos(a) * 1.3;
            const s = 0.07 + value * 0.06;
            const y = ground(x, z) + s * 0.45;
            lump(solid, [x, y, z], [s, s * (0.65 + value * 0.75), s], blend(dull, warm, Math.sqrt(value)), stone, 0.16);
            if (hour === 0) lump(solid, [x, y + s * (0.65 + value * 0.75) + 0.035, z], [0.03, 0.03, 0.03], lin('#ffffff'), stone, 0);
        });

        // Fireflies: moments.
        const fly = stream('fireflies');
        const fireflies = [];
        for (let n = 0; n < Math.min(40, stats.moments); n++) {
            const [x, z] = inDisc(fly, 1.05);
            const y = 0.4 + fly() * (1.25 - Math.hypot(x, z) * 0.45);
            fireflies.push({ x, y, z, phase: fly() * 7, speed: 0.5 + fly() * 0.8 });
            const s = 0.022;
            const tips = [[x + s, y, z], [x - s, y, z], [x, y + s, z], [x, y - s, z], [x, y, z + s], [x, y, z - s]];
            for (const [i, j, k] of [[0, 2, 4], [4, 2, 1], [1, 2, 5], [5, 2, 0], [0, 4, 3], [4, 1, 3], [1, 5, 3], [5, 0, 3]]) {
                triangle(glow, tips[i], tips[j], tips[k], lin('#fff1a8'));
            }
        }

        lump(knob, [0, DOME + DOME_WALL + 0.06, 0], [0.14, 0.11, 0.14], brass, stream('knob'), 0);
        return { solid, glow, knob, fireflies };
    }

    /** The bell jar: a short wall and a half sphere, wound to face out. */
    function dome() {
        const g = geometry();
        const sides = 64, rows = [[0, DOME, 0], [DOME_WALL, DOME, 0]];
        for (let i = 1; i <= 20; i++) {
            const a = i / 20 * Math.PI / 2;
            rows.push([DOME_WALL + Math.sin(a) * DOME, Math.cos(a) * DOME, Math.sin(a)]);
        }
        rows.forEach(([y, r, up]) => {
            for (let j = 0; j <= sides; j++) {
                const a = j / sides * Math.PI * 2, flat = Math.sqrt(1 - up * up);
                vertex(g, [Math.cos(a) * r, y, -Math.sin(a) * r], [Math.cos(a) * flat, up, -Math.sin(a) * flat], [0.75, 0.88, 1]);
            }
        });
        for (let i = 0; i < rows.length - 1; i++) {
            for (let j = 0; j < sides; j++) {
                const a = i * (sides + 1) + j, b = a + sides + 1;
                g.indices.push(a, a + 1, b + 1, a, b + 1, b);
            }
        }
        return g;
    }

    // ---------------------------------------------------------------- GLB

    function writeGlb(meshes) {
        const chunks = [], views = [], accessors = [];
        let length = 0;
        const add = (array, target, accessor) => {
            const bytes = new Uint8Array(array.buffer);
            views.push({ buffer: 0, byteOffset: length, byteLength: bytes.length, target });
            accessors.push({ bufferView: views.length - 1, ...accessor });
            chunks.push(bytes);
            length += bytes.length;
            const pad = (4 - length % 4) % 4;
            if (pad) { chunks.push(new Uint8Array(pad)); length += pad; }
            return accessors.length - 1;
        };
        const gltf = {
            asset: { version: '2.0', generator: 'PoWatch terrarium' },
            scene: 0, scenes: [{ nodes: [] }], nodes: [], meshes: [],
            materials: [
                { name: 'Matte', doubleSided: true, pbrMetallicRoughness: { baseColorFactor: [1, 1, 1, 1], metallicFactor: 0, roughnessFactor: 0.85 } },
                { name: 'Firefly', doubleSided: true, emissiveFactor: [1, 0.82, 0.35], pbrMetallicRoughness: { metallicFactor: 0, roughnessFactor: 1 } },
                { name: 'Glass', alphaMode: 'BLEND', pbrMetallicRoughness: { baseColorFactor: [1, 1, 1, 0.16], metallicFactor: 0, roughnessFactor: 0.05 } },
            ],
        };
        for (const { name, g, material } of meshes) {
            const count = g.positions.length / 3;
            if (!count) continue;
            const min = [Infinity, Infinity, Infinity], max = [-Infinity, -Infinity, -Infinity];
            const positions = new Float32Array(g.positions);
            for (let i = 0; i < positions.length; i++) {
                min[i % 3] = Math.min(min[i % 3], positions[i]);
                max[i % 3] = Math.max(max[i % 3], positions[i]);
            }
            const colors = Uint16Array.from(g.colors, (c) => Math.round(clamp01(c) * 65535));
            const small = count <= 65535;
            const attributes = {
                POSITION: add(positions, 34962, { componentType: 5126, count, type: 'VEC3', min, max }),
                NORMAL: add(new Float32Array(g.normals), 34962, { componentType: 5126, count, type: 'VEC3' }),
                COLOR_0: add(colors, 34962, { componentType: 5123, normalized: true, count, type: 'VEC4' }),
            };
            const indices = add(small ? new Uint16Array(g.indices) : new Uint32Array(g.indices), 34963,
                { componentType: small ? 5123 : 5125, count: g.indices.length, type: 'SCALAR' });
            gltf.meshes.push({ name, primitives: [{ attributes, indices, material }] });
            gltf.scenes[0].nodes.push(gltf.nodes.length);
            gltf.nodes.push({ name, mesh: gltf.meshes.length - 1 });
        }
        Object.assign(gltf, { accessors, bufferViews: views, buffers: [{ byteLength: length }] });

        let text = new TextEncoder().encode(JSON.stringify(gltf));
        if (text.length % 4) {
            const padded = new Uint8Array(text.length + 4 - text.length % 4).fill(0x20);
            padded.set(text);
            text = padded;
        }
        const header = new Uint32Array([0x46546c67, 2, 12 + 8 + text.length + 8 + length, text.length, 0x4e4f534a]);
        return new Blob([header, text, new Uint32Array([length, 0x004e4942]), ...chunks], { type: 'model/gltf-binary' });
    }

    // ---------------------------------------------------------------- rendering

    const DOME_VS = `#version 300 es
layout(location=0) in vec3 aPos;
layout(location=1) in vec3 aNormal;
uniform mat4 uViewProj;
out vec3 vPos;
out vec3 vNormal;
void main() { vPos = aPos; vNormal = aNormal; gl_Position = uViewProj * vec4(aPos, 1.0); }`;

    // Bends what is behind the glass towards the middle, most at the edges, then adds tint and reflections.
    const DOME_FS = `#version 300 es
precision highp float;
uniform sampler2D uScene;
uniform vec2 uRes;
uniform vec3 uCamPos, uRight, uUp, uTint;
in vec3 vPos;
in vec3 vNormal;
out vec4 fragColor;
void main() {
    vec3 n = normalize(vNormal);
    vec3 v = normalize(uCamPos - vPos);
    float edge = 1.0 - max(dot(n, v), 0.0);
    vec2 tilt = vec2(dot(n, uRight), dot(n, uUp));
    vec2 uv = gl_FragCoord.xy / uRes - tilt * (0.006 + 0.07 * edge * edge) * vec2(uRes.y / uRes.x, 1.0);
    vec4 behind = texture(uScene, uv);
    float fresnel = pow(edge, 3.0);
    float spec = pow(max(dot(n, normalize(v + normalize(-uRight * 0.7 + uUp * 0.8 + v * 0.5))), 0.0), 220.0) * 0.6
        + pow(max(dot(n, normalize(v + normalize(uRight + uUp * 0.3))), 0.0), 40.0) * 0.18;
    float streak = smoothstep(0.07, 0.0, abs(tilt.x + 0.68)) * smoothstep(-0.35, 0.3, tilt.y) * smoothstep(0.75, 0.35, tilt.y) * 0.22;
    float shine = spec + streak;
    float alpha = clamp(behind.a + 0.035 + fresnel * 0.55 + shine, 0.0, 1.0);
    vec3 color = behind.rgb * (1.0 - fresnel * 0.3) + uTint * (0.025 + fresnel * 0.55) + shine;
    fragColor = vec4(min(color, vec3(alpha)), alpha);
}`;

    const COPY_VS = `#version 300 es
void main() { gl_Position = vec4(vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0, 0.0, 1.0); }`;

    const COPY_FS = `#version 300 es
precision mediump float;
uniform sampler2D uScene;
out vec4 fragColor;
void main() { fragColor = texelFetch(uScene, ivec2(gl_FragCoord.xy), 0); }`;

    /** An off-screen picture of the plants (multisampled) for the glass to bend. */
    function target(r) {
        const gl = r.gl;
        const msaa = gl.createFramebuffer(), resolved = gl.createFramebuffer();
        const color = gl.createRenderbuffer(), depth = gl.createRenderbuffer(), texture = gl.createTexture();
        r.track(() => {
            gl.deleteFramebuffer(msaa);
            gl.deleteFramebuffer(resolved);
            gl.deleteRenderbuffer(color);
            gl.deleteRenderbuffer(depth);
            gl.deleteTexture(texture);
        });
        let width = 0, height = 0;
        return {
            texture,
            bind() {
                const w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
                if (w !== width || h !== height) {
                    width = w;
                    height = h;
                    const samples = Math.min(4, gl.getParameter(gl.MAX_SAMPLES));
                    gl.bindRenderbuffer(gl.RENDERBUFFER, color);
                    gl.renderbufferStorageMultisample(gl.RENDERBUFFER, samples, gl.RGBA8, w, h);
                    gl.bindRenderbuffer(gl.RENDERBUFFER, depth);
                    gl.renderbufferStorageMultisample(gl.RENDERBUFFER, samples, gl.DEPTH_COMPONENT24, w, h);
                    gl.bindFramebuffer(gl.FRAMEBUFFER, msaa);
                    gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.RENDERBUFFER, color);
                    gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.DEPTH_ATTACHMENT, gl.RENDERBUFFER, depth);
                    gl.bindTexture(gl.TEXTURE_2D, texture);
                    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA8, w, h, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
                    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
                    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
                    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
                    gl.bindFramebuffer(gl.FRAMEBUFFER, resolved);
                    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, texture, 0);
                }
                gl.bindTexture(gl.TEXTURE_2D, null);
                gl.bindFramebuffer(gl.FRAMEBUFFER, msaa);
                gl.clearColor(0, 0, 0, 0);
                gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
            },
            resolve() {
                gl.bindFramebuffer(gl.READ_FRAMEBUFFER, msaa);
                gl.bindFramebuffer(gl.DRAW_FRAMEBUFFER, resolved);
                gl.blitFramebuffer(0, 0, width, height, 0, 0, width, height, gl.COLOR_BUFFER_BIT, gl.NEAREST);
                gl.bindFramebuffer(gl.FRAMEBUFFER, null);
            },
        };
    }

    const meshOf = (r, g) => r.litMesh({
        positions: new Float32Array(g.positions), normals: new Float32Array(g.normals),
        colors: new Float32Array(g.colors), indices: new Uint32Array(g.indices),
    });

    function build(state) {
        const r = state.r, gl = r.gl;
        state.lit = r.lit();
        state.domeProgram = r.program(DOME_VS, DOME_FS);
        state.copy = r.program(COPY_VS, COPY_FS);
        state.target = target(r);
        state.points = r.glowPoints(40);
        state.domeMesh = meshOf(r, dome());
        state.vao = gl.createVertexArray();
        r.track(() => gl.deleteVertexArray(state.vao));
        state.meshes = null;
        upload(state);
    }

    function upload(state) {
        const r = state.r, { solid, glow, knob } = state.grown;
        if (state.meshes) for (const mesh of Object.values(state.meshes)) mesh?.dispose();
        state.meshes = { solid: meshOf(r, solid), glow: glow.indices.length ? meshOf(r, glow) : null, knob: meshOf(r, knob) };
    }

    function draw(state, dt, seconds) {
        const gl3 = window.powatchGL3, { M, V } = gl3;
        const r = state.r, gl = r.gl;
        if (!r.resize()) return false;
        const reduced = state.loop.reduced();
        if (!reduced && !state.dragging) state.turn += dt * 0.16;

        const aspect = r.width / r.height;
        const distance = gl3.fitDistance(1.8, 1.6, FOVY, aspect) + 1.0;
        const eye = gl3.orbitEye(TARGET, 0, state.pitch, distance);
        const view = M.lookAt(eye, TARGET);
        const projection = M.perspective(FOVY, aspect, 0.3, distance + 12);
        const viewProj = M.mul(projection, view);
        const model = M.place([0, 0, 0], state.turn);
        const { light } = state.stats;
        const night = 1 - light;
        const sunColor = V.mix([0.32, 0.42, 0.75], [1.05, 0.92, 0.72], light);

        r.begin();
        state.target.bind();
        state.lit.use({
            uViewProj: viewProj, uModel: model, uCamPos: eye, uSunDir: V.norm([-0.5, 0.75, 0.55]), uSunColor: sunColor,
            uSky: V.mix([0.3, 0.34, 0.55], [0.6, 0.64, 0.7], light), uGround: V.mix([0.13, 0.11, 0.2], [0.3, 0.24, 0.2], light),
            uPointPos: new Float32Array([0, 1.15, 0.2, 0, 0, 0, 0, 0, 0]),
            uPointColor: new Float32Array([...V.scale([1, 0.8, 0.4], Math.min(1, state.stats.moments / 12) * (0.25 + night * 0.6)), 0, 0, 0, 0, 0, 0]),
            uPointRange: new Float32Array([2.4, 0, 0]), uRim: 0.12,
        });
        state.meshes.solid.draw();
        if (state.meshes.glow) {
            state.lit.set({ uEmissive: [1.0, 0.75, 0.25] });
            state.meshes.glow.draw();
        }
        const flies = state.grown.fireflies;
        if (flies.length) {
            const positions = new Float32Array(120), sizes = new Float32Array(40), colors = new Float32Array(160);
            flies.forEach((f, i) => {
                const t = reduced ? 0 : seconds * f.speed + f.phase;
                positions.set(M.point(model, [f.x + Math.sin(t) * 0.06, f.y + Math.sin(t * 1.7) * 0.05, f.z + Math.cos(t * 0.8) * 0.06]), i * 3);
                sizes[i] = 0.2;
                colors.set([1, 0.83, 0.35, (reduced ? 0.8 : 0.55 + 0.45 * Math.sin(t * 2.6)) * (0.6 + night * 0.4)], i * 4);
            });
            state.points.draw(viewProj, gl.drawingBufferHeight / (2 * Math.tan(FOVY / 2)), positions, sizes, colors, flies.length);
        }
        state.target.resolve();

        // The picture as it is, then the glass over it, then the knob on top of the glass.
        gl.disable(gl.DEPTH_TEST);
        gl.activeTexture(gl.TEXTURE0);
        gl.bindTexture(gl.TEXTURE_2D, state.target.texture);
        state.copy.use({ uScene: 0 });
        gl.bindVertexArray(state.vao);
        gl.drawArrays(gl.TRIANGLES, 0, 3);
        gl.bindVertexArray(null);
        gl.enable(gl.CULL_FACE);
        state.domeProgram.use({
            uViewProj: viewProj, uCamPos: eye, uScene: 0, uRes: [gl.drawingBufferWidth, gl.drawingBufferHeight],
            uRight: [view[0], view[4], view[8]], uUp: [view[1], view[5], view[9]], uTint: V.mix([0.35, 0.5, 0.85], [0.62, 0.84, 1], light),
        });
        state.domeMesh.draw();
        gl.disable(gl.CULL_FACE);
        gl.bindTexture(gl.TEXTURE_2D, null);
        gl.enable(gl.DEPTH_TEST);
        state.lit.use({ uViewProj: viewProj, uModel: model, uCamPos: eye, uSunColor: sunColor, uSpec: 0.8, uRim: 0.2 });
        state.meshes.knob.draw();
        return !reduced || state.dragging;
    }

    // ---------------------------------------------------------------- API

    function release(canvas) {
        const state = scenes.get(canvas);
        if (!state) return;
        scenes.delete(canvas);
        state.loop?.stop();
        state.detach?.();
        canvas.removeEventListener('webglcontextlost', state.onLost);
        canvas.removeEventListener('webglcontextrestored', state.onRestored);
        state.r?.dispose();
    }

    function render(canvas, json) {
        if (!canvas) return false;
        const gl3 = window.powatchGL3;
        const stats = parse(json);
        let state = scenes.get(canvas);
        if (state) {
            state.stats = stats;
            state.grown = grow(stats);
            if (state.r) {
                upload(state);
                state.loop.invalidate();
            }
            return Boolean(state.r);
        }
        state = { stats, grown: grow(stats), turn: 0.5, pitch: 0.33, dragging: false, r: gl3.createRenderer(canvas) };
        scenes.set(canvas, state);
        if (!state.r) {
            // The file can still be saved without WebGL2; only the picture is missing.
            gl3.fallback(canvas, 'The 3D terrarium needs WebGL2, which this browser does not offer.');
            return false;
        }
        build(state);
        state.detach = gl3.pointer(canvas, {
            down: () => { state.dragging = true; },
            drag: (_, dx, dy) => {
                state.turn += dx * 0.01;
                state.pitch = Math.max(0.08, Math.min(0.95, state.pitch + dy * 0.006));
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
        return true;
    }

    function exportGlb(canvas, fileName) {
        const state = scenes.get(canvas);
        if (!state) return false;
        const { solid, glow, knob } = state.grown;
        const offset = solid.positions.length / 3;
        const body = {
            positions: solid.positions.concat(knob.positions), normals: solid.normals.concat(knob.normals),
            colors: solid.colors.concat(knob.colors), indices: solid.indices.concat(knob.indices.map((i) => i + offset)),
        };
        const blob = writeGlb([
            { name: 'Terrarium', g: body, material: 0 },
            { name: 'Fireflies', g: glow, material: 1 },
            { name: 'GlassDome', g: dome(), material: 2 },
        ]);
        const name = String(fileName || 'terrarium').replace(/[\\/:*?"<>|]+/g, '-').replace(/\.glb$/i, '');
        const link = document.createElement('a');
        link.href = URL.createObjectURL(blob);
        link.download = `${name}.glb`;
        document.body.appendChild(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(link.href), 30000);
        return true;
    }

    window.powatchTerrarium = {
        render: (canvas, json) => withGl(() => render(canvas, json)),
        exportGlb: (canvas, fileName) => withGl(() => exportGlb(canvas, fileName)),
        release: (canvas) => withGl(() => release(canvas)),
    };
})();
