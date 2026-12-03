// Non-blocking page-side coordinator for Items 18 (RL Caption Policy) and 20 (Visual Scene Embedding).
// Enforces bounded main-thread dispatch/ingest budgets, double-buffered latest-wins action registers,
// overwrite-latest ImageBitmap mailbox (immediately closing superseded bitmaps), and deterministic
// stale-state fallback when off-thread results arrive late or the GPU is busy.
(function () {
  'use strict';

  const rpc = window.powatchWorkerRpc;
  const RL_SOFT_MS = 250;
  const RL_MAX_MS = 1000;
  const SCENE_SOFT_MS = 750;
  const SCENE_MAX_MS = 3000;

  let rlWorker = null;
  let sceneWorker = null;
  let seq = 0;
  let pendingBitmap = null;
  let sceneBusy = false;

  // Double-buffered (ping-pong) action slots.
  const rlSlot = { buffers: [null, null], active: 0, staleDrops: 0 };
  const sceneSlot = { buffers: [null, null], active: 0, staleDrops: 0 };

  const telemetry = {
    lastDispatchUs: 0,
    lastIngestUs: 0,
    overwrittenBitmaps: 0,
    rlStaleDrops: 0,
    sceneStaleDrops: 0,
  };

  function writeSlot(slot, packet) {
    const cur = slot.buffers[slot.active];
    if (cur && cur.policyEpoch === packet.policyEpoch && packet.frameSeq < cur.frameSeq) return;
    const back = 1 - slot.active;
    slot.buffers[back] = packet;
    slot.active = back;
  }

  function readSlot(slot, nowMs, expectedEpoch, softMs, maxMs) {
    const cur = slot.buffers[slot.active];
    if (!cur || cur.policyEpoch !== expectedEpoch) {
      slot.staleDrops++;
      return { stale: true, fallback: true, weight: 0, packet: null };
    }
    const age = Math.max(0, nowMs - cur.obsTimeMs);
    if (age > maxMs) {
      slot.staleDrops++;
      return { stale: true, fallback: true, weight: 0, packet: cur };
    }
    if (age <= softMs) return { stale: false, fallback: false, weight: 1, packet: cur };
    const weight = Math.max(0, Math.min(1, 1 - (age - softMs) / (maxMs - softMs)));
    return { stale: true, fallback: false, weight, packet: cur };
  }

  function ensureRlWorker() {
    if (rlWorker) return rlWorker;
    rlWorker = new Worker(rpc.url('sensing/rl-policy-worker.js'), { type: 'module' });
    rlWorker.onmessage = (e) => {
      if (e.data?.type === 'ACTION') writeSlot(rlSlot, e.data);
    };
    rlWorker.onerror = () => { rlWorker?.terminate(); rlWorker = null; };
    return rlWorker;
  }

  function ensureSceneWorker() {
    if (sceneWorker) return sceneWorker;
    sceneWorker = new Worker(rpc.url('sensing/scene-embed-worker.js'), { type: 'module' });
    sceneWorker.onmessage = (e) => {
      sceneBusy = false;
      if (e.data?.type === 'SCENE_EMBED') writeSlot(sceneSlot, e.data);
      flushMailbox();
    };
    sceneWorker.onerror = () => {
      sceneBusy = false;
      sceneWorker?.terminate();
      sceneWorker = null;
    };
    return sceneWorker;
  }

  function flushMailbox() {
    if (sceneBusy || !pendingBitmap) return;
    if (rpc.gpu?.busy) return; // Lowest priority: always yield when detector/VLM owns the GPU.
    const item = pendingBitmap;
    pendingBitmap = null;
    sceneBusy = true;
    try {
      ensureSceneWorker().postMessage(
        { type: 'EMBED', bitmap: item.bitmap, frameSeq: item.frameSeq, obsTimeMs: item.obsTimeMs, policyEpoch: item.policyEpoch },
        [item.bitmap],
      );
    } catch {
      item.bitmap.close();
      sceneBusy = false;
    }
  }

  function dispatchRlObservation(features, policyEpoch = 1) {
    const t0 = performance.now();
    const frameSeq = ++seq;
    const obsTimeMs = Date.now();
    const arr = features instanceof Float32Array ? features : Float32Array.from(features);
    try {
      ensureRlWorker().postMessage({ type: 'INFER', features: arr, frameSeq, obsTimeMs, policyEpoch }, [arr.buffer]);
    } catch {
      // Deterministic fallback handles missing worker transparently.
    }
    telemetry.lastDispatchUs = Math.round((performance.now() - t0) * 1000 * 100) / 100;
    return frameSeq;
  }

  function ingestRlAction(policyEpoch = 1) {
    const t0 = performance.now();
    const res = readSlot(rlSlot, Date.now(), policyEpoch, RL_SOFT_MS, RL_MAX_MS);
    telemetry.rlStaleDrops = rlSlot.staleDrops;
    telemetry.lastIngestUs = Math.round((performance.now() - t0) * 1000 * 100) / 100;
    return res;
  }

  function recordRlReward(actionKind, features, semanticNovelty, latencyMs, duplicateCaption) {
    try {
      const arr = features instanceof Float32Array ? features : Float32Array.from(features);
      ensureRlWorker().postMessage(
        { type: 'REWARD', actionKind, features: arr, semanticNovelty, latencyMs, duplicateCaption },
        [arr.buffer],
      );
    } catch {
      // Non-critical reward update.
    }
  }

  async function dispatchSceneFrame(video, policyEpoch = 1) {
    if (!video || !window.powatchFrame?.hasFrame(video) || rpc.gpu?.busy) return 0;
    const t0 = performance.now();
    const frameSeq = ++seq;
    const obsTimeMs = Date.now();
    const bitmap = await window.powatchFrame.bitmap(video, 128);
    if (pendingBitmap) {
      pendingBitmap.bitmap.close();
      telemetry.overwrittenBitmaps++;
    }
    pendingBitmap = { bitmap, frameSeq, obsTimeMs, policyEpoch };
    flushMailbox();
    telemetry.lastDispatchUs = Math.round((performance.now() - t0) * 1000 * 100) / 100;
    return frameSeq;
  }

  function ingestSceneSignal(policyEpoch = 1) {
    const t0 = performance.now();
    const res = readSlot(sceneSlot, Date.now(), policyEpoch, SCENE_SOFT_MS, SCENE_MAX_MS);
    telemetry.sceneStaleDrops = sceneSlot.staleDrops;
    telemetry.lastIngestUs = Math.round((performance.now() - t0) * 1000 * 100) / 100;
    return res;
  }

  function stop() {
    if (pendingBitmap) { pendingBitmap.bitmap.close(); pendingBitmap = null; }
    sceneBusy = false;
    rlWorker?.terminate(); rlWorker = null;
    sceneWorker?.terminate(); sceneWorker = null;
  }

  window.powatchAutonomy = {
    dispatchRlObservation,
    ingestRlAction,
    recordRlReward,
    dispatchSceneFrame,
    ingestSceneSignal,
    stop,
    telemetry: () => ({ ...telemetry }),
  };
})();
