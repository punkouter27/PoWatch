// Drag and drop for Live's panels using Pointer Events (works reliably during live Blazor re-renders,
// over <video>/<canvas>/text nodes, and across mouse, pen and touch). Drag from either the ⠿ grip or
// any non-interactive part of a panel's title bar; drop onto another panel to move it there.
(function () {
  'use strict';

  const DRAG_THRESHOLD_PX = 6;
  const INTERACTIVE = 'button, a, input, select, textarea, summary, details, [role="button"], .rz-button';

  let _grid = null;
  let _ref = null;
  let _pointerId = null;
  let _source = null;
  let _sourceId = null;
  let _target = null;
  let _startX = 0;
  let _startY = 0;
  let _dragging = false;
  let _ghost = null;

  function clearTargets() {
    _grid?.querySelectorAll('.live-slot.is-drop-target').forEach((s) => s.classList.remove('is-drop-target'));
    _target = null;
  }

  function removeGhost() {
    if (_ghost) {
      _ghost.remove();
      _ghost = null;
    }
  }

  function unbindWindow() {
    window.removeEventListener('pointermove', onPointerMove, true);
    window.removeEventListener('pointerup', onPointerUp, true);
    window.removeEventListener('pointercancel', onPointerCancel, true);
    window.removeEventListener('keydown', onKeyDown, true);
  }

  function end() {
    unbindWindow();
    removeGhost();
    clearTargets();
    if (_source) _source.classList.remove('is-dragging');
    document.body.classList.remove('is-panel-dragging');
    _pointerId = null;
    _source = null;
    _sourceId = null;
    _dragging = false;
  }

  function slotAt(x, y) {
    if (!_grid) return null;
    const slots = _grid.querySelectorAll(':scope > .live-slot');
    for (const slot of slots) {
      const r = slot.getBoundingClientRect();
      if (x >= r.left && x <= r.right && y >= r.top && y <= r.bottom) return slot;
    }
    return null;
  }

  function startDrag(x, y) {
    _dragging = true;
    _source.classList.add('is-dragging');
    document.body.classList.add('is-panel-dragging');

    const heading = _source.querySelector('.term-panel-head h1, .term-panel-head h2')?.textContent?.trim() || _sourceId;
    _ghost = document.createElement('div');
    _ghost.className = 'panel-drag-ghost';
    _ghost.setAttribute('aria-hidden', 'true');
    _ghost.textContent = `⠿ ${heading}`;
    document.body.appendChild(_ghost);
    moveGhost(x, y);
  }

  function moveGhost(x, y) {
    if (_ghost) _ghost.style.transform = `translate3d(${Math.round(x + 12)}px, ${Math.round(y + 12)}px, 0)`;
  }

  function onPointerDown(e) {
    if (e.button !== 0 && e.pointerType === 'mouse') return;
    if (_pointerId !== null) return;
    const el = e.target instanceof Element ? e.target : null;
    if (!el) return;

    const grip = el.closest('[data-grip]');
    const head = grip ? null : el.closest('.term-panel-head');
    if (!grip && (!head || el.closest(INTERACTIVE))) return;

    const slot = el.closest('.live-slot');
    if (!slot || !_grid?.contains(slot) || !slot.dataset.panel) return;

    _pointerId = e.pointerId;
    _source = slot;
    _sourceId = slot.dataset.panel;
    _startX = e.clientX;
    _startY = e.clientY;
    _dragging = false;

    window.addEventListener('pointermove', onPointerMove, true);
    window.addEventListener('pointerup', onPointerUp, true);
    window.addEventListener('pointercancel', onPointerCancel, true);
    window.addEventListener('keydown', onKeyDown, true);
  }

  function onPointerMove(e) {
    if (e.pointerId !== _pointerId || !_source) return;
    if (!_dragging) {
      if (Math.hypot(e.clientX - _startX, e.clientY - _startY) < DRAG_THRESHOLD_PX) return;
      startDrag(e.clientX, e.clientY);
    }
    e.preventDefault();
    moveGhost(e.clientX, e.clientY);

    const hit = slotAt(e.clientX, e.clientY);
    const next = hit && hit.dataset.panel !== _sourceId ? hit : null;
    if (next === _target) return;
    clearTargets();
    if (next) {
      next.classList.add('is-drop-target');
      _target = next;
    }
  }

  function onPointerUp(e) {
    if (e.pointerId !== _pointerId) return;
    const wasDragging = _dragging;
    const sourceId = _sourceId;
    const dropSlot = wasDragging ? (slotAt(e.clientX, e.clientY) ?? _target) : null;
    const targetId = dropSlot?.dataset.panel ?? null;
    end();
    if (wasDragging && sourceId && targetId && sourceId !== targetId) {
      _ref?.invokeMethodAsync('MovePanel', sourceId, targetId).catch(() => { });
    }
  }

  function onPointerCancel(e) {
    if (e.pointerId === _pointerId) end();
  }

  function onKeyDown(e) {
    if (e.key === 'Escape' && _pointerId !== null) {
      e.preventDefault();
      end();
    }
  }

  function attach(grid, dotnetRef) {
    detach();
    if (!grid) return;
    _grid = grid;
    _ref = dotnetRef;
    _grid.addEventListener('pointerdown', onPointerDown);
  }

  function detach() {
    end();
    if (_grid) _grid.removeEventListener('pointerdown', onPointerDown);
    _grid = null;
    _ref = null;
  }

  window.powatchLayout = { attach, detach };
})();
