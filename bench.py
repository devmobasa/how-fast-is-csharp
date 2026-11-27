#!/usr/bin/env python3
"""Build and compare the published Gemini 4 Neon benchmark implementations."""

import argparse
import json
import os
import platform
import re
import shutil
import statistics
import subprocess
import sys
import tempfile
import time
from hashlib import sha256
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from urllib.request import urlopen

from tools.patch import apply_optimization, optimization_path

SITE = "https://ben-chmarks.com/benchmarks"
MODEL = "gemini-4-neon_high"
NATIVE_AOT_SETTINGS = ("-p:PublishAot=true", "-p:OptimizationPreference=Speed", "-p:IlcInstructionSet=native")

# Display name, C# source file and default entry count of each data structure.
STRUCTURES = {
    "btree": ("B-tree", "BTree.cs", 4_000_000),
    "dlist": ("Doubly linked list", "DList.cs", 3_000_000),
    "hashmap": ("Hash map", "HashMap.cs", 2_000_000),
    "heap": ("Binary heap", "Heap.cs", 3_000_000),
    "radix": ("Radix tree", "RadixTree.cs", 1_500_000),
    "rbtree": ("Red-black tree", "RBTree.cs", 1_500_000),
    "rtree": ("R-tree", "RTree.cs", 400_000),
    "skiplist": ("Skip list", "SkipList.cs", 1_250_000),
    "unionfind": ("Union-find", "UnionFind.cs", 4_000_000),
}

# Driver file and R-tree source files of each reference language.
REFERENCE_DRIVERS = {
    "c": ("driver.c", ("rtree.c", "rtree.h")),
    "cpp": ("driver.cpp", ("rtree.hpp",)),
    "rust": ("driver.rs", ("rtree.rs",)),
    "go": ("driver.go", ("rtree.go",)),
    "zig": ("driver.zig", ("rtree.zig",)),
    "swift": ("main.swift", ("RTree.swift",)),
    "java": ("Driver.java", ("RTree.java",)),
    "node": ("driver.mjs", ("rtree.mjs",)),
    "bun": ("driver.mjs", ("rtree.mjs",)),
    "python": ("driver.py", ("rtree.py",)),
}

# The command that prints the compiler or runtime version of each reference language.
REFERENCE_TOOLS = {
    "c": ("gcc", "--version"),
    "cpp": ("clang++", "--version"),
    "rust": ("rustc", "--version"),
    "go": ("go", "version"),
    "zig": ("zig", "version"),
    "swift": ("swiftc", "--version"),
    "java": ("java", "--version"),
    "node": ("node", "--version"),
    "bun": ("bun", "--version"),
    "python": (sys.executable, "--version"),
}

PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
</Project>
"""


def fetch(path):
    with urlopen(f"{SITE}/{path}", timeout=30) as response:
        return response.read()


def build_csharp(directory, source_name, source, driver, *, native_aot=False):
    directory.mkdir()
    (directory / source_name).write_bytes(source)
    (directory / "Driver.cs").write_bytes(driver)
    (directory / "Bench.csproj").write_text(PROJECT, encoding="utf-8")
    project = directory / "Bench.csproj"

    if native_aot:
        output = directory / "native"
        command = ["dotnet", "publish", "-r", "linux-x64", "-o", output, *NATIVE_AOT_SETTINGS]
        executable = [output / "Bench"]
    else:
        command = ["dotnet", "build"]
        executable = ["dotnet", directory / "bin/Release/net11.0/Bench.dll"]

    subprocess.run(
        [*command, "-c", "Release", "--nologo", "--disable-build-servers", project],
        stdout=sys.stderr, check=True,
    )

    return executable


def reference_sources(structure):
    url = f"https://ben-chmarks.com/gemini-neon/{structure}/"
    with urlopen(url, timeout=30) as response:
        page = response.read().decode("utf-8")

    # Collect each language's solution files from the links on the page, skipping logs and repeats.
    path = rf'href="(?:\.\./)+benchmarks/{structure}/solutions/{MODEL}/([^/]+)/([^"/]+)"'
    sources = defaultdict(list)
    for language, filename in re.findall(path, page):
        if language in REFERENCE_DRIVERS and not filename.endswith(".log") and filename not in sources[language]:
            sources[language].append(filename)

    return sources


def compile_reference(work, language, driver, source_names, prefix=()):
    # Node.js, Bun and Python run the driver as it is; the compiled languages replace this command below.
    command = [REFERENCE_TOOLS[language][0], work / driver]
    if language == "node":
        command.insert(1, "--expose-gc")

    binary = work / "driver"

    # Go builds the solution as the package that the driver imports from a local "bench" module.
    if language == "go":
        package = re.search(r'"bench/([\w]+)"', (work / driver).read_text(encoding="utf-8"))
        if not package:
            raise ValueError(f"Go driver has no bench package import in {work}")

        module_dir = work / package[1]
        module_dir.mkdir(exist_ok=True)
        for name in source_names:
            shutil.copyfile(work / name, module_dir / name)

        (work / "go.mod").write_text("module bench\n\ngo 1.26\n", encoding="utf-8")

    # The published Union-find solution resolves core through the extern prelude.
    rust_edition = ["--edition=2021"] if "unionfind.rs" in source_names else []

    # Compile the languages that need it, then run the program that was built.
    compile_commands = {
        "c": ["gcc", "-O3", "-DNDEBUG", "-march=native", driver,
              *(name for name in source_names if name.endswith(".c")), "-lm", "-o", binary],
        "cpp": ["clang++", "-O3", "-DNDEBUG", "-march=native", "-std=c++20", driver,
                *(name for name in source_names if name.endswith(".cpp")), "-o", binary],
        "rust": ["rustc", *rust_edition, "-O", "-C", "target-cpu=native", driver, "-o", binary],
        "go": ["go", "build", "-o", binary, driver],
        "zig": ["zig", "build-exe", "-O", "ReleaseFast", "-mcpu=native", "-lc", driver, f"-femit-bin={binary}"],
        "swift": ["swiftc", "-O", "-whole-module-optimization", driver, *source_names, "-o", binary],
        "java": ["javac", driver, *source_names],
    }
    if language in compile_commands:
        subprocess.run([*prefix, *compile_commands[language]], cwd=work, check=True)
        command = ["java", "-cp", work, Path(driver).stem] if language == "java" else [binary]

    return [*prefix, *command]


def build_references(directory, languages, structure="rtree"):
    directory.mkdir()
    published = reference_sources(structure) if structure != "rtree" else {}
    for language in languages:
        driver, rtree_sources = REFERENCE_DRIVERS[language]
        names = published[language] if structure != "rtree" else rtree_sources
        if not names:
            raise ValueError(f"No published {language} solution for {structure}")

        work = directory / language
        work.mkdir()
        for name in names:
            (work / name).write_bytes(fetch(f"{structure}/solutions/{MODEL}/{language}/{name}"))

        (work / driver).write_bytes(fetch(f"{structure}/lang/{language}/{driver}"))
        yield language, compile_reference(work, language, driver, names)


def run_cases(command, entries, repetitions, warmups, environment=None):
    try:
        result = subprocess.run(
            [*command, "all", str(entries), str(repetitions), str(warmups)],
            env=environment, check=True, capture_output=True, text=True,
        )
    except subprocess.CalledProcessError as error:
        raise RuntimeError(f"Benchmark failed at {entries:,} entries:\n{error.stderr}") from error

    # The driver prints one JSON line per sample; keep the timed samples of each workload.
    rows = [json.loads(line) for line in result.stdout.splitlines()]
    workloads = defaultdict(list)
    for row in rows:
        if not row["warmup"]:
            workloads[row["case"]].append(row)

    if len(workloads) != 10 or any(len(samples) != repetitions for samples in workloads.values()):
        raise ValueError(f"Incomplete benchmark output for {command}")

    return dict(workloads)


def combine(first, second):
    if first.keys() != second.keys():
        raise ValueError("Workloads differed between runs.")

    return {case: [*rows, *second[case]] for case, rows in first.items()}


def check(baseline, other, label):
    if baseline.keys() != other.keys():
        raise ValueError(f"Workloads differ for {label}.")

    for case, rows in baseline.items():
        identities = {(row["ops"], row["checksum"], row["verify"]) for row in rows + other[case]}
        if len(identities) != 1:
            raise ValueError(f"Verification mismatch in {label}, {case}.")


def geometric_mean(workloads):
    medians = [statistics.median(row["ns"] for row in rows) for rows in workloads.values()]

    return statistics.geometric_mean(medians) / 1e6


def machine(cpu_label):
    return {
        "cpu": cpu_label,
        "system": platform.system(),
        "architecture": platform.machine(),
        "dotnet_sdk": subprocess.check_output(["dotnet", "--version"], text=True).strip(),
        "affinity": sorted(os.sched_getaffinity(0)) if hasattr(os, "sched_getaffinity") else None,
    }


def core_siblings(cpu):
    """The logical CPUs that share a physical core with `cpu`, including itself."""
    # The file lists CPU numbers and ranges, such as "2,10" or "2-3".
    text = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology/thread_siblings_list").read_text().strip()

    return {c for part in text.split(",") for c in range(int(part.split("-")[0]), int(part.split("-")[-1]) + 1)}


def cpu_times():
    """Total and idle jiffies for each logical CPU."""
    rows = {}
    for line in Path("/proc/stat").read_text().splitlines():
        name, *fields = line.split()
        if name.startswith("cpu") and name != "cpu":
            # Idle time is the idle and iowait fields.
            values = [int(v) for v in fields[:8]]
            rows[int(name[3:])] = (sum(values), values[3] + values[4])

    return rows


def idle_share(before, after, cpus):
    # The share of time that `cpus` spent idle between two cpu_times() readings.
    total = sum(after[c][0] - before[c][0] for c in cpus)

    return sum(after[c][1] - before[c][1] for c in cpus) / total if total else 1.0


def wait_for_quiet(cpu, machine_idle=0.90, core_idle=0.97, seconds=3):
    """Block until the machine and the pinned core (and its SMT sibling) have been idle for a few seconds."""
    cores = core_siblings(cpu)
    quiet = 0
    while quiet < seconds:
        before = cpu_times()
        time.sleep(1)
        after = cpu_times()

        ok = (
            idle_share(before, after, after) >= machine_idle
            and all(idle_share(before, after, [c]) >= core_idle for c in cores)
        )

        quiet = quiet + 1 if ok else 0


class QuietWatch:
    """Watches the CPUs other than the pinned one while a timed process runs."""

    def __init__(self, cpu):
        import threading

        self.cpu = cpu
        self.siblings = core_siblings(cpu) - {cpu}
        self.windows = []  # (idle share of the other CPUs, idle share of the SMT siblings) for each second
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)

    def _run(self):
        # Record the idle shares of each one-second window until the watch stops.
        previous = cpu_times()
        while not self._stop.wait(1):
            current = cpu_times()
            others = [c for c in current if c != self.cpu]

            self.windows.append((
                idle_share(previous, current, others),
                idle_share(previous, current, self.siblings) if self.siblings else 1.0,
            ))

            previous = current

    def __enter__(self):
        self.start = cpu_times()
        self._thread.start()

        return self

    def __exit__(self, *_):
        self._stop.set()
        self._thread.join()
        self.end = cpu_times()

    def stayed_quiet(self, machine_idle=0.90, window_idle=0.75, sibling_idle=0.95):
        """True when the other CPUs stayed idle on average and in every one-second window."""
        others = [c for c in self.end if c != self.cpu]
        average = idle_share(self.start, self.end, others)
        siblings = idle_share(self.start, self.end, self.siblings) if self.siblings else 1.0
        worst = min((w[0] for w in self.windows), default=average)

        return average >= machine_idle and worst >= window_idle and siblings >= sibling_idle


def run_quietly(command, entries, repetitions, warmups, environment=None, cpu=6):
    """Run one benchmark process on a quiet machine, and repeat it if the machine got busy while it ran."""
    attempt = 0
    while True:
        attempt += 1
        wait_for_quiet(cpu)

        with QuietWatch(cpu) as watch:
            cases = run_cases(command, entries, repetitions, warmups, environment)

        if watch.stayed_quiet():
            return cases

        print(f"    the machine got busy during attempt {attempt}; repeating this run", file=sys.stderr, flush=True)


def measure(
    directory, key, repetitions, entries, four_lanes, references, *,
    native_aot=False, interleave=False, quiet_cpu=None,
):
    name, filename, _ = STRUCTURES[key]
    print(f"Measuring {name} at {entries:,} entries", file=sys.stderr, flush=True)

    # Build the original C# code.
    source = fetch(f"{key}/solutions/{MODEL}/csharp/{filename}")
    driver = fetch(f"{key}/lang/csharp/Driver.cs")
    directory.mkdir()
    original = build_csharp(directory / "original", filename, source, driver, native_aot=native_aot)

    implementations = {"original": original}
    # Fingerprints of exactly what was built, so a saved run can be matched to the code it timed.
    fingerprints = {"original": sha256(source).hexdigest(), "driver": sha256(driver).hexdigest()}
    order = ["original"]

    # Build the optimized C# code when there is a patch for it, and check that it gives the same results.
    if optimization_path(key).is_file():
        optimized_source = apply_optimization(source, key)
        fingerprints["optimized"] = sha256(optimized_source).hexdigest()
        optimized = build_csharp(directory / "optimized", filename, optimized_source, driver, native_aot=native_aot)
        for n in (1, 17, 100_000):
            check(run_cases(original, n, 1, 0), run_cases(optimized, n, 1, 0), f"{name} n={n}")

        implementations["optimized"] = optimized
        order = ["original", "optimized", "optimized", "original"]

    # Build the reference programs.
    if references:
        implementations.update(build_references(directory / "references", references, key))

    # Choose the order in which the builds run.
    if len(references) == 1 and not interleave:
        reference = references[0]
        order = ["original", reference, reference, "original"]

        if "optimized" in implementations:
            order = [
                "original", "optimized", reference,
                reference, "optimized", "original",
                "optimized", "original", reference,
            ]

    if interleave:
        labels = [label for label in ("original", "optimized") if label in implementations] + list(references)
        order = [*labels, *reversed(labels), *labels]
    elif key == "rtree" and references and "optimized" in implementations:
        first = [language for language in ("c", "rust") if language in references]
        additional = [language for language in references if language not in ("c", "rust")]
        order = ["original", "optimized", *first, *additional, *reversed(first), "optimized", "original"]
    else:
        order.extend(references)

    # Run the builds in this order, pool the samples of each build, and check that all builds agree.
    def run_order(order, environment=None):
        runs = {}
        for variant in order:
            print(f"  {variant}", file=sys.stderr, flush=True)

            if quiet_cpu is not None:
                cases = run_quietly(implementations[variant], entries, repetitions, 1, environment, quiet_cpu)
            else:
                cases = run_cases(implementations[variant], entries, repetitions, 1, environment)

            runs[variant] = combine(runs[variant], cases) if variant in runs else cases

        for variant, rows in runs.items():
            check(runs["original"], rows, variant)

        return runs

    # Time the builds.
    result = {"entries": entries, "name": name, "sample_order": order, "sha256": fingerprints, "runs": run_order(order)}
    if key == "rtree" and four_lanes:
        print("  Four-lane x64 diagnostic", file=sys.stderr, flush=True)
        environment = dict(os.environ, DOTNET_EnableAVX="0")
        result["four_lanes"] = run_order(["optimized", "original", "original", "optimized"], environment)

    return result


def positive(value):
    n = int(value)
    if n < 1:
        raise argparse.ArgumentTypeError("expected a positive integer")

    return n


def comma_list(value, allowed, what):
    items = tuple(item.strip() for item in value.split(",") if item.strip())
    unknown = [item for item in items if item not in allowed]
    if not items or unknown:
        raise argparse.ArgumentTypeError(
            f"unknown {what} {', '.join(unknown) or value!r}; choose from {', '.join(allowed)}"
        )

    return items


def languages(value):
    return comma_list(value, tuple(REFERENCE_DRIVERS), "language")


def structure_keys(value):
    return comma_list(value, tuple(STRUCTURES), "structure")


def main():
    # Read the command line.
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rtree-only", action="store_true")
    parser.add_argument("--entries", type=positive, help="Override the R-tree entry count")
    parser.add_argument("--repetitions", type=positive, default=2, help="Timed samples per process")

    runtime_group = parser.add_mutually_exclusive_group()
    runtime_group.add_argument(
        "--four-lanes", action="store_true", help="Also run the x64 CoreCLR four-lane diagnostic"
    )
    runtime_group.add_argument(
        "--native-aot", action="store_true", help="Compile both C# builds to native Linux x64 executables"
    )

    reference_group = parser.add_mutually_exclusive_group()
    reference_group.add_argument(
        "--references", action="store_true", help="Also benchmark the published C and Rust R-trees"
    )
    reference_group.add_argument(
        "--all-references", action="store_true", help="Also benchmark all ten published reference R-trees"
    )
    reference_group.add_argument(
        "--full-references", action="store_true",
        help="Also benchmark all ten reference entries for every structure",
    )
    reference_group.add_argument(
        "--suite-reference", choices=REFERENCE_DRIVERS,
        help="Pair one published reference with C# for every selected structure",
    )
    reference_group.add_argument(
        "--languages", type=languages, metavar="LANG,LANG",
        help="Also benchmark these references for every selected structure, e.g. c,swift",
    )

    parser.add_argument(
        "--structures", type=structure_keys, metavar="KEY,KEY",
        help="Only these structures, e.g. hashmap,unionfind (default: all)",
    )
    parser.add_argument(
        "--interleave", action="store_true",
        help="Run every build once per round in forward, reverse and forward order",
    )
    parser.add_argument(
        "--quiet-gate", type=int, metavar="CPU",
        help="Before each process, wait until the machine and this logical CPU are idle, "
             "and repeat any process during which the machine got busy",
    )
    parser.add_argument("--cpu-label", help="Optional display name for the CPU in the output")
    parser.add_argument("--output", type=Path, help="Save timed samples and verification signatures as JSON")

    args = parser.parse_args()
    if (args.four_lanes or args.native_aot) and not (
        platform.system() == "Linux" and platform.machine() in ("x86_64", "AMD64")
    ):
        parser.error("--four-lanes and --native-aot each require Linux x64")

    # Choose the reference languages.
    if args.suite_reference:
        references = (args.suite_reference,)
    elif args.languages:
        references = args.languages
    elif args.all_references or args.full_references:
        references = tuple(REFERENCE_DRIVERS)
    else:
        references = ("c", "rust") if args.references else ()

    # Record the machine, the compilers and the settings of this run.
    compiler_versions = {
        language: subprocess.check_output(REFERENCE_TOOLS[language], text=True, stderr=subprocess.STDOUT)
        .splitlines()[0]
        for language in references
    }

    metadata = {
        "recorded_utc": datetime.now(timezone.utc).isoformat(),
        "machine": machine(args.cpu_label),
        "repetitions_per_process": args.repetitions,
        "warmups_per_process": 1,
        "reference_compilers": compiler_versions,
        "csharp_runtime": "NativeAOT" if args.native_aot else "CoreCLR",
        "interleaved": args.interleave,
        "quiet_gate_cpu": args.quiet_gate,
    }
    if args.native_aot:
        metadata["native_aot_settings"] = NATIVE_AOT_SETTINGS
    elif os.environ.get("DOTNET_TieredCompilation") == "0":
        metadata["coreclr_tiered_compilation"] = False

    # Measure each structure, the R-tree first.
    keys = ("rtree",) if args.rtree_only else ("rtree", *(key for key in STRUCTURES if key != "rtree"))
    if args.structures:
        keys = tuple(key for key in keys if key in args.structures)

    results = {}
    with tempfile.TemporaryDirectory(prefix="csharp-bench-") as temporary:
        for key in keys:
            entries = (args.entries if key == "rtree" else None) or STRUCTURES[key][2]
            results[key] = measure(
                Path(temporary) / key, key, args.repetitions, entries, args.four_lanes,
                references if args.full_references or args.suite_reference or args.languages or key == "rtree" else (),
                native_aot=args.native_aot, interleave=args.interleave, quiet_cpu=args.quiet_gate,
            )

    # Save the results in the order of STRUCTURES.
    results = {key: results[key] for key in STRUCTURES if key in results}
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(
            json.dumps({**metadata, "structures": results}, separators=(",", ":")) + "\n", encoding="utf-8"
        )

    # Print a table of geometric mean times.
    heading = f"{'Structure':<20} {'Original (ms)':>14} {'Updated (ms)':>14}"
    if args.suite_reference:
        heading += f" {args.suite_reference + ' (ms)':>14}"

    print(heading)
    suite_scores = []
    for result in results.values():
        rows = result["runs"]
        original = geometric_mean(rows["original"])
        updated = geometric_mean(rows.get("optimized", rows["original"]))
        line = f"{result['name']:<20} {original:14.2f} {updated:14.2f}"
        if args.suite_reference:
            reference = geometric_mean(rows[args.suite_reference])
            line += f" {reference:14.2f}"
            suite_scores.append((original, updated, reference))

        print(line)

    if len(suite_scores) > 1:
        original, updated, reference = map(statistics.geometric_mean, zip(*suite_scores))
        print(f"{'Suite geometric mean':<20} {original:14.2f} {updated:14.2f} {reference:14.2f}")


if __name__ == "__main__":
    main()
