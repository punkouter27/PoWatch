// depth-worker.js
// Depth from a single picture, off the main thread and on the device: Depth Anything V2 (small, int8, WASM)
// for js/three/hologram.js. The picture arrives as an ImageBitmap, is used once and dropped.
// Speaks worker-rpc.js: replies echo the `id`, and a failure is a type 'ERROR' reply.
import { bitmapToRawImage, loadTransformers, modelStatus } from '../transformers-env.js';

const MODEL = 'onnx-community/depth-anything-v2-small';

const status = modelStatus();
let _depth = null;

// WASM, as the other small models here: the GPU stays with the detector and the caption model.
const depth = () => _depth ??= (async () => {
  const started = performance.now();
  const transformers = await loadTransformers();
  const estimate = await transformers.pipeline('depth-estimation', MODEL, {
    device: 'wasm', dtype: 'q8', progress_callback: status.progress('depth', 'wasm', 'q8'),
  });
  status.report({ phase: 'ready', model: 'depth', device: 'wasm', dtype: 'q8', loadMs: Math.round(performance.now() - started) });
  return { estimate, RawImage: transformers.RawImage };
})().catch((err) => {
  _depth = null;
  status.report({ phase: 'failed', model: 'depth', device: 'wasm', error: String(err?.message ?? err) });
  throw err;
});

self.onmessage = async (e) => {
  const { id, type, bitmap } = e.data ?? {};
  try {
    if (type !== 'depth') throw new Error(`Unknown request ${type}`);
    const { estimate, RawImage } = await depth();
    const { image } = bitmapToRawImage(RawImage, bitmap);
    const { predicted_depth: map } = await estimate(image);
    const [height, width] = map.dims.slice(-2);
    const values = Float32Array.from(map.data);
    self.postMessage({ id, depth: values, width, height }, [values.buffer]);
  } catch (err) {
    self.postMessage({ id, type: 'ERROR', message: String(err?.message ?? err) });
  } finally {
    bitmap?.close();
  }
};
