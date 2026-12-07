// Full-body capture → a skeleton animation. Pure arithmetic, no DOM, so `node` runs the same code
// (scripts/mocap.test.cjs).
//
// In: frames recorded by body-overlay.js (mocap-store.js keeps them): per frame the time (ms since
// epoch), the hips' place in the picture and a metres-per-frame-width scale (root motion), then
// MediaPipe Pose's 33 world points (metres around the hips; x right, y down, z away from the camera)
// with a visibility each.
//
// Out: a 22-bone humanoid with Mixamo names (Hips, Spine … LeftToeBase), resampled to a steady frame
// rate and smoothed, as rotations per bone per frame, which toBvh() writes as BVH and mocap-glb.js as
// glTF. Axes are glTF's: Y up, the character facing +Z (towards the camera), its own left at +X.
//
// The solve is direction-based: every bone turns so that it points from its joint to the next one, and
// where a second direction is known (the line across the hips, the shoulders, the ears; the bend of the
// elbow; the knuckles; where the foot points) that fixes its twist too. A bone with no twist reference
// turns the least it can from its parent. The rest pose is a T-pose built from the clip's own median
// bone lengths, so it fits the person who was filmed.
(function (root) {
  'use strict';

  const POINTS = 33;
  /** Values per point as stored: x, y, z (metres, MediaPipe axes), visibility. */
  const PER_POINT = 4;
  /** Values before the points: hips x, hips y (frame-width units), metres per frame width. */
  const HEADER = 3;
  const PER_FRAME = HEADER + (POINTS * PER_POINT);
  /** A camera's focal length in frame widths for ~65° across: turns the scale into a depth. */
  const FOCAL = 0.78;

  // --- vectors [x, y, z] and quaternions [x, y, z, w] ---------------------------------------------
  const add = (a, b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
  const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
  const scale = (a, s) => [a[0] * s, a[1] * s, a[2] * s];
  const dot = (a, b) => (a[0] * b[0]) + (a[1] * b[1]) + (a[2] * b[2]);
  const cross = (a, b) => [(a[1] * b[2]) - (a[2] * b[1]), (a[2] * b[0]) - (a[0] * b[2]), (a[0] * b[1]) - (a[1] * b[0])];
  const length = (a) => Math.sqrt(dot(a, a));
  const lerp = (a, b, t) => [a[0] + ((b[0] - a[0]) * t), a[1] + ((b[1] - a[1]) * t), a[2] + ((b[2] - a[2]) * t)];
  const mid = (a, b) => lerp(a, b, 0.5);
  function normalize(a) {
    const l = length(a);
    return l > 1e-9 ? scale(a, 1 / l) : [0, 0, 0];
  }

  const QI = [0, 0, 0, 1];
  function qmul(a, b) {
    return [
      (a[3] * b[0]) + (a[0] * b[3]) + (a[1] * b[2]) - (a[2] * b[1]),
      (a[3] * b[1]) - (a[0] * b[2]) + (a[1] * b[3]) + (a[2] * b[0]),
      (a[3] * b[2]) + (a[0] * b[1]) - (a[1] * b[0]) + (a[2] * b[3]),
      (a[3] * b[3]) - (a[0] * b[0]) - (a[1] * b[1]) - (a[2] * b[2]),
    ];
  }
  const qinv = (q) => [-q[0], -q[1], -q[2], q[3]];
  function qnorm(q) {
    const l = Math.hypot(q[0], q[1], q[2], q[3]) || 1;
    return [q[0] / l, q[1] / l, q[2] / l, q[3] / l];
  }
  function qrot(q, v) {
    const u = [q[0], q[1], q[2]];
    const t = scale(cross(u, v), 2);
    return add(add(v, scale(t, q[3])), cross(u, t));
  }
  /** The smallest rotation taking direction a onto direction b. */
  function qbetween(a, b) {
    a = normalize(a); b = normalize(b);
    const d = dot(a, b);
    if (d < -0.999999) {
      // Opposite: half a turn about any axis square to a.
      const axis = normalize(Math.abs(a[0]) < 0.9 ? cross(a, [1, 0, 0]) : cross(a, [0, 1, 0]));
      return [axis[0], axis[1], axis[2], 0];
    }
    const c = cross(a, b);
    return qnorm([c[0], c[1], c[2], 1 + d]);
  }
  function qslerp(a, b, t) {
    let d = (a[0] * b[0]) + (a[1] * b[1]) + (a[2] * b[2]) + (a[3] * b[3]);
    if (d < 0) { b = [-b[0], -b[1], -b[2], -b[3]]; d = -d; }
    if (d > 0.9995) return qnorm([a[0] + ((b[0] - a[0]) * t), a[1] + ((b[1] - a[1]) * t), a[2] + ((b[2] - a[2]) * t), a[3] + ((b[3] - a[3]) * t)]);
    const th = Math.acos(d), s = Math.sin(th);
    const wa = Math.sin((1 - t) * th) / s, wb = Math.sin(t * th) / s;
    return [(a[0] * wa) + (b[0] * wb), (a[1] * wa) + (b[1] * wb), (a[2] * wa) + (b[2] * wb), (a[3] * wa) + (b[3] * wb)];
  }
  /** Rotation matrix (rows) → quaternion. */
  function qfromMatrix(m) {
    const [m00, m01, m02] = m[0], [m10, m11, m12] = m[1], [m20, m21, m22] = m[2];
    const tr = m00 + m11 + m22;
    let q;
    if (tr > 0) {
      const s = Math.sqrt(tr + 1) * 2;
      q = [(m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, s / 4];
    } else if (m00 > m11 && m00 > m22) {
      const s = Math.sqrt(1 + m00 - m11 - m22) * 2;
      q = [s / 4, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s];
    } else if (m11 > m22) {
      const s = Math.sqrt(1 + m11 - m00 - m22) * 2;
      q = [(m01 + m10) / s, s / 4, (m12 + m21) / s, (m02 - m20) / s];
    } else {
      const s = Math.sqrt(1 + m22 - m00 - m11) * 2;
      q = [(m02 + m20) / s, (m12 + m21) / s, s / 4, (m10 - m01) / s];
    }
    return qnorm(q);
  }
  /** Quaternion → rotation matrix (rows). */
  function qmatrix(q) {
    const [x, y, z, w] = q;
    return [
      [1 - (2 * ((y * y) + (z * z))), 2 * ((x * y) - (z * w)), 2 * ((x * z) + (y * w))],
      [2 * ((x * y) + (z * w)), 1 - (2 * ((x * x) + (z * z))), 2 * ((y * z) - (x * w))],
      [2 * ((x * z) - (y * w)), 2 * ((y * z) + (x * w)), 1 - (2 * ((x * x) + (y * y)))],
    ];
  }
  /**
   * The rotation whose frame is (primary d, secondary s) — d first, s made square to it — taken from
   * the rest frame (d0, s0): it carries d0 onto d and s0 as near s as it can. Null when s is (nearly)
   * along d and so says nothing about twist.
   */
  function qframes(d0, s0, d, s) {
    const frame = (a, b) => {
      const x = normalize(a);
      const y = sub(b, scale(x, dot(b, x)));
      if (length(y) < 1e-4) return null;
      const yn = normalize(y);
      return [x, yn, cross(x, yn)];
    };
    const f0 = frame(d0, s0), f = frame(d, s);
    if (!f0 || !f) return null;
    // R = F · F0ᵀ, the frames as columns.
    const m = [[0, 0, 0], [0, 0, 0], [0, 0, 0]];
    for (let r = 0; r < 3; r++) for (let c = 0; c < 3; c++) m[r][c] = (f[0][r] * f0[0][c]) + (f[1][r] * f0[1][c]) + (f[2][r] * f0[2][c]);
    return qfromMatrix(m);
  }

  // --- the skeleton -----------------------------------------------------------------------------
  /** [name, parent, tip] — the tip is the joint the bone points at (…End joints are tips only). */
  const BONES = [
    ['Hips', null, 'Spine'],
    ['Spine', 'Hips', 'Spine1'],
    ['Spine1', 'Spine', 'Spine2'],
    ['Spine2', 'Spine1', 'Neck'],
    ['Neck', 'Spine2', 'Head'],
    ['Head', 'Neck', 'HeadEnd'],
    ['LeftShoulder', 'Spine2', 'LeftArm'],
    ['LeftArm', 'LeftShoulder', 'LeftForeArm'],
    ['LeftForeArm', 'LeftArm', 'LeftHand'],
    ['LeftHand', 'LeftForeArm', 'LeftHandEnd'],
    ['RightShoulder', 'Spine2', 'RightArm'],
    ['RightArm', 'RightShoulder', 'RightForeArm'],
    ['RightForeArm', 'RightArm', 'RightHand'],
    ['RightHand', 'RightForeArm', 'RightHandEnd'],
    ['LeftUpLeg', 'Hips', 'LeftLeg'],
    ['LeftLeg', 'LeftUpLeg', 'LeftFoot'],
    ['LeftFoot', 'LeftLeg', 'LeftToeBase'],
    ['LeftToeBase', 'LeftFoot', 'LeftToeEnd'],
    ['RightUpLeg', 'Hips', 'RightLeg'],
    ['RightLeg', 'RightUpLeg', 'RightFoot'],
    ['RightFoot', 'RightLeg', 'RightToeBase'],
    ['RightToeBase', 'RightFoot', 'RightToeEnd'],
  ];
  const NAMES = BONES.map((b) => b[0]);
  const PARENT = BONES.map((b) => (b[1] === null ? -1 : NAMES.indexOf(b[1])));
  const TIP = BONES.map((b) => b[2]);

  // MediaPipe Pose point numbers ("left" is the person's own).
  const P = {
    leftEar: 7, rightEar: 8, leftShoulder: 11, rightShoulder: 12, leftElbow: 13, rightElbow: 14,
    leftWrist: 15, rightWrist: 16, leftPinky: 17, rightPinky: 18, leftIndex: 19, rightIndex: 20,
    leftHip: 23, rightHip: 24, leftKnee: 25, rightKnee: 26, leftAnkle: 27, rightAnkle: 28,
    leftHeel: 29, rightHeel: 30, leftToe: 31, rightToe: 32,
  };

  /** Every joint (and …End tip) from one frame's points, already in glTF axes. */
  function joints(p) {
    const hips = mid(p[P.leftHip], p[P.rightHip]);
    const shoulders = mid(p[P.leftShoulder], p[P.rightShoulder]);
    const ears = mid(p[P.leftEar], p[P.rightEar]);
    const j = {
      Hips: hips,
      Spine: lerp(hips, shoulders, 0.25),
      Spine1: lerp(hips, shoulders, 0.5),
      Spine2: lerp(hips, shoulders, 0.75),
      Neck: lerp(shoulders, ears, 0.1),
      Head: lerp(shoulders, ears, 0.55),
      HeadEnd: lerp(shoulders, ears, 1.5),
    };
    for (const [side, s] of [['Left', 'left'], ['Right', 'right']]) {
      j[`${side}Shoulder`] = lerp(shoulders, p[P[`${s}Shoulder`]], 0.2);
      j[`${side}Arm`] = p[P[`${s}Shoulder`]];
      j[`${side}ForeArm`] = p[P[`${s}Elbow`]];
      j[`${side}Hand`] = p[P[`${s}Wrist`]];
      j[`${side}HandEnd`] = mid(p[P[`${s}Index`]], p[P[`${s}Pinky`]]);
      j[`${side}UpLeg`] = p[P[`${s}Hip`]];
      j[`${side}Leg`] = p[P[`${s}Knee`]];
      j[`${side}Foot`] = p[P[`${s}Ankle`]];
      j[`${side}ToeBase`] = lerp(p[P[`${s}Heel`]], p[P[`${s}Toe`]], 0.7);
      j[`${side}ToeEnd`] = p[P[`${s}Toe`]];
    }
    return j;
  }

  /**
   * Each bone's twist reference in a frame (null: none, turn the least from the parent) and the same
   * direction in the T-pose. Returns [s, weight]; weight below 1 blends towards the least turn, for
   * references that fade (an elbow bend is no reference when the arm is straight).
   */
  function twist(name, j, p) {
    const across = (l, r) => sub(p[l], p[r]);
    const hipsLR = across(P.leftHip, P.rightHip), shouldersLR = across(P.leftShoulder, P.rightShoulder), earsLR = across(P.leftEar, P.rightEar);
    switch (name) {
      case 'Hips': return [hipsLR, 1];
      case 'Spine': return [lerp(hipsLR, shouldersLR, 0.33), 1];
      case 'Spine1': return [lerp(hipsLR, shouldersLR, 0.67), 1];
      case 'Spine2': return [shouldersLR, 1];
      case 'Neck': return [lerp(shouldersLR, earsLR, 0.5), 1];
      case 'Head': return [earsLR, 1];
      default: break;
    }
    const side = name.startsWith('Left') ? 'Left' : 'Right';
    const s = side.toLowerCase();
    const part = name.slice(side.length);
    if (part === 'Arm') {
      const upper = sub(j[`${side}ForeArm`], j[`${side}Arm`]), fore = sub(j[`${side}Hand`], j[`${side}ForeArm`]);
      const bend = cross(upper, fore);
      const sin = length(bend) / Math.max(1e-6, length(upper) * length(fore));
      // Straight below ~10°, a full reference from ~30°.
      return [bend, Math.min(1, Math.max(0, (sin - 0.17) / 0.33))];
    }
    if (part === 'ForeArm' || part === 'Hand') return [sub(p[P[`${s}Index`]], p[P[`${s}Pinky`]]), 1];
    if (part === 'UpLeg' || part === 'Leg') return [sub(p[P[`${s}Toe`]], p[P[`${s}Heel`]]), 1];
    return [null, 0];
  }

  /** The same references in the T-pose: across the body is +X, the knuckles and feet point +Z. */
  function restTwist(name, d0) {
    if (['Hips', 'Spine', 'Spine1', 'Spine2', 'Neck', 'Head'].includes(name)) return [1, 0, 0];
    if (name.endsWith('Arm') && !name.endsWith('ForeArm')) return cross(d0, [0, 0, 1]); // an elbow bends forward
    if (/ForeArm$|Hand$|UpLeg$|Leg$/.test(name)) return [0, 0, 1];
    return null;
  }

  // --- the clip --------------------------------------------------------------------------------
  function median(values) {
    const sorted = values.filter((v) => Number.isFinite(v)).sort((a, b) => a - b);
    return sorted.length ? sorted[Math.floor(sorted.length / 2)] : 0;
  }

  /** Gaussian smoothing of `series` (frames × width, in place) with sigma in frames. */
  function smooth(series, frames, width, sigma) {
    if (sigma <= 0 || frames < 3) return;
    const radius = Math.ceil(sigma * 2.5);
    const kernel = [];
    for (let k = -radius; k <= radius; k++) kernel.push(Math.exp(-(k * k) / (2 * sigma * sigma)));
    const copy = Float64Array.from(series);
    for (let f = 0; f < frames; f++) {
      for (let c = 0; c < width; c++) {
        let sum = 0, weight = 0;
        for (let k = -radius; k <= radius; k++) {
          const g = f + k;
          if (g < 0 || g >= frames) continue;
          sum += copy[(g * width) + c] * kernel[k + radius];
          weight += kernel[k + radius];
        }
        series[(f * width) + c] = sum / weight;
      }
    }
  }

  /**
   * Resamples recorded frames (times ascending, data PER_FRAME floats each) to `fps`, linearly between
   * neighbours, then smooths. Returns { fps, count, points: Float64Array(count × 33 × 3) in glTF axes,
   * root: Float64Array(count × 3) — hips x, y (unused here), depth along the camera, metres }.
   */
  function resample(times, data, fps) {
    const n = times.length;
    if (n < 2) throw new Error('Too little body capture in that stretch: at least two frames are needed.');
    const start = times[0], step = 1000 / fps;
    const count = Math.max(2, Math.floor((times[n - 1] - start) / step) + 1);
    const points = new Float64Array(count * POINTS * 3);
    const rootRaw = new Float64Array(count * 3);
    let i = 0;
    for (let f = 0; f < count; f++) {
      const t = start + (f * step);
      while (i < n - 2 && times[i + 1] < t) i++;
      const t0 = times[i], t1 = times[i + 1];
      const u = t1 > t0 ? Math.min(1, Math.max(0, (t - t0) / (t1 - t0))) : 0;
      const a = i * PER_FRAME, b = (i + 1) * PER_FRAME;
      const at = (k) => data[a + k] + ((data[b + k] - data[a + k]) * u);
      const hx = at(0), hy = at(1), m = at(2);
      // Camera-relative: across in metres, and depth from how big the body looks.
      rootRaw[(f * 3)] = (hx - 0.5) * m;
      rootRaw[(f * 3) + 1] = -hy * m;
      rootRaw[(f * 3) + 2] = -FOCAL * m;
      for (let p = 0; p < POINTS; p++) {
        const k = HEADER + (p * PER_POINT);
        const o = ((f * POINTS) + p) * 3;
        // MediaPipe (x right, y down, z away) → glTF (x the person's left when facing us, y up, z towards us).
        points[o] = at(k);
        points[o + 1] = -at(k + 1);
        points[o + 2] = -at(k + 2);
      }
    }
    smooth(points, count, POINTS * 3, 1.2);
    smooth(rootRaw, count, 3, 3);
    return { fps, count, points, root: rootRaw };
  }

  function pointsAt(clip, f) {
    const p = [];
    for (let i = 0; i < POINTS; i++) {
      const o = ((f * POINTS) + i) * 3;
      p.push([clip.points[o], clip.points[o + 1], clip.points[o + 2]]);
    }
    return p;
  }

  /** The T-pose for the clip's median bone lengths: joint positions in metres, feet on y = 0. */
  function restPose(frames) {
    const len = (a, b) => median(frames.map(({ j }) => length(sub(j[b], j[a]))));
    const torso = median(frames.map(({ j }) => length(sub(mid(j.LeftArm, j.RightArm), j.Hips))));
    const neck = median(frames.map(({ j }) => length(sub(mid(j.LeftArm, j.RightArm), j.Head)))) / 0.55;
    const halfShoulders = len('LeftArm', 'RightArm') / 2;
    const halfHips = len('LeftUpLeg', 'RightUpLeg') / 2;
    const thigh = (len('LeftUpLeg', 'LeftLeg') + len('RightUpLeg', 'RightLeg')) / 2;
    const shin = (len('LeftLeg', 'LeftFoot') + len('RightLeg', 'RightFoot')) / 2;
    const upperArm = (len('LeftArm', 'LeftForeArm') + len('RightArm', 'RightForeArm')) / 2;
    const foreArm = (len('LeftForeArm', 'LeftHand') + len('RightForeArm', 'RightHand')) / 2;
    const hand = (len('LeftHand', 'LeftHandEnd') + len('RightHand', 'RightHandEnd')) / 2;
    const foot = (len('LeftFoot', 'LeftToeBase') + len('RightFoot', 'RightToeBase')) / 2;
    const toe = (len('LeftToeBase', 'LeftToeEnd') + len('RightToeBase', 'RightToeEnd')) / 2;
    // The ankle stands about a third of the ankle-to-ball length off the floor.
    const ankle = foot * 0.35;
    const footForward = Math.sqrt(Math.max(1e-4, (foot * foot) - (ankle * ankle)));
    const hipY = thigh + shin + ankle;
    const shoulderY = hipY + torso;
    const r = {
      Hips: [0, hipY, 0],
      Spine: [0, hipY + (torso * 0.25), 0],
      Spine1: [0, hipY + (torso * 0.5), 0],
      Spine2: [0, hipY + (torso * 0.75), 0],
      Neck: [0, shoulderY + (neck * 0.1), 0],
      Head: [0, shoulderY + (neck * 0.55), 0],
      HeadEnd: [0, shoulderY + (neck * 1.5), 0],
    };
    for (const [side, x] of [['Left', 1], ['Right', -1]]) {
      r[`${side}Shoulder`] = [x * halfShoulders * 0.2, shoulderY, 0];
      r[`${side}Arm`] = [x * halfShoulders, shoulderY, 0];
      r[`${side}ForeArm`] = [x * (halfShoulders + upperArm), shoulderY, 0];
      r[`${side}Hand`] = [x * (halfShoulders + upperArm + foreArm), shoulderY, 0];
      r[`${side}HandEnd`] = [x * (halfShoulders + upperArm + foreArm + hand), shoulderY, 0];
      r[`${side}UpLeg`] = [x * halfHips, hipY, 0];
      r[`${side}Leg`] = [x * halfHips, hipY - thigh, 0];
      r[`${side}Foot`] = [x * halfHips, ankle, 0];
      r[`${side}ToeBase`] = [x * halfHips, 0, footForward];
      r[`${side}ToeEnd`] = [x * halfHips, 0, footForward + toe];
    }
    return r;
  }

  /**
   * Solves recorded frames into a skeleton animation (see the top of the file). Returns
   * { fps, count, names, parents, rest (joint → [x,y,z] T-pose world), offsets (per bone, from its
   * parent; the root's from the origin), root: Float64Array(count × 3) hips position in metres,
   * local: Float64Array(count × bones × 4) per-bone rotation from the T-pose relative to its parent,
   * world: the same rotations from the T-pose in world axes }.
   */
  function solve(times, data, fps = 30) {
    const clip = resample(times, data, fps);
    const frames = [];
    for (let f = 0; f < clip.count; f++) {
      const p = pointsAt(clip, f);
      frames.push({ p, j: joints(p) });
    }
    const rest = restPose(frames);
    const B = BONES.length;
    const restDir = TIP.map((tip, b) => normalize(sub(rest[tip], rest[NAMES[b]])));
    const restSec = NAMES.map((name, b) => restTwist(name, restDir[b]));
    const offsets = NAMES.map((name, b) => (PARENT[b] < 0 ? rest[name] : sub(rest[name], rest[NAMES[PARENT[b]]])));

    const local = new Float64Array(clip.count * B * 4);
    const world = new Float64Array(clip.count * B * 4);
    const rootOut = new Float64Array(clip.count * 3);
    const x0 = clip.root[0], z0 = clip.root[2];
    let previous = null;
    for (let f = 0; f < clip.count; f++) {
      const { p, j } = frames[f];
      const W = new Array(B);
      for (let b = 0; b < B; b++) {
        const name = NAMES[b];
        const d = sub(j[TIP[b]], j[name]);
        const parentW = PARENT[b] < 0 ? QI : W[PARENT[b]];
        // The least turn from where the parent's turn left this bone.
        const least = qmul(qbetween(qrot(parentW, restDir[b]), d), parentW);
        let q = least;
        const [s, weight] = restSec[b] ? twist(name, j, p) : [null, 0];
        if (s && weight > 0) {
          const full = qframes(restDir[b], restSec[b], d, s);
          if (full) q = weight >= 1 ? full : qslerp(least, full, weight);
        }
        // Keep each bone on the same side of the quaternion sphere as last frame, so playback interpolates the short way.
        if (previous) {
          const o = ((f - 1) * B + b) * 4;
          if ((q[0] * world[o]) + (q[1] * world[o + 1]) + (q[2] * world[o + 2]) + (q[3] * world[o + 3]) < 0) q = q.map((v) => -v);
        }
        W[b] = q;
      }
      for (let b = 0; b < B; b++) {
        let l = PARENT[b] < 0 ? W[b] : qmul(qinv(W[PARENT[b]]), W[b]);
        const o = ((f * B) + b) * 4;
        if (previous && (l[0] * local[o - (B * 4)]) + (l[1] * local[o - (B * 4) + 1]) + (l[2] * local[o - (B * 4) + 2]) + (l[3] * local[o - (B * 4) + 3]) < 0) l = l.map((v) => -v);
        local.set(l, o);
        world.set(W[b], o);
      }
      // Height: the hips stand as high above the lowest heel or toe as the frame shows (feet on the floor).
      let lowest = Infinity;
      for (const k of [P.leftHeel, P.rightHeel, P.leftToe, P.rightToe, P.leftAnkle, P.rightAnkle]) lowest = Math.min(lowest, p[k][1]);
      rootOut[f * 3] = (clip.root[f * 3] - x0);
      rootOut[(f * 3) + 1] = Number.isFinite(lowest) ? j.Hips[1] - lowest : rest.Hips[1];
      rootOut[(f * 3) + 2] = (clip.root[(f * 3) + 2] - z0);
      previous = f;
    }
    smooth(rootOut, clip.count, 3, 2);
    return { fps, count: clip.count, names: NAMES, parents: PARENT, tips: TIP, rest, offsets, root: rootOut, local, world };
  }

  /** Joint positions of frame f (bone order), forward from the rest offsets: for drawing a preview. */
  function pose(anim, f) {
    const B = anim.names.length;
    const at = new Array(B);
    for (let b = 0; b < B; b++) {
      if (anim.parents[b] < 0) {
        at[b] = [anim.root[f * 3], anim.root[(f * 3) + 1], anim.root[(f * 3) + 2]];
      } else {
        const pb = anim.parents[b], po = ((f * B) + pb) * 4;
        const pq = [anim.world[po], anim.world[po + 1], anim.world[po + 2], anim.world[po + 3]];
        at[b] = add(at[pb], qrot(pq, anim.offsets[b]));
      }
    }
    // The tips, so the hands, feet and head end somewhere.
    const tips = anim.names.map((name, b) => {
      const tip = anim.tips[b];
      if (anim.names.includes(tip)) return null;
      const o = ((f * B) + b) * 4;
      const q = [anim.world[o], anim.world[o + 1], anim.world[o + 2], anim.world[o + 3]];
      return add(at[b], qrot(q, sub(anim.rest[tip], anim.rest[name])));
    });
    return { joints: at, tips };
  }

  // --- BVH -------------------------------------------------------------------------------------
  /** Z-X-Y Euler angles in degrees (BVH's usual "Zrotation Xrotation Yrotation", R = Rz·Rx·Ry). */
  function eulerZXY(q) {
    const m = qmatrix(q);
    const sx = Math.max(-1, Math.min(1, m[2][1]));
    const x = Math.asin(sx);
    let z, y;
    if (Math.abs(sx) < 0.99999) {
      z = Math.atan2(-m[0][1], m[1][1]);
      y = Math.atan2(-m[2][0], m[2][2]);
    } else {
      z = Math.atan2(m[1][0], m[0][0]);
      y = 0;
    }
    const deg = 180 / Math.PI;
    return [z * deg, x * deg, y * deg];
  }

  /** Writes the animation as BVH text, in centimetres (what Blender, MotionBuilder and Mixamo-era tools expect). */
  function toBvh(anim) {
    const CM = 100;
    const B = anim.names.length;
    const children = anim.names.map((_, b) => anim.parents.map((p, c) => (p === b ? c : -1)).filter((c) => c >= 0));
    const fmt = (v) => (Math.abs(v) < 5e-7 ? '0' : v.toFixed(4));
    const lines = ['HIERARCHY'];
    const order = [];
    const write = (b, depth) => {
      const pad = '  '.repeat(depth);
      const isRoot = anim.parents[b] < 0;
      const off = isRoot ? [0, 0, 0] : anim.offsets[b];
      lines.push(`${pad}${isRoot ? 'ROOT' : 'JOINT'} ${anim.names[b]}`, `${pad}{`);
      lines.push(`${pad}  OFFSET ${off.map((v) => fmt(v * CM)).join(' ')}`);
      lines.push(`${pad}  CHANNELS ${isRoot ? '6 Xposition Yposition Zposition Zrotation Xrotation Yrotation' : '3 Zrotation Xrotation Yrotation'}`);
      order.push(b);
      if (children[b].length === 0) {
        const tip = sub(anim.rest[anim.tips[b]], anim.rest[anim.names[b]]);
        lines.push(`${pad}  End Site`, `${pad}  {`, `${pad}    OFFSET ${tip.map((v) => fmt(v * CM)).join(' ')}`, `${pad}  }`);
      }
      for (const c of children[b]) write(c, depth + 1);
      lines.push(`${pad}}`);
    };
    write(anim.parents.indexOf(-1), 0);
    lines.push('MOTION', `Frames: ${anim.count}`, `Frame Time: ${(1 / anim.fps).toFixed(6)}`);
    const last = new Array(B).fill(null);
    for (let f = 0; f < anim.count; f++) {
      const row = [];
      for (const b of order) {
        if (anim.parents[b] < 0) {
          // The root's place in the world: its rest height lives in the channel, not the OFFSET.
          row.push(anim.root[f * 3] * CM, anim.root[(f * 3) + 1] * CM, anim.root[(f * 3) + 2] * CM);
        }
        const o = ((f * B) + b) * 4;
        const e = eulerZXY([anim.local[o], anim.local[o + 1], anim.local[o + 2], anim.local[o + 3]]);
        // Unwrapped against last frame, so ±180° does not flip and tools interpolate the short way.
        if (last[b]) for (let k = 0; k < 3; k++) e[k] += Math.round((last[b][k] - e[k]) / 360) * 360;
        last[b] = e;
        row.push(...e);
      }
      lines.push(row.map(fmt).join(' '));
    }
    return `${lines.join('\n')}\n`;
  }

  root.powatchMocapSolve = {
    POINTS, PER_POINT, HEADER, PER_FRAME,
    solve, pose, toBvh,
    math: { add, sub, scale, dot, cross, length, normalize, qmul, qinv, qrot, qnorm, qbetween, qslerp, qmatrix, qfromMatrix, eulerZXY },
  };
})(typeof window !== 'undefined' ? window : globalThis);
