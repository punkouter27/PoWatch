# AGENTS.md

Independent Po web app: this repo owns every file; only `PoShared` Azure resources may be shared. See [README.md](README.md), [docs/development.md](docs/development.md), and `docs/adr/`.

## Core Standards
- **Shell:** `.po-header` (title top-left, email/Sign in top-right, no settings gear), `.po-version` (`vYYMMDD`) bottom-right (static after `<main>` on phones ≤ 768 px). Zero overlap or horizontal scroll at 390 px. Colours from `po-tokens.css` (≥ 4.5:1 contrast).
- **UI library:** Radzen (`Radzen.Blazor`) with `pw-plain` styling; native media elements only (camera `<video>`, canvases, replay scrubber).
- **Diagnostics:** `/health/live` (`X-Commit`), `/health`, `/api/diag`, UI `/diag`. Live, cheap, cached probes; off services show `Off` and don't affect the banner.
- **Privacy & People:** Observe-only (no Ask box). Face/body landmarks run on-device; session aggregates (`SessionSummaryDto`) save for Journal/PDF/JSON, and unique people (`PersonProfile`) save in Azure Table Storage and can be named, merged, or deleted on `/people`.
- **Never inferred:** no guess at ethnicity or race, trustworthiness, criminality or intelligence, sexual orientation, or health (illness, pregnancy, disability, drinking) from a face — not from landmarks, not in the UI, not in a journal, export or log (ADR 0004).
- **CI/CD:** Single workflow `.github/workflows/deploy.yml` (format, Release build, tests, publish, deploy, confirm `X-Commit`). Never test against live `app-powatch-win2` or shared `PoShared` resources.

## Workflow & Verification
- Work on `master`; rebase (`git fetch origin && git rebase --autostash origin/master`) before commit/push; abort and report conflicts.
- Zero warnings (targeted suppressions with comment for generated/3rd-party code only). Keep docs updated.
- Caps: Unit 100, Integration 50, E2E API 25, E2E UI 25 (`scripts/check-test-caps.ps1`, `scripts/check-hygiene.ps1`).

## UNITE is not used here

Owner rule (2026-12-01): the UNITE framework comes from PoPunkouterSoftware (`../PoPunkouterSoftware/docs/unite`), and
all UNITE training is done there, never in an app's repo. **Only the Unreal apps and PoRobotTrain (the virtual and real
Unitree R1) use UNITE** (they load the finished brains). **Unity apps do not use UNITE.** This repo is a web app, so it
does not use UNITE: no UNITE contracts, sidecars, loaders or `unite_train.py` here. This replaces the earlier "RL
training must use UNITE" rule.
