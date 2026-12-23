#!/usr/bin/env python3
"""Aggregate Functional JSON reports (OpenCode) and UI/UX Markdown reports (Antigravity) into test-results/sim-master-report.md."""

from __future__ import annotations

import json
import os
import re
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
PERSONAS_PATH = REPO_ROOT / "docs" / "testing" / "persona-simulation" / "opencode-personas.json"
FUNC_DIR = REPO_ROOT / "test-results" / "sim-functional"
UI_DIR = REPO_ROOT / "test-results" / "sim-ui"
MASTER_OUT = REPO_ROOT / "test-results" / "sim-master-report.md"

EXPECTED_UI_IDS = ["UI-G1", "UI-G2", "UI-C1", "UI-M1", "UI-M2", "UI-A1"]
SEVERITY_ORDER = {"P0": 0, "P1": 1, "P2": 2, "P3": 3}


def load_expected_functional_ids() -> list[str]:
    if PERSONAS_PATH.exists():
        data = json.loads(PERSONAS_PATH.read_text(encoding="utf-8"))
        return [p["id"] for p in data.get("personas", [])]
    return [f"F{i:02d}" for i in range(1, 21)]


def parse_functional_reports(expected_ids: list[str]) -> tuple[list[dict], list[dict]]:
    statuses = []
    findings = []

    for pid in expected_ids:
        fpath = FUNC_DIR / f"{pid}.json"
        if not fpath.exists():
            statuses.append({"id": pid, "status": "MISSING", "lane": "-", "bugs": 0, "summary": "Report file not found"})
            continue
        try:
            data = json.loads(fpath.read_text(encoding="utf-8"))
        except Exception as exc:
            statuses.append({"id": pid, "status": "INVALID_JSON", "lane": "-", "bugs": 0, "summary": str(exc)})
            continue

        status = str(data.get("status", "UNKNOWN")).upper()
        lane = data.get("lane", "-")
        raw_findings = data.get("findings", [])
        if not isinstance(raw_findings, list):
            raw_findings = []

        statuses.append({
            "id": pid,
            "status": status,
            "lane": lane,
            "bugs": len(raw_findings),
            "summary": str(data.get("summary", ""))[:120],
        })

        for item in raw_findings:
            if not isinstance(item, dict):
                continue
            sev = str(item.get("severity", "P2")).upper()
            if sev not in SEVERITY_ORDER:
                sev = "P2"
            findings.append({
                "track": "Functional",
                "persona_id": pid,
                "severity": sev,
                "category": str(item.get("category", "Functional")),
                "title": str(item.get("title", "Untitled finding")),
                "endpoint": str(item.get("endpoint", item.get("url", "-"))),
                "root_cause_key": str(item.get("root_cause_key", item.get("endpoint", item.get("title", "")))).strip().lower(),
                "expected": str(item.get("expected", "")),
                "actual": str(item.get("actual", "")),
                "evidence": str(item.get("evidence", "")),
            })

    return statuses, findings


def parse_ui_reports() -> tuple[list[dict], list[dict]]:
    statuses = []
    findings = []

    for uid in EXPECTED_UI_IDS:
        upath = UI_DIR / f"{uid}.md"
        if not upath.exists():
            statuses.append({"id": uid, "status": "MISSING", "bugs": 0, "summary": "Report file not found"})
            continue

        text = upath.read_text(encoding="utf-8")
        status_match = re.search(r"(?im)^\s*(?:-\s*)?\**Status\**\s*:\s*`?([A-Z_]+)`?", text)
        status = status_match.group(1).upper() if status_match else "COMPLETED"

        # Match headings like: ### [P1] [Form Friction] Title here
        blocks = re.split(r"(?m)^###\s+", text)
        ui_count = 0
        for blk in blocks[1:]:
            lines = blk.strip().splitlines()
            if not lines:
                continue
            header = lines[0].strip()
            m = re.match(r"\[?(P[0-3])\]?\s*\[([^\]\n]+)\]\s*[-:]?\s*(.+)", header)
            if not m:
                continue
            sev, cat, title = m.group(1).upper(), m.group(2).strip(), m.group(3).strip()
            body = "\n".join(lines[1:])

            def extract_field(name: str) -> str:
                fm = re.search(rf"(?im)^\s*-\s*\**{name}\**\s*:\s*(.+)$", body)
                return fm.group(1).strip() if fm else "-"

            url = extract_field("URL")
            viewport = extract_field("Viewport/Theme")
            screenshot = extract_field("Screenshot")
            hard_signals = extract_field("Hard Signals")
            impact = extract_field("Impact")

            ui_count += 1
            findings.append({
                "track": "UI/UX",
                "persona_id": uid,
                "severity": sev,
                "category": cat,
                "title": title,
                "endpoint": url,
                "root_cause_key": f"{cat.lower()}::{url.lower()}::{title.lower()[:40]}",
                "expected": f"Viewport/Theme: {viewport}",
                "actual": impact,
                "evidence": f"Screenshot: {screenshot} | Hard Signals: {hard_signals}",
            })

        statuses.append({"id": uid, "status": status, "bugs": ui_count, "summary": f"{ui_count} finding(s)"})

    return statuses, findings


def deduplicate(findings: list[dict]) -> list[dict]:
    grouped: dict[tuple[str, str], dict] = {}
    for f in findings:
        key = (f["track"], f["root_cause_key"] or f["title"].lower())
        if key not in grouped:
            grouped[key] = {
                **f,
                "reporters": [f["persona_id"]],
                "evidences": [f["evidence"]] if f["evidence"] else [],
            }
        else:
            existing = grouped[key]
            if SEVERITY_ORDER[f["severity"]] < SEVERITY_ORDER[existing["severity"]]:
                existing["severity"] = f["severity"]
            if f["persona_id"] not in existing["reporters"]:
                existing["reporters"].append(f["persona_id"])
            if f["evidence"] and f["evidence"] not in existing["evidences"]:
                existing["evidences"].append(f["evidence"])

    return sorted(grouped.values(), key=lambda x: (SEVERITY_ORDER[x["severity"]], x["track"], x["title"]))


def main() -> None:
    expected_f = load_expected_functional_ids()
    f_statuses, f_findings = parse_functional_reports(expected_f)
    u_statuses, u_findings = parse_ui_reports()

    dedup_func = deduplicate(f_findings)
    dedup_ui = deduplicate(u_findings)
    all_dedup = dedup_func + dedup_ui

    sev_counts = defaultdict(int)
    for item in all_dedup:
        sev_counts[item["severity"]] += 1

    f_counts = defaultdict(int)
    for s in f_statuses:
        f_counts[s["status"]] += 1

    u_counts = defaultdict(int)
    for s in u_statuses:
        u_counts[s["status"]] += 1

    now = datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC")
    lines = [
        "# TaiNgheVN — Persona Simulation Master Report",
        "",
        f"Generated: `{now}`",
        "",
        "## 1. Executive Summary",
        "",
        f"- **Functional Track (OpenCode · 20 Agents):** PASS={f_counts['PASS']} | FAIL={f_counts['FAIL']} | BLOCKED={f_counts['BLOCKED']} | MISSING={f_counts['MISSING']} | INVALID_JSON={f_counts['INVALID_JSON']}",
        f"- **UI/UX Track (Antigravity · 6 Personas):** COMPLETED={u_counts['COMPLETED'] + u_counts['PASS'] + u_counts['FAIL']} | MISSING={u_counts['MISSING']}",
        f"- **Deduplicated Findings:** P0={sev_counts['P0']} | P1={sev_counts['P1']} | P2={sev_counts['P2']} | P3={sev_counts['P3']} (Total={len(all_dedup)})",
        "",
        "## 2. Functional Personas Status (`F01..F20`)",
        "",
        "| ID | Lane | Status | Findings | Summary |",
        "|---|---|---|---|---|",
    ]
    for s in f_statuses:
        lines.append(f"| {s['id']} | {s['lane']} | `{s['status']}` | {s['bugs']} | {s['summary']} |")

    lines += [
        "",
        "## 3. UI/UX Personas Status (`UI-G1..UI-A1`)",
        "",
        "| ID | Status | Findings | Summary |",
        "|---|---|---|---|",
    ]
    for s in u_statuses:
        lines.append(f"| {s['id']} | `{s['status']}` | {s['bugs']} | {s['summary']} |")

    lines += ["", "## 4. Deduplicated Functional Bugs", ""]
    if not dedup_func:
        lines.append("_No functional findings reported yet._")
    else:
        for idx, item in enumerate(dedup_func, 1):
            reporters = ", ".join(item["reporters"])
            lines += [
                f"### {idx}. [{item['severity']}] {item['title']}",
                f"- **Reporters:** {reporters} | **Category:** {item['category']} | **Endpoint:** `{item['endpoint']}`",
                f"- **Expected:** {item['expected']}",
                f"- **Actual:** {item['actual']}",
                f"- **Evidence:** {'; '.join(item['evidences'])}",
                "",
            ]

    lines += ["", "## 5. Deduplicated UX Friction & Visual Defects", ""]
    if not dedup_ui:
        lines.append("_No UI/UX findings reported yet._")
    else:
        for idx, item in enumerate(dedup_ui, 1):
            reporters = ", ".join(item["reporters"])
            lines += [
                f"### {idx}. [{item['severity']}] [{item['category']}] {item['title']}",
                f"- **Reporters:** {reporters} | **URL:** `{item['endpoint']}`",
                f"- **Context:** {item['expected']}",
                f"- **Impact:** {item['actual']}",
                f"- **Evidence:** {'; '.join(item['evidences'])}",
                "",
            ]

    lines += ["", "## 6. Root-Cause Fix Backlog (Prioritized P0 → P3)", ""]
    if not all_dedup:
        lines.append("_Run both tracks and re-run `python scripts/sim/aggregate-reports.py` to populate the fix backlog._")
    else:
        for item in sorted(all_dedup, key=lambda x: SEVERITY_ORDER[x["severity"]]):
            lines.append(f"- [ ] `[{item['severity']}]` **({item['track']})** {item['title']} — `{item['endpoint']}` (Reporters: {', '.join(item['reporters'])})")

    MASTER_OUT.parent.mkdir(parents=True, exist_ok=True)
    MASTER_OUT.write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"[sim] Master report written to {MASTER_OUT}")


if __name__ == "__main__":
    main()
