// Live's panels never scroll: every panel shows what fits its cell, whole. The CSS tiers in
// terminal-dash.css trim by cell size, and this pass measures each panel in a batched read phase
// followed by a single stylesheet write per animation frame (zero interleaved read/write layout
// thrashing). When content or grid size settles, no timer polls.
(function () {
  'use strict';

  // Per panel, the pieces to hide, least important first. The headline numbers are never on the list.
  const DROP = {
    metrics: [
      '[data-test="metric-patterns"]', '[data-test="rhythm-meter"]', '[data-test="metric-day-shape"]',
      '.metric-card .trend', '.metric-gauge', '[data-test="metric-talk-gauge"]', '.metric-card .term-stat-hint',
      '.desk-habits small', '.session-timeline .tl-axis', '[data-test="desk-talking"]', '.session-timeline',
    ],
    inframe: [
      '[data-test="object-changes"]', '.live-class-sparks', '.census-groups', '[data-test="posture-split"]',
      '[data-test="upright-spark"]', '[data-test="body-posture-score"]', '[data-test="live-posture"]',
      '[data-test="sit-progress"]', '.inframe-people-spark', '[data-test="visits-by-hour"]',
      '[data-test="comings-timeline"]', '[data-test="inframe-dwell"]', '.live-who li:nth-child(n+3)',
    ],
    faces: [
      '.term-panel-body > .term-stat-hint', '[data-test="body-language-card"]', '.face-history', '.face-breakdown',
      '[data-test="faces-loading"]', '.face-metrics-strip', '[data-test="face-smile-mood-chart"]',
      '[data-test="face-mood-mix"]', '.metric-card .term-spark-wrap', '.metric-card .term-spark',
      '[data-test="faces-list"]', '[data-test="faces-list-empty"]', '.metric-cards > .metric-card:nth-child(n+7)',
      '.metric-card .term-stat-hint', '.metric-cards > .metric-card:nth-child(n+4)',
    ],
    space: [
      '[data-test="space-edges"]', '[data-test="space-picked"]', '[data-test="stats-space"] .fact:nth-child(n+3)',
      '[data-test="space-traffic"]', '.heat-edge', '[data-test="space-legend"]', '[data-test="stats-space"]',
      '[data-test="space-empty"]',
    ],
    narration: [
      '[data-test="narration-facts"]', '.minimap', '.narration-controls', '.live-lines-head', '.narration-summary',
    ],
    environment: [
      '[data-test="weirdest-caption"]', '[data-test="env-facts"] .fact:nth-child(-n+2)', '[data-test="env-words"]',
      '[data-test="env-facts"]', '.env-light-spark', '.mic-level', '.term-stat-hint',
    ],
    regulars: [
      '.regular-history', '[data-test="regulars-facts"]', '.regulars-list .rz-datalist-data > li:nth-child(n+4)',
      '.regulars-list .rz-datalist-data > li:nth-child(n+2)',
    ],
    activity: [
      '[data-test="body-balance"]', '[data-test="body-activity-bar"]', '[data-test="body-energy"]',
      '[data-test="body-partial-hint"]', '.pose-3d-canvas', '[data-test="body-activity"]',
      '.panel-subhead', '[data-test="activity-facts"] .fact:nth-child(n+2)', '.metric-card .trend',
      '[data-test="activity-facts"]', '.metric-card .term-stat-hint',
    ],
  };

  // A feed that takes whatever height is left (the newest lines first) rather than being dropped.
  const ELASTIC = { narration: '.live-lines .moment-list' };
  const ELASTIC_MIN = 56;
  const MAX_CONVERGE_FRAMES = 18;

  let _grid = null;
  let _style = null;
  let _raf = 0;
  let _resize = null;
  let _mutation = null;
  let _budget = 0;
  let _allowRelax = false;
  const _level = new Map();   // panel id -> how many of its pieces are hidden
  const _room = new Map();    // panel id -> max height (px) of its elastic feed
  const _probing = new Map(); // panel id -> previous level while probing if space opened up
  const _locked = new Set();  // panel ids that already failed relaxation at current size
  const _salience = new Map(); // Item 6: panel id -> salience-ordered drop selectors
  const _salienceLock = new Map(); // panel id -> lock expiry ms (5 s hysteresis)
  const SALIENCE_LOCK_MS = 5000;

  function listFor(id) {
    return _salience.get(id) || DROP[id];
  }

  function rules(id, level, room) {
    const scope = `.dash-grid .live-slot[data-panel="${id}"]`;
    const out = (listFor(id) || []).slice(0, level).map((sel) => `${scope} ${sel} { display: none !important; }`);
    if (ELASTIC[id]) out.push(`${scope} ${ELASTIC[id]} { max-height: ${room ?? ELASTIC_MIN}px !important; overflow: hidden !important; }`);
    return out.join('\n');
  }

  function write() {
    if (!_style) return false;
    let css = '';
    for (const id of Object.keys(DROP)) css += rules(id, _level.get(id) || 0, _room.get(id)) + '\n';
    if (_style.textContent === css) return false;
    _style.textContent = css;
    return true;
  }

  const bodyOf = (slot) => slot.querySelector(':scope > .term-panel > .term-panel-body');

  // Single batched frame: read every slot first, compute next levels, write stylesheet once.
  function framePass() {
    _raf = 0;
    if (!_grid || document.hidden) return;

    const slots = _grid.querySelectorAll(':scope > .live-slot');
    const readings = [];
    for (const slot of slots) {
      const id = slot.dataset.panel;
      const list = listFor(id);
      const body = list && bodyOf(slot);
      if (!body) continue;
      const clientH = body.clientHeight;
      if (clientH === 0) continue;
      readings.push({
        id,
        list,
        clientH,
        scrollH: body.scrollHeight,
        hasElastic: Boolean(ELASTIC[id] && slot.querySelector(ELASTIC[id])),
      });
    }

    let changed = false;
    let needMore = false;

    for (const r of readings) {
      const overflow = r.scrollH - r.clientH;
      const level = _level.get(r.id) || 0;

      if (_probing.has(r.id)) {
        const previous = _probing.get(r.id);
        _probing.delete(r.id);
        if (overflow > 1) {
          _level.set(r.id, previous);
          _locked.add(r.id);
          changed = true;
          continue;
        }
      }

      if (overflow > 1) {
        if (r.hasElastic) {
          const curRoom = _room.get(r.id) ?? ELASTIC_MIN;
          if (curRoom > ELASTIC_MIN) {
            _room.set(r.id, Math.max(ELASTIC_MIN, curRoom - overflow));
            changed = true;
            needMore = true;
            continue;
          }
        }
        if (level < r.list.length) {
          // Step faster when overflow is large so deep trims settle in a few frames.
          const step = overflow > r.clientH * 0.65 && level + 2 <= r.list.length ? 2 : 1;
          _level.set(r.id, level + step);
          _locked.add(r.id);
          changed = true;
          needMore = true;
        }
      } else {
        if (r.hasElastic) {
          const curRoom = _room.get(r.id) ?? ELASTIC_MIN;
          const spare = r.clientH - r.scrollH;
          if (spare > 4) {
            _room.set(r.id, curRoom + spare);
            changed = true;
          }
        }
        if (_allowRelax && level > 0 && !_locked.has(r.id)) {
          _probing.set(r.id, level);
          _level.set(r.id, level - 1);
          changed = true;
          needMore = true;
        }
      }
    }

    _allowRelax = false;
    if (changed) write();
    if (needMore && _budget > 0) {
      _budget -= 1;
      _raf = window.requestAnimationFrame(framePass);
    }
  }

  function schedule(relax = false) {
    if (!_grid || document.hidden) return;
    if (relax) {
      _locked.clear();
      _allowRelax = true;
    }
    _budget = MAX_CONVERGE_FRAMES;
    if (!_raf) _raf = window.requestAnimationFrame(framePass);
  }

  function pass() {
    schedule(true);
  }

  function attach(grid) {
    detach();
    if (!grid) return;
    _grid = grid;
    _style = document.createElement('style');
    _style.id = 'live-fit';
    document.head.appendChild(_style);
    _resize = new ResizeObserver(() => schedule(true));
    _resize.observe(grid);
    if (typeof MutationObserver === 'function') {
      _mutation = new MutationObserver(() => schedule(false));
      _mutation.observe(grid, { childList: true, subtree: true });
    }
    schedule(true);
  }

  function detach() {
    if (_raf) window.cancelAnimationFrame(_raf);
    _resize?.disconnect();
    _mutation?.disconnect();
    _style?.remove();
    _grid = null; _style = null; _raf = 0; _resize = null; _mutation = null;
    _budget = 0; _allowRelax = false;
    _level.clear(); _room.clear(); _probing.clear(); _locked.clear();
  }

  /** Item 6: Updates salience-ordered drop list for a panel with 5 s visibility-lock hysteresis. */
  function setSalience(id, orderedSelectors, urgent = false) {
    if (!DROP[id] || !Array.isArray(orderedSelectors) || orderedSelectors.length === 0) return false;
    const now = performance.now();
    if (!urgent && (_salienceLock.get(id) || 0) > now) return false;
    _salience.set(id, orderedSelectors);
    _salienceLock.set(id, now + SALIENCE_LOCK_MS);
    schedule(false);
    return true;
  }

  window.powatchLiveFit = { attach, detach, pass, setSalience };
})();
