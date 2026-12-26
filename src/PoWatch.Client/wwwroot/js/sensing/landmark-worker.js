// Runs one MediaPipe landmarker on the frames an overlay hands it, picked by the message's `task`
// ('face' or 'body', or `?task=` for backwards compatibility):
//   face  Face Landmarker (face-overlay.js): 478 points per face, normalised to the frame, and five
//         blendshape scores (smile, brow down, blink, jaw open, eyes wide).
//   body  Pose Landmarker (body-overlay.js): 33 body points per person (shoulders to toes) with a
//         visibility, plus the same 33 in metres around the hips ("world" points), which keep their depth
//         so a slump towards the camera can be seen. The lite model by default; the message's
//         `model: 'full'` (full-body capture) loads the larger, steadier one, one person only.
// The runtime is self-hosted under wwwroot/lib/mediapipe-1.2.3/ (same-origin for COEP module workers).
import { FaceLandmarker, PoseLandmarker, FilesetResolver } from '../../lib/mediapipe-1.2.3/vision_bundle.mjs';

// MediaPipe's wasm prints its INFO-level lines ("INFO: Created TensorFlow Lite XNNPACK delegate for CPU.")
// on stderr, which the browser shows as console.error, and it has no setting to stop them. This worker
// runs nothing else, so a line starting "INFO: " is dropped here; every real error still shows.
const consoleError = console.error.bind(console);
console.error = (...args) => {
  if (typeof args[0] === 'string' && args[0].startsWith('INFO: ')) return;
  consoleError(...args);
};

const WASM = new URL('../../lib/mediapipe-1.2.3/wasm', import.meta.url).href;
const MODELS = 'https://storage.googleapis.com/mediapipe-models';

const TASKS = {
  face: {
    create: (fileset) => FaceLandmarker.createFromOptions(fileset, {
      baseOptions: { modelAssetPath: `${MODELS}/face_landmarker/face_landmarker/float16/1/face_landmarker.task`, delegate: 'GPU' },
      runningMode: 'VIDEO',
      numFaces: 4,
      outputFaceBlendshapes: true,
    }),
    read: (result) => ({
      faces: (result.faceLandmarks ?? []).map((points) => points.map((p) => [p.x, p.y, p.z ?? 0])),
      blendshapes: (result.faceBlendshapes ?? []).map((b) => {
        const cats = b.categories ?? [];
        const map = Object.create(null);
        let energySum = 0;
        let energyCount = 0;
        let activeAuCount = 0;
        for (const c of cats) {
          map[c.categoryName] = c.score;
          if (c.categoryName !== '_neutral') {
            energySum += c.score * c.score;
            energyCount++;
            if (c.score >= 0.25) activeAuCount++;
          }
        }
        const avg = (left, right) => ((map[left] ?? 0) + (map[right] ?? 0)) * 0.5;
        const cheekEyeSquint = ((map['cheekSquintLeft'] ?? 0) + (map['cheekSquintRight'] ?? 0)
          + (map['eyeSquintLeft'] ?? 0) + (map['eyeSquintRight'] ?? 0)) * 0.25;
        const activityEnergy = energyCount > 0 ? Math.sqrt(energySum / energyCount) : 0;
        const lookH = ((map['eyeLookOutLeft'] ?? 0) + (map['eyeLookInRight'] ?? 0)
          - (map['eyeLookInLeft'] ?? 0) - (map['eyeLookOutRight'] ?? 0)) * 0.5;
        const lookV = ((map['eyeLookDownLeft'] ?? 0) + (map['eyeLookDownRight'] ?? 0)
          - (map['eyeLookUpLeft'] ?? 0) - (map['eyeLookUpRight'] ?? 0)) * 0.5;
        return [
          avg('mouthSmileLeft', 'mouthSmileRight'),
          avg('browDownLeft', 'browDownRight'),
          avg('eyeBlinkLeft', 'eyeBlinkRight'),
          map['jawOpen'] ?? 0,
          avg('eyeWideLeft', 'eyeWideRight'),
          cheekEyeSquint,
          map['mouthSmileLeft'] ?? 0,
          map['mouthSmileRight'] ?? 0,
          map['eyeBlinkLeft'] ?? 0,
          map['eyeBlinkRight'] ?? 0,
          map['browOuterUpLeft'] ?? 0,
          map['browOuterUpRight'] ?? 0,
          map['browInnerUp'] ?? 0,
          map['mouthPucker'] ?? 0,
          map['cheekPuff'] ?? 0,
          activityEnergy,
          lookH,
          lookV,
          avg('noseSneerLeft', 'noseSneerRight'),
          avg('mouthFrownLeft', 'mouthFrownRight'),
          avg('mouthPressLeft', 'mouthPressRight'),
          avg('mouthStretchLeft', 'mouthStretchRight'),
          avg('mouthUpperUpLeft', 'mouthUpperUpRight'),
          avg('mouthLowerDownLeft', 'mouthLowerDownRight'),
          map['mouthFunnel'] ?? 0,
          avg('mouthRollLower', 'mouthRollUpper'),
          Math.max(map['jawForward'] ?? 0, map['jawLeft'] ?? 0, map['jawRight'] ?? 0),
          activeAuCount,
        ];
      }),
    }),
    empty: { faces: [] },
  },
  body: {
    create: (fileset, model) => PoseLandmarker.createFromOptions(fileset, {
      baseOptions: {
        modelAssetPath: model === 'full'
          ? `${MODELS}/pose_landmarker/pose_landmarker_full/float16/1/pose_landmarker_full.task`
          : `${MODELS}/pose_landmarker/pose_landmarker_lite/float16/1/pose_landmarker_lite.task`,
        delegate: 'GPU',
      },
      runningMode: 'VIDEO',
      numPoses: model === 'full' ? 1 : 3,
    }),
    read: (result) => {
      const world = result.worldLandmarks ?? [];
      return {
        bodies: (result.landmarks ?? []).map((points, i) => ({
          points: points.map((p) => [p.x, p.y, p.visibility ?? 0]),
          world: (world[i] ?? []).map((p) => [p.x, p.y, p.z]),
        })),
      };
    },
    empty: { bodies: [] },
  },
};

let task = TASKS[new URL(self.location.href).searchParams.get('task')] ?? null;
/** The model variant, fixed by the first message that names one (a change of model is a new worker). */
let model = null;
let _landmarker = null;
let _loading = null;
let _lastAt = 0;

function load() {
  _loading ??= (async () => {
    // `true` picks the ES-module loader (vision_wasm_module_internal.*): this is a module worker, where
    // the classic loader is import()ed, keeps ModuleFactory to itself, and every frame fails with
    // "ModuleFactory not set." Only the module pair is vendored.
    const fileset = await FilesetResolver.forVisionTasks(WASM, true);
    return task.create(fileset, model);
  })().catch((err) => {
    // A failed download is not remembered: the next frame tries again, as the detector does.
    _loading = null;
    throw err;
  });
  return _loading;
}

self.onmessage = async (event) => {
  const { bitmap, at, task: taskName, model: modelName } = event.data ?? {};
  if (!task && taskName && TASKS[taskName]) task = TASKS[taskName];
  model ??= modelName ?? 'lite';
  if (!bitmap) return;
  try {
    if (!task) throw new Error('Unknown landmark task');
    _landmarker ??= await load();
    // MediaPipe wants a strictly increasing timestamp; a throttled tab can hand us the same one twice.
    _lastAt = Math.max(at | 0, _lastAt + 1);
    const started = performance.now();
    const result = _landmarker.detectForVideo(bitmap, _lastAt);
    // Points are normalised to each side; the page needs the frame's shape to make lengths compare.
    self.postMessage({ ...task.read(result), aspect: bitmap.height / bitmap.width, latencyMs: Math.round(performance.now() - started) });
  } catch (err) {
    self.postMessage({ ...(task?.empty ?? {}), error: String(err?.message ?? err) });
  } finally {
    bitmap.close();
  }
};
