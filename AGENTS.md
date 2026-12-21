# AGENTS.md

Independent Po web app: this repo owns every file; only `PoShared` Azure resources are shared. See [README.md](README.md).

## Core Standards
- **Shell:** `.po-header` (title top-left, email/Sign in + settings gear top-right), `.po-version` (`vYYMMDD`) bottom-right (in-flow on phones ≤768 px). Zero overlap/horizontal scroll at 390 px. Colours from `po-tokens.css` (≥4.5:1 contrast).
- **UI:** Radzen (`Radzen.Blazor`, CSS first) with `pw-plain` styling; native media elements only (`<video>`, `<canvas>`). Live panels support small (default) and large sizes (`LiveSize`).
- **Storage:** Real Azure Table/Blob Storage (`powatchsa2` via `DefaultAzureCredential`) locally and in Azure — never Azurite. Tests use in-memory storage.
- **Diagnostics:** `/health/live` (`X-Commit`), `/health`, `/api/diag`, UI `/diag` probing every service live.
- **Privacy & Ethics:** Observe-only; face/body landmarks stay on-device; session summaries & `PersonProfile` save in Azure Table Storage; optional full-body capture stays in browser IndexedDB (7 days). Never infer race, ethnicity, nationality, trustworthiness, criminality, aggression, threat, intelligence/IQ, competence, sexual orientation/protected identity, or health/disability/pregnancy/intoxication from faces.
- **CI/CD:** Single workflow `.github/workflows/deploy.yml`. Never test against live `app-powatch-win2` or `PoShared`.

## Workflow & Verification
- Work on `master`; rebase (`git fetch origin && git rebase --autostash origin/master`) before commit/push.
- Zero warnings (`TreatWarningsAsErrors`). Local dev: `pwsh scripts/dev.ps1` (restart after API changes). Test caps: Unit 100, Integration 50, E2E API 25, E2E UI 25 (`scripts/check-test-caps.ps1`, `scripts/check-hygiene.ps1`).
- **Agent rules:** Only run tests related to recently changed functionality — never run ALL tests. Always ask 3 follow-up questions on the work just done. Any answer over 100 words must include a simple TL;DR of 20 words or less.

## UNITE
UNITE lives in `PoPunkouterSoftware` and is used only by Unreal apps and `PoRobotTrain`; not used here.
