"""Build the new C# files from the original benchmark code and our patches.

Each patch in optimizations/ records the SHA-256 fingerprint of the original file
it applies to and of the file it produces, so a patch only ever builds the code
that was timed.

  python3 tools/patch.py                write every new C# file into csharp/
  python3 tools/patch.py radix rbtree   only these data structures
  python3 tools/patch.py --check        check that csharp/ matches the patches
  python3 tools/patch.py --save radix   turn your edited csharp/RadixTree.cs into optimizations/radix.json
"""

import argparse
import difflib
import hashlib
import json
import sys
from pathlib import Path
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parent.parent
PATCHES = ROOT / "optimizations"
CSHARP = ROOT / "csharp"
STRUCTURES = sorted(path.stem for path in PATCHES.glob("*.json") if path.stem != "changes")


def optimization_path(structure):
    return PATCHES / f"{structure}.json"


def load(structure):
    return json.loads(optimization_path(structure).read_text(encoding="utf-8"))


def sha(data):
    return hashlib.sha256(data).hexdigest()


def apply_optimization(source, structure):
    patch = load(structure)
    if sha(source) != patch["source_sha256"]:
        raise ValueError(f"The {structure} source differs from the revision used for this optimization.")

    # Apply the hunks from the last one up, so the line numbers of the hunks still to come stay right.
    lines = source.decode("utf-8").splitlines(keepends=True)
    for hunk in reversed(patch["hunks"]):
        start = hunk["line"] - 1
        lines[start:start + hunk["remove"]] = hunk["insert"]

    result = "".join(lines).encode("utf-8")
    if sha(result) != patch["result_sha256"]:
        raise ValueError(f"The generated {structure} failed its SHA-256 check.")

    return result


def original(structure):
    with urlopen(load(structure)["source_url"], timeout=30) as response:
        return response.read()


def csharp_file(structure):
    return CSHARP / load(structure)["source_url"].rsplit("/", 1)[1]


def save(structure):
    """Write optimizations/<structure>.json from the edited file in csharp/."""
    patch = load(structure)
    source, new = original(structure), csharp_file(structure).read_bytes()
    if sha(source) != patch["source_sha256"]:
        raise ValueError(f"The original {structure} file on the benchmark site has changed.")

    # Each block of changed lines becomes a hunk: where it starts, how many lines it removes, and what it inserts.
    old_lines = source.decode("utf-8").splitlines(keepends=True)
    new_lines = new.decode("utf-8").splitlines(keepends=True)
    matcher = difflib.SequenceMatcher(None, old_lines, new_lines, autojunk=False)
    patch["result_sha256"] = sha(new)

    patch["hunks"] = [
        {"line": i1 + 1, "remove": i2 - i1, "insert": new_lines[j1:j2]}
        for tag, i1, i2, j1, j2 in matcher.get_opcodes()
        if tag != "equal"
    ]

    optimization_path(structure).write_text(json.dumps(patch, indent=2) + "\n", encoding="utf-8")

    if apply_optimization(source, structure) != new:
        raise ValueError(f"The new {structure} patch does not rebuild {csharp_file(structure).name}.")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument(
        "structures", nargs="*", metavar="STRUCTURE", help=f"one of: {', '.join(STRUCTURES)} (default: all)"
    )

    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", action="store_true", help="check that the files in csharp/ match the patches")
    mode.add_argument("--save", action="store_true", help="write the patches from the edited files in csharp/")

    args = parser.parse_args()
    unknown = sorted(set(args.structures) - set(STRUCTURES))
    if unknown:
        parser.error(f"unknown structure: {', '.join(unknown)}")

    different = []
    for structure in args.structures or STRUCTURES:
        target = csharp_file(structure)
        name = target.relative_to(ROOT)
        if args.check:
            if not target.is_file() or sha(target.read_bytes()) != load(structure)["result_sha256"]:
                different.append(structure)

            print(f"{name}: {'DIFFERENT from' if structure in different else 'matches'} optimizations/{structure}.json")
        elif args.save:
            save(structure)
            print(f"optimizations/{structure}.json: saved from {name}")
        else:
            CSHARP.mkdir(exist_ok=True)
            target.write_bytes(apply_optimization(original(structure), structure))
            print(f"{name}: written")

    sys.exit(1 if different else 0)


if __name__ == "__main__":
    main()
