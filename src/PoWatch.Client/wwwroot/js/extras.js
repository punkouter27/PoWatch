// extras.js
// Small browser-only helpers for the Journal: read a briefing aloud with the browser's own voice (used
// when the server has no Azure voice) and share a postcard with the system share sheet.
(function () {
  'use strict';

  function say(text, dotNetRef) {
    if (!('speechSynthesis' in window) || !text) return false;
    speechSynthesis.cancel();
    const parts = String(text).split(/\n\n+/).map(s => s.trim()).filter(Boolean);
    if (!dotNetRef || parts.length <= 1) {
      const u = new SpeechSynthesisUtterance(String(text));
      if (dotNetRef) {
        u.onstart = () => dotNetRef.invokeMethodAsync('OnReadingIndex', 0).catch(() => {});
        u.onend = () => dotNetRef.invokeMethodAsync('OnReadingIndex', -1).catch(() => {});
        u.onerror = () => dotNetRef.invokeMethodAsync('OnReadingIndex', -1).catch(() => {});
      }
      speechSynthesis.speak(u);
      return true;
    }
    parts.forEach((part, idx) => {
      const u = new SpeechSynthesisUtterance(part);
      u.onstart = () => dotNetRef.invokeMethodAsync('OnReadingIndex', idx).catch(() => {});
      if (idx === parts.length - 1) {
        u.onend = () => dotNetRef.invokeMethodAsync('OnReadingIndex', -1).catch(() => {});
      }
      u.onerror = () => dotNetRef.invokeMethodAsync('OnReadingIndex', -1).catch(() => {});
      speechSynthesis.speak(u);
    });
    return true;
  }

  function trackAudio(audioEl, count, dotNetRef) {
    if (!audioEl || !dotNetRef || count <= 0) return;
    const onTime = () => {
      const dur = audioEl.duration;
      if (!dur || !Number.isFinite(dur) || dur <= 0) return;
      const idx = Math.min(count - 1, Math.max(0, Math.floor((audioEl.currentTime / dur) * count)));
      dotNetRef.invokeMethodAsync('OnReadingIndex', idx).catch(() => {});
    };
    const onStop = () => dotNetRef.invokeMethodAsync('OnReadingIndex', -1).catch(() => {});
    audioEl.addEventListener('timeupdate', onTime);
    audioEl.addEventListener('ended', onStop);
    audioEl.addEventListener('pause', onStop);
  }

  function hush() {
    window.speechSynthesis?.cancel();
  }

  /** Shares the words, with the painted art when there is one; without a share sheet the art is downloaded. */
  async function share(imageUrl, title, text) {
    let file = null;
    if (imageUrl) {
      const response = await fetch(imageUrl);
      if (response.ok) file = new File([await response.blob()], 'powatch-postcard.png', { type: 'image/png' });
    }
    const data = file && navigator.canShare?.({ files: [file] }) ? { title, text, files: [file] } : { title, text };
    if (navigator.share) {
      try {
        await navigator.share(data);
        return 'shared';
      } catch (error) {
        if (error?.name === 'AbortError') return 'cancelled';
      }
    }
    const link = document.createElement('a');
    link.href = URL.createObjectURL(file ?? new Blob([`${title}\n\n${text}`], { type: 'text/plain' }));
    link.download = file ? file.name : 'powatch-postcard.txt';
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 10000);
    return 'saved';
  }

  window.powatchExtras = { say, hush, share, trackAudio };
})();
