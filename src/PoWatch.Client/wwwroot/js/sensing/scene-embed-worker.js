// Item 20: Off-thread Visual Scene-Embedding & Drift-Aware Policy Worker.
// Computes a compact unit-normalized spatial color/gradient embedding from transferred ImageBitmaps
// (always closing every bitmap immediately to prevent VRAM leaks) and tracks novelty, baseline drift,
// and online cluster assignment for caption-free highlights and time-lapse deduplication.

const EDGE = 32;
const BINS = 64;
const MAX_CLUSTERS = 8;

let canvas = null;
let ctx = null;
let baselineVec = null;
let prevVec = null;
const clusters = [];

function ensureCtx() {
  if (!ctx) {
    canvas = new OffscreenCanvas(EDGE, EDGE);
    ctx = canvas.getContext('2d', { willReadFrequently: true });
  }
  return ctx;
}

function extractEmbedding(bitmap) {
  const c = ensureCtx();
  c.drawImage(bitmap, 0, 0, EDGE, EDGE);
  const data = c.getImageData(0, 0, EDGE, EDGE).data;

  // 64-D unit vector: 4x4 spatial quadrants x (mean R, G, B, edge-gradient magnitude).
  const vec = new Float32Array(BINS);
  const cell = EDGE / 4;
  for (let gy = 0; gy < 4; gy++) {
    for (let gx = 0; gx < 4; gx++) {
      let r = 0; let g = 0; let b = 0; let grad = 0; let count = 0;
      const y0 = gy * cell;
      const x0 = gx * cell;
      for (let y = y0; y < y0 + cell; y++) {
        for (let x = x0; x < x0 + cell; x++) {
          const idx = (y * EDGE + x) * 4;
          const pr = data[idx];
          const pg = data[idx + 1];
          const pb = data[idx + 2];
          r += pr; g += pg; b += pb;
          if (x + 1 < EDGE) {
            const right = idx + 4;
            grad += Math.abs(pr - data[right]) + Math.abs(pg - data[right + 1]) + Math.abs(pb - data[right + 2]);
          }
          count++;
        }
      }
      const base = (gy * 4 + gx) * 4;
      const inv = 1 / Math.max(1, count * 255);
      vec[base] = r * inv;
      vec[base + 1] = g * inv;
      vec[base + 2] = b * inv;
      vec[base + 3] = Math.min(1, grad * inv * 0.5);
    }
  }

  let sq = 0;
  for (let i = 0; i < BINS; i++) sq += vec[i] * vec[i];
  const len = Math.sqrt(sq);
  if (len > 1e-9) {
    for (let i = 0; i < BINS; i++) vec[i] /= len;
  }
  return vec;
}

function cosine(a, b) {
  let dot = 0;
  for (let i = 0; i < a.length; i++) dot += a[i] * b[i];
  return Math.max(-1, Math.min(1, dot));
}

function assignCluster(vec) {
  let bestIdx = -1;
  let bestSim = -1;
  for (let i = 0; i < clusters.length; i++) {
    const sim = cosine(vec, clusters[i]);
    if (sim > bestSim) { bestSim = sim; bestIdx = i; }
  }
  if (bestIdx >= 0 && bestSim >= 0.85) {
    const target = clusters[bestIdx];
    let sq = 0;
    for (let i = 0; i < BINS; i++) {
      target[i] = 0.85 * target[i] + 0.15 * vec[i];
      sq += target[i] * target[i];
    }
    const len = Math.sqrt(sq);
    if (len > 1e-9) for (let i = 0; i < BINS; i++) target[i] /= len;
    return bestIdx;
  }
  if (clusters.length < MAX_CLUSTERS) {
    clusters.push(Float32Array.from(vec));
    return clusters.length - 1;
  }
  return Math.max(0, bestIdx);
}

self.onmessage = (event) => {
  const msg = event.data;
  if (!msg) return;

  if (msg.type === 'RESET') {
    baselineVec = null;
    prevVec = null;
    clusters.length = 0;
    return;
  }

  if (msg.type === 'EMBED' && msg.bitmap) {
    try {
      const vec = extractEmbedding(msg.bitmap);
      if (!baselineVec) {
        baselineVec = Float32Array.from(vec);
      } else {
        // Very slow baseline adaptation (~1% per pass) catches sustained camera/room shifts.
        let sq = 0;
        for (let i = 0; i < BINS; i++) {
          baselineVec[i] = 0.99 * baselineVec[i] + 0.01 * vec[i];
          sq += baselineVec[i] * baselineVec[i];
        }
        const len = Math.sqrt(sq);
        if (len > 1e-9) for (let i = 0; i < BINS; i++) baselineVec[i] /= len;
      }

      const noveltyScore = prevVec ? Math.max(0, Math.min(1, 1 - cosine(vec, prevVec))) : 0;
      const driftScore = Math.max(0, Math.min(1, 1 - cosine(vec, baselineVec)));
      const clusterId = assignCluster(vec);
      prevVec = vec;

      self.postMessage({
        type: 'SCENE_EMBED',
        frameSeq: msg.frameSeq,
        obsTimeMs: msg.obsTimeMs,
        policyEpoch: msg.policyEpoch,
        noveltyScore,
        driftScore,
        clusterId,
      });
    } finally {
      msg.bitmap.close();
    }
  }
};
