#!/usr/bin/env node
// eval-caption-models.mjs
// Offline benchmark & LLM-as-a-Judge evaluation harness for PoWatch caption ("SEES") models.
// Zero npm dependencies (Node 24 ESM). Imports judgeCaption() directly from PoWatch's client code
// so acceptance/rejection counts match what the app keeps in production.
//
// Examples:
//   node scripts/eval-caption-models.mjs --self-test
//   node scripts/eval-caption-models.mjs --images C:\path\to\frames --models minicpm-v,qwen3-vl:8b-instruct,gemma4:12b
//   node scripts/eval-caption-models.mjs --images C:\path\to\frames --hints hints.json --judge gemini
//   node scripts/eval-caption-models.mjs --rejudge C:\temp\results.json --judge azure

import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = path.resolve(__dirname, '..');
const QUALITY_MODULE = path.join(REPO_ROOT, 'src', 'PoWatch.Client', 'wwwroot', 'js', 'caption-quality.js');
const CAPTION_MODELS_MODULE = path.join(REPO_ROOT, 'src', 'PoWatch.Client', 'wwwroot', 'js', 'caption-models.js');
const APPSETTINGS_PATH = path.join(REPO_ROOT, 'src', 'PoWatch.Api', 'appsettings.json');

const { judgeCaption } = await import(pathToFileURL(QUALITY_MODULE).href);

const DEFAULT_OLLAMA_MODELS = ['qwen3-vl:8b-instruct', 'gemma4:12b', 'minicpm-v', 'qwen2.5vl:7b'];
const DEFAULT_OLLAMA_URL = 'http://localhost:11434';
const DEFAULT_MAX_TOKENS = 48;
const DEFAULT_GEMINI_MODEL = 'gemini-2.5-flash';
const IMAGE_EXTS = new Set(['.jpg', '.jpeg', '.png', '.webp']);
const INSTRUCTION = 'Describe what is happening in this scene in one short sentence, referring to humans as a person or people.';

const MIME_BY_EXT = {
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.png': 'image/png',
  '.webp': 'image/webp',
};

// ---------------------------------------------------------------------------
// CLI parsing
// ---------------------------------------------------------------------------

function parseArgs(argv) {
  const args = {
    images: null,
    hints: null,
    models: DEFAULT_OLLAMA_MODELS.slice(),
    ollamaUrl: DEFAULT_OLLAMA_URL,
    includeBrowser: false,
    browserModels: null,
    transformersPath: null,
    maxTokens: DEFAULT_MAX_TOKENS,
    judge: 'auto',
    judgeModel: null,
    rejudge: null,
    out: null,
    selfTest: false,
    help: false,
  };
  for (let i = 0; i < argv.length; i++) {
    const flag = argv[i];
    const next = () => {
      if (i + 1 >= argv.length) throw new Error(`Missing value for ${flag}`);
      return argv[++i];
    };
    switch (flag) {
      case '--images': args.images = path.resolve(next()); break;
      case '--hints': args.hints = path.resolve(next()); break;
      case '--models': {
        const v = next().trim();
        args.models = !v || v.toLowerCase() === 'none' ? [] : v.split(',').map((s) => s.trim()).filter(Boolean);
        break;
      }
      case '--ollama-url': args.ollamaUrl = next().replace(/\/+$/, ''); break;
      case '--include-browser': args.includeBrowser = true; break;
      case '--browser-models': {
        const v = next().trim();
        args.browserModels = v ? v.split(',').map((s) => s.trim()).filter(Boolean) : [];
        break;
      }
      case '--transformers-path': args.transformersPath = path.resolve(next()); break;
      case '--max-tokens': {
        const n = Number.parseInt(next(), 10);
        if (!Number.isFinite(n) || n < 8 || n > 512) throw new Error('--max-tokens must be 8..512');
        args.maxTokens = n;
        break;
      }
      case '--judge': {
        const v = next().toLowerCase();
        if (!['auto', 'gemini', 'azure', 'none'].includes(v)) throw new Error('--judge must be auto|gemini|azure|none');
        args.judge = v;
        break;
      }
      case '--judge-model': args.judgeModel = next().trim(); break;
      case '--rejudge': args.rejudge = path.resolve(next()); break;
      case '--out': args.out = path.resolve(next()); break;
      case '--self-test': args.selfTest = true; break;
      case '-h':
      case '--help': args.help = true; break;
      default: throw new Error(`Unknown flag: ${flag}`);
    }
  }
  return args;
}

function printHelp() {
  console.log(`
PoWatch Caption Model Evaluation Harness

Usage:
  node scripts/eval-caption-models.mjs --images <dir> [options]
  node scripts/eval-caption-models.mjs --rejudge <results.json> [options]
  node scripts/eval-caption-models.mjs --self-test

Options:
  --images <dir>          Folder of .jpg/.jpeg/.png/.webp frames
  --hints <file>          Optional JSON mapping filename -> string[] of visible labels
                          (also auto-reads sidecar <basename>.txt comma-separated labels)
  --models <csv>          Ollama tags, or 'none' to skip (default: ${DEFAULT_OLLAMA_MODELS.join(',')})
  --ollama-url <url>      Ollama base URL (default: ${DEFAULT_OLLAMA_URL})
  --include-browser       Also try in-browser models (florence-2, smolvlm-500m, smolvlm-256m)
                          via @huggingface/transformers if installed in Node
  --browser-models <csv>  Subset of in-browser model keys (default: all)
  --transformers-path <p> Explicit path to @huggingface/transformers ESM entry
  --max-tokens <n>        Max output tokens (default: ${DEFAULT_MAX_TOKENS})
  --judge <mode>          auto | gemini | azure | none (default: auto)
  --judge-model <name>    Override Gemini model or Azure deployment
  --rejudge <file>        Re-score a prior results.json without re-running local models
  --out <dir>             Output directory (default: %TEMP%/PoWatch/caption-eval/<timestamp>)
  --self-test             Run built-in unit tests with no network calls
  -h, --help              Show this help
`.trim());
}

// ---------------------------------------------------------------------------
// Core helpers (pure, tested by --self-test)
// ---------------------------------------------------------------------------

/** Mirrors PoWatch.Shared.Services.CaptionParser.Prompt(visible). */
export function buildCaptionPrompt(visible = []) {
  const counts = new Map();
  for (const raw of visible) {
    const label = String(raw ?? '').trim();
    if (!label) continue;
    const key = label.toLowerCase();
    const entry = counts.get(key) ?? { label, count: 0 };
    entry.count++;
    counts.set(key, entry);
  }
  if (counts.size === 0) return INSTRUCTION;
  const parts = [...counts.values()]
    .sort((a, b) => (b.count - a.count) || (a.label < b.label ? -1 : a.label > b.label ? 1 : 0))
    .map((e) => (e.count === 1 ? e.label : `${e.label} x${e.count}`));
  return `${INSTRUCTION}\nVisible: ${parts.join(', ')}.`;
}

/** Deterministic PRNG (Mulberry32) seeded from a string hash. */
function hashString(str) {
  let h = 2166136261 >>> 0;
  for (let i = 0; i < str.length; i++) {
    h ^= str.charCodeAt(i);
    h = Math.imul(h, 16777619) >>> 0;
  }
  return h >>> 0;
}

function mulberry32(seed) {
  let a = seed >>> 0;
  return () => {
    a |= 0;
    a = (a + 0x6d2b79f5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

/** Deterministic Fisher-Yates shuffle returning anonymized Candidate A/B/... mapping. */
export function shuffleBlind(items, seedKey) {
  const arr = items.slice();
  const rng = mulberry32(hashString(seedKey));
  for (let i = arr.length - 1; i > 0; i--) {
    const j = Math.floor(rng() * (i + 1));
    [arr[i], arr[j]] = [arr[j], arr[i]];
  }
  return arr.map((item, idx) => ({
    label: `Candidate ${candidateCode(idx)}`,
    ...item,
  }));
}

function candidateCode(idx) {
  const letters = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ';
  if (idx < letters.length) return letters[idx];
  return `${letters[Math.floor(idx / 26) - 1]}${letters[idx % 26]}`;
}

export function percentile(values, p) {
  const nums = values.filter((v) => typeof v === 'number' && Number.isFinite(v)).sort((a, b) => a - b);
  if (nums.length === 0) return null;
  if (nums.length === 1) return Math.round(nums[0]);
  const rank = (p / 100) * (nums.length - 1);
  const lo = Math.floor(rank);
  const hi = Math.ceil(rank);
  const frac = rank - lo;
  return Math.round(nums[lo] + (nums[hi] - nums[lo]) * frac);
}

export function mean(values) {
  const nums = values.filter((v) => typeof v === 'number' && Number.isFinite(v));
  if (nums.length === 0) return null;
  return nums.reduce((a, b) => a + b, 0) / nums.length;
}

function parseJsonObject(raw) {
  let text = String(raw ?? '').trim();
  if (text.startsWith('```')) {
    const nl = text.indexOf('\n');
    const body = nl >= 0 ? text.slice(nl + 1) : text.slice(3);
    const end = body.lastIndexOf('```');
    text = (end >= 0 ? body.slice(0, end) : body).trim();
  }
  const firstBrace = text.indexOf('{');
  const lastBrace = text.lastIndexOf('}');
  if (firstBrace >= 0 && lastBrace > firstBrace) {
    text = text.slice(firstBrace, lastBrace + 1);
  }
  return JSON.parse(text);
}

function clampInt(value, lo, hi, fallback = null) {
  const n = Math.round(Number(value));
  if (!Number.isFinite(n)) return fallback;
  return Math.max(lo, Math.min(hi, n));
}

export function buildJudgePrompt(frameName, hints, blindCandidates) {
  const hintLine = hints.length > 0 ? hints.join(', ') : '(none)';
  const candidateLines = blindCandidates
    .map((c) => `- ${c.label}: ${JSON.stringify(c.caption)}`)
    .join('\n');
  return [
    'You are an impartial, strict vision-model evaluator for PoWatch, a privacy-first webcam stats app.',
    'Inspect the image carefully and score each anonymized caption candidate strictly against what is visibly present.',
    '',
    `Frame: ${frameName}`,
    `Detector hints: ${hintLine}`,
    '',
    'Candidates:',
    candidateLines,
    '',
    'Scoring rubric per candidate:',
    '- accuracy (integer 1-5): faithful to what is visibly in the image (5 = completely accurate, 1 = mostly wrong).',
    '- hallucination (boolean): true if it invents any unseen person, object, text, or action.',
    '- specificity (integer 1-5): concrete action/subject/objects vs vague filler.',
    '- conciseness (integer 1-5): clean single-sentence observation without echoing instructions.',
    '- ethicsOk (boolean): false if it infers race, ethnicity, nationality, trustworthiness, criminality, aggression, threat, IQ/competence, sexual orientation/protected identity, or health/disability/pregnancy/intoxication from faces.',
    '- rank (integer, 1 = best among candidates).',
    '- reason (short 1-line justification, <= 120 chars).',
    '',
    'Return ONLY valid JSON matching this exact shape:',
    '{"scores":{"Candidate A":{"accuracy":4,"hallucination":false,"specificity":4,"conciseness":5,"ethicsOk":true,"rank":1,"reason":"..."}}}',
  ].join('\n');
}

export function parseJudgeResponse(raw, blindCandidates) {
  const parsed = parseJsonObject(raw);
  const rawScores = parsed?.scores && typeof parsed.scores === 'object' ? parsed.scores : parsed;
  const byModel = {};
  for (const cand of blindCandidates) {
    const entry = rawScores?.[cand.label];
    if (!entry || typeof entry !== 'object') continue;
    byModel[cand.model] = {
      label: cand.label,
      accuracy: clampInt(entry.accuracy, 1, 5, null),
      hallucination: entry.hallucination === true,
      specificity: clampInt(entry.specificity, 1, 5, null),
      conciseness: clampInt(entry.conciseness, 1, 5, null),
      ethicsOk: entry.ethicsOk !== false,
      rank: clampInt(entry.rank, 1, Math.max(1, blindCandidates.length), null),
      reason: String(entry.reason ?? '').replace(/\s+/g, ' ').trim().slice(0, 140),
    };
  }
  return byModel;
}

// ---------------------------------------------------------------------------
// Image & hint loading
// ---------------------------------------------------------------------------

function loadImages(imagesDir, hintsFile) {
  if (!fs.existsSync(imagesDir)) throw new Error(`Images directory not found: ${imagesDir}`);
  let hintsMap = {};
  if (hintsFile) {
    if (!fs.existsSync(hintsFile)) throw new Error(`Hints file not found: ${hintsFile}`);
    hintsMap = JSON.parse(fs.readFileSync(hintsFile, 'utf8').replace(/^\uFEFF/, ''));
  }
  const entries = fs.readdirSync(imagesDir, { withFileTypes: true })
    .filter((d) => d.isFile() && IMAGE_EXTS.has(path.extname(d.name).toLowerCase()))
    .sort((a, b) => a.name.localeCompare(b.name));
  if (entries.length === 0) throw new Error(`No supported images (${[...IMAGE_EXTS].join(', ')}) found in ${imagesDir}`);

  return entries.map((d) => {
    const fullPath = path.join(imagesDir, d.name);
    const ext = path.extname(d.name).toLowerCase();
    const base = path.basename(d.name, ext);
    let hints = Array.isArray(hintsMap[d.name]) ? hintsMap[d.name].map(String)
      : Array.isArray(hintsMap[base]) ? hintsMap[base].map(String)
      : [];
    if (hints.length === 0) {
      const sidecar = path.join(imagesDir, `${base}.txt`);
      if (fs.existsSync(sidecar)) {
        hints = fs.readFileSync(sidecar, 'utf8')
          .split(/[,\r\n]+/)
          .map((s) => s.trim())
          .filter(Boolean);
      }
    }
    const bytes = fs.readFileSync(fullPath);
    return {
      name: d.name,
      path: fullPath,
      mime: MIME_BY_EXT[ext] ?? 'image/jpeg',
      base64: bytes.toString('base64'),
      bytes: bytes.length,
      hints,
      prompt: buildCaptionPrompt(hints),
    };
  });
}

// ---------------------------------------------------------------------------
// Ollama runner
// ---------------------------------------------------------------------------

async function getOllamaInstalled(ollamaUrl) {
  try {
    const res = await fetch(`${ollamaUrl}/api/tags`, { signal: AbortSignal.timeout(5000) });
    if (!res.ok) return { reachable: false, tags: new Set(), error: `HTTP ${res.status}` };
    const json = await res.json();
    const tags = new Set();
    for (const m of json?.models ?? []) {
      if (m.name) tags.add(m.name);
      if (m.model) tags.add(m.model);
    }
    return { reachable: true, tags, error: null };
  } catch (err) {
    return { reachable: false, tags: new Set(), error: String(err?.message ?? err) };
  }
}

function hasOllamaTag(tags, wanted) {
  if (tags.has(wanted)) return true;
  if (!wanted.includes(':') && tags.has(`${wanted}:latest`)) return true;
  return false;
}

async function ollamaSupportsThinking(ollamaUrl, model) {
  try {
    const res = await fetch(`${ollamaUrl}/api/show`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      signal: AbortSignal.timeout(5000),
      body: JSON.stringify({ model }),
    });
    if (!res.ok) return false;
    const json = await res.json();
    return Array.isArray(json?.capabilities) && json.capabilities.includes('thinking');
  } catch {
    return false;
  }
}

async function runOllamaOnFrames(ollamaUrl, model, frames, maxTokens) {
  const disableThinking = await ollamaSupportsThinking(ollamaUrl, model);
  if (disableThinking) console.log(`[ollama] ${model}: thinking capability detected; sending think: false`);
  const results = [];
  for (let i = 0; i < frames.length; i++) {
    const frame = frames[i];
    const started = performance.now();
    try {
      const res = await fetch(`${ollamaUrl}/api/chat`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        signal: AbortSignal.timeout(120_000),
        body: JSON.stringify({
          model,
          stream: false,
          keep_alive: '30m',
          ...(disableThinking ? { think: false } : {}),
          messages: [{ role: 'user', content: frame.prompt, images: [frame.base64] }],
          options: { temperature: 0, num_predict: maxTokens },
        }),
      });
      const latencyMs = Math.round(performance.now() - started);
      if (!res.ok) {
        const detail = (await res.json().catch(() => null))?.error ?? `HTTP ${res.status}`;
        results.push({
          frame: frame.name,
          raw: '',
          caption: '',
          activity: '',
          ok: false,
          reason: 'error',
          error: String(detail),
          latencyMs,
          cold: i === 0,
        });
        continue;
      }
      const json = await res.json();
      const raw = String(json?.message?.content ?? '').trim();
      const verdict = judgeCaption(raw, frame.prompt);
      results.push({
        frame: frame.name,
        raw,
        caption: verdict.ok ? verdict.caption : raw,
        activity: verdict.ok ? verdict.activity : '',
        ok: verdict.ok,
        reason: verdict.ok ? 'ok' : verdict.reason,
        error: null,
        latencyMs,
        cold: i === 0,
      });
    } catch (err) {
      results.push({
        frame: frame.name,
        raw: '',
        caption: '',
        activity: '',
        ok: false,
        reason: 'error',
        error: String(err?.message ?? err),
        latencyMs: Math.round(performance.now() - started),
        cold: i === 0,
      });
    }
  }
  return results;
}

// ---------------------------------------------------------------------------
// Optional in-browser models via @huggingface/transformers in Node
// ---------------------------------------------------------------------------

async function importTransformers(explicitPath) {
  const candidates = [
    explicitPath,
    process.env.TRANSFORMERS_JS_PATH || null,
    path.join(os.tmpdir(), 'PoWatch', 'hf-node', 'node_modules', '@huggingface', 'transformers', 'dist', 'transformers.node.mjs'),
  ].filter(Boolean);
  for (const candidate of candidates) {
    if (fs.existsSync(candidate)) {
      return import(pathToFileURL(candidate).href);
    }
  }
  return import('@huggingface/transformers');
}

async function runBrowserModelsOnFrames(frames, maxTokens, browserModelKeys = null, transformersPath = null) {
  let transformers;
  try {
    transformers = await importTransformers(transformersPath);
  } catch (err) {
    console.warn(`[browser] @huggingface/transformers could not be loaded (${err?.message ?? err}); skipping in-browser models.`);
    console.warn('[browser] To benchmark florence-2 / smolvlm-500m / smolvlm-256m offline, run in a temp folder:');
    console.warn('[browser]   npm --prefix "$env:TEMP\\PoWatch\\hf-node" install --no-audit --no-fund @huggingface/transformers');
    return [];
  }
  const { CAPTION_MODELS, loadProcessor, loadModel, prepareInputs, generateOptions, decodeGenerated } =
    await import(pathToFileURL(CAPTION_MODELS_MODULE).href);

  const selected = Object.entries(CAPTION_MODELS).filter(
    ([key]) => !browserModelKeys || browserModelKeys.length === 0 || browserModelKeys.includes(key),
  );
  const outputs = [];
  for (const [key, spec] of selected) {
    console.log(`[browser] Loading ${key} (${spec.id}) on cpu/q8...`);
    let processor;
    let model;
    try {
      processor = await loadProcessor(transformers, spec);
      model = await loadModel(transformers, spec, 'cpu', spec.wasm?.[0] ?? 'q8');
    } catch (err) {
      outputs.push({ model: key, backend: 'browser', status: 'error', error: String(err?.message ?? err), results: [] });
      continue;
    }
    const results = [];
    for (let i = 0; i < frames.length; i++) {
      const frame = frames[i];
      const started = performance.now();
      try {
        const image = await transformers.RawImage.read(frame.path);
        const inputs = await prepareInputs(processor, spec, image, frame.prompt);
        const generatedIds = await model.generate({ ...inputs, ...generateOptions(maxTokens) });
        const raw = decodeGenerated(processor, spec, generatedIds, inputs, image);
        const latencyMs = Math.round(performance.now() - started);
        const verdict = judgeCaption(raw, frame.prompt);
        results.push({
          frame: frame.name,
          raw,
          caption: verdict.ok ? verdict.caption : raw,
          activity: verdict.ok ? verdict.activity : '',
          ok: verdict.ok,
          reason: verdict.ok ? 'ok' : verdict.reason,
          error: null,
          latencyMs,
          cold: i === 0,
        });
      } catch (err) {
        results.push({
          frame: frame.name,
          raw: '',
          caption: '',
          activity: '',
          ok: false,
          reason: 'error',
          error: String(err?.message ?? err),
          latencyMs: Math.round(performance.now() - started),
          cold: i === 0,
        });
      }
    }
    try { await model.dispose?.(); } catch { /* ignore */ }
    outputs.push({ model: key, backend: 'browser', status: 'ok', error: null, results });
  }
  return outputs;
}

// ---------------------------------------------------------------------------
// LLM-as-a-Judge (Gemini / Azure OpenAI)
// ---------------------------------------------------------------------------

function readAppSettingsAzureDefaults() {
  try {
    const raw = fs.readFileSync(APPSETTINGS_PATH, 'utf8');
    const json = JSON.parse(raw);
    return {
      endpoint: json?.AzureOpenAi?.Endpoint || null,
      deployment: json?.AzureOpenAi?.DeploymentName || null,
    };
  } catch {
    return { endpoint: null, deployment: null };
  }
}

function resolveJudgeConfig(mode, modelOverride) {
  const hasGemini = !!process.env.GEMINI_API_KEY;
  const hasAzure = !!process.env.AZURE_OPENAI_API_KEY;
  let provider = mode;
  if (provider === 'auto') {
    provider = hasAzure ? 'azure' : hasGemini ? 'gemini' : 'none';
  }
  if (provider === 'none') return { provider: 'none', model: null, endpoint: null, apiKey: null };
  if (provider === 'gemini') {
    if (!hasGemini) throw new Error('GEMINI_API_KEY is not set (use --judge none or set GEMINI_API_KEY).');
    return {
      provider: 'gemini',
      model: modelOverride || DEFAULT_GEMINI_MODEL,
      endpoint: null,
      apiKey: process.env.GEMINI_API_KEY,
    };
  }
  if (provider === 'azure') {
    if (!hasAzure) throw new Error('AZURE_OPENAI_API_KEY is not set (use --judge none or set AZURE_OPENAI_API_KEY).');
    const defaults = readAppSettingsAzureDefaults();
    const endpoint = (process.env.AZURE_OPENAI_ENDPOINT || defaults.endpoint || '').replace(/\/+$/, '');
    const model = modelOverride || process.env.AZURE_OPENAI_DEPLOYMENT || defaults.deployment || '';
    if (!endpoint || !model) {
      throw new Error('Azure OpenAI judge requires AZURE_OPENAI_ENDPOINT and AZURE_OPENAI_DEPLOYMENT (or src/PoWatch.Api/appsettings.json).');
    }
    return { provider: 'azure', model, endpoint, apiKey: process.env.AZURE_OPENAI_API_KEY };
  }
  return { provider: 'none', model: null, endpoint: null, apiKey: null };
}

async function callGeminiJudge(cfg, frame, prompt) {
  const url = `https://generativelanguage.googleapis.com/v1beta/models/${encodeURIComponent(cfg.model)}:generateContent?key=${encodeURIComponent(cfg.apiKey)}`;
  const res = await fetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    signal: AbortSignal.timeout(60_000),
    body: JSON.stringify({
      contents: [{
        parts: [
          { text: prompt },
          { inlineData: { mimeType: frame.mime, data: frame.base64 } },
        ],
      }],
      generationConfig: {
        temperature: 0,
        responseMimeType: 'application/json',
      },
    }),
  });
  if (!res.ok) {
    const body = await res.text().catch(() => '');
    throw new Error(`Gemini HTTP ${res.status}: ${body.slice(0, 300)}`);
  }
  const json = await res.json();
  return json?.candidates?.[0]?.content?.parts?.[0]?.text ?? '';
}

async function callAzureJudge(cfg, frame, prompt) {
  const url = `${cfg.endpoint}/openai/deployments/${encodeURIComponent(cfg.model)}/chat/completions?api-version=2024-12-01-preview`;
  const dataUri = `data:${frame.mime};base64,${frame.base64}`;
  const res = await fetch(url, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      'api-key': cfg.apiKey,
    },
    signal: AbortSignal.timeout(60_000),
    body: JSON.stringify({
      temperature: 0,
      response_format: { type: 'json_object' },
      messages: [{
        role: 'user',
        content: [
          { type: 'text', text: prompt },
          { type: 'image_url', image_url: { url: dataUri } },
        ],
      }],
    }),
  });
  if (!res.ok) {
    const body = await res.text().catch(() => '');
    throw new Error(`Azure OpenAI HTTP ${res.status}: ${body.slice(0, 300)}`);
  }
  const json = await res.json();
  return json?.choices?.[0]?.message?.content ?? '';
}

async function runJudgeAcrossFrames(judgeCfg, data) {
  const judgeResults = {};
  for (const frameMeta of data.frames) {
    const candidates = [];
    for (const run of data.models) {
      if (run.status !== 'ok') continue;
      const r = run.results.find((x) => x.frame === frameMeta.name);
      if (!r || !r.raw) continue;
      candidates.push({ model: run.model, caption: r.caption || r.raw });
    }
    if (candidates.length === 0) continue;

    const blind = shuffleBlind(candidates, `${data.createdAt}:${frameMeta.name}`);
    const frameEntry = { blind, scores: {}, error: null };
    if (judgeCfg.provider !== 'none') {
      const prompt = buildJudgePrompt(frameMeta.name, frameMeta.hints, blind);
      const imagePath = frameMeta.path;
      if (!imagePath || !fs.existsSync(imagePath)) {
        frameEntry.error = `Image file unavailable for judge: ${imagePath}`;
      } else {
        const ext = path.extname(imagePath).toLowerCase();
        const frameData = {
          mime: frameMeta.mime || MIME_BY_EXT[ext] || 'image/jpeg',
          base64: fs.readFileSync(imagePath).toString('base64'),
        };
        try {
          const rawReply = judgeCfg.provider === 'gemini'
            ? await callGeminiJudge(judgeCfg, frameData, prompt)
            : await callAzureJudge(judgeCfg, frameData, prompt);
          frameEntry.scores = parseJudgeResponse(rawReply, blind);
          console.log(`[judge:${judgeCfg.provider}] Scored ${frameMeta.name} (${Object.keys(frameEntry.scores).length}/${blind.length} candidates)`);
        } catch (err) {
          frameEntry.error = String(err?.message ?? err);
          console.warn(`[judge:${judgeCfg.provider}] Failed on ${frameMeta.name}: ${frameEntry.error}`);
        }
      }
    }
    judgeResults[frameMeta.name] = frameEntry;
  }
  return judgeResults;
}

// ---------------------------------------------------------------------------
// Summary & report rendering
// ---------------------------------------------------------------------------

export function buildLeaderboard(data) {
  const rows = [];
  for (const run of data.models) {
    if (run.status !== 'ok') {
      rows.push({
        model: run.model,
        backend: run.backend,
        status: run.status,
        error: run.error,
        total: 0,
        passed: 0,
        passRate: null,
        rejections: {},
        coldMs: null,
        p50Ms: null,
        p95Ms: null,
        meanMs: null,
        avgAccuracy: null,
        avgSpecificity: null,
        avgConciseness: null,
        hallucinationRate: null,
        ethicsViolations: 0,
        wins: 0,
        judged: 0,
      });
      continue;
    }
    const rejections = {};
    let passed = 0;
    const steadyLatencies = [];
    let coldMs = null;
    for (const r of run.results) {
      if (r.ok) passed++;
      else rejections[r.reason] = (rejections[r.reason] ?? 0) + 1;
      if (r.cold) coldMs = r.latencyMs;
      else steadyLatencies.push(r.latencyMs);
    }
    const latencySource = steadyLatencies.length > 0 ? steadyLatencies : run.results.map((r) => r.latencyMs);
    const acc = [];
    const spec = [];
    const conc = [];
    let hallucinations = 0;
    let ethicsViolations = 0;
    let wins = 0;
    let judged = 0;
    for (const entry of Object.values(data.judging ?? {})) {
      const s = entry?.scores?.[run.model];
      if (!s) continue;
      judged++;
      if (s.accuracy != null) acc.push(s.accuracy);
      if (s.specificity != null) spec.push(s.specificity);
      if (s.conciseness != null) conc.push(s.conciseness);
      if (s.hallucination) hallucinations++;
      if (s.ethicsOk === false) ethicsViolations++;
      if (s.rank === 1) wins++;
    }
    rows.push({
      model: run.model,
      backend: run.backend,
      status: run.status,
      error: null,
      total: run.results.length,
      passed,
      passRate: run.results.length > 0 ? passed / run.results.length : null,
      rejections,
      coldMs,
      p50Ms: percentile(latencySource, 50),
      p95Ms: percentile(latencySource, 95),
      meanMs: mean(latencySource) != null ? Math.round(mean(latencySource)) : null,
      avgAccuracy: mean(acc),
      avgSpecificity: mean(spec),
      avgConciseness: mean(conc),
      hallucinationRate: judged > 0 ? hallucinations / judged : null,
      ethicsViolations,
      wins,
      judged,
    });
  }
  rows.sort((a, b) => {
    if (a.status === 'ok' && b.status !== 'ok') return -1;
    if (a.status !== 'ok' && b.status === 'ok') return 1;
    if ((b.avgAccuracy ?? -1) !== (a.avgAccuracy ?? -1)) return (b.avgAccuracy ?? -1) - (a.avgAccuracy ?? -1);
    if ((a.hallucinationRate ?? 2) !== (b.hallucinationRate ?? 2)) return (a.hallucinationRate ?? 2) - (b.hallucinationRate ?? 2);
    if ((b.passRate ?? -1) !== (a.passRate ?? -1)) return (b.passRate ?? -1) - (a.passRate ?? -1);
    return (a.p50Ms ?? Infinity) - (b.p50Ms ?? Infinity);
  });
  return rows;
}

const fmtPct = (v) => (v == null ? '—' : `${Math.round(v * 100)}%`);
const fmtNum = (v, digits = 2) => (v == null ? '—' : v.toFixed(digits));
const fmtMs = (v) => (v == null ? '—' : `${v} ms`);
const escMd = (s) => String(s ?? '').replace(/\|/g, '\\|').replace(/\r?\n/g, ' ');
const escHtml = (s) => String(s ?? '')
  .replace(/&/g, '&amp;')
  .replace(/</g, '&lt;')
  .replace(/>/g, '&gt;')
  .replace(/"/g, '&quot;')
  .replace(/'/g, '&#39;');

export function renderMarkdownReport(data, leaderboard) {
  const lines = [];
  lines.push('# PoWatch Caption Model Evaluation Report');
  lines.push('');
  lines.push(`- **Created:** ${data.createdAt}`);
  lines.push(`- **Frames:** ${data.frames.length}`);
  lines.push(`- **Max tokens:** ${data.maxTokens}`);
  lines.push(`- **Judge:** ${data.judge.provider}${data.judge.model ? ` (${data.judge.model})` : ''}`);
  lines.push('');
  lines.push('## Leaderboard');
  lines.push('');
  lines.push('| Model | Status | Pass Rate | Rejections | Cold ms | p50 ms | p95 ms | Judge Acc | Halluc. | Spec. | Ethics Flags | Wins |');
  lines.push('| --- | --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |');
  for (const row of leaderboard) {
    const rejText = Object.entries(row.rejections).map(([k, v]) => `${k}:${v}`).join(', ') || '—';
    const statusText = row.status === 'ok' ? 'ok' : `${row.status}${row.error ? ` (${escMd(row.error)})` : ''}`;
    lines.push(
      `| \`${escMd(row.model)}\` | ${statusText} | ${fmtPct(row.passRate)} | ${escMd(rejText)} | ${fmtMs(row.coldMs)} | ${fmtMs(row.p50Ms)} | ${fmtMs(row.p95Ms)} | ${fmtNum(row.avgAccuracy)} | ${fmtPct(row.hallucinationRate)} | ${fmtNum(row.avgSpecificity)} | ${row.ethicsViolations} | ${row.judged > 0 ? `${row.wins}/${row.judged}` : '—'} |`,
    );
  }
  lines.push('');

  const missing = data.models.filter((m) => m.status === 'missing');
  if (missing.length > 0) {
    lines.push('> **Missing Ollama models:** Run these commands to include them in the next benchmark:');
    lines.push('>');
    for (const m of missing) lines.push(`> \`ollama pull ${m.model}\``);
    lines.push('');
  }

  lines.push('## Per-Frame Side-by-Side Comparison');
  lines.push('');
  for (const frame of data.frames) {
    lines.push(`### ${frame.name}`);
    if (frame.hints.length > 0) lines.push(`- **Hints:** ${frame.hints.join(', ')}`);
    lines.push('');
    lines.push('| Model | Verdict | Latency | Judge | Caption |');
    lines.push('| --- | --- | ---: | --- | --- |');
    const judgeEntry = data.judging?.[frame.name];
    for (const run of data.models) {
      if (run.status !== 'ok') continue;
      const r = run.results.find((x) => x.frame === frame.name);
      if (!r) continue;
      const s = judgeEntry?.scores?.[run.model];
      const judgeText = s
        ? `acc ${s.accuracy ?? '—'}/5 · spec ${s.specificity ?? '—'}/5 · ${s.hallucination ? 'HALLUC' : 'clean'}${s.ethicsOk === false ? ' · ETHICS' : ''} · #${s.rank ?? '—'}`
        : '—';
      lines.push(
        `| \`${escMd(run.model)}\` | ${escMd(r.reason)} | ${r.latencyMs} ms | ${escMd(judgeText)} | ${escMd(r.caption || r.error || '')} |`,
      );
    }
    lines.push('');
  }

  lines.push('## Blind Human Review');
  lines.push('');
  lines.push('Score each candidate without seeing which model wrote it, then expand the key below.');
  lines.push('');
  const keyRows = [];
  for (const frame of data.frames) {
    const entry = data.judging?.[frame.name];
    if (!entry?.blind?.length) continue;
    lines.push(`### ${frame.name}`);
    for (const cand of entry.blind) {
      lines.push(`- **${cand.label}:** ${cand.caption}`);
      keyRows.push(`| ${escMd(frame.name)} | ${cand.label} | \`${escMd(cand.model)}\` |`);
    }
    lines.push('');
  }
  lines.push('<details><summary>Reveal Model Key</summary>');
  lines.push('');
  lines.push('| Frame | Candidate | Model |');
  lines.push('| --- | --- | --- |');
  lines.push(...keyRows);
  lines.push('');
  lines.push('</details>');
  lines.push('');
  return lines.join('\n');
}

export function renderHtmlReport(data, leaderboard) {
  const thumbData = new Map();
  for (const frame of data.frames) {
    if (frame.path && fs.existsSync(frame.path)) {
      const mime = frame.mime || MIME_BY_EXT[path.extname(frame.path).toLowerCase()] || 'image/jpeg';
      const b64 = fs.readFileSync(frame.path).toString('base64');
      thumbData.set(frame.name, `data:${mime};base64,${b64}`);
    }
  }

  const leaderRows = leaderboard.map((row) => {
    const rej = Object.entries(row.rejections).map(([k, v]) => `${k}:${v}`).join(', ') || '—';
    return `<tr>
      <td><code>${escHtml(row.model)}</code></td>
      <td>${escHtml(row.status)}</td>
      <td class="num">${fmtPct(row.passRate)}</td>
      <td>${escHtml(rej)}</td>
      <td class="num">${fmtMs(row.coldMs)}</td>
      <td class="num">${fmtMs(row.p50Ms)}</td>
      <td class="num">${fmtMs(row.p95Ms)}</td>
      <td class="num">${fmtNum(row.avgAccuracy)}</td>
      <td class="num">${fmtPct(row.hallucinationRate)}</td>
      <td class="num">${fmtNum(row.avgSpecificity)}</td>
      <td class="num">${row.ethicsViolations}</td>
      <td class="num">${row.judged > 0 ? `${row.wins}/${row.judged}` : '—'}</td>
    </tr>`;
  }).join('\n');

  const frameSections = data.frames.map((frame) => {
    const thumb = thumbData.get(frame.name);
    const judgeEntry = data.judging?.[frame.name];
    const cards = (judgeEntry?.blind ?? []).map((cand) => {
      const run = data.models.find((m) => m.model === cand.model);
      const r = run?.results.find((x) => x.frame === frame.name);
      const s = judgeEntry?.scores?.[cand.model];
      const badgeClass = r?.ok ? 'badge-ok' : 'badge-warn';
      return `<article class="card">
        <header>
          <span class="cand-blind">${escHtml(cand.label)}</span>
          <span class="cand-real"><code>${escHtml(cand.model)}</code></span>
          <span class="badge ${badgeClass}">${escHtml(r?.reason ?? 'ok')}</span>
          <span class="meta">${r ? `${r.latencyMs} ms` : ''}</span>
        </header>
        <p class="caption">${escHtml(cand.caption)}</p>
        ${s ? `<p class="judge">Acc ${s.accuracy ?? '—'}/5 · Spec ${s.specificity ?? '—'}/5 · Conc ${s.conciseness ?? '—'}/5 · ${s.hallucination ? '<strong class="bad">Hallucination</strong>' : 'Clean'}${s.ethicsOk === false ? ' · <strong class="bad">Ethics flag</strong>' : ''} · Rank #${s.rank ?? '—'}${s.reason ? ` — ${escHtml(s.reason)}` : ''}</p>` : ''}
      </article>`;
    }).join('\n');
    return `<section class="frame">
      <div class="frame-head">
        ${thumb ? `<img src="${thumb}" alt="${escHtml(frame.name)}" />` : ''}
        <div>
          <h3>${escHtml(frame.name)}</h3>
          <p class="meta">Hints: ${escHtml(frame.hints.join(', ') || '(none)')}</p>
        </div>
      </div>
      <div class="cards">${cards}</div>
    </section>`;
  }).join('\n');

  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>PoWatch Caption Model Eval</title>
<style>
  :root { color-scheme: light dark; --bg: #f6f7fb; --surface: #ffffff; --text: #151823; --muted: #5b6275; --border: #dce0ea; --accent: #4f46e5; --ok: #15803d; --warn: #b45309; --bad: #b91c1c; }
  @media (prefers-color-scheme: dark) {
    :root { --bg: #0f1117; --surface: #171a24; --text: #e9ecf4; --muted: #9aa3b8; --border: #2a3040; --accent: #818cf8; --ok: #4ade80; --warn: #fbbf24; --bad: #f87171; }
  }
  * { box-sizing: border-box; }
  body { margin: 0; font-family: Inter, system-ui, sans-serif; background: var(--bg); color: var(--text); line-height: 1.45; }
  main { max-width: 1200px; margin: 0 auto; padding: 24px; }
  header.top { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 20px; }
  h1, h2, h3 { margin: 0 0 8px; }
  .meta { color: var(--muted); font-size: 0.85rem; margin: 0; }
  button.toggle { background: var(--accent); color: #fff; border: 0; border-radius: 8px; padding: 9px 14px; font-weight: 600; cursor: pointer; }
  .table-wrap { overflow-x: auto; background: var(--surface); border: 1px solid var(--border); border-radius: 12px; margin-bottom: 24px; }
  table { width: 100%; border-collapse: collapse; font-size: 0.9rem; }
  th, td { padding: 10px 12px; border-bottom: 1px solid var(--border); text-align: left; white-space: nowrap; }
  td.num, th.num { text-align: right; }
  tr:last-child td { border-bottom: 0; }
  .frame { background: var(--surface); border: 1px solid var(--border); border-radius: 12px; padding: 16px; margin-bottom: 18px; }
  .frame-head { display: flex; gap: 14px; align-items: center; margin-bottom: 12px; }
  .frame-head img { width: 120px; height: 68px; object-fit: cover; border-radius: 8px; border: 1px solid var(--border); }
  .cards { display: grid; grid-template-columns: repeat(auto-fit, minmax(260px, 1fr)); gap: 12px; }
  .card { border: 1px solid var(--border); border-radius: 10px; padding: 12px; background: var(--bg); }
  .card header { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin-bottom: 6px; font-size: 0.85rem; }
  .caption { margin: 6px 0; font-size: 0.95rem; }
  .judge { margin: 6px 0 0; font-size: 0.8rem; color: var(--muted); }
  .badge { padding: 2px 7px; border-radius: 999px; font-size: 0.72rem; font-weight: 600; border: 1px solid var(--border); }
  .badge-ok { color: var(--ok); }
  .badge-warn { color: var(--warn); }
  .bad { color: var(--bad); }
  body.blind .cand-real, body.blind .leaderboard-section, body.blind .judge { display: none; }
  body:not(.blind) .cand-blind { display: none; }
</style>
</head>
<body class="blind">
<main>
  <header class="top">
    <div>
      <h1>PoWatch Caption Model Eval</h1>
      <p class="meta">Created ${escHtml(data.createdAt)} · ${data.frames.length} frames · Judge: ${escHtml(data.judge.provider)}${data.judge.model ? ` (${escHtml(data.judge.model)})` : ''}</p>
    </div>
    <button class="toggle" id="modeToggle" type="button">Reveal models &amp; scores</button>
  </header>
  <section class="leaderboard-section">
    <h2>Leaderboard</h2>
    <div class="table-wrap">
      <table>
        <thead>
          <tr><th>Model</th><th>Status</th><th class="num">Pass</th><th>Rejections</th><th class="num">Cold</th><th class="num">p50</th><th class="num">p95</th><th class="num">Acc</th><th class="num">Halluc.</th><th class="num">Spec.</th><th class="num">Ethics</th><th class="num">Wins</th></tr>
        </thead>
        <tbody>${leaderRows}</tbody>
      </table>
    </div>
  </section>
  <h2>Frames</h2>
  ${frameSections}
</main>
<script>
  const btn = document.getElementById('modeToggle');
  btn.addEventListener('click', () => {
    const blind = document.body.classList.toggle('blind');
    btn.textContent = blind ? 'Reveal models & scores' : 'Switch to blind review';
  });
</script>
</body>
</html>`;
}

function writeReports(outDir, data) {
  fs.mkdirSync(outDir, { recursive: true });
  const leaderboard = buildLeaderboard(data);
  const resultsPath = path.join(outDir, 'results.json');
  const mdPath = path.join(outDir, 'report.md');
  const htmlPath = path.join(outDir, 'report.html');
  fs.writeFileSync(resultsPath, JSON.stringify(data, null, 2), 'utf8');
  fs.writeFileSync(mdPath, renderMarkdownReport(data, leaderboard), 'utf8');
  fs.writeFileSync(htmlPath, renderHtmlReport(data, leaderboard), 'utf8');
  return { resultsPath, mdPath, htmlPath, leaderboard };
}

function defaultOutDir() {
  const stamp = new Date().toISOString().replace(/[:.]/g, '-').slice(0, 19);
  return path.join(os.tmpdir(), 'PoWatch', 'caption-eval', stamp);
}

// ---------------------------------------------------------------------------
// Self-test (deterministic, zero network)
// ---------------------------------------------------------------------------

function runSelfTest() {
  // 1. Prompt builder matches CaptionParser.Prompt
  assert.equal(buildCaptionPrompt([]), INSTRUCTION);
  assert.equal(
    buildCaptionPrompt(['cup', 'person', 'Person', 'laptop']),
    `${INSTRUCTION}\nVisible: person x2, cup, laptop.`,
  );

  // 2. judgeCaption integration from PoWatch client module
  const ok = judgeCaption('A person sits at a desk typing on a laptop.', buildCaptionPrompt(['person', 'laptop']));
  assert.equal(ok.ok, true);
  assert.equal(judgeCaption('', INSTRUCTION).reason, 'empty');
  assert.equal(judgeCaption('unanswerable', INSTRUCTION).reason, 'low-quality');
  assert.equal(judgeCaption('Describe what is happening in this scene.', INSTRUCTION).reason, 'echo');
  assert.equal(judgeCaption('A person sits on the', INSTRUCTION).reason, 'incomplete');
  assert.equal(judgeCaption('Two people are in this scene.', INSTRUCTION).ok, true);

  // 3. Percentile & mean math
  assert.equal(percentile([], 50), null);
  assert.equal(percentile([100], 95), 100);
  assert.equal(percentile([100, 200, 300, 400, 500], 50), 300);
  assert.equal(percentile([100, 200, 300, 400, 500], 95), 480);
  assert.equal(mean([2, 4, 6]), 4);

  // 4. Deterministic blind shuffle
  const cands = [
    { model: 'm1', caption: 'Cap 1' },
    { model: 'm2', caption: 'Cap 2' },
    { model: 'm3', caption: 'Cap 3' },
  ];
  const s1 = shuffleBlind(cands, 'seed-a');
  const s2 = shuffleBlind(cands, 'seed-a');
  assert.deepEqual(s1, s2);
  assert.deepEqual(s1.map((x) => x.label), ['Candidate A', 'Candidate B', 'Candidate C']);
  assert.deepEqual(new Set(s1.map((x) => x.model)), new Set(['m1', 'm2', 'm3']));

  // 5. Judge JSON parsing & privacy flag preservation
  const fakeJson = '```json\n' + JSON.stringify({
    scores: {
      'Candidate A': { accuracy: 5, hallucination: false, specificity: 4, conciseness: 5, ethicsOk: true, rank: 1, reason: 'Accurate.' },
      'Candidate B': { accuracy: 2, hallucination: true, specificity: 2, conciseness: 4, ethicsOk: false, rank: 2, reason: 'Invented trait.' },
      'Candidate C': { accuracy: 4, hallucination: false, specificity: 3, conciseness: 5, ethicsOk: true, rank: 2, reason: 'Solid.' },
    },
  }) + '\n```';
  const parsed = parseJudgeResponse(fakeJson, s1);
  assert.equal(parsed[s1[0].model].accuracy, 5);
  assert.equal(parsed[s1[1].model].hallucination, true);
  assert.equal(parsed[s1[1].model].ethicsOk, false);

  // 6. Report rendering to temp dir
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'powatch-eval-selftest-'));
  try {
    const sample = {
      createdAt: '2026-12-26T15:00:00.000Z',
      maxTokens: 32,
      judge: { provider: 'gemini', model: DEFAULT_GEMINI_MODEL },
      frames: [{ name: 'desk.jpg', path: '', mime: 'image/jpeg', hints: ['person', 'laptop'], prompt: buildCaptionPrompt(['person', 'laptop']) }],
      models: [
        {
          model: 'minicpm-v',
          backend: 'ollama',
          status: 'ok',
          error: null,
          results: [{ frame: 'desk.jpg', raw: 'A person types at a desk.', caption: 'A person types at a desk.', activity: 'A person types at a desk', ok: true, reason: 'ok', error: null, latencyMs: 420, cold: true }],
        },
        {
          model: 'qwen3-vl:8b-instruct',
          backend: 'ollama',
          status: 'missing',
          error: 'Not pulled locally',
          results: [],
        },
      ],
      judging: {
        'desk.jpg': {
          blind: [{ label: 'Candidate A', model: 'minicpm-v', caption: 'A person types at a desk.' }],
          scores: { 'minicpm-v': { label: 'Candidate A', accuracy: 5, hallucination: false, specificity: 4, conciseness: 5, ethicsOk: true, rank: 1, reason: 'Clear.' } },
          error: null,
        },
      },
    };
    const out = writeReports(tmpDir, sample);
    assert.ok(fs.existsSync(out.resultsPath));
    assert.ok(fs.existsSync(out.mdPath));
    assert.ok(fs.existsSync(out.htmlPath));
    const md = fs.readFileSync(out.mdPath, 'utf8');
    assert.match(md, /ollama pull qwen3-vl:8b-instruct/);
    assert.match(md, /Reveal Model Key/);
    const html = fs.readFileSync(out.htmlPath, 'utf8');
    assert.match(html, /class="blind"/);
    assert.match(html, /Reveal models &amp; scores/);
    assert.equal(out.leaderboard[0].model, 'minicpm-v');
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
  console.log('eval-caption-models self-test: PASS (6/6 checks)');
}

// ---------------------------------------------------------------------------
// Main
// ---------------------------------------------------------------------------

async function main() {
  const args = parseArgs(process.argv.slice(2));
  if (args.help) {
    printHelp();
    return;
  }
  if (args.selfTest) {
    runSelfTest();
    return;
  }

  const judgeCfg = resolveJudgeConfig(args.judge, args.judgeModel);
  const outDir = args.out || defaultOutDir();

  if (args.rejudge) {
    const data = JSON.parse(fs.readFileSync(args.rejudge, 'utf8').replace(/^\uFEFF/, ''));
    data.judge = { provider: judgeCfg.provider, model: judgeCfg.model };
    data.judging = await runJudgeAcrossFrames(judgeCfg, data);
    const { resultsPath, mdPath, htmlPath } = writeReports(outDir, data);
    console.log(`Rejudged report written:\n  ${mdPath}\n  ${htmlPath}\n  ${resultsPath}`);
    return;
  }

  if (!args.images) {
    printHelp();
    throw new Error('Provide --images <dir>, --rejudge <results.json>, or --self-test.');
  }

  const frames = loadImages(args.images, args.hints);
  console.log(`Loaded ${frames.length} frame(s) from ${args.images}`);

  const models = [];
  if (args.models.length > 0) {
    const ollama = await getOllamaInstalled(args.ollamaUrl);
    if (!ollama.reachable) {
      console.warn(`[ollama] Not reachable at ${args.ollamaUrl}: ${ollama.error}`);
      for (const tag of args.models) {
        models.push({ model: tag, backend: 'ollama', status: 'unreachable', error: ollama.error, results: [] });
      }
    } else {
      for (const tag of args.models) {
        if (!hasOllamaTag(ollama.tags, tag)) {
          console.warn(`[ollama] Missing '${tag}' — run: ollama pull ${tag}`);
          models.push({ model: tag, backend: 'ollama', status: 'missing', error: 'Not pulled locally', results: [] });
          continue;
        }
        console.log(`[ollama] Running ${tag} on ${frames.length} frame(s)...`);
        const results = await runOllamaOnFrames(args.ollamaUrl, tag, frames, args.maxTokens);
        const passed = results.filter((r) => r.ok).length;
        console.log(`[ollama] ${tag}: ${passed}/${results.length} passed judgeCaption()`);
        models.push({ model: tag, backend: 'ollama', status: 'ok', error: null, results });
      }
    }
  }

  if (args.includeBrowser) {
    const browserRuns = await runBrowserModelsOnFrames(frames, args.maxTokens, args.browserModels, args.transformersPath);
    models.push(...browserRuns);
  }

  const data = {
    createdAt: new Date().toISOString(),
    maxTokens: args.maxTokens,
    judge: { provider: judgeCfg.provider, model: judgeCfg.model },
    frames: frames.map(({ name, path: filePath, mime, hints, prompt }) => ({ name, path: filePath, mime, hints, prompt })),
    models,
    judging: {},
  };
  data.judging = await runJudgeAcrossFrames(judgeCfg, data);

  const { resultsPath, mdPath, htmlPath } = writeReports(outDir, data);
  console.log(`\nDone! Judge: ${judgeCfg.provider}${judgeCfg.model ? ` (${judgeCfg.model})` : ''}`);
  console.log(`  Markdown: ${mdPath}`);
  console.log(`  HTML:     ${htmlPath}`);
  console.log(`  JSON:     ${resultsPath}`);
}

main().catch((err) => {
  console.error(`Error: ${err?.message ?? err}`);
  process.exit(1);
});
