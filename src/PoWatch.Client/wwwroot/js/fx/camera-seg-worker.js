// Person segmentation for camera-fx.js's ghost mode: MediaPipe's selfie segmenter on small frames the page
// hands over, answered with a one-byte-per-pixel "is a person" mask. Frames never leave the device.
// CPU delegate on purpose: the object detector and captions keep the GPU.
import { ImageSegmenter, FilesetResolver } from '../../lib/mediapipe-1.2.3/vision_bundle.mjs';

// MediaPipe's wasm prints INFO lines on stderr (see sensing/landmark-worker.js).
const consoleError = console.error.bind(console);
console.error = (...args) => {
  if (typeof args[0] === 'string' && args[0].startsWith('INFO: ')) return;
  consoleError(...args);
};

const WASM = new URL('../../lib/mediapipe-1.2.3/wasm', import.meta.url).href;
const MODEL = 'https://storage.googleapis.com/mediapipe-models/image_segmenter/selfie_segmenter/float16/latest/selfie_segmenter.tflite';

let _loading = null;
let _lastAt = 0;

function load() {
  _loading ??= (async () => {
    const fileset = await FilesetResolver.forVisionTasks(WASM, true);
    return ImageSegmenter.createFromOptions(fileset, {
      baseOptions: { modelAssetPath: MODEL, delegate: 'CPU' },
      runningMode: 'VIDEO',
      outputConfidenceMasks: true,
      outputCategoryMask: false,
    });
  })();
  return _loading;
}

self.onmessage = async (event) => {
  const { bitmap, at } = event.data ?? {};
  if (!bitmap) return;
  let segmenter;
  try {
    segmenter = await load();
  } catch (err) {
    bitmap.close();
    self.postMessage({ fatal: String(err?.message ?? err) });
    return;
  }
  try {
    _lastAt = Math.max(at | 0, _lastAt + 1);
    segmenter.segmentForVideo(bitmap, _lastAt, (result) => {
      const masks = result.confidenceMasks ?? [];
      if (!masks.length) { self.postMessage({ error: 'no mask' }); return; }
      // One channel is the person; with more, channel 0 is the background.
      const invert = masks.length > 1;
      const floats = masks[0].getAsFloat32Array();
      const out = new Uint8Array(floats.length);
      for (let i = 0; i < floats.length; i++) out[i] = 255 * (invert ? 1 - floats[i] : floats[i]);
      self.postMessage({ mask: out, width: masks[0].width, height: masks[0].height }, [out.buffer]);
    });
  } catch (err) {
    self.postMessage({ error: String(err?.message ?? err) });
  } finally {
    bitmap.close();
  }
};
