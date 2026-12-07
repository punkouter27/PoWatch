// Full-body capture's frames, kept in this browser only (IndexedDB "powatch-mocap"), never sent.
// body-overlay.js pushes one frame per pose reading while capture is on and a whole body is in view;
// they are written in chunks of up to two seconds, each keyed [first ms, last ms] so the Journal can
// list the takes (getAllKeys) without reading a single frame. A frame is mocap-solve.js's PER_FRAME
// floats (hips in the picture, scale, 33 world points with visibility). Kept KEEP_DAYS days, and at most
// MAX_CHUNKS chunks (about four hours), oldest dropped first.
(function () {
  'use strict';

  const PER_FRAME = 3 + (33 * 4);
  const CHUNK_MS = 2000;
  const KEEP_DAYS = 7;
  const MAX_CHUNKS = 7200;
  /** Frames further apart than this belong to different takes. */
  const TAKE_GAP_MS = 1500;

  const { run } = window.powatchIdb.store('powatch-mocap', 'chunks', (db) => db.createObjectStore('chunks'));

  let _times = [];
  let _values = [];
  let _flushes = 0;
  let _writing = Promise.resolve();

  /** One frame at `at` (ms since epoch): `values` is PER_FRAME numbers. Written once two seconds have gathered. */
  function push(at, values) {
    if (values.length !== PER_FRAME) return;
    if (_times.length && at - _times[0] >= CHUNK_MS) flush();
    _times.push(at);
    _values.push(values);
  }

  /** Writes what has gathered. Best-effort: a full or blocked store loses the chunk, sensing carries on. */
  function flush() {
    if (_times.length === 0) return _writing;
    const times = Float64Array.from(_times);
    const data = new Float32Array(_values.length * PER_FRAME);
    _values.forEach((v, i) => data.set(v, i * PER_FRAME));
    _times = [];
    _values = [];
    const key = [times[0], times[times.length - 1]];
    const prune = ++_flushes % 30 === 1;
    _writing = _writing
      .then(() => run('readwrite', (store) => store.put({ times, data }, key)))
      .then(() => (prune ? trim() : undefined))
      .catch(() => { /* storage full or blocked */ });
    return _writing;
  }

  /** Drops chunks older than KEEP_DAYS and, past MAX_CHUNKS, the oldest. */
  async function trim() {
    const cutoff = Date.now() - (KEEP_DAYS * 86400000);
    await run('readwrite', (store) => store.delete(IDBKeyRange.upperBound([cutoff, Infinity])));
    const keys = (await run('readonly', (store) => store.getAllKeys())) ?? [];
    if (keys.length > MAX_CHUNKS) {
      const last = keys[keys.length - MAX_CHUNKS - 1];
      await run('readwrite', (store) => store.delete(IDBKeyRange.upperBound(last)));
    }
  }

  const range = (from, to) => IDBKeyRange.bound([from - CHUNK_MS], [to, Infinity]);

  /** The takes between `from` and `to` (ms): [{ from, to }] — stretches where a whole body was captured. */
  async function takes(from, to) {
    await flush();
    let keys = [];
    try {
      keys = (await run('readonly', (store) => store.getAllKeys(range(from, to)))) ?? [];
    } catch {
      return [];
    }
    const out = [];
    for (const [start, end] of keys) {
      if (end < from || start > to) continue;
      const last = out[out.length - 1];
      if (last && start - last.to <= TAKE_GAP_MS) last.to = Math.max(last.to, end);
      else out.push({ from: start, to: end });
    }
    return out.map((t) => ({ from: Math.max(t.from, from), to: Math.min(t.to, to) }));
  }

  /** The frames between `from` and `to` (ms) as { times: Float64Array, data: Float32Array }. */
  async function read(from, to) {
    await flush();
    let chunks = [];
    try {
      chunks = (await run('readonly', (store) => store.getAll(range(from, to)))) ?? [];
    } catch {
      chunks = [];
    }
    const times = [], rows = [];
    for (const c of chunks) {
      for (let i = 0; i < c.times.length; i++) {
        if (c.times[i] < from || c.times[i] > to) continue;
        times.push(c.times[i]);
        rows.push(c.data.subarray(i * PER_FRAME, (i + 1) * PER_FRAME));
      }
    }
    const data = new Float32Array(rows.length * PER_FRAME);
    rows.forEach((r, i) => data.set(r, i * PER_FRAME));
    return { times: Float64Array.from(times), data };
  }

  /** Forgets every captured frame on this device. */
  async function clear() {
    _times = [];
    _values = [];
    try {
      await run('readwrite', (store) => store.clear());
      return true;
    } catch {
      return false;
    }
  }

  window.powatchMocapStore = { PER_FRAME, push, flush, takes, read, clear };
})();
