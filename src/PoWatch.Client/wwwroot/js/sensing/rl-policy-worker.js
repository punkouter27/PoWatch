// Item 18: Off-thread Contextual-Bandit / Offline-RL VLM Caption Policy Worker.
// Runs diagonal-LinUCB scoring over a 16-float observation vector in < 50 us off-thread so the
// main thread only pays bounded dispatch/ingest costs via double-buffered registers.

const ACTION_COUNT = 4;
const FEATURE_COUNT = 16;
const ALPHA = 0.35;
const LR = 0.08;

// Stage-0 warm-started weights matching RlCaptionPolicy.cs.
const weights = Array.from({ length: ACTION_COUNT }, () => new Float64Array(FEATURE_COUNT));
const diagPrec = Array.from({ length: ACTION_COUNT }, () => new Float64Array(FEATURE_COUNT).fill(1.0));

weights[0][0] = 0.20; weights[0][5] = 0.55; weights[0][11] = -0.50;
weights[1][0] = 0.15; weights[1][3] = -0.35; weights[1][5] = 0.25;
weights[2][1] = 0.55; weights[2][2] = 0.45; weights[2][3] = 0.35; weights[2][11] = 0.65; weights[2][15] = 0.30;
weights[3][1] = 0.45; weights[3][4] = 0.65; weights[3][7] = 0.40; weights[3][11] = 0.70; weights[3][14] = 0.50; weights[3][15] = 0.50;

function infer(features) {
  let bestAction = 0;
  let bestUcb = -Infinity;
  let secondUcb = -Infinity;

  for (let a = 0; a < ACTION_COUNT; a++) {
    const w = weights[a];
    const p = diagPrec[a];
    let mean = 0;
    let varSum = 0;
    for (let i = 0; i < FEATURE_COUNT; i++) {
      const x = features[i] || 0;
      mean += w[i] * x;
      varSum += (x * x) / p[i];
    }
    const ucb = mean + ALPHA * Math.sqrt(varSum);
    if (ucb > bestUcb) {
      secondUcb = bestUcb;
      bestUcb = ucb;
      bestAction = a;
    } else if (ucb > secondUcb) {
      secondUcb = ucb;
    }
  }

  const margin = Math.max(0, Math.min(1, bestUcb - secondUcb));
  const maxTokens = bestAction === 3 ? 128 : bestAction === 2 ? 64 : 0;
  return {
    actionKind: bestAction,
    confidence: Math.round((0.5 + 0.5 * margin) * 1000) / 1000,
    expectedNovelty: Math.round(Math.max(0, Math.min(1, bestUcb)) * 1000) / 1000,
    maxTokens,
  };
}

function updateReward(actionKind, features, semanticNovelty, latencyMs, duplicateCaption) {
  const a = Math.max(0, Math.min(ACTION_COUNT - 1, actionKind | 0));
  const latencyPenalty = Math.max(0, Math.min(0.6, (latencyMs || 0) / 3000));
  const dupPenalty = duplicateCaption ? 0.5 : 0;
  const reward = Math.max(-1, Math.min(1, (semanticNovelty || 0) - latencyPenalty - dupPenalty));

  const w = weights[a];
  const p = diagPrec[a];
  let pred = 0;
  for (let i = 0; i < FEATURE_COUNT; i++) pred += w[i] * (features[i] || 0);
  const err = reward - pred;

  for (let i = 0; i < FEATURE_COUNT; i++) {
    const x = features[i] || 0;
    p[i] += x * x;
    w[i] = Math.max(-3, Math.min(3, w[i] + (LR * err * x) / p[i]));
  }
}

self.onmessage = (event) => {
  const msg = event.data;
  if (!msg) return;

  if (msg.type === 'INFER') {
    const res = infer(msg.features);
    self.postMessage({
      type: 'ACTION',
      frameSeq: msg.frameSeq,
      obsTimeMs: msg.obsTimeMs,
      policyEpoch: msg.policyEpoch,
      action: res,
    });
  } else if (msg.type === 'REWARD') {
    updateReward(msg.actionKind, msg.features, msg.semanticNovelty, msg.latencyMs, msg.duplicateCaption);
  }
};
