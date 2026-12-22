// extras.js
// Small browser-only helpers for the Journal: read a briefing aloud with the browser's own voice (used
// when the server has no Azure voice) and share a postcard with the system share sheet.
(function () {
  'use strict';

  function say(text) {
    if (!('speechSynthesis' in window) || !text) return false;
    speechSynthesis.cancel();
    speechSynthesis.speak(new SpeechSynthesisUtterance(String(text)));
    return true;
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

  window.powatchExtras = { say, hush, share };
})();
