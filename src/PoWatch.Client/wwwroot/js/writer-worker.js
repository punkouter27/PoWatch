// writer-worker.js
// PoWatch's own small language model, for browsers without a built-in one (local-ai.js asks the
// browser's model first). It rewords recaps and the Live summary from facts it is given; nothing it
// reads or writes leaves this device. Downloaded once (~0.5 GB, then cached by the browser), run on
// WebGPU when there is one, else on the CPU.
import { loadTransformers, modelStatus } from './transformers-env.js';

// Qwen2.5 0.5B Instruct: the smallest instruction model that reliably writes a clean sentence from a
// list of facts. q4f16 is the WebGPU build; q4 the CPU one.
const MODEL_ID = 'onnx-community/Qwen2.5-0.5B-Instruct';
const PLAN = [{ device: 'webgpu', dtype: 'q4f16' }, { device: 'wasm', dtype: 'q4' }];

const status = modelStatus();
let transformers = null;
let tokenizer = null;
let model = null;
let device = null;
let loading = null;

async function hasWebGpu() {
  try {
    return !!navigator.gpu && (await navigator.gpu.requestAdapter()) !== null;
  } catch {
    return false;
  }
}

function load(avoidGpu) {
  loading ??= (async () => {
    transformers ??= await loadTransformers();
    tokenizer ??= await transformers.AutoTokenizer.from_pretrained(MODEL_ID);
    const gpu = !avoidGpu && await hasWebGpu();
    let lastError = null;
    for (const step of PLAN.filter((s) => gpu || s.device !== 'webgpu')) {
      try {
        model = await transformers.AutoModelForCausalLM.from_pretrained(MODEL_ID, {
          device: step.device,
          dtype: step.dtype,
          progress_callback: status.progress(MODEL_ID, step.device, step.dtype),
        });
        device = step.device;
        status.report({
          phase: 'ready', model: MODEL_ID, device: step.device, dtype: step.dtype,
          reason: step.device === 'wasm' ? (gpu ? 'WebGPU could not load it' : 'this browser offers no WebGPU adapter') : null,
        });
        return;
      } catch (err) {
        lastError = err;
      }
    }
    throw lastError ?? new Error('The writing model could not load');
  })();
  // A failed load is tried again on the next call rather than remembered.
  loading.catch((err) => {
    loading = null;
    status.report({ phase: 'failed', model: MODEL_ID, error: String(err?.message ?? err) });
  });
  return loading;
}

async function generate(system, user, maxNewTokens) {
  const messages = [{ role: 'system', content: system }, { role: 'user', content: user }];
  const inputs = tokenizer.apply_chat_template(messages, { add_generation_prompt: true, return_dict: true });
  const output = await model.generate({
    ...inputs,
    max_new_tokens: maxNewTokens,
    do_sample: false,
    // Greedy decoding on a small model can loop; forbidding a repeated trigram stops it at the source.
    no_repeat_ngram_size: 3,
  });
  const reply = output.slice(null, [inputs.input_ids.dims[1], null]);
  return (tokenizer.batch_decode(reply, { skip_special_tokens: true })[0] ?? '').trim();
}

self.onmessage = async (event) => {
  const { id, type } = event.data;
  try {
    if (type === 'load') {
      await load(event.data.avoidGpu);
      self.postMessage({ id, type: 'LOADED', device });
    } else if (type === 'generate') {
      await load(event.data.avoidGpu);
      const text = await generate(event.data.system, event.data.user, event.data.maxNewTokens ?? 160);
      self.postMessage({ id, type: 'GENERATED', text, device });
    }
  } catch (err) {
    self.postMessage({ id, type: 'ERROR', message: String(err?.message ?? err) });
  }
};
