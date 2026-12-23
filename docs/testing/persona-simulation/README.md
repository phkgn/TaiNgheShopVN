# TaiNgheVN — 2-Track Dual-Engine Persona Simulation Runbook

This harness separates **UI/UX Visual Inspection (Antigravity)** and **20-Agent Parallel Functional Testing (OpenCode)** across **7 isolated Kestrel + SQLite lanes** (`lane-0` on `:5100`, `lane-1..6` on `:5101..5106`).

## 3-Session Workflow

1. **Bootstrap 7 isolated lanes (Session C — Coordinator):**
   ```pwsh
   pwsh -File scripts/sim/bootstrap-lanes.ps1
   ```
   - Clones `TaiNgheVN.Web/TaiNgheVN.db` into `.sim-lanes/lane-0..6/` (Golden DB is never modified).
   - Disables `RateLimiting__Enabled` on Lanes 0–5; keeps `RateLimiting__Enabled=true` on Lane 6 (`:5106`).
   - Writes `.sim-lanes/lanes-manifest.json` with ports, PIDs, seeded accounts, and fixture IDs.

2. **Run Track 1 & Track 2 in parallel:**
   - **Track 2 (OpenCode · `deepseek v4.1 flash v1214` high effort):** Paste `docs/testing/persona-simulation/opencode-orchestrator-prompt.md` → produces `test-results/sim-functional/F01..F20.json`.
   - **Track 1 (Antigravity Computer Use / Browser):** Paste `docs/testing/persona-simulation/antigravity-ui-prompt.md` → produces `test-results/sim-ui/UI-*.md` and `test-results/sim-ui/screenshots/*.png`.

3. **Aggregate & Teardown (Session C — Coordinator):**
   ```pwsh
   python scripts/sim/aggregate-reports.py
   pwsh -File scripts/sim/teardown-lanes.ps1 -Clean
   ```
   - Generates `test-results/sim-master-report.md` with deduplicated root causes ranked `P0` → `P3`.
