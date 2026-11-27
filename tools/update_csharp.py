"""Put new C# timings into docs/data/results.json without running every language again.

Time the new C# beside a few other programs on the same quiet core, and keep every run you make:

    taskset -c 6 python3 bench.py --native-aot --languages c,swift,zig --structures hashmap \\
        --interleave --quiet-gate 6 --repetitions 1 --output runs/csharp-1.json

Then pass all your run files to this tool. For each data structure it only uses runs that

- timed exactly the code in the current patch (the run's SHA-256 fingerprints must match it),
- used the same test size, build and pinned CPU as the full run, and
- pass the check: C# original and the other programs in the run are the check programs. Their
  average change from the full run (a geometric mean) must be under 5%, and each of them must
  be within 3% of that average.

Every run that qualifies is used: its C# new timings are scaled by its own average change, and
the timings of all qualifying runs are pooled. Structures without a qualifying run keep their
old timings. The unscaled times and the list of runs used are kept in results.json.
"""

import argparse
import json
import sys
from datetime import datetime, timezone
from pathlib import Path
from statistics import geometric_mean, median

# Import the other tools and bench.py when this file runs as a script.
sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from make_results import BUILDS, ROOT  # noqa: E402
from patch import optimization_path  # noqa: E402
from bench import NATIVE_AOT_SETTINGS  # noqa: E402

BUILD_ID = {label: build_id for build_id, label, *_ in BUILDS}  # bench.py run label -> build id in results.json
NAMES = {build_id: name for build_id, _, _, name, _ in BUILDS}  # build id -> name shown in the table


def geo_ms(rows, workloads, scale=1.0):
    # The geometric mean of the median time of each workload, in ms, divided by scale.
    return geometric_mean([median(row["ns"] for row in rows[w]) / scale / 1e6 for w in workloads])


def why_not_usable(bench, key, result, stored, pinned_cpu):
    """The reason a run cannot be used for this structure, or None."""
    patch = json.loads(optimization_path(key).read_text(encoding="utf-8"))
    sha = result.get("sha256") or {}
    if not sha:
        return "no code fingerprints (made before bench.py recorded them)"

    if sha.get("original") != patch["source_sha256"] or sha.get("optimized") != patch["result_sha256"]:
        return "timed different code than the current patch"

    if result.get("entries") != stored["entries"]:
        return f"size {result.get('entries')} instead of {stored['entries']}"

    if list(result["runs"].get("original", {})) != stored["workloads"] or "optimized" not in result["runs"]:
        return "needs C# original and C# new with the same tests as the full run"

    if not bench.get("interleaved") or bench.get("quiet_gate_cpu") is None:
        return "not run with --interleave and --quiet-gate"

    if bench.get("quiet_gate_cpu") != pinned_cpu:
        return f"pinned to CPU {bench.get('quiet_gate_cpu')} instead of {pinned_cpu}"

    if (
        bench.get("csharp_runtime") != "NativeAOT"
        or list(bench.get("native_aot_settings", [])) != list(NATIVE_AOT_SETTINGS)
    ):
        return "C# was not built with the same NativeAOT settings"

    # The check programs are C# original and every other program that the full run also timed.
    anchors = [label for label in result["runs"] if label != "optimized" and BUILD_ID.get(label) in stored["times_ms"]]
    if len(anchors) < 3:
        return "needs at least two other languages beside C# (for example --languages c,swift,zig)"

    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("inputs", type=Path, nargs="+", help="bench.py --output files (pass every run you made)")
    parser.add_argument("--results", type=Path, default=ROOT / "docs/data/results.json")
    parser.add_argument(
        "--max-drift", type=float, default=0.05,
        help="Largest allowed average change of the check programs (default 0.05)",
    )
    parser.add_argument(
        "--tolerance", type=float, default=0.03,
        help="Largest allowed distance of one check program from that average (default 0.03)",
    )
    parser.add_argument(
        "--structures", metavar="KEY,KEY", help="Only these structures (default: all found in the inputs)"
    )
    parser.add_argument("--dry-run", action="store_true", help="Only show the checks, write nothing")
    args = parser.parse_args()

    results = json.loads(args.results.read_text(encoding="utf-8"))
    if results.get("preview"):
        sys.exit("results.json is a preview; run the full benchmark first")

    stored = {s["key"]: s for s in results["structures"]}
    pinned_cpu = results["machine"].get("pinned_logical_cpu")
    wanted = [k.strip() for k in args.structures.split(",")] if args.structures else None
    changes = json.loads((ROOT / "optimizations/changes.json").read_text(encoding="utf-8"))

    # Check every run, and print a table of how far each check program moved since the full run.
    used = {}  # key -> list of (file, bench, result, drift, ratios)
    seen = set()
    print(f"{'Run':<22} {'Structure':<16} {'Program':<12} {'Full run':>9} {'Now':>9} {'Change':>8} {'From avg':>9}")
    for path in args.inputs:
        bench = json.loads(path.read_text(encoding="utf-8"))
        for key, result in bench["structures"].items():
            if wanted and key not in wanted:
                continue

            seen.add(key)
            s = stored.get(key)
            if s is None:
                sys.exit(f"{key} is not in {args.results}")

            reason = why_not_usable(bench, key, result, s, pinned_cpu)
            if reason:
                print(f"{path.name:<22} {s['name']:<16} not used: {reason}")
                continue

            # How much each check program moved; their average change is the drift that C# new is scaled by.
            runs, workloads = result["runs"], s["workloads"]
            anchors = [label for label in runs if label != "optimized" and BUILD_ID.get(label) in s["times_ms"]]
            ratios = {
                BUILD_ID[l]: geo_ms(runs[l], workloads) / geometric_mean(s["times_ms"][BUILD_ID[l]])
                for l in anchors
            }

            drift = geometric_mean(list(ratios.values()))
            ok = abs(drift - 1) <= args.max_drift
            for build_id, ratio in ratios.items():
                off = ratio / drift - 1
                ok &= abs(off) <= args.tolerance
                full = geometric_mean(s["times_ms"][build_id])

                print(
                    f"{path.name:<22} {s['name']:<16} {NAMES[build_id]:<12} {full:9.2f} {full * ratio:9.2f} "
                    f"{ratio - 1:+8.1%} {off:+9.1%}{'  too far' if abs(off) > args.tolerance else ''}"
                )

            print(
                f"{path.name:<22} {s['name']:<16} {'average':<12} {'':>9} {'':>9} {drift - 1:+8.1%}"
                f"{'  too far' if abs(drift - 1) > args.max_drift else ''}"
            )

            print(
                f"{path.name:<22} {s['name']:<16} {'C# new':<12} {geometric_mean(s['times_ms']['updated']):9.2f} "
                f"{geo_ms(runs['optimized'], workloads):9.2f}   "
                f"scaled: {geo_ms(runs['optimized'], workloads, drift):.2f}   -> {'used' if ok else 'not used'}"
            )

            if ok:
                used.setdefault(key, []).append((path.name, bench, result, drift, ratios))

    if wanted:
        for key in wanted:
            if key not in seen:
                sys.exit(f"{key} is in none of the inputs")

    # Pool the C# new samples of the qualifying runs of each structure, each scaled by its run's drift.
    print()
    for key in sorted(seen):
        s, runs_used = stored[key], used.get(key, [])
        if not runs_used:
            print(f"{s['name']}: no qualifying run, timings unchanged")
            continue

        workloads = s["workloads"]
        scaled = {
            w: [round(r["ns"] / drift) for _, _, res, drift, _ in runs_used for r in res["runs"]["optimized"][w]]
            for w in workloads
        }

        raw = {w: [r["ns"] for _, _, res, _, _ in runs_used for r in res["runs"]["optimized"][w]] for w in workloads}
        times = [round(median(scaled[w]) / 1e6, 3) for w in workloads]

        print(
            f"{s['name']}: {len(runs_used)} run(s) used, "
            f"C# new {geometric_mean(s['times_ms']['updated']):.2f} -> {geometric_mean(times):.2f} ms"
        )

        if args.dry_run:
            continue

        # Store the new timings, and record the runs that were used and how they were scaled.
        s["samples_ns"]["updated"] = [scaled[w] for w in workloads]
        s["times_ms"]["updated"] = times
        s["change"] = changes.get(key)

        checks = {
            b: round(geometric_mean([r[4][b] for r in runs_used if b in r[4]]) - 1, 4) for b in runs_used[0][4]
        }

        s["csharp_update"] = {
            "recorded_utc": max(r[1].get("recorded_utc") or "" for r in runs_used),
            "scale": round(geometric_mean([r[3] for r in runs_used]), 4),
            "checks": checks,
            "unscaled_ms": [round(median(raw[w]) / 1e6, 3) for w in workloads],
            "runs": [
                {
                    "file": name, "recorded_utc": b.get("recorded_utc"), "scale": round(d, 4),
                    "checks": {k: round(v - 1, 4) for k, v in ratios.items()}, "sha256": res["sha256"],
                    "sample_order": res.get("sample_order"),
                }
                for name, b, res, d, ratios in runs_used
            ],
            "tolerance": args.tolerance, "max_drift": args.max_drift,
        }

    if args.dry_run:
        print("Dry run, nothing written")

        return

    if used:
        results["generated_utc"] = datetime.now(timezone.utc).isoformat()
        args.results.write_text(json.dumps(results, separators=(",", ":")) + "\n", encoding="utf-8")
        print(f"Wrote new C# timings for {', '.join(stored[k]['name'] for k in sorted(used))} to {args.results}")

    if set(seen) - set(used):
        sys.exit(1)


if __name__ == "__main__":
    main()
