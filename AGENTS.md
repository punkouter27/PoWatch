# AGENTS.md

For UNITE model and brain work, follow the shared guidance in `../PoPunkouterSoftware/docs/unite/docs/AGENTS-SECTION.md`.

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

## Reinforcement-learning training must use UNITE

Owner rule (2026-11-29), for every Po app. Any new RL training in this repo, for any creature or robot, uses the UNITE
framework at `../PoPunkouterSoftware/docs/unite`. Read its `RULES.md` before training. This applies whenever this repo
trains an RL policy, including the first time it does.

- **Train against the creature's contract.** Use `docs/unite/creatures/<creature>/contract.json`, which fixes the
  131-observation / 28-action role-ordered interface and the contract physics, and use the real-Earth envelope in
  `training-envelope.json`. If the body has no contract there, stop and report. Do not invent one.
- **Export to the UNITE format.** That means a plain-MLP ONNX with no normalisation in the graph and a sidecar beside it.
  It must pass `tools/verify_policy.py`. It may be called portable only after it passes the 10-corner envelope eval.
- **Read UNITE by path.** Never copy UNITE files into this repo. Loaders and observation builders here are this repo's
  own code; repos share no code.
- **Load portable brains unchanged.** A brain trained elsewhere is not retrained or re-exported here. One example is the
  Unitree R1 walk brain at `PoRobotTrain/logs/unite/r1_walk_*/policy.onnx`.
- **Legacy brains are grandfathered.** Shipped non-UNITE brains keep running and are not migrated. New training runs,
  including retrains of those brains, use UNITE.
- **Direction: UNITE everywhere.** Owner direction (2026-11-30): every Po repo that trains RL ends up fully on UNITE.
  This repo trains none today; if it ever does, it starts on UNITE with no legacy path.
