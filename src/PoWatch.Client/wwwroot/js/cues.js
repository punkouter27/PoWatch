// Sound cues and desktop notifications. Everything is generated here (no audio files): UI cues are
// short oscillator chimes. The microphone ignores the room while isPlaying() is true (js/sensing/audio-layer.js).
(function () {
    'use strict';

    const KEY = 'powatch:sound';
    const LEVELS = { off: 0, low: 0.25, mid: 0.5, high: 0.85 };
    const ORDER = ['off', 'low', 'mid', 'high'];
    // The mic hands over quarter-second chunks, so it still hears a cue shortly after it ends.
    const TAIL_MS = 300;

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
    let ctx = null;
    let playingUntil = 0;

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

    function play(name, pan = 0, _depth = 0.5, energy = 0.5) {
        if (!(LEVELS[level] > 0)) return;
        chime(name, pan, energy);
    }

    function cycle() {
        level = ORDER[(ORDER.indexOf(level) + 1) % ORDER.length];
        save(KEY, level);
        if (level !== 'off') play('click', 0, 0.5, 0.5);
        return level;
    }

    /** True while this app may be heard by its own microphone. */
    function isPlaying() {
        return performance.now() < playingUntil;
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

    window.powatchCues = { play, cycle, level: () => level, isPlaying, notify, allowNotifications };
})();
