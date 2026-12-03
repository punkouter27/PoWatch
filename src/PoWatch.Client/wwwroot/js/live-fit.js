// Live's panels never scroll: every panel shows what fits its cell, whole. The CSS tiers in
// terminal-dash.css trim by cell size, but what a panel holds changes as the session runs (nine face
// cards, a long body-movement block), so a pass here measures each panel and, while its content is taller
// than its cell, hides the panel's least important pieces one at a time, in the order below. It brings
// them back one at a time as soon as there is room again. Hiding goes through a stylesheet of its own, so
// Blazor's re-renders never undo it, and each panel is a size container, so a measurement relays out that
// panel alone.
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

  let _grid = null;
  let _style = null;
  let _timer = 0;
  let _resize = null;
  const _level = new Map();   // panel id → how many of its pieces are hidden
  const _room = new Map();    // panel id → max height (px) of its elastic feed

  function rules(id, level, room) {
    const scope = `.dash-grid .live-slot[data-panel="${id}"]`;
    const out = (DROP[id] || []).slice(0, level).map((sel) => `${scope} ${sel} { display: none !important; }`);
    if (ELASTIC[id]) out.push(`${scope} ${ELASTIC[id]} { max-height: ${room ?? ELASTIC_MIN}px !important; overflow: hidden !important; }`);
    return out.join('\n');
  }

  function write() {
    if (!_style) return;
    let css = '';
    for (const id of Object.keys(DROP)) css += rules(id, _level.get(id) || 0, _room.get(id)) + '\n';
    if (_style.textContent !== css) _style.textContent = css;
  }

  const bodyOf = (slot) => slot.querySelector(':scope > .term-panel > .term-panel-body');
  const over = (body) => body.scrollHeight - body.clientHeight > 1;

  function fit(slot) {
    const id = slot.dataset.panel;
    const list = DROP[id];
    const body = list && bodyOf(slot);
    if (!body || body.clientHeight === 0) return;
    let level = _level.get(id) || 0;
    if (ELASTIC[id]) { _room.set(id, ELASTIC_MIN); }
    // Try one piece fewer first (room may have opened up); then hide more until the panel fits.
    if (level > 0) {
      _level.set(id, level - 1); write();
      if (!over(body)) level -= 1; else { _level.set(id, level); write(); }
    } else write();
    while (over(body) && level < list.length) { level += 1; _level.set(id, level); write(); }
    if (ELASTIC[id]) {
      const feed = slot.querySelector(ELASTIC[id]);
      if (feed) { _room.set(id, Math.max(ELASTIC_MIN, ELASTIC_MIN + body.clientHeight - body.scrollHeight)); write(); }
    }
  }

  function pass() {
    if (!_grid || document.hidden) return;
    _grid.querySelectorAll(':scope > .live-slot').forEach(fit);
  }

  function attach(grid) {
    detach();
    if (!grid) return;
    _grid = grid;
    _style = document.createElement('style');
    _style.id = 'live-fit';
    document.head.appendChild(_style);
    _timer = window.setInterval(pass, 700);
    _resize = new ResizeObserver(() => pass());
    _resize.observe(grid);
    pass();
  }

  function detach() {
    if (_timer) window.clearInterval(_timer);
    _resize?.disconnect();
    _style?.remove();
    _grid = null; _style = null; _timer = 0; _resize = null;
    _level.clear(); _room.clear();
  }

  window.powatchLiveFit = { attach, detach, pass };
})();
