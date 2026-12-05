// The writing model that runs in this browser ("This browser" under WRITES): it rewords a recap or the
// Live summary from the facts it is given, and nothing it reads or writes leaves the device.
//   1. The browser's own model (the Prompt API: Gemini Nano in Chrome, Phi-4-mini in Edge), when the
//      browser has one. It downloads once, started by choosing "This browser" (the API wants a click).
//   2. Otherwise PoWatch's own small model in writer-worker.js (~0.5 GB once, cached).
// Off unless chosen; the choice is remembered in this browser only. rewrite() returns null whenever
// nothing can write, and the caller keeps its template text.
(function () {
  'use strict';

  const PREF_KEY = 'powatch.writer';
  const LANGS = { expectedInputs: [{ type: 'text', languages: ['en'] }], expectedOutputs: [{ type: 'text', languages: ['en'] }] };
  // Our model: one worker, released a while after its last answer so its memory goes back.
  const rpc = window.powatchWorkerRpc('writer-worker.js', 'writer');

  // The built-in model's download, when this page started one (the API reports it only to its creator).
  let builtinDownload = null; // { loaded, total } in bytes-as-fraction (total = 1)
  let lastError = null;

  const enabled = () => { try { return localStorage.getItem(PREF_KEY) === 'browser'; } catch { return false; } };

  async function builtinAvailability() {
    try {
      return 'LanguageModel' in self ? await LanguageModel.availability(LANGS) : 'unavailable';
    } catch {
      return 'unavailable';
    }
  }

  /** Starts the built-in model's download (needs the click that chose "This browser"). */
  async function downloadBuiltin() {
    builtinDownload = { loaded: 0, total: 1 };
    try {
      const session = await LanguageModel.create({
        ...LANGS,
        monitor(m) { m.addEventListener('downloadprogress', (e) => { builtinDownload = { loaded: e.loaded, total: 1 }; }); },
      });
      session.destroy();
      builtinDownload = null;
      return true;
    } catch (err) {
      builtinDownload = null;
      lastError = String(err?.message ?? err);
      return false;
    }
  }

  async function builtinRewrite(system, user) {
    const session = await LanguageModel.create({ ...LANGS, initialPrompts: [{ role: 'system', content: system }] });
    try {
      return (await session.prompt(user)).trim();
    } finally {
      session.destroy();
    }
  }

  /** Our model, on its turn at the GPU (the camera's models share it). */
  async function modelCall(message) {
    rpc.keep();
    try {
      return await window.powatchWorkerRpc.gpu.run(() => rpc({ ...message, avoidGpu: rpc.gpuLosses >= 2 }));
    } finally {
      rpc.releaseAfter(window.powatchWorkerRpc.IDLE_MS);
    }
  }

  /**
   * Remembers the choice; turning it on starts whichever model will write (call it from the click, which
   * the built-in model's download needs). Returns at once; status() follows the download.
   */
  function setEnabled(on) {
    try { localStorage.setItem(PREF_KEY, on ? 'browser' : 'template'); } catch { /* private mode: this page only */ }
    if (on) prepare();
  }

  async function prepare() {
    lastError = null;
    const availability = await builtinAvailability();
    if (availability === 'available') return;
    if ((availability === 'downloadable' || availability === 'downloading') && await downloadBuiltin()) return;
    modelCall({ type: 'load' }).catch((err) => { lastError = String(err?.message ?? err); });
  }

  /** The reworded text, or null when "This browser" is off or nothing could write it. */
  async function rewrite(system, user) {
    if (!enabled()) return null;
    try {
      if (await builtinAvailability() === 'available') return await builtinRewrite(system, user);
    } catch {
      // The built-in model refused (busy, policy): ours writes instead.
    }
    try {
      const reply = await modelCall({ type: 'generate', system, user, maxNewTokens: 160 });
      lastError = null;
      return reply.text || null;
    } catch (err) {
      lastError = String(err?.message ?? err);
      return null;
    }
  }

  /**
   * What WRITES shows for "This browser": { enabled, engine: 'builtin'|'model', phase:
   * 'idle'|'downloading'|'warming'|'ready'|'failed', loaded, total, device, error }.
   */
  async function status() {
    const base = { enabled: enabled(), error: lastError };
    if (builtinDownload) return { ...base, engine: 'builtin', phase: 'downloading', loaded: builtinDownload.loaded, total: builtinDownload.total };
    if (await builtinAvailability() === 'available') return { ...base, engine: 'builtin', phase: 'ready' };
    const own = window.powatchModels?.snapshot().find((m) => m.name === 'writer');
    return {
      ...base,
      engine: 'model',
      phase: own?.phase ?? (lastError ? 'failed' : 'idle'),
      loaded: own?.loaded ?? 0,
      total: own?.total ?? 0,
      device: own?.device ?? null,
      error: own?.error ?? lastError,
    };
  }

  window.powatchLocalAi = { enabled, setEnabled, rewrite, status };
})();
