"""Turn a bench.py output file into docs/data/results.json, the data behind the report page."""

import argparse
import json
from datetime import datetime, timezone
from pathlib import Path
from statistics import median

ROOT = Path(__file__).resolve().parent.parent
BUILDS = [
    ("updated", "optimized", "C#", "C# new", "NativeAOT, OptimizationPreference=Speed, IlcInstructionSet=native"),
    ("original", "original", "C#", "C# original", "NativeAOT, same settings as C# new"),
    ("c", "c", "C", "C", "gcc -O3 -DNDEBUG -march=native"),
    ("cpp", "cpp", "C++", "C++", "clang++ -O3 -DNDEBUG -march=native -std=c++20"),
    ("rust", "rust", "Rust", "Rust", "rustc -O -C target-cpu=native"),
    ("zig", "zig", "Zig", "Zig", "zig build-exe -O ReleaseFast -mcpu=native"),
    ("go", "go", "Go", "Go", "go build"),
    ("swift", "swift", "Swift", "Swift", "swiftc -O -whole-module-optimization"),
    ("java", "java", "Java", "Java", "javac, then java"),
    ("node", "node", "Node.js", "Node.js", "node --expose-gc"),
    ("bun", "bun", "Bun", "Bun", "bun"),
    ("python", "python", "Python", "Python", "python3"),
]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("input", type=Path, help="A bench.py --output file")
    parser.add_argument("--output", type=Path, default=ROOT / "docs/data/results.json")
    parser.add_argument("--cpu", default="16-core AMD computer", help="How the page names the test machine")
    parser.add_argument("--preview", action="store_true", help="Mark the data as a preview in the page")
    args = parser.parse_args()

    bench = json.loads(args.input.read_text(encoding="utf-8"))
    changes = json.loads((ROOT / "optimizations/changes.json").read_text(encoding="utf-8"))

    # The version of each build; both C# builds show the .NET SDK version.
    versions = dict(bench.get("reference_compilers", {}))
    sdk = bench.get("machine", {}).get("dotnet_sdk")
    if sdk:
        versions["updated"] = versions["original"] = f".NET SDK {sdk}"

    # The samples and median times of each build, for every structure and workload.
    structures = []
    for key, result in bench["structures"].items():
        runs = result["runs"]
        workloads = list(runs["original"])
        times, samples = {}, {}
        for build_id, label, *_ in BUILDS:
            rows = runs.get(label)
            if not rows:
                continue

            samples[build_id] = [[row["ns"] for row in rows[w]] for w in workloads]
            times[build_id] = [round(median(ns) / 1e6, 3) for ns in samples[build_id]]

        structures.append({
            "key": key, "name": result["name"], "entries": result["entries"], "workloads": workloads,
            "times_ms": times, "samples_ns": samples, "change": changes.get(key),
            "sample_order": result.get("sample_order"),
        })

    # The page data. Every workload has the same number of samples, so the first one gives the count.
    machine = bench.get("machine", {})
    samples_per = len(next(iter(structures[0]["samples_ns"].values()))[0])
    doc = {
        "preview": args.preview,
        "generated_utc": datetime.now(timezone.utc).isoformat(),
        "recorded_utc": bench.get("recorded_utc"),
        "machine": {
            "cpu": args.cpu,
            "os": f"{machine.get('system', 'Linux')} {machine.get('architecture', 'x86_64')}",
            "pinned_logical_cpu": (machine.get("affinity") or [None])[0],
        },
        "method": {
            "samples_per_workload": samples_per,
            "warmups_per_process": bench.get("warmups_per_process", 1),
            "interleaved": bench.get("interleaved", False),
            "quiet_gate": bench.get("quiet_gate_cpu") is not None,
        },
        # Only the builds that were timed on every structure.
        "implementations": [
            {
                "id": build_id, "language": language, "label": label_text, "build": flags,
                "version": versions.get(build_id),
            }
            for build_id, _, language, label_text, flags in BUILDS
            if all(build_id in s["times_ms"] for s in structures)
        ],
        "structures": structures,
    }

    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(doc, separators=(",", ":")) + "\n", encoding="utf-8")
    print(f"Wrote {args.output} with {len(structures)} structures and {len(doc['implementations'])} builds")


if __name__ == "__main__":
    main()
