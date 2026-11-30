// One place to take a frame from the camera <video>, scaled to a width with its own aspect ratio kept.
// The detector, the face and body overlays, the Space still, highlight snapshots and the time-lapse
// all read frames this way (window.powatchFrame).
(function () {
  'use strict';

  /** True once the video has a frame to read (HAVE_CURRENT_DATA and a known size). */
  function hasFrame(video) {
    return !!video && video.readyState >= 2 && video.videoWidth > 0;
  }

  /** The frame's height at `width`, keeping the camera's aspect ratio. */
  function heightAt(video, width) {
    return Math.round(width * video.videoHeight / video.videoWidth);
  }

  /** The current frame as an ImageBitmap `width` pixels wide, for a worker; rejects without a frame. */
  function bitmap(video, width) {
    if (!hasFrame(video)) return Promise.reject(new Error('No camera frame yet'));
    return createImageBitmap(video, { resizeWidth: width, resizeHeight: heightAt(video, width) });
  }

  /** The current frame drawn on a new canvas at most `maxWidth` wide (never upscaled), or null without a frame. */
  function canvas(video, maxWidth) {
    if (!hasFrame(video)) return null;
    const c = document.createElement('canvas');
    c.width = Math.min(maxWidth, video.videoWidth);
    c.height = heightAt(video, c.width);
    c.getContext('2d')?.drawImage(video, 0, 0, c.width, c.height);
    return c;
  }

  window.powatchFrame = { hasFrame, bitmap, canvas };
})();
