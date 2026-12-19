// pulse-hud.js
// 60 fps canvas oscilloscope, FFT frequency spectrum, baseline sparkline, multi-modal behavioral
// strip, and on-device composited HUD clip recording + CSV/JSON telemetry export.
// Strictly on-device: raw video frames and waveforms never leave this browser.
(() => {
  'use strict';

  let _state = null;
  let _rafId = null;
  let _active = false;
  let _recorder = null;
  let _recChunks = [];
  let _recCanvas = null;
  let _recRaf = null;
  let _recVideo = null;
  let _recStartedAt = 0;

  function resizeHiDpi(canvas) {
    const dpr = Math.min(2, window.devicePixelRatio || 1);
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(10, Math.round(rect.width));
    const h = Math.max(10, Math.round(rect.height));
    const tw = Math.round(w * dpr);
    const th = Math.round(h * dpr);
    if (canvas.width !== tw || canvas.height !== th) {
      canvas.width = tw;
      canvas.height = th;
    }
    const ctx = canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    return { ctx, w, h };
  }

  function drawBaseline(canvas, s) {
    if (!canvas) return;
    const { ctx, w, h } = resizeHiDpi(canvas);
    ctx.clearRect(0, 0, w, h);
    const hist = s?.bpmHistory ?? [];
    if (hist.length < 2) {
      ctx.strokeStyle = 'rgba(148, 163, 184, 0.25)';
      ctx.setLineDash([3, 3]);
      ctx.beginPath();
      ctx.moveTo(2, h * 0.55);
      ctx.lineTo(w - 2, h * 0.55);
      ctx.stroke();
      ctx.setLineDash([]);
      return;
    }

    const base = s.baselineBpm ?? hist[0];
    let min = Math.min(base, ...hist) - 4;
    let max = Math.max(base, ...hist) + 4;
    if (max - min < 14) { const mid = (min + max) * 0.5; min = mid - 7; max = mid + 7; }

    const mapY = (v) => h - 4 - (((v - min) / (max - min)) * (h - 8));

    // Baseline dashed reference.
    const by = mapY(base);
    ctx.strokeStyle = 'rgba(148, 163, 184, 0.35)';
    ctx.lineWidth = 1;
    ctx.setLineDash([3, 3]);
    ctx.beginPath();
    ctx.moveTo(0, by);
    ctx.lineTo(w, by);
    ctx.stroke();
    ctx.setLineDash([]);

    // Live BPM curve (coral when above baseline +6, emerald otherwise).
    const rising = (s.deltaBpm ?? 0) >= 6;
    ctx.strokeStyle = rising ? '#fb7185' : '#4ade80';
    ctx.lineWidth = 2;
    ctx.lineJoin = 'round';
    ctx.beginPath();
    hist.forEach((v, i) => {
      const x = (i / (hist.length - 1)) * (w - 4) + 2;
      const y = mapY(v);
      if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
    });
    ctx.stroke();

    // Leading dot.
    const lx = w - 2;
    const ly = mapY(hist[hist.length - 1]);
    ctx.fillStyle = rising ? '#fb7185' : '#4ade80';
    ctx.beginPath();
    ctx.arc(lx, ly, 2.8, 0, Math.PI * 2);
    ctx.fill();
  }

  function drawWaveform(canvas, s, nowMs) {
    if (!canvas) return;
    const { ctx, w, h } = resizeHiDpi(canvas);
    ctx.clearRect(0, 0, w, h);

    // Subtle horizontal grid lines.
    ctx.strokeStyle = 'rgba(148, 163, 184, 0.14)';
    ctx.lineWidth = 1;
    for (const frac of [0.25, 0.5, 0.75]) {
      const y = Math.round(h * frac) + 0.5;
      ctx.beginPath();
      ctx.moveTo(0, y);
      ctx.lineTo(w, y);
      ctx.stroke();
    }

    const wave = s?.waveform ?? [];
    if (wave.length < 3) {
      // Gentle scanning baseline while acquiring signal.
      const scanX = ((nowMs * 0.08) % w);
      ctx.strokeStyle = 'rgba(94, 234, 212, 0.35)';
      ctx.lineWidth = 1.5;
      ctx.beginPath();
      ctx.moveTo(0, h * 0.5);
      ctx.lineTo(w, h * 0.5);
      ctx.stroke();
      ctx.fillStyle = '#5eead4';
      ctx.beginPath();
      ctx.arc(scanX, h * 0.5, 3, 0, Math.PI * 2);
      ctx.fill();
      return;
    }

    let maxAbs = 1.6;
    for (const v of wave) maxAbs = Math.max(maxAbs, Math.abs(v));
    const padY = 8;
    const usableH = h - (padY * 2);
    const mapX = (i) => (i / (wave.length - 1)) * (w - 8) + 2;
    const mapY = (v) => padY + ((0.5 - (v / (maxAbs * 2.1))) * usableH);

    // Subtle gradient fill under waveform.
    const grad = ctx.createLinearGradient(0, 0, 0, h);
    grad.addColorStop(0, 'rgba(74, 222, 160, 0.22)');
    grad.addColorStop(1, 'rgba(74, 222, 160, 0.0)');
    ctx.fillStyle = grad;
    ctx.beginPath();
    ctx.moveTo(mapX(0), h);
    for (let i = 0; i < wave.length; i++) ctx.lineTo(mapX(i), mapY(wave[i]));
    ctx.lineTo(mapX(wave.length - 1), h);
    ctx.closePath();
    ctx.fill();

    // Smooth PPG waveform stroke.
    ctx.strokeStyle = '#5eead4';
    ctx.lineWidth = 1.8;
    ctx.lineJoin = 'round';
    ctx.beginPath();
    for (let i = 0; i < wave.length; i++) {
      const x = mapX(i), y = mapY(wave[i]);
      if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
    }
    ctx.stroke();

    // Systolic peak dots.
    const peaks = s.peakIndices ?? [];
    ctx.fillStyle = '#a7f3d0';
    for (const idx of peaks) {
      if (idx < 0 || idx >= wave.length) continue;
      ctx.beginPath();
      ctx.arc(mapX(idx), mapY(wave[idx]), 2.4, 0, Math.PI * 2);
      ctx.fill();
    }

    // Live leading cursor dot with pulse halo.
    const lx = mapX(wave.length - 1);
    const ly = mapY(wave[wave.length - 1]);
    ctx.fillStyle = 'rgba(94, 234, 212, 0.28)';
    ctx.beginPath();
    ctx.arc(lx, ly, 6, 0, Math.PI * 2);
    ctx.fill();
    ctx.fillStyle = '#5eead4';
    ctx.beginPath();
    ctx.arc(lx, ly, 3, 0, Math.PI * 2);
    ctx.fill();
  }

  function drawSpectrum(canvas, s) {
    if (!canvas) return;
    const { ctx, w, h } = resizeHiDpi(canvas);
    ctx.clearRect(0, 0, w, h);

    const spec = s?.spectrum ?? [];
    const noise = s?.noiseCurve ?? [];
    const minHz = s?.spectrumMinHz ?? 0.75;
    const maxHz = s?.spectrumMaxHz ?? 3.5;
    const peakHz = s?.peakHz ?? 0;
    const locked = s?.lockState === 'Locked';
    const axisH = 16;
    const plotH = Math.max(16, h - axisH - 4);
    const n = spec.length || 56;
    const stepW = w / n;
    const barW = Math.max(1.5, stepW - 1.5);

    // Axis baseline.
    ctx.strokeStyle = 'rgba(148, 163, 184, 0.2)';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(0, plotH + 0.5);
    ctx.lineTo(w, plotH + 0.5);
    ctx.stroke();

    // Frequency bars.
    for (let i = 0; i < n; i++) {
      const hz = minHz + (i * (maxHz - minHz) / Math.max(1, n - 1));
      const val = Math.max(0.03, Math.min(1, spec[i] ?? 0));
      const bh = val * (plotH - 4);
      const nearPeak = peakHz > 0 && Math.abs(hz - peakHz) <= 0.14;
      ctx.fillStyle = nearPeak
        ? (locked ? '#4ade80' : '#5eead4')
        : 'rgba(148, 163, 184, 0.28)';
      ctx.fillRect((i * stepW) + 0.5, plotH - bh, barW, bh);
    }

    // Dashed noise-floor curve overlay.
    if (noise.length === n) {
      ctx.strokeStyle = 'rgba(148, 163, 184, 0.55)';
      ctx.lineWidth = 1.2;
      ctx.setLineDash([3, 3]);
      ctx.beginPath();
      for (let i = 0; i < n; i++) {
        const x = (i + 0.5) * stepW;
        const y = plotH - (Math.max(0.02, Math.min(1, noise[i])) * (plotH - 4));
        if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
      }
      ctx.stroke();
      ctx.setLineDash([]);
    }

    // 1 Hz, 2 Hz, 3 Hz labels.
    ctx.fillStyle = 'rgba(148, 163, 184, 0.78)';
    ctx.font = '600 10px ui-monospace, "Cascadia Mono", Consolas, monospace';
    ctx.textAlign = 'center';
    for (const mark of [1, 2, 3]) {
      const frac = (mark - minHz) / (maxHz - minHz);
      if (frac < 0 || frac > 1) continue;
      const x = frac * w;
      ctx.fillText(`${mark} Hz`, x, h - 3);
    }
    ctx.textAlign = 'left';
  }

  function drawBehavioralStrip(canvas, s) {
    if (!canvas) return;
    const { ctx, w, h } = resizeHiDpi(canvas);
    ctx.clearRect(0, 0, w, h);

    const pts = s?.behavior ?? [];
    // Lane dividers: BPM delta (top 54%), Blink & Expression markers (bottom 46%).
    const splitY = Math.round(h * 0.56) + 0.5;
    ctx.strokeStyle = 'rgba(148, 163, 184, 0.16)';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(0, splitY);
    ctx.lineTo(w, splitY);
    ctx.stroke();

    if (pts.length < 2) {
      ctx.fillStyle = 'rgba(148, 163, 184, 0.65)';
      ctx.font = '500 11px ui-monospace, "Cascadia Mono", Consolas, monospace';
      ctx.fillText('Collecting aligned optical pulse, blink, expression & posture cues…', 6, h * 0.5 + 3);
      return;
    }

    const mapX = (i) => (i / (pts.length - 1)) * (w - 8) + 4;
    const bpms = pts.map((p) => p.bpm).filter((v) => v != null);
    let minB = bpms.length ? Math.min(...bpms) - 4 : 55;
    let maxB = bpms.length ? Math.max(...bpms) + 4 : 110;
    if (maxB - minB < 14) { const m = (minB + maxB) * 0.5; minB = m - 7; maxB = m + 7; }

    // Top lane: BPM curve.
    ctx.strokeStyle = '#5eead4';
    ctx.lineWidth = 1.8;
    ctx.beginPath();
    let started = false;
    pts.forEach((p, i) => {
      if (p.bpm == null) return;
      const x = mapX(i);
      const y = (splitY - 6) - (((p.bpm - minB) / (maxB - minB)) * (splitY - 12));
      if (!started) { ctx.moveTo(x, y); started = true; } else ctx.lineTo(x, y);
    });
    ctx.stroke();

    // Bottom lane: aligned event ticks (coral = blink halt/spike, amber = quirk/brow, indigo = posture cue, sky = talking).
    const laneTop = splitY + 5;
    const laneH = Math.max(8, h - laneTop - 4);
    const barW = Math.max(2, (w / pts.length) * 0.72);
    pts.forEach((p, i) => {
      const x = mapX(i) - (barW * 0.5);
      if (p.blinksHalted) {
        ctx.fillStyle = 'rgba(251, 113, 133, 0.85)';
        ctx.fillRect(x, laneTop, barW, laneH * 0.38);
      }
      if (p.activeQuirk || (p.concentrationScore != null && p.concentrationScore >= 65)) {
        ctx.fillStyle = 'rgba(240, 184, 79, 0.85)';
        ctx.fillRect(x, laneTop + (laneH * 0.34), barW, laneH * 0.32);
      }
      if (p.bodyCueSummary) {
        ctx.fillStyle = 'rgba(139, 133, 255, 0.85)';
        ctx.fillRect(x, laneTop + (laneH * 0.68), barW, laneH * 0.32);
      }
      if (p.isTalking) {
        ctx.fillStyle = 'rgba(121, 168, 255, 0.9)';
        ctx.beginPath();
        ctx.arc(x + (barW * 0.5), 5, 2, 0, Math.PI * 2);
        ctx.fill();
      }
    });
  }

  function renderFrame(nowMs) {
    if (!_active) { _rafId = null; return; }
    const s = _state;
    drawBaseline(document.getElementById('pulse-baseline-canvas'), s);
    drawWaveform(document.getElementById('pulse-wave-canvas'), s, nowMs);
    drawSpectrum(document.getElementById('pulse-fft-canvas'), s);
    drawBehavioralStrip(document.getElementById('pulse-behavior-canvas'), s);
    _rafId = requestAnimationFrame(renderFrame);
  }

  function start() {
    if (_active) return;
    _active = true;
    if (_rafId == null) _rafId = requestAnimationFrame(renderFrame);
  }

  function stop() {
    _active = false;
    if (_rafId != null) { cancelAnimationFrame(_rafId); _rafId = null; }
    stopRecording();
  }

  function update(jsonPayload) {
    try {
      _state = typeof jsonPayload === 'string' ? JSON.parse(jsonPayload) : jsonPayload;
    } catch {
      return;
    }
    if (!_active) start();
  }

  /** Composites live video + ROI overlay + right-hand Optical Pulse HUD onto a 1280×720 canvas for WebM export. */
  function renderCompositeFrame() {
    if (!_recorder || _recorder.state !== 'recording' || !_recCanvas) return;
    const ctx = _recCanvas.getContext('2d');
    const W = _recCanvas.width, H = _recCanvas.height;
    const leftW = Math.round(W * 0.62);
    const rightX = leftW + 12;
    const rightW = W - rightX - 12;

    ctx.fillStyle = '#090b10';
    ctx.fillRect(0, 0, W, H);

    // Top bar on video side.
    const elapsed = ((performance.now() - _recStartedAt) / 1000).toFixed(2);
    ctx.fillStyle = '#ef4444';
    ctx.beginPath(); ctx.arc(22, 22, 4, 0, Math.PI * 2); ctx.fill();
    ctx.fillStyle = '#e2e8f0';
    ctx.font = '600 12px ui-monospace, Consolas, monospace';
    ctx.fillText('SOURCE · LIVE CAM · POWATCH', 34, 26);
    ctx.textAlign = 'right';
    ctx.fillStyle = '#94a3b8';
    ctx.fillText(`${elapsed}s`, leftW - 12, 26);
    ctx.textAlign = 'left';

    // Video + ROI canvas cropped cleanly into left stage.
    const stageY = 40, stageH = H - 68;
    if (_recVideo && _recVideo.readyState >= 2) {
      ctx.save();
      ctx.beginPath();
      ctx.rect(12, stageY, leftW - 24, stageH);
      ctx.clip();
      const vw = _recVideo.videoWidth || 16, vh = _recVideo.videoHeight || 9;
      const scale = Math.max((leftW - 24) / vw, stageH / vh);
      const dw = vw * scale, dh = vh * scale;
      const dx = 12 + (((leftW - 24) - dw) * 0.5);
      const dy = stageY + ((stageH - dh) * 0.5);
      ctx.drawImage(_recVideo, dx, dy, dw, dh);
      const faceCanvas = document.querySelector('canvas.live-face-mesh');
      if (faceCanvas && faceCanvas.width > 0 && faceCanvas.height > 0) {
        ctx.drawImage(faceCanvas, 12, stageY, leftW - 24, stageH);
      }
      ctx.restore();
    }

    // Right column: Optical Pulse telemetry cards.
    const s = _state;
    ctx.fillStyle = '#f8fafc';
    ctx.font = '600 22px "Space Grotesk", Inter, sans-serif';
    ctx.fillText('Optical pulse', rightX, 30);
    ctx.strokeStyle = '#34d399';
    ctx.strokeRect(W - 122, 12, 110, 22);
    ctx.fillStyle = '#34d399';
    ctx.font = '600 11px ui-monospace, Consolas, monospace';
    ctx.fillText('NO SENSORS', W - 112, 27);

    // Card 1: Hero BPM.
    const drawCard = (y, ch) => {
      ctx.fillStyle = '#11151d';
      ctx.fillRect(rightX, y, rightW, ch);
      ctx.strokeStyle = '#242b3a';
      ctx.strokeRect(rightX, y, rightW, ch);
    };
    drawCard(44, 152);
    ctx.fillStyle = '#fb7185';
    ctx.font = '600 11px ui-monospace, Consolas, monospace';
    ctx.fillText('| HEART RATE', rightX + 14, 66);
    ctx.fillStyle = '#f8fafc';
    ctx.font = '700 62px "Space Grotesk", Inter, sans-serif';
    ctx.fillText(s?.bpm != null ? `${Math.round(s.bpm)}` : '—', rightX + 14, 134);
    ctx.fillStyle = '#94a3b8';
    ctx.font = '600 14px ui-monospace, Consolas, monospace';
    ctx.fillText('BPM', rightX + 140, 134);
    const deltaText = s?.deltaBpm != null
      ? `BASELINE ${Math.round(s.baselineBpm)} · Δ ${s.deltaBpm >= 0 ? '+' : ''}${Math.round(s.deltaBpm)} BPM`
      : 'ACQUIRING BASELINE…';
    ctx.fillStyle = '#fb7185';
    ctx.font = '600 11px ui-monospace, Consolas, monospace';
    ctx.fillText(deltaText, rightX + 14, 174);
    const baseCanvas = document.getElementById('pulse-baseline-canvas');
    if (baseCanvas && baseCanvas.width > 0) ctx.drawImage(baseCanvas, rightX + rightW - 140, 74, 126, 76);

    // Card 2: Skin Reflectance waveform.
    drawCard(208, 148);
    ctx.fillStyle = '#5eead4';
    ctx.font = '600 11px ui-monospace, Consolas, monospace';
    ctx.fillText('| 01 / SKIN REFLECTANCE (GREEN CH)', rightX + 14, 230);
    const waveCanvas = document.getElementById('pulse-wave-canvas');
    if (waveCanvas && waveCanvas.width > 0) ctx.drawImage(waveCanvas, rightX + 12, 240, rightW - 24, 106);

    // Card 3: Frequency Spectrum (FFT).
    drawCard(368, 166);
    ctx.fillStyle = '#5eead4';
    ctx.fillText('| 02 / FREQUENCY SPECTRUM (FFT)', rightX + 14, 390);
    ctx.fillStyle = '#e2e8f0';
    ctx.font = '600 13px ui-monospace, Consolas, monospace';
    ctx.fillText(`${(s?.peakHz ?? 0).toFixed(2)} Hz · ${s?.bpm != null ? `${Math.round(s.bpm)} BPM` : '—'}`, rightX + 14, 412);
    const fftCanvas = document.getElementById('pulse-fft-canvas');
    if (fftCanvas && fftCanvas.width > 0) ctx.drawImage(fftCanvas, rightX + 12, 422, rightW - 24, 102);

    // Card 4: Confidence + Respiration + HRV.
    drawCard(546, 120);
    ctx.fillStyle = '#5eead4';
    ctx.font = '600 11px ui-monospace, Consolas, monospace';
    ctx.fillText('| 03 / CONFIDENCE · RESP · HRV', rightX + 14, 568);
    ctx.fillStyle = '#f8fafc';
    ctx.font = '600 13px ui-monospace, Consolas, monospace';
    const respTxt = s?.respirationBpm != null ? `${s.respirationBpm.toFixed(1)}/m` : '—';
    const hrvTxt = s?.hrvRmssdMs != null ? `${s.hrvRmssdMs.toFixed(0)} ms` : '—';
    ctx.fillText(`SNR ${(s?.snrDb ?? 0).toFixed(1)} dB · ${(s?.lockState ?? 'SEARCHING').toUpperCase()}`, rightX + 14, 592);
    ctx.fillStyle = '#94a3b8';
    ctx.fillText(`RESP ${respTxt}  ·  HRV RMSSD ${hrvTxt}  ·  ${(s?.algorithm ?? 'POS')}`, rightX + 14, 616);

    // Segmented SNR bar.
    const segs = 22;
    const lit = Math.max(0, Math.min(segs, Math.round(((s?.snrDb ?? 0) / 14) * segs)));
    const sw = (rightW - 28 - ((segs - 1) * 3)) / segs;
    for (let i = 0; i < segs; i++) {
      ctx.fillStyle = i < lit ? '#34d399' : '#1f2937';
      ctx.fillRect(rightX + 14 + (i * (sw + 3)), 634, sw, 14);
    }

    // Footer guardrail.
    ctx.fillStyle = '#64748b';
    ctx.font = '500 10px ui-monospace, Consolas, monospace';
    ctx.fillText('ON DEVICE · Experimental optical reflectance — not medical or lie-detection advice', 12, H - 10);
    ctx.textAlign = 'right';
    ctx.fillText(`${Math.round(s?.sampleHz ?? 0)} FPS`, W - 12, H - 10);
    ctx.textAlign = 'left';

    _recRaf = requestAnimationFrame(renderCompositeFrame);
  }

  function startRecording(videoEl) {
    if (_recorder && _recorder.state === 'recording') return true;
    if (typeof MediaRecorder === 'undefined') return false;
    _recVideo = videoEl || document.querySelector('video.live-video') || document.querySelector('video');
    _recCanvas = document.createElement('canvas');
    _recCanvas.width = 1280;
    _recCanvas.height = 720;
    const stream = _recCanvas.captureStream(30);
    const mime = MediaRecorder.isTypeSupported('video/webm;codecs=vp9')
      ? 'video/webm;codecs=vp9'
      : (MediaRecorder.isTypeSupported('video/webm') ? 'video/webm' : '');
    _recChunks = [];
    _recorder = mime ? new MediaRecorder(stream, { mimeType: mime, videoBitsPerSecond: 3_500_000 }) : new MediaRecorder(stream);
    _recorder.ondataavailable = (e) => { if (e.data && e.data.size > 0) _recChunks.push(e.data); };
    _recorder.onstop = () => {
      if (_recChunks.length === 0) return;
      const blob = new Blob(_recChunks, { type: mime || 'video/webm' });
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = `powatch-optical-pulse-${new Date().toISOString().replace(/[:.]/g, '-')}.webm`;
      a.click();
      setTimeout(() => URL.revokeObjectURL(url), 4000);
      _recChunks = [];
    };
    _recStartedAt = performance.now();
    _recorder.start(250);
    _recRaf = requestAnimationFrame(renderCompositeFrame);
    return true;
  }

  function stopRecording() {
    if (_recRaf != null) { cancelAnimationFrame(_recRaf); _recRaf = null; }
    if (_recorder && _recorder.state !== 'inactive') {
      try { _recorder.stop(); } catch { /* ignore */ }
    }
    _recorder = null;
    _recCanvas = null;
    _recVideo = null;
    return true;
  }

  function downloadText(filename, mimeType, content) {
    const blob = new Blob([content], { type: mimeType });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 3000);
  }

  window.powatchPulseHud = {
    start, stop, update, startRecording, stopRecording, downloadText,
  };
})();
