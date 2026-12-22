// Sound cues, synthesised animal voices and desktop notifications. Everything is generated here (no audio
// files): UI cues are short oscillator chimes; animal calls are a source-filter voice rendered to a buffer
// (glottal pulses or a bird's syrinx, moving formant resonators, breath noise, syllables), a new one each
// call. The microphone ignores the room while isPlaying() is true (js/sensing/audio-layer.js).
(function () {
    'use strict';

    const KEY = 'powatch:sound';
    const ANIMALS_KEY = 'powatch:animals';
    const LEVELS = { off: 0, low: 0.25, mid: 0.5, high: 0.85 };
    const ORDER = ['off', 'low', 'mid', 'high'];
    // The mic hands over quarter-second chunks, so it still hears a cue shortly after it ends.
    const TAIL_MS = 300;
    const MAX_VOICES = 3;
    const ANY_GAP_MS = 150;
    const SAME_GAP_MS = 900;

    const TONES = {
        start: [[440, 0, 0.12], [660, 0.1, 0.16]],
        stop: [[587, 0, 0.12], [392, 0.1, 0.18]],
        enter: [[784, 0, 0.08]],
        regular: [[587, 0, 0.08], [880, 0.08, 0.12]],
        alert: [[740, 0, 0.12], [740, 0.16, 0.12]],
        error: [[220, 0, 0.22]],
        click: [[1100, 0, 0.03]],
    };

    function read(key) {
        try { return localStorage.getItem(key); } catch { return null; }
    }
    function save(key, value) {
        try { localStorage.setItem(key, value); } catch { /* private mode: the choice lasts this visit */ }
    }

    let level = read(KEY);
    if (!(level in LEVELS)) level = 'low';
    let animalsOn = read(ANIMALS_KEY) !== 'off';
    let ctx = null;
    let playingUntil = 0;
    let lastAnimal = -Infinity;
    const lastBySpecies = new Map();
    const voices = new Set();

    /** The shared AudioContext, or null when there is none or no gesture yet allows it to sound. */
    function ensureContext() {
        const Ctor = window.AudioContext || window.webkitAudioContext;
        if (!Ctor) return null;
        try {
            if (!ctx) ctx = new Ctor();
        } catch {
            return null;
        }
        if (ctx.state === 'suspended') {
            // Without any gesture it cannot resume: queued sounds would pile up and mute the mic for nothing.
            if (navigator.userActivation?.hasBeenActive === false) return null;
            ctx.resume()?.catch(() => {});
        }
        return ctx;
    }

    function hold(seconds, audio) {
        const latency = (audio.outputLatency || audio.baseLatency || 0) * 1000;
        playingUntil = Math.max(playingUntil, performance.now() + (seconds * 1000) + latency + TAIL_MS);
    }

    const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));
    const num = (v, fallback) => (v !== null && Number.isFinite(Number(v)) ? Number(v) : fallback);

    function panned(audio, node, pan) {
        if (typeof audio.createStereoPanner !== 'function') {
            node.connect(audio.destination);
            return;
        }
        const panner = audio.createStereoPanner();
        panner.pan.setValueAtTime(clamp(num(pan, 0), -1, 1), audio.currentTime);
        node.connect(panner);
        panner.connect(audio.destination);
    }

    function chime(name, pan, energy) {
        const audio = ensureContext();
        if (!audio) return;
        const steps = TONES[name] ?? TONES.enter;
        const now = audio.currentTime;
        const amp = Math.min(1, LEVELS[level] * Math.max(0.25, num(energy, 0.5)));
        let end = now;
        for (const [freq, at, dur] of steps) {
            const osc = audio.createOscillator();
            const gain = audio.createGain();
            osc.type = 'sine';
            osc.frequency.setValueAtTime(freq, now + at);
            gain.gain.setValueAtTime(0.0001, now + at);
            gain.gain.linearRampToValueAtTime(amp * 0.22, now + at + 0.01);
            gain.gain.exponentialRampToValueAtTime(0.0001, now + at + dur);
            osc.connect(gain);
            panned(audio, gain, pan);
            osc.start(now + at);
            osc.stop(now + at + dur + 0.02);
            end = Math.max(end, now + at + dur + 0.02);
        }
        hold(end - now, audio);
    }

    // --- animal voices ----------------------------------------------------------------------------
    // Each species returns syllables: { at, dur, f0: [[u, Hz]], formants: [[u, F1, F2, F3]], gains, bw,
    // breath, rough (period jitter), sub (every other pulse weaker), vib/trem [Hz, depth], swell (vib and
    // trem grow), env [attack, release] as shares of the syllable, source 'glottal' | 'syrinx' | 'noise',
    // direct (unfiltered share) }.
    const between = (rand, lo, hi) => lo + (rand() * (hi - lo));

    const SPECIES = {
        cat(rand, energy, pitch) {
            const meows = energy > 0.85 ? 2 : 1;
            const out = [];
            let at = 0;
            for (let m = 0; m < meows; m++) {
                const dur = meows > 1 ? between(rand, 0.34, 0.42) : between(rand, 0.45, 0.72);
                const p = pitch * between(rand, 0.95, 1.06);
                out.push({
                    at, dur,
                    f0: [[0, 470 * p], [0.25, between(rand, 640, 740) * p], [0.6, 640 * p], [1, between(rand, 380, 450) * p]],
                    formants: [[0, 320, 1100, 2900], [0.18, 760, 2150, 3300], [0.55, between(rand, 850, 1000), 1700, 3300], [1, 500, 950, 2900]],
                    gains: [1, 0.75, 0.35], bw: [110, 160, 260], breath: 0.05, rough: 0.012, vib: [between(rand, 4.5, 6.5), 0.022], env: [0.1, 0.25],
                });
                at += dur + between(rand, 0.08, 0.14);
            }
            return out;
        },
        dog(rand, energy, pitch) {
            const barks = 1 + (energy > 0.4 ? 1 : 0) + (energy > 0.8 ? 1 : 0);
            const out = [];
            let at = 0;
            for (let b = 0; b < barks; b++) {
                const dur = between(rand, 0.11, 0.17);
                const p = pitch * between(rand, 0.9, 1.1);
                out.push({
                    at, dur,
                    f0: [[0, 270 * p], [0.2, between(rand, 390, 450) * p], [1, 180 * p]],
                    formants: [[0, 480, 1000, 2400], [0.3, between(rand, 700, 820), 1280, 2500], [1, 440, 900, 2300]],
                    gains: [1, 0.65, 0.3], bw: [130, 210, 320], breath: 0.32, rough: 0.06, sub: 0.35, env: [0.05, 0.45],
                });
                at += dur + between(rand, 0.07, 0.12);
            }
            return out;
        },
        bird(rand, energy, pitch) {
            const n = 2 + Math.round(energy * 3);
            const out = [];
            const base = between(rand, 2600, 3900) * pitch;
            const shapes = [[0.75, 1.1, 1.3], [1.35, 1.05, 0.8], [0.8, 1.3, 0.9]];
            let at = 0;
            for (let s = 0; s < n; s++) {
                const dur = between(rand, 0.05, 0.1);
                const b = base * between(rand, 0.88, 1.12);
                const [a, m, z] = shapes[Math.floor(rand() * shapes.length)];
                out.push({
                    at, dur, source: 'syrinx',
                    f0: [[0, b * a], [0.5, b * m], [1, b * z]],
                    formants: [[0, b, b * 1.7, 7600]],
                    gains: [0.55, 0.2, 0], bw: [900, 1400, 2000], direct: 0.7, breath: 0.02, vib: [between(rand, 28, 60), 0.045], env: [0.2, 0.35],
                });
                at += dur + between(rand, 0.025, 0.07);
            }
            return out;
        },
        horse(rand, energy, pitch) {
            const dur = between(rand, 0.75, 0.92);
            const rate = between(rand, 10, 13);
            const out = [{
                at: 0, dur,
                f0: [[0, 700 * pitch], [0.08, between(rand, 1050, 1200) * pitch], [0.35, 920 * pitch], [1, between(rand, 300, 360) * pitch]],
                formants: [[0, 700, 1800, 2900], [1, 450, 1150, 2600]],
                gains: [1, 0.6, 0.3], bw: [130, 200, 300], breath: 0.2, rough: 0.03, vib: [rate, 0.085], trem: [rate, 0.45], swell: true, env: [0.05, 0.3],
            }];
            if (energy > 0.6) {
                // A short snort after an excited whinny.
                out.push({ at: dur + 0.04, dur: 0.12, source: 'noise', f0: [[0, 90], [1, 80]], formants: [[0, 500, 1400, 2600]], gains: [1, 0.6, 0.3], bw: [300, 500, 700], trem: [30, 0.8], env: [0.1, 0.6], amp: 0.5 });
            }
            return out;
        },
        sheep(rand, energy, pitch) {
            const baas = energy > 0.8 ? 2 : 1;
            const out = [];
            let at = 0;
            for (let b = 0; b < baas; b++) {
                const dur = baas > 1 ? between(rand, 0.42, 0.5) : between(rand, 0.55, 0.75);
                const rate = between(rand, 8, 11);
                const p = pitch * between(rand, 0.93, 1.08);
                out.push({
                    at, dur,
                    f0: [[0, 230 * p], [0.2, 272 * p], [1, 215 * p]],
                    formants: [[0, 350, 1300, 2500], [0.1, between(rand, 680, 780), 1680, 2600], [1, 640, 1550, 2550]],
                    gains: [1, 0.7, 0.35], bw: [100, 160, 260], breath: 0.12, rough: 0.025, vib: [rate, 0.055], trem: [rate, 0.6], env: [0.05, 0.25],
                });
                at += dur + between(rand, 0.06, 0.1);
            }
            return out;
        },
        cow(rand, energy, pitch) {
            const dur = between(rand, 0.85, 1.08);
            return [{
                at: 0, dur,
                f0: [[0, 105 * pitch], [0.3, between(rand, 140, 160) * pitch], [0.75, 135 * pitch], [1, 98 * pitch]],
                formants: [[0, 270, 900, 2200], [0.2, between(rand, 400, 460), 850, 2350], [0.8, 460, 900, 2400], [1, 300, 750, 2200]],
                gains: [1, 0.6, 0.22], bw: [80, 120, 220], breath: 0.06, rough: 0.015, vib: [4.5, 0.02], env: [0.12, 0.25],
            }];
        },
        creature(rand, energy, pitch) {
            const n = 1 + Math.floor(rand() * (energy > 0.5 ? 3 : 2));
            const out = [];
            let at = 0;
            for (let s = 0; s < n; s++) {
                const dur = between(rand, 0.14, n > 2 ? 0.28 : 0.4);
                const base = between(rand, 180, 520) * pitch;
                out.push({
                    at, dur,
                    f0: [[0, base], [between(rand, 0.25, 0.6), base * between(rand, 0.7, 1.7)], [1, base * between(rand, 0.6, 1.4)]],
                    formants: [[0, between(rand, 300, 900), between(rand, 900, 2400), 3000], [1, between(rand, 300, 900), between(rand, 900, 2400), 3100]],
                    gains: [1, 0.65, 0.25], bw: [100, 180, 300], breath: between(rand, 0.05, 0.3), rough: between(rand, 0.01, 0.05),
                    vib: [between(rand, 5, 18), between(rand, 0.02, 0.08)], env: [0.1, 0.3],
                });
                at += dur + between(rand, 0.03, 0.06);
            }
            return out;
        },
        /** Anything else that moves: a soft two-note chirp. */
        chirp(rand, energy, pitch) {
            const base = between(rand, 1300, 2000) * pitch;
            return [[1, 1.25], [1.2, 1.55]].map(([from, to], s) => ({
                at: s * 0.13, dur: 0.09, source: 'syrinx',
                f0: [[0, base * from], [1, base * to]],
                formants: [[0, base, base * 2, 6000]], gains: [0.4, 0.15, 0], bw: [700, 1100, 1500], direct: 0.8, env: [0.2, 0.4],
            }));
        },
    };

    /** Column k of a contour [[u, v…], …] read at u, linear between its points. */
    function contour(points, u, k = 1) {
        let i = 0;
        while (i < points.length - 2 && u > points[i + 1][0]) i++;
        const a = points[i], b = points[Math.min(i + 1, points.length - 1)];
        const t = b[0] > a[0] ? clamp((u - a[0]) / (b[0] - a[0]), 0, 1) : 0;
        return a[k] + ((b[k] - a[k]) * t);
    }

    /** Adds one syllable into `out` at `rate` samples a second. */
    function syllable(out, rate, s, rand) {
        const start = Math.round(s.at * rate);
        const n = Math.min(out.length - start, Math.round(s.dur * rate));
        const [attack, release] = s.env;
        const history = [[0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0]];
        const coef = [null, null, null];
        // Retune the three formant resonators (band-pass biquads) along their contour.
        const tune = (u) => {
            for (let k = 0; k < 3; k++) {
                const f = clamp(contour(s.formants, u, k + 1), 60, rate * 0.45);
                const w = 2 * Math.PI * f / rate;
                const alpha = Math.sin(w) / (2 * Math.max(0.5, f / s.bw[k]));
                const a0 = 1 + alpha;
                coef[k] = [alpha / a0, -2 * Math.cos(w) / a0, (1 - alpha) / a0];
            }
        };
        let phase = rand(), jitter = 1, shimmer = 1, cycle = 0, previousPulse = 0;
        for (let i = 0; i < n; i++) {
            const u = i / n;
            if (i % 64 === 0) tune(u);
            const t = i / rate;
            const grow = s.swell ? Math.min(1, u * 2.5) : 1;
            let f0 = contour(s.f0, u) * jitter;
            if (s.vib) f0 *= 1 + (s.vib[1] * grow * Math.sin(2 * Math.PI * s.vib[0] * t));
            phase += f0 / rate;
            if (phase >= 1) {
                phase -= Math.floor(phase);
                cycle++;
                jitter = 1 + ((s.rough ?? 0) * ((rand() * 2) - 1));
                shimmer = 1 + ((s.rough ?? 0) * 3 * ((rand() * 2) - 1));
            }
            const noise = (rand() * 2) - 1;
            let x;
            if (s.source === 'noise') {
                x = noise * 0.5;
            } else if (s.source === 'syrinx') {
                const p = 2 * Math.PI * phase;
                x = ((Math.sin(p) + (0.18 * Math.sin(2 * p)) + (0.06 * Math.sin(3 * p))) * 0.8) + ((s.breath ?? 0) * noise);
            } else {
                // Rosenberg glottal pulse, differentiated (what leaves the lips), with breath in the open phase.
                const pulse = phase < 0.4 ? 0.5 * (1 - Math.cos(Math.PI * phase / 0.4)) : phase < 0.56 ? Math.cos(Math.PI * (phase - 0.4) / 0.32) : 0;
                const slope = clamp((pulse - previousPulse) * rate / f0, -12, 12);
                previousPulse = pulse;
                x = (slope * 0.15 * shimmer * (cycle % 2 ? 1 - (s.sub ?? 0) : 1)) + ((s.breath ?? 0) * noise * (0.25 + pulse));
            }
            let y = x * (s.direct ?? 0.04);
            for (let k = 0; k < 3; k++) {
                const [b0, a1, a2] = coef[k];
                const h = history[k];
                const v = (b0 * (x - h[1])) - (a1 * h[2]) - (a2 * h[3]);
                h[1] = h[0]; h[0] = x; h[3] = h[2]; h[2] = v;
                y += v * s.gains[k];
            }
            let env = 1;
            if (u < attack) env = 0.5 - (0.5 * Math.cos(Math.PI * u / attack));
            else if (u > 1 - release) env = 0.5 - (0.5 * Math.cos(Math.PI * (1 - u) / release));
            if (s.trem) env *= 1 - (s.trem[1] * grow * (0.5 - (0.5 * Math.cos(2 * Math.PI * s.trem[0] * t))));
            out[start + i] += y * env * (s.amp ?? 1);
        }
    }

    /** A new call of `species` as mono samples at `rate`, peak 0.85, under 1.2 s. */
    function render(species, rate, energy, rand = Math.random) {
        const pitch = (0.9 + (0.22 * energy)) * between(rand, 0.93, 1.07);
        const parts = SPECIES[species](rand, energy, pitch);
        const seconds = Math.min(1.19, Math.max(...parts.map((p) => p.at + p.dur)) + 0.01);
        const out = new Float32Array(Math.ceil(seconds * rate));
        for (const part of parts) syllable(out, rate, part, rand);
        // Drop the DC the pulses leave, then scale to a steady peak with click-free ends.
        let previous = 0, filtered = 0, peak = 0;
        for (let i = 0; i < out.length; i++) {
            filtered = out[i] - previous + (0.995 * filtered);
            previous = out[i];
            out[i] = filtered;
            peak = Math.max(peak, Math.abs(filtered));
        }
        const scale = peak > 0 ? 0.85 / peak : 0;
        for (let i = 0; i < out.length; i++) out[i] *= scale;
        const fade = Math.min(out.length >> 1, Math.round(rate * 0.004));
        for (let i = 0; i < fade; i++) { out[i] *= i / fade; out[out.length - 1 - i] *= i / fade; }
        return out;
    }

    function stopVoices() {
        for (const voice of voices) {
            try { voice.source.stop(); } catch { /* already stopped */ }
        }
        voices.clear();
    }

    /** One animal call: at most MAX_VOICES at once, and the same animal not again straight away. */
    function animal(species, pan, depth, energy) {
        if (!animalsOn) return;
        const now = performance.now();
        for (const voice of voices) if (voice.until <= now) voices.delete(voice);
        if (voices.size >= MAX_VOICES || now - lastAnimal < ANY_GAP_MS || now - (lastBySpecies.get(species) ?? -Infinity) < SAME_GAP_MS) return;
        const audio = ensureContext();
        if (!audio) return;

        const e = clamp(num(energy, 0.5), 0, 1);
        const d = clamp(num(depth, 0.5), 0, 1);
        const samples = render(species, audio.sampleRate, e);
        const buffer = audio.createBuffer(1, samples.length, audio.sampleRate);
        buffer.getChannelData(0).set(samples);
        const source = audio.createBufferSource();
        source.buffer = buffer;
        const air = audio.createBiquadFilter();
        air.type = 'lowpass';
        air.frequency.value = 14000 * Math.pow(0.14, d);
        const gain = audio.createGain();
        // 0.45 keeps three voices at once below full scale.
        gain.gain.value = LEVELS[level] * (0.45 + (0.55 * e)) * (1 - (0.6 * d)) * 0.45;
        source.connect(air);
        air.connect(gain);
        panned(audio, gain, pan);
        source.start();

        const voice = { source, until: now + (buffer.duration * 1000) };
        voices.add(voice);
        source.onended = () => voices.delete(voice);
        lastAnimal = now;
        lastBySpecies.set(species, now);
        hold(buffer.duration, audio);
    }

    function play(name, pan = 0, depth = 0.5, energy = 0.5) {
        if (!(LEVELS[level] > 0)) return;
        if (typeof name === 'string' && name.startsWith('animal:')) {
            const kind = name.slice(7).trim().toLowerCase();
            animal(Object.hasOwn(SPECIES, kind) ? kind : 'chirp', pan, depth, energy);
            return;
        }
        chime(name, pan, energy);
    }

    /** Animal voices on or off (remembered; on by default). Without an argument it only reports. */
    function animals(on) {
        if (on !== undefined && on !== null) {
            animalsOn = !!on;
            save(ANIMALS_KEY, animalsOn ? 'on' : 'off');
            if (!animalsOn) stopVoices();
        }
        return animalsOn;
    }

    function cycle() {
        level = ORDER[(ORDER.indexOf(level) + 1) % ORDER.length];
        save(KEY, level);
        if (level === 'off') stopVoices();
        else play('click', 0, 0.5, 0.5);
        return level;
    }

    /** True while this app may be heard by its own microphone: a cue, a voice or the time-lapse soundtrack. */
    function isPlaying() {
        return performance.now() < playingUntil || !!window.powatchSoundscape?.isAudible?.();
    }

    // Android Chrome only allows notifications through the service worker (new Notification() throws there).
    async function notify(text) {
        if (!text || typeof Notification === 'undefined' || Notification.permission !== 'granted') return;
        const options = { body: String(text), icon: 'icon-192.png' };
        try {
            const worker = navigator.serviceWorker;
            // `ready` never settles without a registration, so ask for one first and do not wait for ever.
            if (worker && await worker.getRegistration()) {
                let timer;
                const registration = await Promise.race([worker.ready, new Promise((resolve) => { timer = setTimeout(resolve, 3000); })]);
                clearTimeout(timer);
                if (registration?.showNotification) {
                    await registration.showNotification('PoWatch', options);
                    return;
                }
            }
        } catch { /* fall back to a page notification */ }
        try { new Notification('PoWatch', options); } catch { /* not allowed here */ }
    }

    async function allowNotifications() {
        if (typeof Notification === 'undefined') return 'unsupported';
        if (Notification.permission === 'granted' || Notification.permission === 'denied') return Notification.permission;
        try { return await Notification.requestPermission(); } catch { return 'denied'; }
    }

    window.powatchCues = { play, cycle, level: () => level, isPlaying, notify, allowNotifications, animals };
})();
