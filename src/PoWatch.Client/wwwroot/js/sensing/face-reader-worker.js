// Reads one face crop (224 x 224, cut by face-overlay.js around the landmarks) with small
// transformers.js models, all on the CPU so they never wait for or crowd the GPU the detector and
// captions share:
//   age           jdp8/vit-age-classifier                 probabilities over 9 bands
//   presentation  onnx-community/gender-classification-ONNX probabilities over female, male
//   descriptor    Xenova/dinov2-small                     384 numbers for the session's "Person N" labels
//   emotion       Xenova/facial_emotions_image_detection  probabilities over 7 emotions (EMOTIONS order)
// The emotion model (~87 MB) loads on its own once the others are ready, so a slow or failed download
// never holds up age, presentation or labels; until it is ready a reading's emotion is empty.
// The answers go back to the page and on to SensingSession; nothing here keeps a crop or a reading.
// Speaks worker-rpc.js: replies echo the `id`, and a failure is a type 'ERROR' reply.
import { bitmapToRawImage, loadTransformers, modelStatus } from '../transformers-env.js';

const MODELS = {
  age: 'jdp8/vit-age-classifier',
  presentation: 'onnx-community/gender-classification-ONNX',
  descriptor: 'Xenova/dinov2-small',
  emotion: 'Xenova/facial_emotions_image_detection',
  style: 'Xenova/clip-vit-base-patch32',
};
// The order FaceReadings.Emotions expects; the model's own label order is mapped onto it.
const EMOTIONS = ['happy', 'neutral', 'surprise', 'sad', 'angry', 'fear', 'disgust'];
// Fixed prompt groups for optional zero-shot visible style classification (19 prompts total: 3 + 5 + 5 + 4 + 2).
// Strictly observable styling/accessories only (never ethnicity, health, or personality).
const STYLE_GROUPS = [
  [
    'a photo of a person not wearing glasses',
    'a photo of a person wearing clear eyeglasses',
    'a photo of a person wearing dark sunglasses',
  ],
  [
    'a photo of a clean-shaven face with no facial hair',
    'a photo of a face with short facial stubble',
    'a photo of a person with a mustache',
    'a photo of a person with a goatee',
    'a photo of a person with a full beard',
  ],
  [
    'a photo of a person wearing no hat and no headphones',
    'a photo of a person wearing a knit hat or beanie',
    'a photo of a person wearing a baseball cap',
    'a photo of a person wearing a hoodie hood up',
    'a photo of a person wearing over-ear headphones',
  ],
  [
    'a photo of a person with short hair',
    'a photo of a person with medium length hair',
    'a photo of a person with long hair',
    'a photo of a bald person with a shaved head',
  ],
  [
    'a photo of a person with an uncovered forehead and no bangs',
    'a photo of a person with bangs or hair fringe covering the forehead',
  ],
];
const STYLE_PROMPTS = STYLE_GROUPS.flat();
const CLIP_LOGIT_SCALE = 100.0;
const EMOTION_RETRY_MS = 60000;
const STYLE_RETRY_MS = 90000;
const DEVICE = 'wasm';
const DTYPE = 'q8';

const status = modelStatus();
let _loading = null;
let _readyStatus = null;
let _emotion = null;
let _emotionLoading = null;
let _emotionRetryAt = 0;
let _style = null;
let _styleLoading = null;
let _styleRetryAt = 0;

function softmax(logits) {
  const values = Array.from(logits);
  const max = Math.max(...values);
  const exps = values.map((v) => Math.exp(v - max));
  const sum = exps.reduce((a, b) => a + b, 0);
  return exps.map((v) => v / sum);
}

function l2Normalize(vec) {
  let norm = 0;
  for (let i = 0; i < vec.length; i++) norm += vec[i] * vec[i];
  const inv = norm > 1e-12 ? 1 / Math.sqrt(norm) : 0;
  const out = new Float32Array(vec.length);
  for (let i = 0; i < vec.length; i++) out[i] = vec[i] * inv;
  return out;
}

function load() {
  _loading ??= (async () => {
    const started = performance.now();
    const t = await loadTransformers();
    const options = { device: DEVICE, dtype: DTYPE, progress_callback: status.progress('face models', DEVICE, DTYPE) };
    const [ageProcessor, age, presentationProcessor, presentation, descriptorProcessor, descriptor] = await Promise.all([
      t.AutoProcessor.from_pretrained(MODELS.age),
      t.AutoModelForImageClassification.from_pretrained(MODELS.age, options),
      t.AutoProcessor.from_pretrained(MODELS.presentation),
      t.AutoModelForImageClassification.from_pretrained(MODELS.presentation, options),
      t.AutoProcessor.from_pretrained(MODELS.descriptor),
      t.AutoModel.from_pretrained(MODELS.descriptor, options),
    ]);
    _readyStatus = { phase: 'ready', model: 'face models', device: DEVICE, dtype: DTYPE, loadMs: Math.round(performance.now() - started) };
    status.report(_readyStatus);
    return { RawImage: t.RawImage, ageProcessor, age, presentationProcessor, presentation, descriptorProcessor, descriptor };
  })().catch((err) => {
    // A failed download is not remembered: the next reading tries again.
    _loading = null;
    status.report({ phase: 'failed', model: 'face models', device: DEVICE, dtype: DTYPE, error: String(err?.message ?? err) });
    throw err;
  });
  return _loading;
}

/**
 * Starts the emotion model's load once, in the background. It reports its own download on this worker's
 * status line; a failure puts the face models' ready status back (emotion is optional) and is retried later.
 */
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
    // order[i] is the model's output index for EMOTIONS[i].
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

/**
 * Starts the optional CLIP style attribute classifier once, in the background after the emotion model
 * has settled. Pre-computes all 19 prompt text embeddings once and releases the text encoder, so per-face
 * inference only runs the quantized vision encoder.
 */
function loadStyle(t) {
  if (_style || _styleLoading || performance.now() < _styleRetryAt) return;
  _styleLoading = (async () => {
    const started = performance.now();
    const options = { device: DEVICE, dtype: DTYPE, progress_callback: status.progress('style model', DEVICE, DTYPE) };
    const [tokenizer, processor, textModel, visionModel] = await Promise.all([
      t.AutoTokenizer.from_pretrained(MODELS.style),
      t.AutoProcessor.from_pretrained(MODELS.style),
      t.CLIPTextModelWithProjection.from_pretrained(MODELS.style, options),
      t.CLIPVisionModelWithProjection.from_pretrained(MODELS.style, options),
    ]);
    const textInputs = tokenizer(STYLE_PROMPTS, { padding: true, truncation: true });
    const textOut = await textModel(textInputs);
    const embeds = textOut.text_embeds;
    const dim = embeds.dims[embeds.dims.length - 1];
    const promptVectors = [];
    for (let i = 0; i < STYLE_PROMPTS.length; i++) {
      promptVectors.push(l2Normalize(embeds.data.subarray(i * dim, (i + 1) * dim)));
    }
    try { await textModel.dispose?.(); } catch { /* ignore disposal errors */ }
    _style = { processor, vision: visionModel, promptVectors, dim };
    status.report({ phase: 'ready', model: 'style model', device: DEVICE, dtype: DTYPE, loadMs: Math.round(performance.now() - started) });
  })().catch((err) => {
    console.warn('Style attribute model did not load:', err);
    _styleRetryAt = performance.now() + STYLE_RETRY_MS;
    if (_readyStatus) status.report(_readyStatus);
  }).finally(() => { _styleLoading = null; });
}

async function readStyle(image) {
  if (!_style) return [];
  const visOut = await _style.vision(await _style.processor(image));
  const imgVec = l2Normalize(visOut.image_embeds.data);
  const flat = [];
  let offset = 0;
  for (const group of STYLE_GROUPS) {
    const logits = new Float64Array(group.length);
    for (let i = 0; i < group.length; i++) {
      const pv = _style.promptVectors[offset + i];
      let dot = 0;
      for (let d = 0; d < pv.length; d++) dot += imgVec[d] * pv[d];
      logits[i] = dot * CLIP_LOGIT_SCALE;
    }
    const probs = softmax(logits);
    for (const p of probs) flat.push(p);
    offset += group.length;
  }
  return flat;
}

async function read(bitmap) {
  const m = await load();
  const { image } = bitmapToRawImage(m.RawImage, bitmap);
  const started = performance.now();
  const age = softmax((await m.age(await m.ageProcessor(image))).logits.data);
  const presentation = softmax((await m.presentation(await m.presentationProcessor(image))).logits.data);
  const out = await m.descriptor(await m.descriptorProcessor(image));
  // DINOv2's pooled output is its class token after the last norm; the first 384 values either way.
  const descriptor = Array.from((out.pooler_output ?? out.last_hidden_state).data.slice(0, 384));
  const emotion = await readEmotion(image);
  const style = await readStyle(image);
  if (!_emotion && !_emotionLoading) {
    loadEmotion(await loadTransformers());
  } else if (_emotion && !_style && !_styleLoading) {
    loadStyle(await loadTransformers());
  }
  return { age, presentation, descriptor, emotion, style, latencyMs: Math.round(performance.now() - started) };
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
