// Keeps the camera <video> alive across pages. The element lives in the layout (so navigating away
// from Live never removes it — Chrome pauses a video the moment it leaves the document) and is
// positioned over whichever "slot" the Live page offers. Updates are rAF-coalesced and memoized by
// whole-pixel rect so Chrome's hardware video compositor layer never invalidates or flickers.
(function () {
  'use strict';

  let _video = null;
  let _slot = null;
  let _observer = null;
  let _raf = 0;
  let _lastKey = '';

  function applyPlace() {
    _raf = 0;
    if (!_video || !_slot || !_slot.isConnected) return;
    const r = _slot.getBoundingClientRect();
    if (r.width < 2 || r.height < 2) return;
    const main = document.getElementById('main-content');
    const m = main ? main.getBoundingClientRect() : { top: 0, left: 0, right: innerWidth, bottom: innerHeight };

    const left = Math.round(r.left);
    const top = Math.round(r.top);
    const width = Math.round(r.width);
    const height = Math.round(r.height);
    const ct = Math.max(0, Math.round(m.top - r.top));
    const cr = Math.max(0, Math.round(r.right - m.right));
    const cb = Math.max(0, Math.round(r.bottom - m.bottom));
    const cl = Math.max(0, Math.round(m.left - r.left));
    const clip = (ct === 0 && cr === 0 && cb === 0 && cl === 0) ? 'none' : `inset(${ct}px ${cr}px ${cb}px ${cl}px)`;

    const key = `${left}|${top}|${width}|${height}|${clip}`;
    if (key === _lastKey && _video.style.visibility === 'visible') return;
    _lastKey = key;

    Object.assign(_video.style, {
      left: `${left}px`,
      top: `${top}px`,
      width: `${width}px`,
      height: `${height}px`,
      clipPath: clip,
      visibility: 'visible',
    });
  }

  function place() {
    if (_raf) return;
    _raf = requestAnimationFrame(applyPlace);
  }

  function dock(video, slot) {
    _video?.removeEventListener('resize', place);
    _video?.removeEventListener('loadedmetadata', place);
    _video = video;
    _lastKey = '';
    video.addEventListener('resize', place);
    video.addEventListener('loadedmetadata', place);
    _slot = slot;
    _observer?.disconnect();
    _observer = new ResizeObserver(place);
    _observer.observe(slot);
    const dash = slot.closest('.dash');
    if (dash) _observer.observe(dash);
    addEventListener('resize', place);
    addEventListener('scroll', place, true);
    applyPlace();
  }

  function undock() {
    if (_raf) { cancelAnimationFrame(_raf); _raf = 0; }
    _slot = null;
    _lastKey = '';
    _observer?.disconnect();
    _observer = null;
    removeEventListener('resize', place);
    removeEventListener('scroll', place, true);
    if (_video) _video.style.visibility = 'hidden';
  }

  let _hiddenAt = null;
  let _returnRef = null;
  let _returnAfterSeconds = 300;
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) { _hiddenAt = Date.now(); return; }
    if (_hiddenAt && _returnRef && (Date.now() - _hiddenAt) / 1000 >= _returnAfterSeconds) {
      _returnRef.invokeMethodAsync('OnReturned', Math.round((Date.now() - _hiddenAt) / 1000)).catch(() => { });
    }
    _hiddenAt = null;
  });

  function watchReturn(dotnetRef, afterSeconds) {
    _returnRef = dotnetRef;
    _returnAfterSeconds = afterSeconds || 300;
  }

  function unwatchReturn() { _returnRef = null; }

  function still(on) {
    if (_video) _video.classList.toggle('is-still', !!on);
  }

  function frame(width) {
    try {
      return window.powatchFrame.canvas(_video, Math.max(64, Math.min(640, width || 320)))?.toDataURL('image/jpeg', 0.6) ?? null;
    } catch {
      return null;
    }
  }

  let _fitMode = false;

  function setFitMode(fit) {
    _fitMode = Boolean(fit);
    if (_video) _video.style.objectFit = _fitMode ? 'contain' : 'cover';
  }

  window.powatchFeed = { dock, undock, watchReturn, unwatchReturn, still, frame, setFitMode };
})();
