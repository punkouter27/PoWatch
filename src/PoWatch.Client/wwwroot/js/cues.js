// Lightweight sound cues and desktop notifications (Web Audio oscillator chimes).
// Keeps the public powatchCues API stable for callers without heavy DSP worklets.
(function () {
    'use strict';

    const KEY = 'powatch:sound';
    const LEVELS = { off: 0, low: 0.25, mid: 0.5, high: 0.85 };
    const ORDER = ['off', 'low', 'mid', 'high'];

    const TONES = {
        start: [[440, 0, 0.12], [660, 0.1, 0.16]],
        stop: [[587, 0, 0.12], [392, 0.1, 0.18]],
        enter: [[784, 0, 0.08]],
        regular: [[587, 0, 0.08], [880, 0.08, 0.12]],
        alert: [[740, 0, 0.12], [740, 0.16, 0.12]],
        error: [[220, 0, 0.22]],
        click: [[1100, 0, 0.03]],
    };

    let level = localStorage.getItem(KEY);
    if (!(level in LEVELS)) level = 'low';
    let ctx = null;
    let playingUntil = 0;

    function ensureContext() {
        const Ctor = window.AudioContext || window.webkitAudioContext;
        if (!Ctor) return null;
        if (!ctx) ctx = new Ctor();
        if (ctx.state === 'suspended') ctx.resume().catch(() => {});
        return ctx;
    }

    function play(name, pan = 0, _depth = 0.5, energy = 0.5) {
        const gainLevel = LEVELS[level] ?? 0;
        if (gainLevel <= 0) return;
        const audio = ensureContext();
        if (!audio) return;
        const key = TONES[name] ? name : 'enter';
        const steps = TONES[key];
        const now = audio.currentTime;
        const amp = Math.min(1, gainLevel * Math.max(0.25, Number(energy) || 0.5));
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
            if (typeof audio.createStereoPanner === 'function') {
                const panner = audio.createStereoPanner();
                panner.pan.setValueAtTime(Math.max(-1, Math.min(1, Number(pan) || 0)), now + at);
                gain.connect(panner);
                panner.connect(audio.destination);
            } else {
                gain.connect(audio.destination);
            }
            osc.start(now + at);
            osc.stop(now + at + dur + 0.02);
            end = Math.max(end, now + at + dur + 0.02);
        }
        playingUntil = Math.max(playingUntil, performance.now() + (end - now) * 1000);
    }

    function cycle() {
        level = ORDER[(ORDER.indexOf(level) + 1) % ORDER.length];
        try { localStorage.setItem(KEY, level); } catch { /* ignore */ }
        if (level !== 'off') play('click', 0, 0.5, 0.5);
        return level;
    }

    function isPlaying() {
        return performance.now() < playingUntil;
    }

    function notify(text) {
        if (!text || typeof Notification === 'undefined' || Notification.permission !== 'granted') return;
        try { new Notification('PoWatch', { body: String(text) }); } catch { /* ignore */ }
    }

    async function allowNotifications() {
        if (typeof Notification === 'undefined') return 'unsupported';
        if (Notification.permission === 'granted' || Notification.permission === 'denied') return Notification.permission;
        try { return await Notification.requestPermission(); } catch { return 'denied'; }
    }

    window.powatchCues = { play, cycle, level: () => level, isPlaying, notify, allowNotifications };
})();
