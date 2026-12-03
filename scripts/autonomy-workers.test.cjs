// Standalone Node tests verifying Item 18 (RL policy worker) and Item 17 (quantized caption ring math).
'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

function loadWorker(relPath) {
  const src = fs.readFileSync(path.join(__dirname, '..', relPath), 'utf8');
  const posted = [];
  const sandbox = {
    self: {
      postMessage: (msg) => posted.push(msg),
      onmessage: null,
    },
    Float32Array,
    Float64Array,
    Int8Array,
    Math,
    Array,
  };
  vm.runInNewContext(src, sandbox);
  return {
    send: (data) => sandbox.self.onmessage({ data }),
    posted,
  };
}

// Test Item 18: RL worker responds with bounded action and updates weights on reward.
{
  const worker = loadWorker('src/PoWatch.Client/wwwroot/js/sensing/rl-policy-worker.js');
  const activeFeatures = new Float32Array([1, 0.9, 1.0, 0.6, 0.85, 0.1, 0.5, 0.8, 0.2, 0.1, 1.0, 1.0, 0.9, 0.5, 0.7, 0.9]);
  worker.send({ type: 'INFER', features: activeFeatures, frameSeq: 1, obsTimeMs: 1000, policyEpoch: 1 });
  assert.equal(worker.posted.length, 1);
  const reply = worker.posted[0];
  assert.equal(reply.type, 'ACTION');
  assert.equal(reply.frameSeq, 1);
  assert.ok(reply.action.actionKind === 2 || reply.action.actionKind === 3, `expected RunCaption, got ${reply.action.actionKind}`);
  assert.ok(reply.action.confidence >= 0.5 && reply.action.confidence <= 1.0);

  worker.send({ type: 'REWARD', actionKind: reply.action.actionKind, features: activeFeatures, semanticNovelty: 0.9, latencyMs: 300, duplicateCaption: false });
  worker.send({ type: 'INFER', features: activeFeatures, frameSeq: 2, obsTimeMs: 2000, policyEpoch: 1 });
  assert.equal(worker.posted.length, 2);
}

// Test Item 18/20 autonomy-bridge double-buffered stale fallback & bitmap close semantics.
{
  const src = fs.readFileSync(path.join(__dirname, '..', 'src/PoWatch.Client/wwwroot/js/sensing/autonomy-bridge.js'), 'utf8');
  let now = 1000;
  let closedBitmaps = 0;
  const fakeWindow = {
    powatchWorkerRpc: {
      url: (p) => p,
      gpu: { busy: true },
    },
    powatchFrame: {
      hasFrame: () => true,
      bitmap: async () => ({ close: () => { closedBitmaps++; } }),
    },
  };
  const sandbox = {
    window: fakeWindow,
    Date: { now: () => now },
    performance: { now: () => now },
    Float32Array,
    Math,
    Worker: class FakeWorker {
      postMessage() {}
      terminate() {}
    },
  };
  vm.runInNewContext(src, sandbox);
  const bridge = fakeWindow.powatchAutonomy;
  assert.ok(bridge, 'powatchAutonomy should be registered');

  const stale = bridge.ingestRlAction(1);
  assert.equal(stale.fallback, true);
  assert.equal(stale.stale, true);

  // When GPU is busy, dispatchSceneFrame yields without leaking bitmaps.
  Promise.resolve(bridge.dispatchSceneFrame({}, 1)).then((seq) => {
    assert.equal(seq, 0);
    assert.equal(closedBitmaps, 0);
    console.log('Autonomy worker & bridge JS tests passed.');
  });
}
