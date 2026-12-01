// po-devwindow.js (wwwroot/js/po-devwindow.js), owned by this repo.
// Opens the developer diagnostics popup (/po-dev.html) on Ctrl+Shift+D (only on localhost or when
// localStorage['po.dev'] === '1'). Telemetry collection (rAF FPS, long-task observer, route polling)
// starts lazily when the dev window is actually opened so normal sessions pay zero idle CPU cost
// and Tab keyboard navigation is never hijacked.
(function () {
  if (window.poOpenDevWindow) return;

  var isDevHost = location.hostname === 'localhost' || location.hostname === '127.0.0.1' || location.hostname === '[::1]';
  var devEnabled = isDevHost;
  try { devEnabled = devEnabled || localStorage.getItem('po.dev') === '1'; } catch (_) { /* storage blocked */ }

  var started = false;
  var devWin = null;

  function ensureTelemetry() {
    if (started) return;
    started = true;
    var stats = window.__poStats = {
      startedAt: Date.now(), fps: 0, errors: [], longTasks: 0, navigations: 0,
      lastRoute: location.pathname
    };

    function pushError(msg) {
      stats.errors.push({ at: new Date().toISOString(), msg: String(msg).slice(0, 300) });
      if (stats.errors.length > 50) stats.errors.shift();
    }
    window.addEventListener('error', function (e) { pushError(e.message || 'error'); });
    window.addEventListener('unhandledrejection', function (e) {
      pushError('Unhandled promise: ' + (e.reason && e.reason.message || e.reason));
    });

    var frames = 0, last = performance.now();
    function tick(now) {
      if (!devWin || devWin.closed) return;
      frames++;
      if (now - last >= 1000) { stats.fps = Math.round(frames * 1000 / (now - last)); frames = 0; last = now; }
      requestAnimationFrame(tick);
    }
    requestAnimationFrame(tick);

    try {
      new PerformanceObserver(function (list) { stats.longTasks += list.getEntries().length; })
        .observe({ type: 'longtask', buffered: true });
    } catch (_) { /* longtask is Chromium-only */ }

    setInterval(function () {
      if (!devWin || devWin.closed) return;
      if (location.pathname !== stats.lastRoute) { stats.lastRoute = location.pathname; stats.navigations++; }
    }, 500);
  }

  function openDevWindow() {
    if (devWin && !devWin.closed) { devWin.focus(); return true; }
    devWin = window.open('/po-dev.html', 'po-dev', 'popup,width=560,height=820');
    if (devWin) ensureTelemetry();
    return !!devWin;
  }
  window.poOpenDevWindow = openDevWindow;

  if (!devEnabled) return;

  document.addEventListener('keydown', function (e) {
    if (e.ctrlKey && e.shiftKey && !e.altKey && !e.metaKey && e.key.toLowerCase() === 'd') {
      if (openDevWindow()) e.preventDefault();
    }
  }, true);
})();
