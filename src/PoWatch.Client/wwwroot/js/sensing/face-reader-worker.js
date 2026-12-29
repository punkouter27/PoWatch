// Reads one face crop (224 x 224, cut by face-overlay.js around the landmarks) with small
// transformers.js models, all on the CPU so they never wait for or crowd the GPU the detector and
// captions share:
//   age           jdp8/vit-age-classifier                 probabilities over 9 bands
//   presentation  onnx-community/gender-classification-ONNX probabilities over female, male
//   descriptor    Xenova/dinov2-small                     384 numbers for the session's "Person N" labels
//   emotion       Xenova/facial_emotions_image_detection  probabilities over 7 emotions (EMOTIONS order)
// Loads the three core models sequentially so WASM memory stays bounded and download progress is smooth
// and monotonic (0% -> 100%). The emotion model loads lazily in the background afterward.
import { bitmapToRawImage, loadTransformers, modelStatus } from '../transformers-env.js';

const MODELS = {
  age: 'jdp8/vit-age-classifier',
  presentation: 'onnx-community/gender-classification-ONNX',
  descriptor: 'Xenova/dinov2-small',
  emotion: 'Xenova/facial_emotions_image_detection',
};
const EMOTIONS = ['happy', 'neutral', 'surprise', 'sad', 'angry', 'fear', 'disgust'];
const EMOTION_RETRY_MS = 60000;
const DEVICE = 'wasm';
const DTYPE = 'q8';

const status = modelStatus();
let _loading = null;
let _readyStatus = null;
let _emotion = null;
let _emotionLoading = null;
let _emotionRetryAt = 0;

function softmax(logits) {
  const values = Array.from(logits);
  const max = Math.max(...values);
  const exps = values.map((v) => Math.exp(v - max));
  const sum = exps.reduce((a, b) => a + b, 0);
  return exps.map((v) => v / sum);
}

/** Tracks cumulative download bytes across sequential model loads (1/3, 2/3, 3/3). */
function createAggregateProgress() {
  const files = new Map();
  let lastPost = 0;
  let stepLabel = 'Face models (1/3 Age)';

  const emit = (force = false) => {
    const now = performance.now();
    if (!force && now - lastPost < 200) return;
    lastPost = now;
    let loaded = 0;
    let total = 0;
    for (const f of files.values()) {
      loaded += f.loaded;
      total += f.total;
    }
    status.report({ phase: 'downloading', model: stepLabel, device: DEVICE, dtype: DTYPE, loaded, total });
  };

  return {
    setStep(label) {
      stepLabel = label;
      emit(true);
    },
    callback(modelKey) {
      return (event) => {
        const key = `${modelKey}:${event.file ?? ''}`;
        if (event.status === 'progress' && event.total) {
          files.set(key, { loaded: event.loaded, total: event.total });
          emit(false);
        } else if (event.status === 'done' && files.has(key)) {
          files.get(key).loaded = files.get(key).total;
          emit(true);
        }
      };
    },
  };
}

function load() {
  _loading ??= (async () => {
    const started = performance.now();
    const prog = createAggregateProgress();
    prog.setStep('Face models · 1/3 Age');
    const t = await loadTransformers();

    const ageProcessor = await t.AutoProcessor.from_pretrained(MODELS.age);
    const age = await t.AutoModelForImageClassification.from_pretrained(MODELS.age, {
      device: DEVICE, dtype: DTYPE, progress_callback: prog.callback('age'),
    });

    prog.setStep('Face models · 2/3 Presentation');
    const presentationProcessor = await t.AutoProcessor.from_pretrained(MODELS.presentation);
    const presentation = await t.AutoModelForImageClassification.from_pretrained(MODELS.presentation, {
      device: DEVICE, dtype: DTYPE, progress_callback: prog.callback('presentation'),
    });

    prog.setStep('Face models · 3/3 Face ID');
    const descriptorProcessor = await t.AutoProcessor.from_pretrained(MODELS.descriptor);
    const descriptor = await t.AutoModel.from_pretrained(MODELS.descriptor, {
      device: DEVICE, dtype: DTYPE, progress_callback: prog.callback('descriptor'),
    });

    status.report({ phase: 'warming', model: 'Face models', device: DEVICE, dtype: DTYPE });
    _readyStatus = { phase: 'ready', model: 'Face models', device: DEVICE, dtype: DTYPE, loadMs: Math.round(performance.now() - started) };
    status.report(_readyStatus);
    return { RawImage: t.RawImage, ageProcessor, age, presentationProcessor, presentation, descriptorProcessor, descriptor };
  })().catch((err) => {
    // A failed download is not remembered: the next reading or Retry button tries again.
    _loading = null;
    status.report({ phase: 'failed', model: 'Face models', device: DEVICE, dtype: DTYPE, error: String(err?.message ?? err) });
    throw err;
  });
  return _loading;
}

function loadEmotion(t) {
  if (_emotion || _emotionLoading || performance.now() < _emotionRetryAt) return;
  _emotionLoading = (async () => {
    const started = performance.now();
    const options = { device: DEVICE, dtype: DTYPE, progress_callback: status.progress('emotion model', DEVICE, DTYPE) };
    const [processor, model] = await Promise.all([
      t.AutoProcessor.from_pretrained(MODELS.emotion),
      t.AutoModelForImageClassification.from_pretrained(MODELS.emotion, options),
    ]);
    const labels = model.config?.id2label ?? {};
    const order = EMOTIONS.map((name) => Number(Object.keys(labels).find((k) => String(labels[k]).toLowerCase() === name) ?? -1));
    if (order.some((i) => i < 0)) throw new Error('Emotion model labels did not match');
    _emotion = { processor, model, order };
    status.report({ phase: 'ready', model: 'emotion model', device: DEVICE, dtype: DTYPE, loadMs: Math.round(performance.now() - started) });
  })().catch((err) => {
    console.warn('Emotion model did not load:', err);
    _emotionRetryAt = performance.now() + EMOTION_RETRY_MS;
    if (_readyStatus) status.report(_readyStatus);
  }).finally(() => { _emotionLoading = null; });
}

async function readEmotion(image) {
  if (!_emotion) return [];
  const probabilities = softmax((await _emotion.model(await _emotion.processor(image))).logits.data);
  return _emotion.order.map((i) => probabilities[i]);
}

async function read(bitmap) {
  const m = await load();
  const { image } = bitmapToRawImage(m.RawImage, bitmap);
  const started = performance.now();
  const age = softmax((await m.age(await m.ageProcessor(image))).logits.data);
  const presentation = softmax((await m.presentation(await m.presentationProcessor(image))).logits.data);
  const out = await m.descriptor(await m.descriptorProcessor(image));
  const descriptor = Array.from((out.pooler_output ?? out.last_hidden_state).data.slice(0, 384));
  const emotion = await readEmotion(image);
  if (!_emotion && !_emotionLoading) {
    loadEmotion(await loadTransformers());
  }
  return { age, presentation, descriptor, emotion, style: [], latencyMs: Math.round(performance.now() - started) };
}

self.onmessage = async (event) => {
  const { id, bitmap } = event.data ?? {};
  try {
    if (!bitmap) throw new Error('No face crop to read');
    self.postMessage({ id, ...(await read(bitmap)) });
  } catch (err) {
    self.postMessage({ id, type: 'ERROR', message: String(err?.message ?? err) });
  } finally {
    bitmap?.close();
  }
};
