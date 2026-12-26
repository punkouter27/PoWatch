// The microphone, for a camera session. Every second it reports how loud the room was (for the
// 10-second ticks); a stretch of speech (loud, then quiet for most of a second) goes to Whisper and comes
// back as words; a loud moment that is not speech goes to the sound classifier and comes back as a label.
// All of it runs in audio-worker.js on this machine. The audio itself is never stored or sent: only the
// loudness, the words (with a voice embedding, matched to a regular in the browser) and the labels reach
// SensingSession (OnSoundLevel with its voiced share, OnHeard, OnSound).
(function () {
  'use strict';

  const RATE = 16000;
  const SPEECH_END_MS = 800;      // this much quiet ends a stretch of speech
  const SPEECH_MIN_MS = 600;
  const SPEECH_MAX_MS = 15000;
  const PRE_ROLL_MS = 300;        // the start of a word comes before it is loud enough to notice
  const SOUND_EVERY_MS = 3000;    // at most one sound classification every three seconds
  const SOUND_WINDOW_MS = 1500;
  const SOUND_MIN_SCORE = 0.25;
  const SOUND_REPEAT_MS = 30000;  // per-label cooldown so concurrent sounds can coexist
  // AudioSet's labels for speech, silence and the room itself say nothing a story needs; generic tones
  // ("sound effect", "sine wave") say nothing either, and body sounds read as medical, which stories avoid.
  const IGNORED = /^(speech|male speech|female speech|child speech|conversation|narration|silence|inside, small room|inside, large room|inside, public space|outside|white noise|pink noise|hum|static|noise|environmental noise|mains hum|sound effect|sine wave|tone|heart murmur|heart sounds|breathing|wheeze|gasp|cough|sneeze|snoring)/i;

  const rpc = window.powatchWorkerRpc;
  const call = rpc('sensing/audio-worker.js', 'hearing');
  let _opening = null;
  let _starts = 0;
  let state = null;

  /** 0 at −60 dBFS or below, 1 at full scale. */
  const level = (rms) => Math.max(0, Math.min(1, (20 * Math.log10(Math.max(rms, 1e-6)) + 60) / 60));

  function concat(chunks) {
    const total = chunks.reduce((n, c) => n + c.length, 0);
    const out = new Float32Array(total);
    let at = 0;
    for (const c of chunks) { out.set(c, at); at += c.length; }
    return out;
  }

  /** Lightweight acoustic prosody DSP over a 16 kHz utterance: duration, RMS dB, voiced share, median pitch (75–380 Hz). */
  function extractProsody(samples) {
    const durationSec = samples.length / RATE;
    let sumSq = 0;
    for (let i = 0; i < samples.length; i++) sumSq += samples[i] * samples[i];
    const rms = Math.sqrt(sumSq / Math.max(1, samples.length));
    const rmsDb = Math.round(20 * Math.log10(Math.max(rms, 1e-6)));

    const frameLen = Math.round(RATE * 0.03); // 30 ms frames
    const minLag = Math.floor(RATE / 380);
    const maxLag = Math.floor(RATE / 75);
    const pitches = [];
    let voiced = 0;
    let totalFrames = 0;
    for (let off = 0; off + frameLen <= samples.length; off += frameLen) {
      totalFrames++;
      let e = 0;
      for (let i = 0; i < frameLen; i++) {
        const s = samples[off + i];
        e += s * s;
      }
      const frameRms = Math.sqrt(e / frameLen);
      if (frameRms < 0.015) continue;
      voiced++;
      let bestLag = -1;
      let bestCorr = 0.45; // voiced periodicity floor
      for (let lag = minLag; lag <= maxLag && lag < frameLen; lag++) {
        let num = 0, denA = 0, denB = 0;
        for (let i = 0; i + lag < frameLen; i += 2) {
          const a = samples[off + i];
          const b = samples[off + i + lag];
          num += a * b;
          denA += a * a;
          denB += b * b;
        }
        const denom = Math.sqrt(denA * denB);
        if (denom > 1e-8) {
          const corr = num / denom;
          if (corr > bestCorr) { bestCorr = corr; bestLag = lag; }
        }
      }
      if (bestLag > 0) pitches.push(RATE / bestLag);
    }
    pitches.sort((a, b) => a - b);
    const pitchHz = pitches.length >= 2 ? Math.round(pitches[Math.floor(pitches.length / 2)]) : null;
    const voicedShare = totalFrames > 0 ? Math.round((voiced / totalFrames) * 100) / 100 : 0;
    return { durationSec: Math.round(durationSec * 10) / 10, rmsDb, voicedShare, pitchHz };
  }

  async function transcribe(samples, atMs) {
    try {
      const prosody = extractProsody(samples);
      const { text, voice } = await call({ type: 'transcribe', samples }, [samples.buffer], 60000);
      if (text && state) {
        const words = text.trim().split(/\s+/).filter(Boolean).length;
        const wpm = Math.round((words / Math.max(0.4, prosody.durationSec)) * 60);
        try {
          await state.dotnet.invokeMethodAsync(
            'OnHeardDetailed',
            new Date(atMs).toISOString(),
            text,
            voice ? JSON.stringify(voice) : null,
            prosody.durationSec,
            wpm,
            prosody.pitchHz,
            prosody.rmsDb,
            prosody.voicedShare
          );
        } catch {
          await state.dotnet.invokeMethodAsync('OnHeard', new Date(atMs).toISOString(), text, voice ? JSON.stringify(voice) : null);
        }
      }
    } catch { /* a missed line is better than a stalled microphone */ }
  }

  async function classify(samples, atMs) {
    state.classifying = true;
    try {
      const { labels } = await call({ type: 'classify', samples }, [samples.buffer], 30000);
      const kept = [];
      for (const l of (labels ?? [])) {
        if (l.score < SOUND_MIN_SCORE || IGNORED.test(l.label)) continue;
        const prev = state.lastLabelAtByName.get(l.label) ?? -Infinity;
        if (atMs - prev <= SOUND_REPEAT_MS) continue;
        state.lastLabelAtByName.set(l.label, atMs);
        kept.push({ label: l.label, score: Math.round(l.score * 100) / 100 });
        if (kept.length >= 3) break;
      }
      if (kept.length > 0 && state) {
        try {
          await state.dotnet.invokeMethodAsync('OnSoundsDetected', new Date(atMs).toISOString(), JSON.stringify(kept));
        } catch {
          await state.dotnet.invokeMethodAsync('OnSound', new Date(atMs).toISOString(), kept[0].label, kept[0].score);
        }
      }
    } catch { /* the classifier is optional */ }
    finally { if (state) state.classifying = false; }
  }

  function onChunk(chunk) {
    const s = state;
    if (!s) return;
    const now = Date.now();
    // Drop contaminated buffers (including pre-roll) rather than classify our own speakers as a room event.
    // This also drops simultaneous real speech: headphones or sound off avoid that deliberate trade-off.
    if (window.powatchCues?.isPlaying?.()) {
      s.speech = null;
      s.recent = [];
      s.recentSamples = 0;
      return;
    }
    let sum = 0;
    let peak = 0;
    let crossings = 0;
    let prev = chunk[0] ?? 0;
    for (let i = 0; i < chunk.length; i++) {
      const v = chunk[i];
      sum += v * v;
      const av = Math.abs(v);
      if (av > peak) peak = av;
      if ((v >= 0) !== (prev >= 0)) crossings++;
      prev = v;
    }
    const rms = Math.sqrt(sum / Math.max(1, chunk.length));
    const loud = level(rms);
    const crest = rms > 1e-6 ? peak / rms : 1;
    // Adaptive ambient noise floor tracks quiet chunks so soft speech is caught without hum false triggers.
    if (loud < s.noiseFloor + 0.08) {
      s.noiseFloor = Math.max(0.12, Math.min(0.50, (s.noiseFloor * 0.94) + (loud * 0.06)));
    }
    const adaptiveGate = Math.max(0.28, Math.min(0.55, s.noiseFloor + 0.12));
    // Speech has moderate zero-crossing rate and higher crest factor than steady fan hum.
    const zcr = crossings / Math.max(1, chunk.length);
    const voiceLike = loud >= adaptiveGate && zcr >= 0.015 && zcr <= 0.30 && crest >= 1.8;
    s.levels.push(loud);
    if (voiceLike) s.voiced += 1;

    // The last second and a half, for the sound classifier and the speech pre-roll.
    s.recent.push(chunk);
    s.recentSamples += chunk.length;
    while (s.recentSamples - s.recent[0].length >= RATE * SOUND_WINDOW_MS / 1000) s.recentSamples -= s.recent.shift().length;

    if (s.speech) {
      s.speech.chunks.push(chunk);
      if (voiceLike) s.speech.lastLoud = now;
      const length = now - s.speech.startMs;
      if (now - s.speech.lastLoud >= SPEECH_END_MS || length >= SPEECH_MAX_MS) {
        const done = s.speech;
        s.speech = null;
        if (done.lastLoud - done.startMs >= SPEECH_MIN_MS) transcribe(concat(done.chunks), done.startMs);
      }
    } else if (voiceLike) {
      const preRoll = Math.ceil(PRE_ROLL_MS / (1000 * chunk.length / RATE));
      s.speech = { startMs: now, lastLoud: now, chunks: s.recent.slice(-preRoll) };
    }

    if (loud >= adaptiveGate && !s.classifying && now - s.lastClassify >= SOUND_EVERY_MS) {
      s.lastClassify = now;
      classify(concat(s.recent), now);
    }
  }

  function report() {
    const s = state;
    if (!s || s.levels.length === 0) return;
    const mean = s.levels.reduce((a, b) => a + b, 0) / s.levels.length;
    const max = Math.max(...s.levels);
    // The share of this second that sounded like a voice: talking time (SensingSession.Desk.cs).
    const voiced = s.voiced / s.levels.length;
    s.levels = [];
    s.voiced = 0;
    s.dotnet.invokeMethodAsync('OnSoundLevel', mean, max, voiced).catch(() => { });
  }

  /** Opens the microphone; resolves to 'OK' or a reason it could not listen. */
  function start(dotnet) {
    if (state) return Promise.resolve('OK');
    // One opening at a time: a second Start while the permission prompt is up waits for the first, and
    // opens again only if a Stop in between gave that one's stream back.
    if (_opening) return _opening.then((result) => (state || result !== 'OK' ? result : start(dotnet)));
    return _opening = open(dotnet).finally(() => { _opening = null; });
  }

  async function open(dotnet) {
    const opening = (_starts += 1);
    let stream;
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true } });
    } catch (err) {
      return err?.name === 'NotAllowedError' ? 'Microphone access was not allowed.' : 'No microphone could be opened.';
    }
    const release = () => stream.getTracks().forEach((t) => t.stop());
    // Stopped while the permission prompt was up: the microphone must not stay open behind it.
    if (opening !== _starts) { release(); return 'OK'; }

    let context = null;
    let processor;
    try {
      context = new AudioContext({ sampleRate: RATE });
      const source = context.createMediaStreamSource(stream);
      // The tap runs on the audio thread (mic-tap.worklet.js) and posts 4096-sample chunks, a quarter of
      // a second at 16 kHz. It outputs nothing, so the microphone is never played back.
      await context.audioWorklet.addModule(new URL('js/sensing/mic-tap.worklet.js', document.baseURI));
      // Stopped while the worklet loaded: give the microphone back.
      if (opening !== _starts) { release(); context.close().catch(() => { }); return 'OK'; }
      processor = new AudioWorkletNode(context, 'powatch-mic-tap', { numberOfInputs: 1, numberOfOutputs: 0, channelCount: 1, channelCountMode: 'explicit' });
      processor.port.onmessage = (e) => onChunk(e.data);
      source.connect(processor);
    } catch {
      release();
      context?.close().catch(() => { });
      return 'No microphone could be opened.';
    }
    state = {
      dotnet, stream, context, processor, levels: [], voiced: 0, recent: [], recentSamples: 0, speech: null,
      classifying: false, lastClassify: 0, lastLabelAtByName: new Map(), noiseFloor: 0.25,
      timer: setInterval(report, 1000),
    };
    // Load both models now, while the room is quiet, rather than on the first word.
    call.keep();
    call({ type: 'warm' }).catch(() => { });
    return 'OK';
  }

  function stop() {
    _starts += 1; // an opening still waiting on the permission prompt gives its stream back
    const s = state;
    if (!s) return;
    state = null;
    clearInterval(s.timer);
    s.processor.port.onmessage = null;
    s.processor.disconnect();
    s.stream.getTracks().forEach((t) => t.stop());
    s.context.close().catch(() => { });
    // The hearing models stay loaded for a quick restart, then their worker is let go (worker-rpc.js).
    call.releaseAfter(rpc.IDLE_MS);
  }

  window.powatchAudio = { start, stop };
})();
