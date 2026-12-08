# AGENTS.md

Independent Po web app: this repo owns every file; only `PoShared` Azure resources may be shared. See [README.md](README.md).

## Core Standards
- **Shell:** `.po-header` (title top-left, email/Sign in top-right, no settings gear), `.po-version` (`vYYMMDD`) bottom-right (static after `<main>` on phones ≤ 768 px). Zero overlap or horizontal scroll at 390 px. Colours from `po-tokens.css` (≥ 4.5:1 contrast).
- **UI:** Radzen (`Radzen.Blazor`) with `pw-plain` styling; native media elements only (`<video>`, canvases). Live's panels come in two sizes — small (the default: tighter type and spacing, secondary text left out) and large (as designed), switched by the header's size button and remembered per browser (`LiveSize`).
- **Storage:** Use Azure Table/Blob Storage (`powatchsa2` via `DefaultAzureCredential`) both locally and in Azure — never Azurite. Automated tests use Test-only in-memory storage.
- **Diagnostics:** `/health/live` (`X-Commit`), `/health`, `/api/diag`, UI `/diag`. Live, cheap, cached probes; off services show `Off` and never affect the banner.
- **Privacy & People:** Observe-only (no Ask box). Face/body landmarks run on-device; session summaries save for Journal/PDF/JSON, and unique people (`PersonProfile`) save in Azure Table Storage (name, merge, delete on `/people`). Opt-in full-body capture keeps skeleton frames only in the browser (IndexedDB, 7 days), never uploaded.
- **Never inferred:** No guess at race/ethnicity, trustworthiness, criminality, intelligence, sexual orientation, or health (illness, pregnancy, disability, drinking) from faces anywhere.
- **CI/CD:** Single workflow `.github/workflows/deploy.yml` (format, Release build, tests, publish, deploy, confirm `X-Commit`). Never test against live `app-powatch-win2` or shared `PoShared` resources.

## Workflow & Verification
- Work on `master`; rebase (`git fetch origin && git rebase --autostash origin/master`) before commit/push; abort on conflicts.
- Zero warnings (`TreatWarningsAsErrors`); targeted suppressions need a comment for generated/3rd-party code only. Keep docs updated.
- Test caps: Unit 100, Integration 50, E2E API 25, E2E UI 25 (`scripts/check-test-caps.ps1`, `scripts/check-hygiene.ps1`).

## UNITE
UNITE lives in `PoPunkouterSoftware` (all training there) and is used only by Unreal apps and `PoRobotTrain`. This web app does not use UNITE: no UNITE contracts, sidecars, loaders, or `unite_train.py`.
