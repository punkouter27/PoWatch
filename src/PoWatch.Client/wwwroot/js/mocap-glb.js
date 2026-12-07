// glTF binary (GLB) for full-body capture, written by hand (no library): pure arithmetic and bytes,
// so `node` runs it too (scripts/mocap.test.cjs).
//
// mannequin(anim)          a GLB of its own: the solved skeleton with a plain box-per-bone mesh skinned
//                          to it, and the take as one animation. Opens in Blender, Unity, Godot, three.js.
// retarget(anim, glbBytes) the user's own character (a self-contained .glb with a skin) with the take
//                          added as a new animation, "PoWatch mocap". Bones are found by name (Mixamo,
//                          Unreal, VRM, Unity/Blender "upper_arm.L" and similar); each mapped bone takes the
//                          same world turn the captured bone made from its T-pose, after its own rest pose
//                          (A-pose, T-pose) is lined up with it, so the character's proportions and rest pose
//                          stay its own. Unmapped bones (fingers, twist bones) keep their rest pose.
(function (root) {
  'use strict';

  const S = () => root.powatchMocapSolve;
  const FLOAT = 5126, UBYTE = 5121, USHORT = 5123;
  const GLB_MAGIC = 0x46546C67, CHUNK_JSON = 0x4E4F534A, CHUNK_BIN = 0x004E4942;

  // --- writing ---------------------------------------------------------------------------------
  /** Accumulates binary views and accessors onto a glTF JSON whose buffer 0 already holds `bin`. */
  function builder(json, bin) {
    json.buffers ??= [];
    if (json.buffers.length === 0) json.buffers.push({ byteLength: 0 });
    if (json.buffers[0].uri !== undefined) throw new Error('Only a self-contained .glb can be used (its buffer is a separate file).');
    json.bufferViews ??= [];
    json.accessors ??= [];
    const parts = [];
    let size = 0;
    if (bin && bin.byteLength) { parts.push(bin); size = bin.byteLength; }

    function pad() {
      const extra = (4 - (size % 4)) % 4;
      if (extra) { parts.push(new Uint8Array(extra)); size += extra; }
    }
    function view(typed, target) {
      pad();
      const bytes = new Uint8Array(typed.buffer, typed.byteOffset, typed.byteLength);
      parts.push(bytes);
      json.bufferViews.push({ buffer: 0, byteOffset: size, byteLength: bytes.byteLength, ...(target ? { target } : {}) });
      size += bytes.byteLength;
      return json.bufferViews.length - 1;
    }
    const WIDTH = { SCALAR: 1, VEC3: 3, VEC4: 4, MAT4: 16 };
    function accessor(typed, type, componentType, { target, bounds } = {}) {
      const width = WIDTH[type];
      const entry = { bufferView: view(typed, target), componentType, count: typed.length / width, type };
      if (bounds) {
        const min = new Array(width).fill(Infinity), max = new Array(width).fill(-Infinity);
        for (let i = 0; i < typed.length; i++) { const c = i % width; min[c] = Math.min(min[c], typed[i]); max[c] = Math.max(max[c], typed[i]); }
        entry.min = min.map(Math.fround);
        entry.max = max.map(Math.fround);
      }
      json.accessors.push(entry);
      return json.accessors.length - 1;
    }
    function finish() {
      pad();
      const out = new Uint8Array(size);
      let at = 0;
      for (const p of parts) { out.set(p, at); at += p.byteLength; }
      json.buffers[0].byteLength = size;
      return out;
    }
    return { accessor, finish };
  }

  /** JSON and BIN chunks into a GLB file (Uint8Array). */
  function glb(json, bin) {
    const text = new TextEncoder().encode(JSON.stringify(json));
    const jsonLength = Math.ceil(text.byteLength / 4) * 4;
    const binLength = bin.byteLength;
    const total = 12 + 8 + jsonLength + (binLength ? 8 + binLength : 0);
    const out = new Uint8Array(total);
    const dv = new DataView(out.buffer);
    dv.setUint32(0, GLB_MAGIC, true);
    dv.setUint32(4, 2, true);
    dv.setUint32(8, total, true);
    dv.setUint32(12, jsonLength, true);
    dv.setUint32(16, CHUNK_JSON, true);
    out.set(text, 20);
    out.fill(0x20, 20 + text.byteLength, 20 + jsonLength);
    if (binLength) {
      dv.setUint32(20 + jsonLength, binLength, true);
      dv.setUint32(24 + jsonLength, CHUNK_BIN, true);
      out.set(bin, 28 + jsonLength);
    }
    return out;
  }

  /** A GLB file → { json, bin }. Throws on anything that is not GLB version 2. */
  function parse(bytes) {
    const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
    const dv = new DataView(u8.buffer, u8.byteOffset, u8.byteLength);
    if (u8.byteLength < 20 || dv.getUint32(0, true) !== GLB_MAGIC) throw new Error('That file is not a .glb (binary glTF).');
    if (dv.getUint32(4, true) !== 2) throw new Error('Only glTF 2.0 .glb files can be used.');
    let at = 12, json = null, bin = new Uint8Array(0);
    while (at + 8 <= u8.byteLength) {
      const length = dv.getUint32(at, true), type = dv.getUint32(at + 4, true);
      const body = u8.subarray(at + 8, at + 8 + length);
      if (type === CHUNK_JSON) json = JSON.parse(new TextDecoder().decode(body));
      else if (type === CHUNK_BIN && bin.byteLength === 0) bin = body.slice();
      at += 8 + length;
    }
    if (!json) throw new Error('That .glb has no JSON chunk.');
    return { json, bin };
  }

  /** The times of each frame in seconds. */
  function timeline(anim) {
    const t = new Float32Array(anim.count);
    for (let f = 0; f < anim.count; f++) t[f] = f / anim.fps;
    return t;
  }

  // --- the mannequin ---------------------------------------------------------------------------
  /** Box size across (x) and through (z) for a bone of that name, metres. */
  function girth(name, len) {
    if (name === 'Hips' || name.startsWith('Spine')) return [0.26, 0.16];
    if (name === 'Head') return [0.16, 0.18];
    if (name === 'Neck') return [0.09, 0.09];
    if (name.endsWith('Shoulder')) return [0.07, 0.07];
    if (name.endsWith('Hand') || name.endsWith('Foot') || name.endsWith('ToeBase')) return [0.07, 0.04];
    return [Math.max(0.05, Math.min(0.11, len * 0.3)), Math.max(0.05, Math.min(0.11, len * 0.3))];
  }

  function mannequin(anim) {
    const { sub, cross, normalize, length, add, scale } = S().math;
    const B = anim.names.length;
    const json = {
      asset: { version: '2.0', generator: 'PoWatch full-body capture' },
      scene: 0,
      scenes: [{ name: 'PoWatch mocap', nodes: [0, B] }],
      nodes: [],
      meshes: [],
      skins: [],
      materials: [{ name: 'Mannequin', pbrMetallicRoughness: { baseColorFactor: [0.62, 0.66, 0.74, 1], metallicFactor: 0, roughnessFactor: 0.8 } }],
      animations: [],
    };
    const b = builder(json, null);
    for (let i = 0; i < B; i++) {
      const children = [];
      for (let c = 0; c < B; c++) if (anim.parents[c] === i) children.push(c);
      json.nodes.push({ name: anim.names[i], translation: anim.offsets[i].map(Math.fround), ...(children.length ? { children } : {}) });
    }
    json.nodes.push({ name: 'Mannequin', mesh: 0, skin: 0 });

    // One box per bone, from its joint to its tip, skinned wholly to that bone.
    const positions = [], normals = [], joints = [], weights = [], indices = [];
    for (let i = 0; i < B; i++) {
      const name = anim.names[i];
      const a = anim.rest[name], tip = anim.rest[anim.tips[i]];
      const dir = sub(tip, a), len = length(dir);
      if (len < 1e-4) continue;
      const along = normalize(dir);
      const side = normalize(Math.abs(along[0]) > 0.9 ? cross(along, [0, 1, 0]) : cross([0, 0, 1], along).map((v) => -v));
      const depth = normalize(cross(along, side));
      const [gx, gz] = girth(name, len);
      const corner = (u, v, w) => add(add(add(a, scale(along, u * len)), scale(side, v * gx / 2)), scale(depth, w * gz / 2));
      const faces = [
        [[0, -1, -1], [1, -1, -1], [1, 1, -1], [0, 1, -1], scale(depth, -1)],
        [[0, -1, 1], [0, 1, 1], [1, 1, 1], [1, -1, 1], depth],
        [[0, -1, -1], [0, -1, 1], [1, -1, 1], [1, -1, -1], scale(side, -1)],
        [[0, 1, -1], [1, 1, -1], [1, 1, 1], [0, 1, 1], side],
        [[0, -1, -1], [0, 1, -1], [0, 1, 1], [0, -1, 1], scale(along, -1)],
        [[1, -1, -1], [1, -1, 1], [1, 1, 1], [1, 1, -1], along],
      ];
      for (const [p0, p1, p2, p3, n] of faces) {
        const base = positions.length / 3;
        for (const c of [p0, p1, p2, p3]) {
          positions.push(...corner(...c));
          normals.push(...n);
          joints.push(i, 0, 0, 0);
          weights.push(1, 0, 0, 0);
        }
        // Wound so the face's normal points out (counter-clockwise seen from outside).
        const p = [corner(...p0), corner(...p1), corner(...p2)];
        const facing = S().math.dot(cross(sub(p[1], p[0]), sub(p[2], p[0])), n);
        if (facing >= 0) indices.push(base, base + 1, base + 2, base, base + 2, base + 3);
        else indices.push(base, base + 2, base + 1, base, base + 3, base + 2);
      }
    }
    const ARRAY = 34962, ELEMENTS = 34963;
    json.meshes.push({
      name: 'Mannequin',
      primitives: [{
        attributes: {
          POSITION: b.accessor(new Float32Array(positions), 'VEC3', FLOAT, { target: ARRAY, bounds: true }),
          NORMAL: b.accessor(new Float32Array(normals), 'VEC3', FLOAT, { target: ARRAY }),
          JOINTS_0: b.accessor(new Uint8Array(joints), 'VEC4', UBYTE, { target: ARRAY }),
          WEIGHTS_0: b.accessor(new Float32Array(weights), 'VEC4', FLOAT, { target: ARRAY }),
        },
        indices: b.accessor(new Uint16Array(indices), 'SCALAR', USHORT, { target: ELEMENTS }),
        material: 0,
      }],
    });
    // Rest rotations are all identity, so each inverse bind matrix only undoes the joint's rest position.
    const ibm = new Float32Array(B * 16);
    for (let i = 0; i < B; i++) {
      const p = anim.rest[anim.names[i]];
      ibm.set([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, -p[0], -p[1], -p[2], 1], i * 16);
    }
    json.skins.push({ name: 'Skeleton', joints: [...Array(B).keys()], skeleton: 0, inverseBindMatrices: b.accessor(ibm, 'MAT4', FLOAT) });

    const input = b.accessor(timeline(anim), 'SCALAR', FLOAT, { bounds: true });
    const samplers = [], channels = [];
    const translation = new Float32Array(anim.count * 3);
    for (let f = 0; f < anim.count * 3; f++) translation[f] = anim.root[f];
    samplers.push({ input, output: b.accessor(translation, 'VEC3', FLOAT), interpolation: 'LINEAR' });
    channels.push({ sampler: 0, target: { node: 0, path: 'translation' } });
    for (let i = 0; i < B; i++) {
      const out = new Float32Array(anim.count * 4);
      for (let f = 0; f < anim.count; f++) out.set(anim.local.subarray(((f * B) + i) * 4, ((f * B) + i + 1) * 4), f * 4);
      samplers.push({ input, output: b.accessor(out, 'VEC4', FLOAT), interpolation: 'LINEAR' });
      channels.push({ sampler: samplers.length - 1, target: { node: i, path: 'rotation' } });
    }
    json.animations.push({ name: 'PoWatch mocap', samplers, channels });
    return glb(json, b.finish());
  }

  // --- the user's character -------------------------------------------------------------------
  // 4×4 matrices are column-major arrays of 16, as glTF writes them.
  function compose(t, r, s) {
    const [x, y, z, w] = r;
    const [sx, sy, sz] = s;
    return [
      (1 - (2 * ((y * y) + (z * z)))) * sx, 2 * ((x * y) + (z * w)) * sx, 2 * ((x * z) - (y * w)) * sx, 0,
      2 * ((x * y) - (z * w)) * sy, (1 - (2 * ((x * x) + (z * z)))) * sy, 2 * ((y * z) + (x * w)) * sy, 0,
      2 * ((x * z) + (y * w)) * sz, 2 * ((y * z) - (x * w)) * sz, (1 - (2 * ((x * x) + (y * y)))) * sz, 0,
      t[0], t[1], t[2], 1,
    ];
  }
  function multiply(a, b) {
    const out = new Array(16).fill(0);
    for (let c = 0; c < 4; c++) for (let r = 0; r < 4; r++) for (let k = 0; k < 4; k++) out[(c * 4) + r] += a[(k * 4) + r] * b[(c * 4) + k];
    return out;
  }
  function invert(m) {
    const inv = new Array(16);
    inv[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15] + m[9] * m[7] * m[14] + m[13] * m[6] * m[11] - m[13] * m[7] * m[10];
    inv[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15] - m[8] * m[7] * m[14] - m[12] * m[6] * m[11] + m[12] * m[7] * m[10];
    inv[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15] + m[8] * m[7] * m[13] + m[12] * m[5] * m[11] - m[12] * m[7] * m[9];
    inv[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14] - m[8] * m[6] * m[13] - m[12] * m[5] * m[10] + m[12] * m[6] * m[9];
    inv[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15] - m[9] * m[3] * m[14] - m[13] * m[2] * m[11] + m[13] * m[3] * m[10];
    inv[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15] + m[8] * m[3] * m[14] + m[12] * m[2] * m[11] - m[12] * m[3] * m[10];
    inv[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15] - m[8] * m[3] * m[13] - m[12] * m[1] * m[11] + m[12] * m[3] * m[9];
    inv[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14] + m[8] * m[2] * m[13] + m[12] * m[1] * m[10] - m[12] * m[2] * m[9];
    inv[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15] + m[5] * m[3] * m[14] + m[13] * m[2] * m[7] - m[13] * m[3] * m[6];
    inv[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15] - m[4] * m[3] * m[14] - m[12] * m[2] * m[7] + m[12] * m[3] * m[6];
    inv[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15] + m[4] * m[3] * m[13] + m[12] * m[1] * m[7] - m[12] * m[3] * m[5];
    inv[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14] - m[4] * m[2] * m[13] - m[12] * m[1] * m[6] + m[12] * m[2] * m[5];
    inv[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11] - m[5] * m[3] * m[10] - m[9] * m[2] * m[7] + m[9] * m[3] * m[6];
    inv[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11] + m[4] * m[3] * m[10] + m[8] * m[2] * m[7] - m[8] * m[3] * m[6];
    inv[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11] - m[4] * m[3] * m[9] - m[8] * m[1] * m[7] + m[8] * m[3] * m[5];
    inv[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10] + m[4] * m[2] * m[9] + m[8] * m[1] * m[6] - m[8] * m[2] * m[5];
    const det = (m[0] * inv[0]) + (m[1] * inv[4]) + (m[2] * inv[8]) + (m[3] * inv[12]);
    return inv.map((v) => v / (det || 1));
  }
  const point = (m, p) => [
    (m[0] * p[0]) + (m[4] * p[1]) + (m[8] * p[2]) + m[12],
    (m[1] * p[0]) + (m[5] * p[1]) + (m[9] * p[2]) + m[13],
    (m[2] * p[0]) + (m[6] * p[1]) + (m[10] * p[2]) + m[14],
  ];

  /** A node's rest translation, rotation and scale (a `matrix` is taken apart). */
  function trs(node) {
    if (Array.isArray(node.matrix)) {
      const m = node.matrix;
      const sx = Math.hypot(m[0], m[1], m[2]) || 1, sy = Math.hypot(m[4], m[5], m[6]) || 1, sz = Math.hypot(m[8], m[9], m[10]) || 1;
      const rows = [[m[0] / sx, m[4] / sy, m[8] / sz], [m[1] / sx, m[5] / sy, m[9] / sz], [m[2] / sx, m[6] / sy, m[10] / sz]];
      return { t: [m[12], m[13], m[14]], r: S().math.qfromMatrix(rows), s: [sx, sy, sz] };
    }
    return { t: node.translation ?? [0, 0, 0], r: node.rotation ?? [0, 0, 0, 1], s: node.scale ?? [1, 1, 1] };
  }

  // Bone names: the part of the body, and on which side, in the spellings rigs use.
  const CENTRE = {
    Hips: ['hips', 'hip', 'pelvis'],
    Spine: ['spine', 'spine01', 'spine0', 'lowerspine', 'abdomen'],
    Spine1: ['spine1', 'spine02', 'chest', 'spine001'],
    Spine2: ['spine2', 'spine03', 'upperchest', 'spine002'],
    Neck: ['neck', 'neck01', 'neck1'],
    Head: ['head'],
  };
  const LIMBS = {
    Shoulder: ['shoulder', 'clavicle', 'collar', 'collarbone'],
    Arm: ['arm', 'upperarm', 'uparm'],
    ForeArm: ['forearm', 'lowerarm'],
    Hand: ['hand', 'wrist'],
    UpLeg: ['upleg', 'upperleg', 'thigh'],
    Leg: ['leg', 'lowerleg', 'calf', 'shin'],
    Foot: ['foot', 'ankle'],
    ToeBase: ['toebase', 'toe', 'toes', 'ball'],
  };
  /** Prefixes rigs put before every bone (Mixamo's "mixamorig:", VRM's "J_Bip_", 3ds Max's "Bip01", Rigify's "DEF-"). */
  const PREFIXES = /^(mixamorig\d*|jbip|bip0*1|def|armature)/;

  function aliasTable() {
    const table = new Map();
    const put = (key, bone) => { if (!table.has(key)) table.set(key, bone); };
    for (const [bone, names] of Object.entries(CENTRE)) for (const n of names) { put(n, bone); put(`c${n}`, bone); }
    for (const [part, names] of Object.entries(LIMBS)) {
      for (const [side, words] of [['Left', ['left', 'l']], ['Right', ['right', 'r']]]) {
        for (const n of names) for (const w of words) { put(`${w}${n}`, `${side}${part}`); put(`${n}${w}`, `${side}${part}`); }
      }
    }
    return table;
  }
  const ALIASES = aliasTable();

  /** The skeleton bone a node name stands for, or null. */
  function boneFor(name) {
    if (!name) return null;
    const key = String(name).toLowerCase().replace(/^.*[:|]/, '').replace(/[^a-z0-9]/g, '');
    return ALIASES.get(key) ?? ALIASES.get(key.replace(PREFIXES, '')) ?? null;
  }

  /** Canonical bone → node index, from the skin's joints (the first skin with the most of them found). */
  function mapBones(json) {
    const nodes = json.nodes ?? [];
    const pools = (json.skins ?? []).map((s) => s.joints ?? []);
    if (pools.length === 0) pools.push(nodes.map((_, i) => i));
    let best = new Map();
    for (const pool of pools) {
      const found = new Map();
      for (const n of pool) {
        const bone = boneFor(nodes[n]?.name);
        if (bone && !found.has(bone)) found.set(bone, n);
      }
      if (found.size > best.size) best = found;
    }
    return best;
  }

  /**
   * Adds the take to the character in `bytes` (a .glb) as the animation "PoWatch mocap" and returns the
   * new .glb with { bytes, mapped: [bone names found], missing: [bone names not found] }.
   */
  function retarget(anim, bytes) {
    const M = S().math;
    const { json, bin } = parse(bytes);
    const nodes = json.nodes ?? [];
    const map = mapBones(json);
    const need = ['Hips', 'LeftArm', 'RightArm', 'LeftUpLeg', 'RightUpLeg'];
    const lacking = need.filter((n) => !map.has(n));
    if (lacking.length) throw new Error(`Could not find these bones in the character: ${lacking.join(', ')}. Bone names like Mixamo's (Hips, LeftArm, LeftUpLeg …) work.`);

    // The rest pose: each node's parent, local turn, and world matrix and turn.
    const parent = new Array(nodes.length).fill(-1);
    nodes.forEach((n, i) => (n.children ?? []).forEach((c) => { parent[c] = i; }));
    const local = nodes.map(trs);
    const order = [];
    const visit = (i) => { order.push(i); for (const c of nodes[i].children ?? []) visit(c); };
    nodes.forEach((_, i) => { if (parent[i] < 0) visit(i); });
    const worldM = new Array(nodes.length), worldQ = new Array(nodes.length);
    for (const i of order) {
      const m = compose(local[i].t, local[i].r, local[i].s);
      worldM[i] = parent[i] < 0 ? m : multiply(worldM[parent[i]], m);
      worldQ[i] = parent[i] < 0 ? M.qnorm(local[i].r) : M.qnorm(M.qmul(worldQ[parent[i]], local[i].r));
    }
    const at = (i) => [worldM[i][12], worldM[i][13], worldM[i][14]];

    // Which way the character faces: its own left should be +X; if not, the take is turned to match.
    const lr = M.sub(at(map.get('LeftUpLeg')), at(map.get('RightUpLeg')));
    const yaw = Math.atan2(-lr[2], lr[0]);
    const face = [0, Math.sin(yaw / 2), 0, Math.cos(yaw / 2)];

    // For each mapped bone, the turn that lines its rest direction up with the T-pose's.
    const names = anim.names, B = names.length;
    const index = new Map(names.map((n, b) => [n, b]));
    const align = new Array(B).fill(null);
    for (let b = 0; b < B; b++) {
      const n = map.get(names[b]);
      if (n === undefined) continue;
      // Where the bone points in the character: at the next mapped bone of the chain, else its children.
      let tip = anim.tips[b], to = null;
      while (index.has(tip) && !map.has(tip)) tip = anim.tips[index.get(tip)];
      if (map.has(tip)) to = at(map.get(tip));
      else {
        const kids = (nodes[n].children ?? []).map(at).filter((p) => M.length(M.sub(p, at(n))) > 1e-6);
        if (kids.length) to = M.scale(kids.reduce((a, p) => M.add(a, p), [0, 0, 0]), 1 / kids.length);
      }
      const want = M.qrot(face, M.normalize(M.sub(anim.rest[anim.tips[b]], anim.rest[names[b]])));
      if (to) align[b] = M.qbetween(M.sub(to, at(n)), want);
    }
    // A bone with nowhere to point (a head or hand with no children) lines up as its parent did.
    for (let b = 0; b < B; b++) {
      if (align[b] || !map.has(names[b])) continue;
      let p = anim.parents[b];
      while (p >= 0 && !align[p]) p = anim.parents[p];
      align[b] = p >= 0 ? align[p] : [0, 0, 0, 1];
    }

    // Root motion, scaled from the filmed hips' height to the character's.
    const hips = map.get('Hips');
    let ground = 0;
    for (const bone of ['LeftFoot', 'RightFoot', 'LeftToeBase', 'RightToeBase']) if (map.has(bone)) ground = Math.min(ground, at(map.get(bone))[1]);
    const hipsAt = at(hips);
    const k = Math.max(1e-6, hipsAt[1] - ground) / Math.max(1e-6, anim.rest.Hips[1]);
    const hipsParent = parent[hips] < 0 ? null : invert(worldM[parent[hips]]);

    const mappedNodes = new Map();
    for (let b = 0; b < B; b++) if (map.has(names[b])) mappedNodes.set(map.get(names[b]), b);
    const outputs = new Map([...mappedNodes.keys()].map((n) => [n, new Float32Array(anim.count * 4)]));
    const moves = new Float32Array(anim.count * 3);
    const faceInv = M.qinv(face);
    const nowQ = new Array(nodes.length);
    for (let f = 0; f < anim.count; f++) {
      for (const i of order) {
        const up = parent[i] < 0 ? [0, 0, 0, 1] : nowQ[parent[i]];
        const b = mappedNodes.get(i);
        if (b === undefined) { nowQ[i] = M.qmul(up, local[i].r); continue; }
        const o = ((f * B) + b) * 4;
        const turn = M.qmul(M.qmul(face, [anim.world[o], anim.world[o + 1], anim.world[o + 2], anim.world[o + 3]]), faceInv);
        const want = M.qnorm(M.qmul(M.qmul(turn, align[b]), worldQ[i]));
        let q = M.qnorm(M.qmul(M.qinv(up), want));
        const out = outputs.get(i);
        if (f > 0 && (q[0] * out[(f - 1) * 4]) + (q[1] * out[((f - 1) * 4) + 1]) + (q[2] * out[((f - 1) * 4) + 2]) + (q[3] * out[((f - 1) * 4) + 3]) < 0) q = q.map((v) => -v);
        out.set(q, f * 4);
        nowQ[i] = want;
      }
      const step = M.qrot(face, [anim.root[f * 3] * k, 0, anim.root[(f * 3) + 2] * k]);
      const world = [hipsAt[0] + step[0], ground + (anim.root[(f * 3) + 1] * k), hipsAt[2] + step[2]];
      moves.set(hipsParent ? point(hipsParent, world) : world, f * 3);
    }

    const b = builder(json, bin);
    const input = b.accessor(timeline(anim), 'SCALAR', FLOAT, { bounds: true });
    const samplers = [], channels = [];
    samplers.push({ input, output: b.accessor(moves, 'VEC3', FLOAT), interpolation: 'LINEAR' });
    channels.push({ sampler: 0, target: { node: hips, path: 'translation' } });
    for (const [n, out] of outputs) {
      samplers.push({ input, output: b.accessor(out, 'VEC4', FLOAT), interpolation: 'LINEAR' });
      channels.push({ sampler: samplers.length - 1, target: { node: n, path: 'rotation' } });
    }
    json.animations ??= [];
    json.animations.push({ name: 'PoWatch mocap', samplers, channels });
    const out = glb(json, b.finish());
    return { bytes: out, mapped: [...map.keys()], missing: names.filter((n) => !map.has(n)) };
  }

  root.powatchMocapGlb = { mannequin, retarget, parse, boneFor };
})(typeof window !== 'undefined' ? window : globalThis);
