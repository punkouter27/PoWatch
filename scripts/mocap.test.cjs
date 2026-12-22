// Full-body capture's maths (wwwroot/js/mocap-solve.js, mocap-glb.js) against synthetic bodies whose
// answer is known: the solved skeleton must point every bone where the points do, the BVH and GLB must
// read back, and a character with another rest pose and facing must end up pointing the same way.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { resolve } = require('node:path');
const vm = require('node:vm');

const context = { console, Math, JSON, Map, Set, WeakMap, Number, String, Array, Object, Error, TextEncoder, TextDecoder, Uint8Array, Uint16Array, Float32Array, Float64Array, DataView, Infinity };
context.globalThis = context;
vm.createContext(context);
for (const file of ['mocap-solve.js', 'mocap-glb.js']) {
    vm.runInContext(readFileSync(resolve(__dirname, '..', 'src', 'PoWatch.Client', 'wwwroot', 'js', file), 'utf8'), context);
}
const solver = context.powatchMocapSolve;
const glb = context.powatchMocapGlb;
const M = solver.math;

const yaw = (deg) => [0, Math.sin(deg * Math.PI / 360), 0, Math.cos(deg * Math.PI / 360)];
const angle = (a, b) => Math.acos(Math.max(-1, Math.min(1, M.dot(M.normalize(a), M.normalize(b))))) * 180 / Math.PI;

/** A person in glTF axes (facing +Z, own left +X), hips at the origin; `change` edits the points. */
function person(change) {
    const p = {};
    for (const [side, x] of [['l', 1], ['r', -1]]) {
        p[`${side}Hip`] = [x * 0.1, 0, 0];
        p[`${side}Shoulder`] = [x * 0.18, 0.5, 0];
        p[`${side}Elbow`] = [x * 0.46, 0.5, 0];
        p[`${side}Wrist`] = [x * 0.72, 0.5, 0];
        p[`${side}Pinky`] = [x * 0.8, 0.5, -0.02];
        p[`${side}Index`] = [x * 0.8, 0.5, 0.02];
        p[`${side}Ear`] = [x * 0.07, 0.65, 0];
        p[`${side}Knee`] = [x * 0.1, -0.45, 0];
        p[`${side}Ankle`] = [x * 0.1, -0.88, 0];
        p[`${side}Heel`] = [x * 0.1, -0.95, -0.05];
        p[`${side}Toe`] = [x * 0.1, -0.95, 0.15];
    }
    p.nose = [0, 0.62, 0.1];
    change?.(p);
    return p;
}

const INDEX = { nose: 0, lEar: 7, rEar: 8, lShoulder: 11, rShoulder: 12, lElbow: 13, rElbow: 14, lWrist: 15, rWrist: 16, lPinky: 17, rPinky: 18, lIndex: 19, rIndex: 20, lHip: 23, rHip: 24, lKnee: 25, rKnee: 26, lAnkle: 27, rAnkle: 28, lHeel: 29, rHeel: 30, lToe: 31, rToe: 32 };

/**
 * Frames as body-overlay.js stores them (MediaPipe axes: x right, y down, z away), `turn` applied to every
 * point. `where(f)` gives the hips' place in the picture that frame, [x, y] in frame widths (2 m each).
 */
function frames(p, count = 20, turn = [0, 0, 0, 1], where = () => [0.5, 0.5]) {
    const times = new Float64Array(count), data = new Float32Array(count * solver.PER_FRAME);
    for (let f = 0; f < count; f++) {
        times[f] = 1_700_000_000_000 + (f * 33);
        const o = f * solver.PER_FRAME;
        data.set([...where(f), 2], o);
        for (const [name, i] of Object.entries(INDEX)) {
            const g = M.qrot(turn, p[name]);
            data.set([g[0], -g[1], -g[2], 1], o + solver.HEADER + (i * solver.PER_POINT));
        }
    }
    return { times, data };
}

/** Each bone's direction in frame f of the solved animation, by name. */
function directions(anim, f) {
    const { joints, tips } = solver.pose(anim, f);
    const out = {};
    anim.names.forEach((name, b) => {
        const tip = tips[b] ?? joints[anim.names.indexOf(anim.tips[b])];
        out[name] = M.sub(tip, joints[b]);
    });
    return out;
}

/** The same directions straight from the points (the joints mocap-solve.js builds). */
function wanted(p) {
    const mid = (a, b) => M.scale(M.add(a, b), 0.5);
    return {
        LeftArm: M.sub(p.lElbow, p.lShoulder), LeftForeArm: M.sub(p.lWrist, p.lElbow), RightArm: M.sub(p.rElbow, p.rShoulder),
        LeftUpLeg: M.sub(p.lKnee, p.lHip), LeftLeg: M.sub(p.lAnkle, p.lKnee), RightLeg: M.sub(p.rAnkle, p.rKnee),
        Hips: M.sub(mid(p.lShoulder, p.rShoulder), mid(p.lHip, p.rHip)),
        LeftHand: M.sub(mid(p.lIndex, p.lPinky), p.lWrist),
    };
}

function waving(p) {
    // Left arm out and up, elbow bent forward; right arm down; left knee lifted; hand turned.
    p.lElbow = [0.4, 0.7, 0.05];
    p.lWrist = [0.45, 0.95, 0.2];
    p.lIndex = [0.47, 1.03, 0.26];
    p.lPinky = [0.43, 1.04, 0.22];
    p.rElbow = [-0.22, 0.22, 0.02];
    p.rWrist = [-0.24, -0.04, 0.08];
    p.lKnee = [0.12, -0.25, 0.35];
    p.lAnkle = [0.12, -0.65, 0.4];
    p.lHeel = [0.12, -0.72, 0.36];
    p.lToe = [0.12, -0.68, 0.55];
}

test('every solved bone points where the captured joints do', () => {
    for (const change of [undefined, waving]) {
        const p = person(change);
        const { times, data } = frames(p);
        const anim = solver.solve(times, data, 30);
        assert.equal(anim.names.length, 22);
        assert.ok(anim.count >= 19);
        const got = directions(anim, 5);
        for (const [name, d] of Object.entries(wanted(p))) assert.ok(angle(got[name], d) < 2, `${name} is ${angle(got[name], d).toFixed(1)}° off`);
    }
});

test('a body turned about the vertical turns only the hips', () => {
    const still = solver.solve(...Object.values(frames(person(waving))), 30);
    const turned = solver.solve(...Object.values(frames(person(waving), 20, yaw(40))), 30);
    const B = still.names.length;
    const hips = Array.from(turned.local.subarray(5 * B * 4, (5 * B * 4) + 4));
    assert.ok(Math.abs(Math.abs(M.qmul(hips, M.qinv(yaw(40)))[3]) - 1) < 1e-3, 'the hips carry the 40° turn');
    for (let b = 1; b < B; b++) {
        const o = ((5 * B) + b) * 4;
        const a = Array.from(still.local.subarray(o, o + 4)), c = Array.from(turned.local.subarray(o, o + 4));
        const d = Math.abs((a[0] * c[0]) + (a[1] * c[1]) + (a[2] * c[2]) + (a[3] * c[3]));
        assert.ok(d > 0.999, `${still.names[b]} changed with the turn`);
    }
});

/** A limb's middle joint (name) in frame f, from the line between its ends: [x, y, z]. */
function bend(anim, f, upper, middle, lower) {
    const { joints } = solver.pose(anim, f);
    const [a, b, c] = [upper, middle, lower].map((name) => joints[anim.names.indexOf(name)]);
    const axis = M.normalize(M.sub(c, a));
    const limb = M.sub(b, a);
    return M.sub(limb, M.scale(axis, M.dot(limb, axis)));
}

/** Where a joint is, frame by frame. */
const track = (anim, name) => Array.from({ length: anim.count }, (_, f) => solver.pose(anim, f).joints[anim.names.indexOf(name)]);
const spread = (values) => Math.max(...values) - Math.min(...values);

test('a knee or elbow captured bending backwards is turned to bend the way it can', () => {
    const p = person((q) => {
        q.lKnee = [0.1, -0.45, -0.12];          // behind the line from hip to ankle
        q.lElbow = [0.2, 0.22, 0];              // arm hanging, forearm going back
        q.lWrist = [0.2, 0.0, -0.2];
    });
    const anim = solver.solve(...Object.values(frames(p)), 30);
    assert.ok(bend(anim, 5, 'LeftUpLeg', 'LeftLeg', 'LeftFoot')[2] >= -0.005, 'the knee points forward');
    assert.ok(bend(anim, 5, 'LeftArm', 'LeftForeArm', 'LeftHand')[2] < 0, 'the elbow points back');
});

test('a foot that is down stays put while the capture wobbles, and a real slide is kept', () => {
    const wobble = frames(person(), 60, undefined, (f) => [0.5 + (0.015 * Math.sin(f * Math.PI / 10)), 0.5]);
    const planted = solver.solve(wobble.times, wobble.data, 30);
    for (const name of ['LeftFoot', 'RightFoot', 'LeftToeBase']) {
        const at = track(planted, name).slice(5, 55);
        assert.ok(spread(at.map((v) => v[0])) < 0.005, `${name} skates ${spread(at.map((v) => v[0])).toFixed(3)} m`);
    }
    const slide = frames(person(), 60, undefined, (f) => [0.2 + (0.01 * f), 0.5]);
    const x = track(solver.solve(slide.times, slide.data, 30), 'LeftFoot').map((v) => v[0]);
    assert.ok(x[55] - x[5] > 0.85, 'moving at 0.6 m/s is not planted');
});

test('a jump follows an arc off the floor instead of standing on its feet', () => {
    // Half a second in the air, the whole body 30 cm up in the picture at the top (0.15 frame widths).
    const height = (f) => (f > 20 && f < 36 ? 0.6 * ((f - 20) / 16) * (1 - ((f - 20) / 16)) : 0);
    const jump = frames(person(), 56, undefined, (f) => [0.5, 0.5 - height(f)]);
    const anim = solver.solve(jump.times, jump.data, 30);
    const hips = track(anim, 'Hips').map((v) => v[1]), toes = track(anim, 'LeftToeBase').map((v) => v[1]);
    const rise = Math.max(...hips) - hips[5];
    assert.ok(rise > 0.2 && rise < 0.45, `rose ${rise.toFixed(2)} m`);
    assert.ok(Math.max(...toes) > 0.2, 'the feet leave the floor');
    for (const f of [5, 50]) assert.ok(Math.abs(toes[f]) < 0.01 && Math.abs(hips[f] - hips[5]) < 0.01, `frame ${f} stands on the floor`);
});

test('Z-X-Y Euler angles rebuild the rotation they came from', () => {
    const rad = Math.PI / 180;
    for (const q of [yaw(30), M.qnorm([0.3, -0.2, 0.5, 0.8]), M.qnorm([-0.7, 0.1, 0.1, 0.2]), [0, 0, 0, 1]]) {
        const [z, x, y] = M.eulerZXY(q).map((v) => v * rad);
        const rz = [0, 0, Math.sin(z / 2), Math.cos(z / 2)];
        const rx = [Math.sin(x / 2), 0, 0, Math.cos(x / 2)];
        const ry = [0, Math.sin(y / 2), 0, Math.cos(y / 2)];
        const back = M.qmul(M.qmul(rz, rx), ry);
        assert.ok(Math.abs((back[0] * q[0]) + (back[1] * q[1]) + (back[2] * q[2]) + (back[3] * q[3])) > 0.99999);
    }
});

test('the BVH has one value per channel on every frame line', () => {
    const anim = solver.solve(...Object.values(frames(person(waving), 12)), 30);
    const text = solver.toBvh(anim);
    const channels = [...text.matchAll(/CHANNELS (\d+)/g)].reduce((n, m) => n + Number(m[1]), 0);
    assert.equal(channels, 6 + (21 * 3));
    const motion = text.split('MOTION\n')[1].trim().split('\n');
    assert.equal(motion[0], `Frames: ${anim.count}`);
    const rows = motion.slice(2);
    assert.equal(rows.length, anim.count);
    for (const row of rows) assert.equal(row.split(' ').map(Number).filter(Number.isFinite).length, channels);
    assert.equal((text.match(/\{/g) ?? []).length, (text.match(/\}/g) ?? []).length);
});

test('the GLB mannequin reads back as a skinned, animated skeleton', () => {
    const anim = solver.solve(...Object.values(frames(person(waving), 12)), 30);
    const { json, bin } = glb.parse(glb.mannequin(anim));
    assert.equal(json.asset.version, '2.0');
    assert.equal(json.skins[0].joints.length, 22);
    assert.equal(json.animations[0].channels.length, 23);
    assert.equal(json.buffers[0].byteLength, bin.byteLength);
    for (const v of json.bufferViews) assert.ok(v.byteOffset % 4 === 0 && v.byteOffset + v.byteLength <= bin.byteLength);
    const times = json.accessors[json.animations[0].samplers[0].input];
    assert.equal(times.count, anim.count);
});

test('bone names from common rigs map to the skeleton', () => {
    const cases = {
        'mixamorig:LeftForeArm': 'LeftForeArm', 'mixamorig1:Hips': 'Hips', upperarm_l: 'LeftArm', calf_r: 'RightLeg',
        spine_03: 'Spine2', J_Bip_L_UpperArm: 'LeftArm', J_Bip_C_Hips: 'Hips', 'upper_arm.L': 'LeftArm', 'thigh.R': 'RightUpLeg',
        'Bip01 L Thigh': 'LeftUpLeg', pelvis: 'Hips', ball_l: 'LeftToeBase', LeftHandIndex1: null, HeadTop_End: null,
    };
    for (const [name, bone] of Object.entries(cases)) assert.equal(glb.boneFor(name), bone, name);
});

test('a character with its own rest pose and facing moves its bones the captured way', () => {
    const still = solver.solve(...Object.values(frames(person(), 12)), 30);
    const anim = solver.solve(...Object.values(frames(person(waving), 12)), 30);
    // A character made from the T-pose, renamed Mixamo-style, its left arm lowered to an A-pose and the
    // whole of it turned to face -Z under an "Armature" node.
    const { json, bin } = glb.parse(glb.mannequin(still));
    json.nodes.forEach((n, i) => { if (i < 22) n.name = `mixamorig:${n.name}`; });
    const leftArm = json.nodes.findIndex((n) => n.name === 'mixamorig:LeftArm');
    json.nodes[leftArm].rotation = [0, 0, Math.sin(-Math.PI / 8), Math.cos(-Math.PI / 8)];
    json.nodes.push({ name: 'Armature', rotation: yaw(180), children: [0] });
    json.scenes[0].nodes = [json.nodes.length - 1, 22];
    json.animations = [];
    const character = (() => {
        // The edited JSON and the same binary chunk, as a .glb again.
        const text = new TextEncoder().encode(JSON.stringify(json));
        const jl = Math.ceil(text.length / 4) * 4, total = 28 + jl + bin.byteLength;
        const out = new Uint8Array(total), dv = new DataView(out.buffer);
        dv.setUint32(0, 0x46546C67, true); dv.setUint32(4, 2, true); dv.setUint32(8, total, true);
        dv.setUint32(12, jl, true); dv.setUint32(16, 0x4E4F534A, true); out.set(text, 20); out.fill(0x20, 20 + text.length, 20 + jl);
        dv.setUint32(20 + jl, bin.byteLength, true); dv.setUint32(24 + jl, 0x004E4942, true); out.set(bin, 28 + jl);
        return out;
    })();

    const result = glb.retarget(anim, character);
    assert.equal(result.missing.length, 0);
    const back = glb.parse(result.bytes);
    const clip = back.json.animations.find((a) => a.name === 'PoWatch mocap');
    assert.ok(clip);
    const read = (accessor) => {
        const a = back.json.accessors[accessor], v = back.json.bufferViews[a.bufferView];
        return new Float32Array(back.bin.buffer.slice(back.bin.byteOffset + v.byteOffset, back.bin.byteOffset + v.byteOffset + v.byteLength));
    };
    const f = 5;
    const rotation = new Map(clip.channels.filter((c) => c.target.path === 'rotation')
        .map((c) => [c.target.node, Array.from(read(clip.samplers[c.sampler].output).subarray(f * 4, (f * 4) + 4))]));
    // The character's world turn of a node at frame f, from the armature down.
    const parent = new Map();
    back.json.nodes.forEach((n, i) => (n.children ?? []).forEach((c) => parent.set(c, i)));
    const worldQ = (i) => {
        const own = rotation.get(i) ?? back.json.nodes[i].rotation ?? [0, 0, 0, 1];
        return parent.has(i) ? M.qmul(worldQ(parent.get(i)), own) : own;
    };
    const byName = (name) => back.json.nodes.findIndex((n) => n.name === `mixamorig:${name}`);
    const captured = directions(anim, f);
    for (const [bone, child] of [['LeftArm', 'LeftForeArm'], ['LeftForeArm', 'LeftHand'], ['LeftUpLeg', 'LeftLeg'], ['RightArm', 'RightForeArm']]) {
        const n = byName(bone);
        const d = M.qrot(worldQ(n), back.json.nodes[byName(child)].translation);
        const want = M.qrot(yaw(180), captured[bone]);
        assert.ok(angle(d, want) < 2, `${bone} is ${angle(d, want).toFixed(1)}° off`);
    }
});
