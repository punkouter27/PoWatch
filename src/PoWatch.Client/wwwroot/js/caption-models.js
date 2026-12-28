// caption-models.js
// The caption models PoWatch can run, and how the in-browser Florence-2 fallback is loaded, prompted and decoded.
// Shared by inference-worker.js; nothing here touches the DOM or imports the library itself.

const OLLAMA_CAPTION_MODELS = ['qwen3-vl:8b-instruct', 'gemma4:12b'];

export function isOllamaModel(key) {
  return OLLAMA_CAPTION_MODELS.includes(key);
}

// In-browser model (WebGPU, else the CPU): Florence-2 runs directly when chosen or when no Ollama server answers.
export const CAPTION_MODELS = {
  'florence-2': {
    id: 'onnx-community/Florence-2-base-ft',
    kind: 'florence',
    // fp16 decoders produce garbage on WebGPU; the q4 encoder/decoder is the published working mix.
    webgpu: [{ embed_tokens: 'fp16', vision_encoder: 'fp16', encoder_model: 'q4', decoder_model_merged: 'q4' }, 'fp32'],
    wasm: ['q8'],
    task: '<CAPTION>',
  },
};

export const DEFAULT_CAPTION_MODEL = 'florence-2';

export const FLORENCE_TASKS = {
  caption: '<CAPTION>',
  detailed: '<MORE_DETAILED_CAPTION>',
  ocr: '<OCR_WITH_REGION>',
  dense: '<DENSE_REGION_CAPTION>',
};

export function captionSpec(key) {
  return CAPTION_MODELS[key] ?? CAPTION_MODELS[DEFAULT_CAPTION_MODEL];
}

export function dtypeName(dtype) {
  return typeof dtype === 'string' ? dtype : 'mixed';
}

export function loadProcessor(transformers, spec) {
  return transformers.AutoProcessor.from_pretrained(spec.id);
}

/** `onProgress` is transformers.js's progress_callback (inference-worker.js reports it to the page); optional. */
export function loadModel(transformers, spec, device, dtype, onProgress) {
  return transformers.Florence2ForConditionalGeneration.from_pretrained(spec.id, { device, dtype, progress_callback: onProgress });
}

/** Model inputs for one frame. `taskOverride` selects the Florence task token. */
export async function prepareInputs(processor, spec, image, _prompt, taskOverride = null) {
  const task = typeof taskOverride === 'string' ? taskOverride : spec.task;
  return processor(image, processor.construct_prompts(task));
}

export function generateOptions(maxNewTokens) {
  return {
    max_new_tokens: maxNewTokens,
    do_sample: false,
    no_repeat_ngram_size: 3,
  };
}

/** The reply as plain text. */
export function decodeGenerated(processor, spec, generatedIds, _inputs, image, taskOverride = null) {
  const task = taskOverride ?? spec.task;
  const raw = processor.batch_decode(generatedIds, { skip_special_tokens: false })[0] ?? '';
  const parsed = processor.post_process_generation(raw, task, image.size);
  return String(parsed?.[task] ?? '').trim();
}

/** Extracts deduplicated label strings from Florence-2 OCR or dense-region tasks. */
export function decodeFlorenceExtras(processor, generatedIds, image, task) {
  try {
    const raw = processor.batch_decode(generatedIds, { skip_special_tokens: false })[0] ?? '';
    const parsed = processor.post_process_generation(raw, task, image.size)?.[task];
    const labels = Array.isArray(parsed?.labels) ? parsed.labels : [];
    const seen = new Set();
    const out = [];
    for (const label of labels) {
      const text = String(label ?? '').replace(/<\/?s>|[\r\n]+/g, ' ').trim();
      if (text.length < 2) continue;
      const key = text.toLowerCase();
      if (seen.has(key)) continue;
      seen.add(key);
      out.push(text.slice(0, 64));
      if (out.length >= 6) break;
    }
    return out;
  } catch {
    return [];
  }
}
