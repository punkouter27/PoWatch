# PoWatch

PoWatch is a fun, stat-heavy webcam observer. Point a camera at anything, press Start, walk away, and
come back to a nerdy statistical picture of what happened: presence, motion, space, objects, recurring
"regulars", time patterns, anomalies, environment, captions, and pipeline telemetry. The
app runs as a hosted Blazor WebAssembly client served by `PoWatch.Api`; the API owns authentication,
storage, telemetry, diagnostics, and vertical feature endpoints.

The browser runs the sensing locally (pixel metrics, an object detector, and a small vision-language
model) against the device camera. Frames never leave the device except chosen highlight snapshots.
Compact 10-second ticks are posted through the BFF boundary, stored in Azure Table Storage (`powatchsa2`
both locally via `az login` / `DefaultAzureCredential` and in Azure via Managed Identity — never Azurite),
and rolled up into minute/hour/day/all-time stats.

PoWatch observes; it does not converse. Recurring people, pets and objects are recognised by look
("Person 3", "Cat 1"). On `/people` you can name a face-matched person, and each one gets a profile
page (`/people/{id}`) with daily trends, days off their own usual, when they are around, what they do,
and who they are with.
Face readings stop at what the camera can see. The app never guesses race, ethnicity or nationality;
trustworthiness; criminality, aggression or threat; intelligence or competence; sexual orientation or
other protected identity; or health (illness or depression, neurodivergence, disability, pregnancy,
drugs or alcohol) from a face, on the device or anywhere else. Physiognomy and phrenology are debunked
science, and criminality, intelligence or identity classifiers only pick up lighting, expression and
policing artifacts, so such outputs would be discrimination rather than measurement.

Never inferred, with the reason each one is off limits:

- **Race, Ethnicity, or Nationality Classification:** Treats socially defined categories as biological
  facial traits, fails badly across lighting and mixed heritage, and enables discriminatory profiling.
- **Criminality, Aggression, or Threat Scoring:** Modern physiognomy/phrenology—scientifically
  debunked, and models trained on mugshots only learn dataset artifacts (lighting, expression, policing bias).
- **Intelligence (IQ) or Competence Estimation:** Zero valid connection between facial proportions and
  cognitive ability; using it for screening or ranking is outright discrimination.
- **Sexual Orientation or Protected Identity Inference:** Invasive profiling of private, protected
  traits; classifiers only latch onto grooming, lighting, or expression stereotypes and create serious
  safety risks.
- **Health, Disability, Pregnancy, or Intoxication Diagnosis:** Guessing illness, depression,
  autism/neurodivergence, disability, pregnancy, or alcohol/drug use from a webcam is inaccurate,
  stigmatizing, and strays into unregulated medical diagnosis.
There is no Ask box: the app tells you what happened, it does not answer questions.

## Alerts, briefing, postcard and weather

- **Alerts in plain words** (Settings → Recording → Alerts): "a dog between 6 and 8pm". Common sentences are
  read on the device; only the rest go to a model (the chosen one, else Azure), once. Rules then run free in
  the browser. A rule is a thing the detector knows plus hours of the day.
- **Listen to a day** (Journal): an Azure voice (`AzureOpenAi:SpeechDeployment`), else the browser's own.
- **Weekly postcard** (Journal → week): numbers from the week, art painted on request from those numbers only
  (`AzureOpenAi:ImageDeployment`; never a camera frame), Share, and, once `Email:Endpoint` and `Email:Sender`
  name an Azure Communication Services resource, a Monday email to your own sign-in address.
- **Weather and daylight** (Journal → Explore patterns): name a city; Open-Meteo (free, no key) is compared
  with the last 60 days.

## Camera effects, 3D and sound

- **View menu** on the camera: motion smoke, glass lenses on detections, ghost mode (a smoke silhouette instead
  of you) and a draggable privacy curtain. They change the screen only; while ghost or curtain is on, highlight
  moments are kept without a picture. Effects slow themselves down when detection needs the GPU.
- **Focus** gives a big picture with three readouts and a side drawer; **Show companion** adds a soft creature
  that naps and perks up with the room.
- **Journal**: replay a day in a 3D room, grow a terrarium from its numbers (saves `.glb`), view a snapshot in
  3D (on-device depth model, downloaded once), and time-lapses have a synthesised **Sound of the day**.
- Pets and wildlife get synthesised **animal voices** when they arrive or move (Settings → Preferences).
- 3D assets are built by `scripts/blender/build_assets.py`; editable `.blend` files are in `assets/blender/`.

**Full-body capture (motion capture for games).** Settings → Recording → *Full-body capture* (needs
Posture; off by default). While a session runs, the larger MediaPipe pose model follows one person at up
to ~30 fps; a label over the camera says whether it is capturing or what is out of view (stand back so
shoulders to feet show). Frames with the whole body in view are kept in this browser only (IndexedDB
`powatch-mocap`, 7 days, about four hours at most) and never uploaded. In the Journal replay those
stretches are green along the track; pick a take, trim its start and end (slider, or the playhead's
minute), preview it, and export:

- **BVH** (centimetres, 30 fps, Mixamo bone names) for Blender, MotionBuilder, Cascadeur, or Unity/Unreal via Blender.
- **GLB mannequin**: the skeleton with a simple skinned body and the take as an animation.
- **On my character (.glb)**: a self-contained rigged `.glb` (Mixamo, Unreal, VRM, Blender `upper_arm.L`-style
  names) gets the take added as the animation "PoWatch mocap"; its rest pose (T or A) and facing are matched.
  FBX: import the GLB or BVH into Blender and export FBX from there.

One webcam limits it: depth is the weakest axis, fingers are not tracked, and root height comes from the
feet, so jumps flatten. The maths is `wwwroot/js/mocap-solve.js` and `mocap-glb.js`, tested by
`node scripts/mocap.test.cjs`.

### Phone sensor (`src/PoWatch.Mobile`)

A native .NET MAUI app (Android/iOS; not in `PoWatch.slnx`, manual CI dispatch only) turns a phone — an old
one on a shelf is the point — into the same sensor, posting the same ticks:

- **Native camera + on-device ML.** Camera2 (Android) / AVCapture (iOS) frames go through a C# port
  of the web pixel layer (16×9 grid, threshold 28, Rec.709 luma, 4-bit palette) and the same detector,
  RF-DETR nano int8 (`onnx-community/rfdetr_nano-ONNX`, downloaded once, ~29 MB, resumable) on ONNX
  Runtime (`Microsoft.ML.OnnxRuntime`) with NNAPI / Core ML when the phone has them; same 0.5
  threshold, COCO labels and colour signature, then the shared `CentroidTracker`, `TickBatcher` and
  `HighlightRules`. Highlights upload a snapshot like the web; regulars are observed the same way.
  Posture (ViTPose) and captions (VLM) are not on the phone yet, so those tick fields stay empty.
- **Sensor mode.** Android runs observing as a camera + microphone foreground service with a
  partial wake lock (screen off; Stop is on the notification); iOS keeps the screen on, dimmed. A
  near-black dim screen, keep-screen-on switch, and the detector slows on low battery (3 s) or heat
  (5 s, paused when critical).
- **Offline tick buffer.** Every closed batch is written to the phone first (one file per batch,
  oldest first, capped at two days) and posted from there; the server's `batchKey` ledger makes
  resends safe. Offline stops are retried.
- **Phone sensors.** Ticks carry three optional fields, null/0 from browsers: `AmbientLux` (light
  sensor, Android), `PressureHpa` (barometer) and `DeviceMovedSeconds` (accelerometer: the camera was
  bumped). They are validated (`Tick.Validate`), stored on the tick row only when present, and the
  scene narrator mentions them (light-meter range, a pressure swing ≥ 2 hPa, the camera moving).

Pages: Live (preview, readings, outbox counters, sensor mode), Journal (week digest, days and
sessions → day recap with moments and snapshots, presence, objects, light; session story), Settings
(profile, regulars list, watch rules per phone, share links, AI model, CSV export, delete
data, server), System status. Sign-in: Microsoft (Entra PKCE → bearer, needs redirect
`powatch://auth`) or, in Debug, the dev guest. Dev loop: run the API with
`--urls http://localhost:5560`, then `pwsh scripts/mobile-dev.ps1 -ApiPort 5560 -Run`.

The project targets .NET 10 from `global.json` and uses central package management. The client and shared DTO assembly are trim-analyzer clean, using source-generated JSON metadata instead of reflection-heavy serialization. Authentication is BFF-style: Microsoft Entra ID or dev/test guest sign-in creates an encrypted HttpOnly cookie, while the WASM client only asks `/auth/me` for state.

## Local Setup

Run the setup script from the repository root:

```powershell
.\scripts\setup.ps1
```

The script prepares local tooling, walks the Azure login path (so local dev connects directly to real Azure Table Storage `powatchsa2` via `DefaultAzureCredential`, with no Azurite), and installs git hooks. The development API listens on `http://localhost` (port 80, set by `PoWatch:Ports:Http` in
`appsettings.Development.json`) and `https://localhost:5001`. If either port is taken, the dev host
steps to the next free one and logs it; an explicit `--urls` (or `ASPNETCORE_URLS`) is used as given
instead. Sign in at `/auth/login/fake?returnUrl=/` (guest, Dev/Test only).

Useful commands:

```powershell
dotnet restore PoWatch.slnx
dotnet build PoWatch.slnx
dotnet test tests/PoWatch.Unit --no-build
dotnet run --project src/PoWatch.Api/PoWatch.Api.csproj
```

Test suites have maximums of 100 unit, 50 integration, 25 API E2E, and 25 UI E2E cases.
After building, run `./scripts/check-test-caps.ps1` and `./scripts/check-hygiene.ps1`.
For UI verification, install Chromium using the suite's generated `playwright.ps1` and run
`pwsh scripts/run-browser-tests.ps1 -Repeat 3`: it publishes the trimmed Release build (what deploys), starts the
published app with in-memory Test storage, and runs the browser tier against it three times in a row. `dotnet test
tests/PoWatch.E2EUI -c Release` is the quicker untrimmed run (the app hosted in-process, or `E2E_BASE_URL`);
without Chromium it skips with the reason.

Shell (the Po web standard): one header on every page, signed in or out, with `PoWatch` upper-left and
the signed-in email, whose menu holds Settings, System status and Sign out (signed out: Sign in), upper-right; a `v{YYMMDD}` version badge
bottom-right (the HEAD commit's UTC date; on phones it follows the page content); Radzen controls; Inter + Space Grotesk, one indigo accent, and light/dark
that follow the device (`css/po-tokens.css`).

Diagnostics: `/diag` ("System status") is a plain-language status page (API, data, services, version,
environment) that works signed out, fed by the anonymous `GET /api/diag`, which checks every external service with a live call
(services switched off on purpose show "Off"); signed in, it also shows the
server runtime, inference engine and pipeline. `GET /api/diag/boot` is the boot-readiness
probe. On a phone, the sections are a bottom tab bar (`BottomNav`).

Session and day recaps (and their PDFs) are written by a template by default. Set
`AiProvider:Provider` to `AzureOpenAi` to let a model rewrite the
paragraph; the numbers always come from the stats, and the template takes over on any timeout, error
or invented number. `Auto` uses a local Ollama when it answers, then Azure OpenAI, then Google Gemini.
Model answers are saved for 30 days (`PoWatchAi` table), so the same facts are never paid for twice, and
`/diag` shows calls, tokens and saved answers per model. With no server model, **WRITES → This browser** (AI menu) rewords the day recap and the
Live summary on the device instead (`js/local-ai.js`): the browser's built-in model (Prompt API) when it
has one, else Qwen2.5-0.5B-Instruct in `js/writer-worker.js` (~0.5 GB once, WebGPU or CPU). The choice
is remembered per browser; Template keeps plain template text.
Once a session ends, its ten-minute chapters are joined into one story. With a model configured that
story is told from the session's own beats — a timeline of who came and went, what was said, captions
de-duplicated and capped per ten minutes, the cast longest-stay first, and one note on the room for the
whole session — rather than from the chapters' finished sentences, so it reads as a story instead of a
list of facts; the same number check falls back to the joined chapters.
Pushing to `master` deploys to production through `.github/workflows/deploy.yml` (the only workflow):
format check, build, repo checks (hygiene, test caps, the standalone JS tests), Unit and Integration tests,
publish, deploy, then wait for `/health/live` to serve the pushed commit (a `mobile` job builds the Android
client on manual `workflow_dispatch`). Run the E2E tiers and
`scripts/ci-checks.ps1` locally before pushing. Bicep reads
resource names from `infra/deployment.json`; CI reads the app and resource group from the repo
variables `AZURE_WEBAPP_NAME` and `AZURE_RESOURCE_GROUP`. A subscription owner sets those up once with
`pwsh infra/ensure-azure-access.ps1` (the app identity's roles, the CI deploy identity, the repo variables).

## Documentation

- `AGENTS.md` — the Po web app standard this repo follows, and the rules for any agent (or human) working in it.
- `SCREENSHOTS/` — before/after pages of UI changes (`{YYMMDD}-{feature}.html` + one annotated `.png`), made by
  `pwsh scripts/screenshots.ps1 -Feature <name>`. Git-ignored: local review aids, not committed.

This `README.md` stays at the level of "what is this app and how do I run it".

