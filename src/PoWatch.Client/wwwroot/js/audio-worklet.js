// Low-latency real-time AudioWorklet DSP synthesizer for PoWatch:
// 1. Modal resonant chimes (UI, entry, alerts) with exponential attack/decay and excitation noise.
// 2. Bioacoustic formant/syrinx/brass animal vocalizations (cat, dog, bird, horse, cow, sheep,
//    elephant, bear, zebra, giraffe) with continuous pitch contour, dual 2-pole resonant formant
//    filters, FM vibrato/tremolo flutter, aspirated breath noise, and soft-clip protection.
class PoWatchModalSynth extends AudioWorkletProcessor {
    constructor(options) {
        super();
        this.note = options.processorOptions;
        this.randomState = (this.note.seed >>> 0) || 0x6d2b79f5;
        this.stopped = false;
        this.phase = 0;
        this.modPhase = 0;
        this.vibPhase = 0;
        // Two-pole state-variable bandpass resonators for vocal-tract formants F1 and F2.
        this.f1Low = 0;
        this.f1Band = 0;
        this.f2Low = 0;
        this.f2Band = 0;
        this.port.onmessage = event => {
            if (event.data?.type === 'stop') this.stopped = true;
        };
    }

    random() {
        let value = this.randomState;
        value ^= value << 13;
        value ^= value >>> 17;
        value ^= value << 5;
        this.randomState = value >>> 0;
        return this.randomState / 0x100000000 * 2 - 1;
    }

    processAnimal(output, note) {
        const sr = sampleRate;
        const srInv = 1 / sr;
        const duration = Math.max(0.02, note.duration);
        const attack = Math.max(0.002, note.attack || 0.014);
        const release = Math.max(0.015, note.release || 0.04);
        const pitchScale = Math.max(0.5, Math.min(2.0, note.pitchScale || 1));
        const fStart = Math.max(30, (note.f0Start || note.frequency || 220) * pitchScale);
        const fPeak = Math.max(30, (note.f0Peak || fStart) * pitchScale);
        const fEnd = Math.max(30, (note.f0End || fStart) * pitchScale);
        const peakAt = Math.max(0.05, Math.min(0.95, note.peakAt || 0.35));
        const vibHz = note.vibratoHz || 0;
        const vibDepth = note.vibratoDepth || 0;
        const tremHz = note.tremoloHz || 0;
        const tremDepth = note.tremoloDepth || 0;
        const breathAmt = note.breath || 0;
        const sourceType = note.source || 'glottal';
        const f1 = note.f1 || [600, 500, 4.5, 0.75];
        const f2 = note.f2 || [1600, 1400, 5.5, 0.45];
        const twoPi = 2 * Math.PI;

        for (let i = 0; i < output.length; i++) {
            const elapsed = currentTime + i * srInv - note.startAt;
            if (elapsed < 0 || elapsed >= duration) {
                output[i] = 0;
                continue;
            }

            const u = elapsed / duration;
            // Smooth piecewise pitch arc: start -> peak -> end.
            let freq;
            if (u < peakAt) {
                const t = u / peakAt;
                const s = t * t * (3 - 2 * t);
                freq = fStart + (fPeak - fStart) * s;
            } else {
                const t = (u - peakAt) / (1 - peakAt);
                const s = t * t * (3 - 2 * t);
                freq = fPeak + (fEnd - fPeak) * s;
            }

            if (vibHz > 0 && vibDepth > 0) {
                this.vibPhase += vibHz * srInv * twoPi;
                freq *= 1 + Math.sin(this.vibPhase) * vibDepth;
            }

            this.phase += freq * srInv * twoPi;
            if (this.phase > twoPi) this.phase -= twoPi;

            // Source excitation: glottal pulse train, avian FM syrinx, or brassy nonlinear wave.
            let exc;
            if (sourceType === 'syrinx') {
                const fmRatio = note.fmRatio || 2.0;
                const fmIndex = (note.fmIndex || 1.4) * (1 - u * 0.45);
                this.modPhase += freq * fmRatio * srInv * twoPi;
                if (this.modPhase > twoPi) this.modPhase -= twoPi;
                exc = Math.sin(this.phase + fmIndex * Math.sin(this.modPhase)) * 0.72
                    + Math.sin(this.phase * 2) * 0.22;
            } else if (sourceType === 'brass') {
                const saw = (this.phase / Math.PI) - 1;
                const raw = saw * 0.65 + Math.sin(this.phase * 2) * 0.35;
                exc = Math.tanh(raw * (note.drive || 2.6));
            } else {
                // Rich harmonic glottal waveform for mammalian vocal tracts.
                exc = Math.sin(this.phase) * 0.56
                    + Math.sin(this.phase * 2) * 0.32
                    + Math.sin(this.phase * 3) * 0.19
                    + Math.sin(this.phase * 4) * 0.11
                    + Math.sin(this.phase * 5) * 0.06;
            }

            if (breathAmt > 0) {
                exc += this.random() * breathAmt * (0.4 + 0.6 * (1 - u));
            }

            // Dual Chamberlin state-variable bandpass formant resonators (clamped below Nyquist).
            const f1Hz = Math.min(sr * 0.42, Math.max(80, f1[0] + (f1[1] - f1[0]) * u));
            const f2Hz = Math.min(sr * 0.44, Math.max(120, f2[0] + (f2[1] - f2[0]) * u));
            const g1 = Math.min(0.85, 2 * Math.sin(Math.PI * f1Hz * srInv));
            const q1 = 1 / Math.max(1.2, f1[2]);
            const hp1 = exc - this.f1Low - q1 * this.f1Band;
            this.f1Band += g1 * hp1;
            this.f1Low += g1 * this.f1Band;

            const g2 = Math.min(0.85, 2 * Math.sin(Math.PI * f2Hz * srInv));
            const q2 = 1 / Math.max(1.2, f2[2]);
            const hp2 = exc - this.f2Low - q2 * this.f2Band;
            this.f2Band += g2 * hp2;
            this.f2Low += g2 * this.f2Band;

            let sample = this.f1Band * f1[3] + this.f2Band * f2[3] + exc * (sourceType === 'syrinx' ? 0.45 : 0.12);

            if (tremHz > 0 && tremDepth > 0) {
                sample *= 1 - tremDepth * 0.5 * (1 - Math.sin(elapsed * tremHz * twoPi));
            }

            const attackEnv = 1 - Math.exp(-elapsed / attack);
            const releaseEnv = Math.min(1, (duration - elapsed) / release);
            const decayEnv = note.decay ? Math.exp(-elapsed / Math.max(0.05, note.decay)) : 1;
            output[i] = Math.tanh(sample * note.amplitude * attackEnv * releaseEnv * decayEnv * 0.72);
        }

        return currentTime + output.length * srInv < note.startAt + duration;
    }

    process(_inputs, outputs) {
        const output = outputs[0][0];
        const note = this.note;
        if (this.stopped) {
            output.fill(0);
            return false;
        }
        if (note.synth === 'animal') {
            return this.processAnimal(output, note);
        }

        const sampleRateInverse = 1 / sampleRate;
        const attack = Math.max(0.001, note.attack || 0.004);
        const duration = Math.max(0.01, note.duration);
        const pitchScale = Math.max(0.6, Math.min(1.6, note.pitchScale || 1));
        const baseFreq = Math.max(20, note.frequency * pitchScale);
        const endFreq = note.frequencyEnd ? Math.max(20, note.frequencyEnd * pitchScale) : 0;

        for (let i = 0; i < output.length; i++) {
            const elapsed = currentTime + i * sampleRateInverse - note.startAt;
            if (elapsed < 0 || elapsed >= duration) {
                output[i] = 0;
                continue;
            }

            const attackEnvelope = 1 - Math.exp(-elapsed / attack);
            const releaseEnvelope = Math.min(1, (duration - elapsed) / 0.018);
            let resonant = 0;
            let modeWeight = 0;
            const sweep = endFreq ? Math.log(endFreq / baseFreq) / duration : 0;
            const phaseTime = sweep ? Math.expm1(sweep * elapsed) / sweep : elapsed;
            for (const [ratio, amplitude, decayMultiplier] of note.modes) {
                const decay = Math.max(0.02, note.decay * decayMultiplier);
                resonant += Math.sin(phaseTime * baseFreq * ratio * 2 * Math.PI) * amplitude * Math.exp(-elapsed / decay);
                modeWeight += amplitude;
            }

            const noise = elapsed < 0.05
                ? this.random() * note.noise * Math.exp(-elapsed * 95)
                : 0;
            output[i] = Math.tanh(note.amplitude * attackEnvelope * releaseEnvelope
                * (resonant / Math.max(1, modeWeight) * 0.42 + noise * 0.12));
        }
        return currentTime + output.length * sampleRateInverse < note.startAt + duration;
    }
}

registerProcessor('powatch-modal-synth', PoWatchModalSynth);
