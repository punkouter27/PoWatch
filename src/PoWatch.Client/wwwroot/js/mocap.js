// The Journal's side of full-body capture (MocapPanel.razor): lists the takes this browser kept
// (mocap-store.js), plays the chosen stretch as a turning stick figure, and exports it as BVH, as a GLB
// mannequin, or onto a character .glb the user picks (mocap-solve.js, mocap-glb.js). All on the device.
(function () {
  'use strict';

  const FPS = 30;
  const previews = new WeakMap();

  /** The takes between from and to (ms), as JSON [from, to, from, to, …]. */
  async function takes(from, to) {
    return JSON.stringify((await window.powatchMocapStore.takes(Number(from), Number(to))).flatMap((t) => [t.from, t.to]));
  }

  async function animation(from, to) {
    const { times, data } = await window.powatchMocapStore.read(Number(from), Number(to));
    return window.powatchMocapSolve.solve(times, data, FPS);
  }

  function color(el, variable, fallback) {
    return getComputedStyle(el).getPropertyValue(variable).trim() || fallback;
  }

  /** Draws frame f of `anim` on `canvas`, seen from a little to the side and above, turning slowly. */
  function drawFrame(canvas, anim, f, turn) {
    const dpr = Math.min(devicePixelRatio || 1, 2);
    const w = Math.max(1, Math.round(canvas.clientWidth * dpr)), h = Math.max(1, Math.round(canvas.clientHeight * dpr));
    if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
    const ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, w, h);
    const { joints, tips } = window.powatchMocapSolve.pose(anim, f);
    const tall = anim.rest.HeadEnd[1] * 1.25;
    const unit = (h * 0.85) / tall;
    const cos = Math.cos(turn), sin = Math.sin(turn);
    // The figure stays centred: the root's travel shows as the floor moving under it.
    const cx = anim.root[f * 3], cz = anim.root[(f * 3) + 2];
    const place = ([x, y, z]) => {
      const rx = x - cx, rz = z - cz;
      const sx = (rx * cos) + (rz * sin), depth = (-rx * sin) + (rz * cos);
      return [(w / 2) + (sx * unit), (h * 0.93) - ((y - (depth * 0.15)) * unit)];
    };
    ctx.strokeStyle = color(canvas, '--term-line', '#262d38');
    ctx.lineWidth = dpr;
    ctx.beginPath();
    for (let g = -2; g <= 2; g++) {
      const a = place([cx + g * 0.5, 0, cz - 1]), b = place([cx + g * 0.5, 0, cz + 1]);
      ctx.moveTo(a[0], a[1]); ctx.lineTo(b[0], b[1]);
    }
    ctx.stroke();
    ctx.strokeStyle = color(canvas, '--term-green', '#4ade80');
    ctx.lineWidth = 3 * dpr;
    ctx.lineCap = 'round';
    ctx.beginPath();
    anim.names.forEach((_, b) => {
      const to = tips[b] ?? joints[anim.names.indexOf(anim.tips[b])];
      if (!to) return;
      const a = place(joints[b]), c = place(to);
      ctx.moveTo(a[0], a[1]); ctx.lineTo(c[0], c[1]);
    });
    ctx.stroke();
  }

  /** Plays from..to on `canvas` in a loop; resolves with the frame count, 0 when there is nothing to play. */
  async function preview(canvas, from, to) {
    stopPreview(canvas);
    if (!canvas) return 0;
    let anim;
    try {
      anim = await animation(from, to);
    } catch {
      return 0;
    }
    const state = { raf: 0 };
    previews.set(canvas, state);
    const started = performance.now();
    const step = (now) => {
      if (!canvas.isConnected || previews.get(canvas) !== state) return;
      const f = Math.floor(((now - started) / 1000) * anim.fps) % anim.count;
      drawFrame(canvas, anim, f, 0.5 + ((now - started) / 9000));
      state.raf = requestAnimationFrame(step);
    };
    state.raf = requestAnimationFrame(step);
    return anim.count;
  }

  function stopPreview(canvas) {
    const state = canvas && previews.get(canvas);
    if (state) cancelAnimationFrame(state.raf);
    if (canvas) previews.delete(canvas);
  }

  function download(bytes, name, type) {
    const url = URL.createObjectURL(new Blob([bytes], { type }));
    const link = document.createElement('a');
    link.href = url;
    link.download = name;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 60000);
  }

  function pickGlbFile() {
    return new Promise((resolve) => {
      const el = document.createElement('input');
      el.type = 'file';
      el.accept = '.glb,model/gltf-binary';
      el.onchange = () => resolve(el.files?.[0] ?? null);
      el.oncancel = () => resolve(null);
      el.click();
    });
  }

  /**
   * Exports from..to as `format` ('bvh', 'glb', or 'character' with the .glb chosen in `input`) under
   * `name` (no extension). Resolves with a line for the page: what was saved, or why not.
   */
  async function exportTake(format, from, to, name, input) {
    try {
      const anim = await animation(from, to);
      const seconds = (anim.count / anim.fps).toFixed(1);
      if (format === 'bvh') {
        download(window.powatchMocapSolve.toBvh(anim), `${name}.bvh`, 'text/plain');
        return `Saved ${name}.bvh · ${anim.count} frames, ${seconds} s at ${anim.fps} fps.`;
      }
      if (format === 'glb') {
        download(window.powatchMocapGlb.mannequin(anim), `${name}.glb`, 'model/gltf-binary');
        return `Saved ${name}.glb · a mannequin with ${anim.count} frames, ${seconds} s.`;
      }
      const file = input?.files?.[0] ?? await pickGlbFile();
      if (!file) return 'Choose a character .glb first.';
      const bytes = await file.arrayBuffer();
      if (input) input.value = '';
      const result = window.powatchMocapGlb.retarget(anim, bytes);
      const base = file.name.replace(/\.glb$/i, '');
      download(result.bytes, `${base}-${name}.glb`, 'model/gltf-binary');
      const missing = result.missing.length ? ` Not found, left in rest pose: ${result.missing.join(', ')}.` : '';
      return `Saved ${base}-${name}.glb · ${result.mapped.length} bones animated, ${seconds} s.${missing}`;
    } catch (err) {
      return `Could not export: ${err?.message ?? err}`;
    }
  }

  /** Forgets every captured frame on this device. */
  function clear() {
    return window.powatchMocapStore.clear();
  }

  window.powatchMocap = { takes, preview, stopPreview, exportTake, clear };
})();
