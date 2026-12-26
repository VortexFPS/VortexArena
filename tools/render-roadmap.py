#!/usr/bin/env python3
"""Generate ROADMAP.md and docs/roadmap.json from docs/roadmap.yaml.

docs/roadmap.yaml is the single source of truth for the Vortex Arena roadmap.
After updating it in a PR, run:

    python tools/render-roadmap.py

CI checks that generated outputs stay in sync with:

    python tools/render-roadmap.py --check
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

import yaml

ROOT = Path(__file__).resolve().parents[1]
SOURCE_PATH = ROOT / "docs" / "roadmap.yaml"
MARKDOWN_PATH = ROOT / "ROADMAP.md"
JSON_PATH = ROOT / "docs" / "roadmap.json"

VALID_STATUSES = ("done", "in_progress", "planned")

STATUS_LABEL = {
    "done": "Complete",
    "in_progress": "In Progress",
    "planned": "Planned",
}

STATUS_BADGE = {
    "done": "Complete",
    "in_progress": "In Progress",
    "planned": "Planned",
}


def validate_and_normalize(raw: dict[str, Any]) -> dict[str, Any]:
    if not isinstance(raw, dict):
        raise ValueError("roadmap.yaml root must be a mapping")

    schema = raw.get("schema")
    if schema != 1:
        raise ValueError(f"Unsupported roadmap schema version: {schema!r} (expected 1)")

    milestones_raw = raw.get("milestones")
    if not isinstance(milestones_raw, list) or not milestones_raw:
        raise ValueError("roadmap.yaml must contain a non-empty 'milestones' list")

    seen_milestones: set[str] = set()
    seen_items: set[str] = set()
    normalized_milestones: list[dict[str, Any]] = []

    overall_items = {"done": 0, "in_progress": 0, "planned": 0, "total": 0}
    overall_details = {"done": 0, "total": 0}

    for ms in milestones_raw:
        ms_id = str(ms["id"]).strip()
        if not ms_id or ms_id in seen_milestones:
            raise ValueError(f"Duplicate or empty milestone id: {ms_id!r}")
        seen_milestones.add(ms_id)

        ms_status = str(ms.get("status", "planned"))
        if ms_status not in VALID_STATUSES:
            raise ValueError(f"Milestone {ms_id!r} has invalid status {ms_status!r}")

        items_raw = ms.get("items") or []
        if not isinstance(items_raw, list):
            raise ValueError(f"Milestone {ms_id!r} 'items' must be a list")

        ms_item_counts = {"done": 0, "in_progress": 0, "planned": 0, "total": 0}
        ms_detail_counts = {"done": 0, "total": 0}
        normalized_items: list[dict[str, Any]] = []

        for item in items_raw:
            item_id = str(item["id"]).strip()
            if not item_id or item_id in seen_items:
                raise ValueError(f"Duplicate or empty item id: {item_id!r}")
            seen_items.add(item_id)

            item_status = str(item.get("status", "planned"))
            if item_status not in VALID_STATUSES:
                raise ValueError(f"Item {item_id!r} has invalid status {item_status!r}")

            details_raw = item.get("details") or []
            if not isinstance(details_raw, list):
                raise ValueError(f"Item {item_id!r} 'details' must be a list")

            details: list[dict[str, Any]] = []
            done_details = 0
            for d in details_raw:
                if isinstance(d, str):
                    text = d.strip()
                    done = item_status == "done"
                elif isinstance(d, dict):
                    text = str(d["text"]).strip()
                    done = bool(d.get("done", False))
                else:
                    raise ValueError(f"Invalid detail entry in {item_id!r}: {d!r}")
                if not text:
                    raise ValueError(f"Empty detail text in {item_id!r}")
                if done:
                    done_details += 1
                details.append({"text": text, "done": done})

            links_raw = item.get("links") or []
            links = [
                {"label": str(lk["label"]).strip(), "url": str(lk["url"]).strip()}
                for lk in links_raw
            ]

            total_details = len(details)
            item_pct = (
                round((done_details / total_details) * 100)
                if total_details > 0
                else (100 if item_status == "done" else 0)
            )

            ms_item_counts[item_status] += 1
            ms_item_counts["total"] += 1
            ms_detail_counts["done"] += done_details
            ms_detail_counts["total"] += total_details

            overall_items[item_status] += 1
            overall_items["total"] += 1
            overall_details["done"] += done_details
            overall_details["total"] += total_details

            normalized_items.append(
                {
                    "id": item_id,
                    "title": str(item["title"]).strip(),
                    "status": item_status,
                    "status_label": STATUS_LABEL[item_status],
                    "area": str(item.get("area", "")).strip(),
                    "repo": str(item.get("repo", "")).strip(),
                    "summary": str(item.get("summary", "")).strip(),
                    "details": details,
                    "links": links,
                    "progress": {
                        "done": done_details,
                        "total": total_details,
                        "percent": item_pct,
                    },
                }
            )

        ms_pct = (
            round((ms_detail_counts["done"] / ms_detail_counts["total"]) * 100)
            if ms_detail_counts["total"] > 0
            else (100 if ms_status == "done" else 0)
        )

        normalized_milestones.append(
            {
                "id": ms_id,
                "name": str(ms["name"]).strip(),
                "label": str(ms.get("label", "")).strip(),
                "status": ms_status,
                "status_label": STATUS_LABEL[ms_status],
                "summary": str(ms.get("summary", "")).strip(),
                "stats": {
                    "items": ms_item_counts,
                    "details": {
                        "done": ms_detail_counts["done"],
                        "total": ms_detail_counts["total"],
                        "percent": ms_pct,
                    },
                },
                "items": normalized_items,
            }
        )

    current_ms = str(raw.get("current_milestone", "")).strip()
    if current_ms and current_ms not in seen_milestones:
        raise ValueError(f"current_milestone {current_ms!r} not found in milestones")

    overall_pct = (
        round((overall_details["done"] / overall_details["total"]) * 100)
        if overall_details["total"] > 0
        else 0
    )

    return {
        "schema": 1,
        "project": str(raw.get("project", "Vortex Arena")).strip(),
        "website": str(raw.get("website", "https://vortexfps.org")).strip(),
        "roadmap_url": str(raw.get("roadmap_url", "https://vortexfps.org/roadmap/")).strip(),
        "repository": str(
            raw.get("repository", "https://github.com/VortexFPS/VortexArena")
        ).strip(),
        "updated": str(raw.get("updated", "")).strip(),
        "current_milestone": current_ms,
        "intro": str(raw.get("intro", "")).strip(),
        "stats": {
            "items": overall_items,
            "details": {
                "done": overall_details["done"],
                "total": overall_details["total"],
                "percent": overall_pct,
            },
        },
        "milestones": normalized_milestones,
    }


def render_markdown(data: dict[str, Any]) -> str:
    lines: list[str] = []
    lines.append("<!-- Generated from docs/roadmap.yaml by tools/render-roadmap.py. Do not edit by hand. -->")
    lines.append("")
    lines.append(f"# {data['project']} Roadmap")
    lines.append("")
    lines.append(data["intro"])
    lines.append("")
    lines.append(
        f"**Live web view:** [{data['roadmap_url']}]({data['roadmap_url']})  "
    )
    lines.append(
        f"**Source of truth:** [`docs/roadmap.yaml`](docs/roadmap.yaml) · **Last updated:** {data['updated']}"
    )
    lines.append("")
    lines.append("## Release overview")
    lines.append("")
    lines.append("| Milestone | Status | Features | Checklist progress |")
    lines.append("|---|---|---|---|")

    for ms in data["milestones"]:
        anchor = ms["name"].lower().replace(".", "").replace(" ", "-")
        items = ms["stats"]["items"]
        details = ms["stats"]["details"]
        feature_summary = f"{items['total']} ({items['in_progress']} active, {items['done']} complete)"
        if items["in_progress"] == 0 and items["done"] == 0:
            feature_summary = f"{items['total']} planned"
        elif items["done"] == items["total"] and items["total"] > 0:
            feature_summary = f"{items['total']} complete"
        lines.append(
            f"| [**{ms['name']}**](#{anchor}) | {STATUS_BADGE[ms['status']]} | "
            f"{feature_summary} | {details['done']}/{details['total']} ({details['percent']}%) |"
        )

    lines.append("")

    for ms in data["milestones"]:
        lines.append("---")
        lines.append("")
        lines.append(f"## {ms['name']}")
        lines.append("")
        lines.append(f"**Status:** {STATUS_BADGE[ms['status']]} — {ms['summary']}")
        lines.append("")

        for item in ms["items"]:
            meta_parts = [f"**{STATUS_BADGE[item['status']]}**"]
            if item["area"]:
                meta_parts.append(item["area"])
            if item["repo"]:
                meta_parts.append(f"`{item['repo']}`")
            meta = " · ".join(meta_parts)

            lines.append(f"### {item['title']}")
            lines.append("")
            lines.append(f"{meta}")
            lines.append("")
            if item["summary"]:
                lines.append(item["summary"])
                lines.append("")

            for detail in item["details"]:
                box = "x" if detail["done"] else " "
                lines.append(f"- [{box}] {detail['text']}")

            if item["links"]:
                link_str = " · ".join(
                    f"[{lk['label']}]({lk['url']})" for lk in item["links"]
                )
                lines.append("")
                lines.append(f"*Related:* {link_str}")

            lines.append("")

    lines.append("---")
    lines.append("")
    lines.append("## Updating this roadmap")
    lines.append("")
    lines.append(
        "The roadmap is maintained in [`docs/roadmap.yaml`](docs/roadmap.yaml) alongside the code "
        "so status updates can land in the same pull request as the feature itself:"
    )
    lines.append("")
    lines.append("1. Edit `docs/roadmap.yaml` (flip checklist items to `done: true`, update feature status, and bump `updated`).")
    lines.append("2. Regenerate `ROADMAP.md` and `docs/roadmap.json`:")
    lines.append("")
    lines.append("   ```bash")
    lines.append("   python tools/render-roadmap.py")
    lines.append("   ```")
    lines.append("")
    lines.append(
        "3. Commit all three files together. Once merged into `main`, "
        f"[{data['roadmap_url']}]({data['roadmap_url']}) picks up the updated `docs/roadmap.json` automatically."
    )
    lines.append("")

    return "\n".join(lines)


def render_json(data: dict[str, Any]) -> str:
    return json.dumps(data, indent=2, ensure_ascii=False) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Generate ROADMAP.md and docs/roadmap.json from docs/roadmap.yaml."
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="Verify committed outputs match docs/roadmap.yaml without modifying files.",
    )
    parser.add_argument(
        "--source",
        type=Path,
        default=SOURCE_PATH,
        help="Path to roadmap.yaml (default: docs/roadmap.yaml).",
    )
    args = parser.parse_args()

    with args.source.open("r", encoding="utf-8") as fh:
        raw = yaml.safe_load(fh)

    data = validate_and_normalize(raw)
    md_text = render_markdown(data)
    json_text = render_json(data)

    if args.check:
        mismatches: list[str] = []
        for path, expected in ((MARKDOWN_PATH, md_text), (JSON_PATH, json_text)):
            if not path.exists():
                mismatches.append(f"missing: {path.relative_to(ROOT)}")
                continue
            actual = path.read_text(encoding="utf-8").replace("\r\n", "\n")
            if actual != expected:
                mismatches.append(f"out of sync: {path.relative_to(ROOT)}")
        if mismatches:
            print("Roadmap files are out of sync with docs/roadmap.yaml:", file=sys.stderr)
            for m in mismatches:
                print(f"  - {m}", file=sys.stderr)
            print("Run: python tools/render-roadmap.py", file=sys.stderr)
            return 1
        print(
            f"roadmap ok: {len(data['milestones'])} milestones, "
            f"{data['stats']['items']['total']} features, "
            f"{data['stats']['details']['done']}/{data['stats']['details']['total']} checklist items done."
        )
        return 0

    MARKDOWN_PATH.write_text(md_text, encoding="utf-8", newline="\n")
    JSON_PATH.write_text(json_text, encoding="utf-8", newline="\n")
    print(
        f"Generated {MARKDOWN_PATH.relative_to(ROOT)} and {JSON_PATH.relative_to(ROOT)} "
        f"({len(data['milestones'])} milestones, {data['stats']['items']['total']} features)."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
