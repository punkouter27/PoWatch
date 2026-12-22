// The time-lapse's soundtrack, "sound of your day": a small granular synthesiser. Short grains are cut
// from procedurally generated buffers (a glass chime, a warm pad, a plucked string, air) and placed
// around the listener, over a soft drone. timelapse.js tells it about each frame; how much changed
// since the last one, how bright it is and, in a highlight reel, how busy its minute was and whether it
// is a starred moment set the density, register and colour. Its output goes into the recording (and to
// the speakers while the flipbook plays). Follows the powatchCues level; nothing is downloaded.
(function () {
  'use strict';

  const KEY = 'powatch:soundscape';
  const LEVELS = { off: 0, low: 0.25, mid: 0.5, high: 0.85 };
  const SCALE = [0, 2, 4, 7, 9];            // major pentatonic, in semitones: grains never clash
  const BASE_HZ = 261.63;                   // C4: the pitch the pitched buffers are made at
  const MAX_GRAINS = 48;                    // sounding or scheduled at once
  const FADE = 0.5;

  let on = read() !== 'off';
  let ctx = null;
  let buffers = null;
  const live = new Set();                   // sessions not yet closed
  let audibleUntil = 0;

  function read() {
    try { return localStorage.getItem(KEY); } catch { return null; }
  }

  const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));
  const level = () => (window.powatchCues ? LEVELS[window.powatchCues.level()] ?? 0 : LEVELS.mid);

  /** The source material, synthesised once: each is about a second of a steady texture. */
  function makeBuffers(audio) {
    const rate = audio.sampleRate;
    const make = (seconds, sample) => {
      const buffer = audio.createBuffer(1, Math.ceil(seconds * rate), rate);
      const data = buffer.getChannelData(0);
      let peak = 0;
      for (let i = 0; i < data.length; i++) { data[i] = sample(i / rate, i); peak = Math.max(peak, Math.abs(data[i])); }
      for (let i = 0; i < data.length; i++) data[i] *= 0.8 / (peak || 1);
      return buffer;
    };
    const tau = 2 * Math.PI;
    const glass = make(1.6, (t) => [[1, 1], [2.01, 0.45], [3.0, 0.2], [4.21, 0.1]]
      .reduce((sum, [ratio, amp]) => sum + (amp * Math.sin(tau * BASE_HZ * ratio * t) * Math.exp(-t * ratio * 0.8)), 0));
    const warm = make(1.6, (t) => {
      let sum = 0;
      for (const detune of [0.996, 1, 1.004]) for (let h = 1; h <= 6; h++) sum += Math.sin(tau * BASE_HZ * detune * h * t) / (h * h);
      return sum;
    });
    let low = 0, lower = 0;
    const air = make(1.4, () => {
      low += 0.18 * ((Math.random() * 2) - 1 - low);
      lower += 0.02 * (low - lower);
      return low - lower;
    });
    // Karplus-Strong: a noise burst circulating through an averaging delay line.
    const ring = new Float32Array(Math.round(rate / BASE_HZ)).map(() => (Math.random() * 2) - 1);
    const pluck = make(1.2, (_, i) => {
      const k = i % ring.length, value = ring[k];
      ring[k] = 0.498 * (value + ring[(k + 1) % ring.length]);
      return value;
    });
    return { glass, warm, air, pluck };
  }

  /** The context, running, or null (no Web Audio, or no gesture yet allows it). */
  async function context() {
    const Ctor = window.AudioContext || window.webkitAudioContext;
    if (!Ctor) return null;
    ctx ??= new Ctor();
    if (ctx.state !== 'running') {
      // resume() never settles while no gesture allows it, so give up after a moment.
      await Promise.race([ctx.resume().catch(() => {}), new Promise((resolve) => setTimeout(resolve, 300))]);
    }
    // A stalled context would stall the recorder, which waits for its audio track.
    if (ctx.state !== 'running') return null;
    buffers ??= makeBuffers(ctx);
    return ctx;
  }

  /** How much is going on in a frame, from a thumbnail of it. */
  function looker() {
    const canvas = document.createElement('canvas');
    canvas.width = 32;
    canvas.height = 18;
    const g = canvas.getContext('2d', { willReadFrequently: true });
    let previous = null;
    return (image) => {
      g.drawImage(image, 0, 0, canvas.width, canvas.height);
      const pixels = g.getImageData(0, 0, canvas.width, canvas.height).data;
      const luma = new Float32Array(canvas.width * canvas.height);
      let brightness = 0, change = 0;
      for (let i = 0; i < luma.length; i++) {
        luma[i] = ((0.2126 * pixels[i * 4]) + (0.7152 * pixels[(i * 4) + 1]) + (0.0722 * pixels[(i * 4) + 2])) / 255;
        brightness += luma[i];
        if (previous) change += Math.abs(luma[i] - previous[i]);
      }
      previous = luma;
      return { brightness: brightness / luma.length, motion: clamp((change / luma.length) * 8, 0, 1) };
    };
  }

  function session(audio, audible) {
    const master = audio.createGain();
    const limiter = audio.createDynamicsCompressor();
    limiter.threshold.value = -12;
    limiter.ratio.value = 12;
    const bus = audio.createGain();
    bus.connect(limiter);
    limiter.connect(master);
    master.gain.value = level();
    const destination = typeof audio.createMediaStreamDestination === 'function' ? audio.createMediaStreamDestination() : null;
    if (destination) master.connect(destination);
    let monitoring = audible;
    if (monitoring) master.connect(audio.destination);

    // The drone holds the picture together while one frame stays up.
    const tone = audio.createBiquadFilter();
    tone.type = 'lowpass';
    tone.frequency.value = 400;
    const droneGain = audio.createGain();
    droneGain.gain.setValueAtTime(0, audio.currentTime);
    droneGain.gain.linearRampToValueAtTime(0.07, audio.currentTime + 1);
    tone.connect(droneGain);
    droneGain.connect(bus);
    const drone = [[BASE_HZ / 4, 'sawtooth'], [BASE_HZ * 3 / 8, 'triangle']].map(([hz, type]) => {
      const osc = audio.createOscillator();
      osc.type = type;
      osc.frequency.value = hz;
      osc.connect(tone);
      osc.start();
      return osc;
    });

    const look = looker();
    let brightness = 0.5, activity = 0.15, owed = 0, grains = 0, ended = false;

    /** One grain: a windowed slice of `buffer`, `semitones` from C4, at (x, z) around the listener. */
    function grain(buffer, at, length, semitones, gain, x, z, attack = 0.5) {
      if (grains >= MAX_GRAINS) return;
      const source = audio.createBufferSource();
      source.buffer = buffer;
      const speed = Math.pow(2, semitones / 12);
      source.playbackRate.value = speed;
      // Percussive buffers are read from their start; steady ones from anywhere.
      const room = Math.max(0, buffer.duration - (length * speed));
      const offset = buffer === buffers.pluck || buffer === buffers.glass ? Math.random() * 0.02 : Math.random() * room;
      const envelope = audio.createGain();
      envelope.gain.setValueAtTime(0, at);
      envelope.gain.linearRampToValueAtTime(gain, at + (length * attack));
      envelope.gain.linearRampToValueAtTime(0, at + length);
      const place = audio.createPanner();
      place.panningModel = 'equalpower';
      place.distanceModel = 'inverse';
      place.rolloffFactor = 0.5;
      if (place.positionX) {
        place.positionX.value = x;
        place.positionZ.value = z;
      } else {
        place.setPosition(x, 0, z);
      }
      source.connect(envelope);
      envelope.connect(place);
      place.connect(bus);
      source.start(at, offset);
      source.stop(at + length + 0.02);
      grains++;
      source.onended = () => { grains--; place.disconnect(); };
    }

    /** A note of the scale, `octave` octaves from C4. */
    const note = (octave) => (12 * octave) + SCALE[Math.floor(Math.random() * SCALE.length)];

    function frame(image, { seconds = 0.1, level: minute = null, star = false } = {}) {
      if (ended) return;
      try {
        master.gain.value = on ? level() : 0;   // the sound button works while it plays
        if (image) {
          const seen = look(image);
          brightness = seen.brightness;
          // A reel already knows how busy each minute was; the pictures add how much changed.
          const now = minute === null ? seen.motion : (0.4 * seen.motion) + (0.6 * clamp(minute, 0, 1));
          activity += 0.6 * (now - activity);
        } else {
          activity *= 0.5;
        }
        const busy = clamp(activity + (star ? 0.25 : 0), 0, 1);
        const start = audio.currentTime + 0.03;
        const register = brightness < 0.3 ? -1 : brightness > 0.62 ? 1 : 0;
        tone.frequency.setTargetAtTime(220 + (busy * 1400) + (brightness * 500), start, 0.2);

        owed = Math.min(MAX_GRAINS, owed + ((5 + (26 * busy)) * seconds));
        for (; owed >= 1; owed--) {
          const at = start + (Math.random() * seconds);
          const quiet = Math.random() > busy * 1.3;
          const buffer = quiet ? (Math.random() < 0.7 ? buffers.warm : buffers.air) : (Math.random() < 0.6 ? buffers.pluck : buffers.glass);
          const length = quiet ? 0.25 + (Math.random() * 0.3) : 0.08 + (Math.random() * 0.2 * (1.2 - busy));
          const spread = 1.5 + (busy * 3);
          grain(buffer, at, length, note(register + (quiet ? -1 : 0)), 0.16 + (0.14 * busy),
            ((Math.random() * 2) - 1) * spread, -0.5 - (Math.random() * 2), quiet ? 0.5 : 0.08);
        }
        if (star) {
          // A starred moment rings a little chord.
          [0, 4, 7, 12].forEach((step, i) => grain(buffers.glass, start + (i * 0.07), 1.1, 12 + step, 0.22, (i - 1.5) * 0.8, -1, 0.02));
        }
      } catch { /* the pictures matter more than their sound */ }
    }

    function mute() {
      if (!monitoring) return;
      monitoring = false;
      try { master.disconnect(audio.destination); } catch { /* not connected */ }
    }

    /** Fades out; resolves when silent. */
    async function end() {
      if (ended) return;
      ended = true;
      const now = audio.currentTime;
      master.gain.setValueAtTime(master.gain.value, now);
      master.gain.linearRampToValueAtTime(0, now + FADE);
      await new Promise((resolve) => setTimeout(resolve, (FADE * 1000) + 50));
    }

    function close() {
      if (!live.delete(self)) return;
      ended = true;
      if (monitoring) audibleUntil = performance.now() + 500;
      for (const osc of drone) osc.stop();
      master.disconnect();
      destination?.stream.getTracks().forEach((track) => track.stop());
      if (live.size === 0) audio.suspend().catch(() => {});
    }

    const self = {
      track: destination?.stream.getAudioTracks()[0] ?? null,
      frame, mute, end, close,
      audible: () => monitoring,
      silence: () => { master.gain.cancelScheduledValues(audio.currentTime); master.gain.value = 0; mute(); },
    };
    live.add(self);
    return self;
  }

  /**
   * For timelapse.js: a soundtrack for one playback or recording, `audible` when the flipbook is on
   * screen. Resolves with { track, frame(image, { seconds, level, star }), mute(), end(), close() },
   * or null when the soundtrack is off, sound is off or there is no Web Audio.
   */
  async function start({ audible = false } = {}) {
    if (!on || !(level() > 0)) return null;
    try {
      const audio = await context();
      return audio ? session(audio, audible) : null;
    } catch {
      return null;
    }
  }

  function setOn(value) {
    on = !!value;
    try { localStorage.setItem(KEY, on ? 'on' : 'off'); } catch { /* lasts this visit */ }
    if (!on) for (const s of live) s.silence();
    return on;
  }

  /** True while the soundtrack is coming out of the speakers (powatchCues.isPlaying includes it). */
  const isAudible = () => performance.now() < audibleUntil || [...live].some((s) => s.audible());

  window.powatchSoundscape = { isOn: () => on, setOn, start, isAudible };
})();
