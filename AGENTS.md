# AGENTS.md

Independent Po web app: this repo owns every file; only `PoShared` Azure resources may be shared. See [README.md](README.md).

## Core Standards
- **Shell:** `.po-header` (title top-left, email/Sign in top-right, no settings gear), `.po-version` (`vYYMMDD`) bottom-right (static after `<main>` on phones ≤ 768 px). Zero overlap or horizontal scroll at 390 px. Colours from `po-tokens.css` (≥ 4.5:1 contrast).
- **UI:** Radzen (`Radzen.Blazor`) with `pw-plain` styling; native media elements only (`<video>`, canvases). Live's panels come in two sizes — small (the default: tighter type and spacing, secondary text left out) and large (as designed), switched by the header's size button and remembered per browser (`LiveSize`).
- **Storage:** Use Azure Table/Blob Storage (`powatchsa2` via `DefaultAzureCredential`) both locally and in Azure — never Azurite. Automated tests use Test-only in-memory storage.
- **Diagnostics:** `/health/live` (`X-Commit`), `/health`, `/api/diag`, UI `/diag`. Live, cheap, cached probes; off services show `Off` and never affect the banner.
- **Privacy & People:** Observe-only (no Ask box). Face/body landmarks run on-device; session summaries save for Journal/PDF/JSON, and unique people (`PersonProfile`) save in Azure Table Storage (name, merge, delete on `/people`). Opt-in full-body capture keeps skeleton frames only in the browser (IndexedDB, 7 days), never uploaded.
- **Never inferred:** No guess at race, ethnicity or nationality; trustworthiness; criminality, aggression or threat; intelligence or competence; sexual orientation or other protected identity; or health (illness or depression, neurodivergence, disability, pregnancy, drugs or alcohol) from faces anywhere. Physiognomy and phrenology are debunked, mugshot- and identity-trained classifiers learn dataset artifacts (lighting, expression, policing bias), and face shape carries no IQ, competence, or health signal — such outputs are only discrimination.
  - **Race, Ethnicity, or Nationality Classification:** Treats socially defined categories as biological facial traits, fails badly across lighting and mixed heritage, and enables discriminatory profiling.
  - **Criminality, Aggression, or Threat Scoring:** Modern physiognomy/phrenology—scientifically debunked, and models trained on mugshots only learn dataset artifacts (lighting, expression, policing bias).
  - **Intelligence (IQ) or Competence Estimation:** Zero valid connection between facial proportions and cognitive ability; using it for screening or ranking is outright discrimination.
  - **Sexual Orientation or Protected Identity Inference:** Invasive profiling of private, protected traits; classifiers only latch onto grooming, lighting, or expression stereotypes and create serious safety risks.
  - **Health, Disability, Pregnancy, or Intoxication Diagnosis:** Guessing illness, depression, autism/neurodivergence, disability, pregnancy, or alcohol/drug use from a webcam is inaccurate, stigmatizing, and strays into unregulated medical diagnosis.
- **CI/CD:** Single workflow `.github/workflows/deploy.yml` (format, Release build, tests, publish, deploy, confirm `X-Commit`). Never test against live `app-powatch-win2` or shared `PoShared` resources.

## Workflow & Verification
- Work on `master`; rebase (`git fetch origin && git rebase --autostash origin/master`) before commit/push; abort on conflicts.
- Zero warnings (`TreatWarningsAsErrors`); targeted suppressions need a comment for generated/3rd-party code only. Keep docs updated.
- Test caps: Unit 100, Integration 50, E2E API 25, E2E UI 25 (`scripts/check-test-caps.ps1`, `scripts/check-hygiene.ps1`).

## UNITE
UNITE lives in `PoPunkouterSoftware` (all training there) and is used only by Unreal apps and `PoRobotTrain`. This web app does not use UNITE: no UNITE contracts, sidecars, loaders, or `unite_train.py`.
