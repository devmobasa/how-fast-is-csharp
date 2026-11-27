"""Rewrite the results section of README.md (between its results-table markers) from docs/data/results.json."""

import json
import re
from datetime import datetime
from pathlib import Path
from statistics import geometric_mean

ROOT = Path(__file__).resolve().parent.parent
START, END = "<!-- results-table -->", "<!-- /results-table -->"


def day(iso):
    d = datetime.fromisoformat(iso)

    return f"{d.day} {d:%B %Y}"


def lower_name(name):
    # "Radix tree" -> "radix tree", but keep names like "R-tree" as they are.
    return name if len(name) > 1 and (name[1] == "-" or name[1].isupper()) else name[0].lower() + name[1:]


def join(items):
    return items[0] if len(items) == 1 else f"{', '.join(items[:-1])} and {items[-1]}"


def section(data):
    # Score each program on each data structure, and over all of them.
    label = {i["id"]: i["label"] for i in data["implementations"]}
    ids = list(label)
    per = {s["key"]: {i: geometric_mean(s["times_ms"][i]) for i in ids} for s in data["structures"]}
    score = {i: geometric_mean([per[s["key"]][i] for s in data["structures"]]) for i in ids}
    new, ranked = score["updated"], sorted(ids, key=score.get)

    # The heading and the first paragraph.
    lines = [
        START, "## Results", "",
        f"Full run on {day(data['recorded_utc'])}, on a {data['machine']['cpu']}. Lower is faster. "
        "A score combines the median times of all 90 tests (geometric mean, in ms).",
    ]

    # Explain which C# new times come from later runs, and how much they were adjusted.
    updated = [s for s in data["structures"] if s.get("csharp_update")]
    if updated:
        dates = sorted({day(s["csharp_update"]["recorded_utc"]) for s in updated})
        checks = join(
            [label.get(b, b) for b in dict.fromkeys(b for s in updated for b in s["csharp_update"]["checks"])]
        )
        each = [f"{lower_name(s['name'])} {s['csharp_update']['scale'] - 1:+.1%}" for s in updated]

        lines += [
            "",
            f"After later code changes, C# new was timed again on {join(dates)} for: {join(each)}. "
            f"The percentages are how much the check programs ({checks}) had moved since the full run; "
            "the new C# times were adjusted by the same amount "
            "(see [Test a new C# change](#test-a-new-c-change)).",
        ]

    # Sum up how C# new compares with the original C# and with the programs that are faster or about as fast.
    faster = [i for i in ranked if score[i] < new / 1.01]
    same = [i for i in ranked if i != "updated" and new / 1.01 <= score[i] <= new * 1.01]
    summary = (
        f"C# new is {score['original'] / new:.2f}× faster than the original C# "
        f"and ranks #{ranked.index('updated') + 1} of {len(ids)}."
    )

    if same:
        summary += f" It is about as fast as {join([label[i] for i in same])}."

    if faster:
        gaps = [new / score[i] - 1 for i in faster]
        summary += (
            f" {join([label[i] for i in faster])} {'is' if len(faster) == 1 else 'are'} still "
            f"{min(gaps) * 100:.0f}–{max(gaps):.0%} faster."
            if len(faster) > 1
            else f" {label[faster[0]]} is still {gaps[0]:.0%} faster."
        )

    # The ranking of all programs.
    lines += ["", summary, "", "| Rank | Program | Score (ms) | Compared with C# new |", "|---:|---|---:|---|"]
    for rank, i in enumerate(ranked, 1):
        if i == "updated":
            lines.append(f"| {rank} | **C# new** | {score[i]:.1f} | — |")
            continue

        ratio = new / score[i] if score[i] < new else score[i] / new
        text = "about the same" if ratio < 1.01 else f"{ratio:.2f}× {'faster' if score[i] < new else 'slower'}"
        lines.append(f"| {rank} | {label[i]} | {score[i]:.1f} | {text} |")

    # The scores of each data structure.
    lines += [
        "", "Each data structure (score in ms):", "",
        "| Data structure | C# original | C# new | C# got faster by | Fastest program |", "|---|---:|---:|---:|---|",
    ]
    for s in data["structures"]:
        p = per[s["key"]]
        best = min(ids, key=p.get)
        lines.append(
            f"| {s['name']} | {p['original']:.1f} | {p['updated']:.1f} | {p['original'] / p['updated']:.2f}× "
            f"| {label[best]} ({p[best]:.1f}) |"
        )

    lines.append(END)

    return "\n".join(lines)


def main():
    data = json.loads((ROOT / "docs/data/results.json").read_text(encoding="utf-8"))
    readme = ROOT / "README.md"
    text = readme.read_text(encoding="utf-8")
    if START not in text or END not in text:
        raise SystemExit("README.md has no results-table markers")

    pattern = re.compile(re.escape(START) + ".*?" + re.escape(END), re.S)
    readme.write_text(pattern.sub(lambda _: section(data), text, count=1), encoding="utf-8")
    print("README.md results updated")


if __name__ == "__main__":
    main()
