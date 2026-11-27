# How fast is C#?

We take the C# code from the Gemini 4 Neon benchmark, make it faster, and time it against 10 other languages. There are 12 programs in total: the original C#, our new C#, and C, C++, Rust, Zig, Go, Swift, Java, Node.js, Bun and Python. Each one runs the same 90 tests on 9 data structures, using the benchmark's own test code.

**See the report: https://devmobasa.github.io/how-fast-is-csharp/**

The report is in [`docs/`](docs/) and reads all its numbers from [`docs/data/results.json`](docs/data/results.json). To view it on your own computer:

```sh
python3 -m http.server 8768 --bind 127.0.0.1 --directory docs
```

Then open http://127.0.0.1:8768/.

<!-- results-table -->
## Results

Full run on 27 November 2026, on a 16-core AMD computer. Lower is faster. A score combines the median times of all 90 tests (geometric mean, in ms).

After later code changes, C# new was timed again on 27 November 2026 for: radix tree +4.2%, red-black tree -2.0%, R-tree +2.7% and union-find +2.3%. The percentages are how much the check programs (C# original, C, Swift and Zig) had moved since the full run; the new C# times were adjusted by the same amount (see [Test a new C# change](#test-a-new-c-change)).

C# new is 1.35× faster than the original C# and ranks #1 of 12.

| Rank | Program | Score (ms) | Compared with C# new |
|---:|---|---:|---|
| 1 | **C# new** | 213.3 | — |
| 2 | Zig | 222.3 | 1.04× slower |
| 3 | C++ | 225.6 | 1.06× slower |
| 4 | C | 227.9 | 1.07× slower |
| 5 | Rust | 231.4 | 1.09× slower |
| 6 | Swift | 245.5 | 1.15× slower |
| 7 | Go | 277.5 | 1.30× slower |
| 8 | C# original | 287.2 | 1.35× slower |
| 9 | Java | 296.2 | 1.39× slower |
| 10 | Node.js | 522.0 | 2.45× slower |
| 11 | Bun | 650.6 | 3.05× slower |
| 12 | Python | 5856.1 | 27.46× slower |

Each data structure (score in ms):

| Data structure | C# original | C# new | C# got faster by | Fastest program |
|---|---:|---:|---:|---|
| B-tree | 299.1 | 250.8 | 1.19× | C (219.8) |
| Doubly linked list | 206.8 | 199.8 | 1.04× | Swift (163.4) |
| Hash map | 161.4 | 148.8 | 1.08× | Rust (134.6) |
| Binary heap | 290.5 | 270.7 | 1.07× | C (240.4) |
| Radix tree | 363.6 | 251.7 | 1.44× | C (236.4) |
| Red-black tree | 442.6 | 280.4 | 1.58× | C# new (280.4) |
| R-tree | 313.5 | 87.4 | 3.58× | C# new (87.4) |
| Skip list | 423.3 | 403.9 | 1.05× | C++ (358.5) |
| Union-find | 214.7 | 181.4 | 1.18× | Zig (137.2) |
<!-- /results-table -->

During the full run, 10 runs were thrown away and done again because the computer got busy.

## What we changed in C#

The new C# files are in [`csharp/`](csharp/). Each one is the original file plus a small patch, stored in [`optimizations/`](optimizations/). The tests, and the results they check, stay the same.

After the timings, the C# files were reformatted to make them easier to read (layout, comments and names only). Each file still compiles to exactly the same program (the same IL) as the code that was timed.

- **B-tree.** Keys line up in memory, so the CPU can compare eight keys in one step.
- **Doubly linked list.** Each link is stored as a scaled offset, so getting from a link to its item takes one simple step.
- **Hash map.** The key 0 is kept on its own, outside the table, so an empty slot always ends a search. A lookup reads that key directly and wraps around the table with a bit mask, so its loop never calls other code.
- **Binary heap.** Adding an item makes one comparison per level. In small heaps, replacing the top item first walks down by the smaller child, then moves the new item back up.
- **Radix tree.** A leaf that only holds a value now takes 8 bytes instead of a full node, so the tree is half the size and a parent can tell a child is a leaf without loading it. All nodes sit in one block of memory, a node’s child keys are searched with one vector compare, and prefix scans load upcoming nodes early. Labels are compared 8 bytes at a time.
- **Red-black tree.** Nodes are 16 bytes instead of 32, and each link also holds the child's color, so more of the tree fits in the CPU cache and rebalancing reads fewer nodes. Lookups and deletes pick left or right without a branch the CPU could guess wrong. Nodes are packed so that new nodes do not compete for the same spot in the CPU's fastest cache.
- **R-tree.** Each coordinate gets its own array, so the CPU checks all 16 boxes of a node in one step. Choosing where to insert and splitting full nodes no longer use branches the CPU could guess wrong, child ids sit inside their node, and searches have no calls inside their loop.
- **Skip list.** Fewer nodes reach the upper levels (1 in 4 instead of 1 in 2), so each node holds fewer links.
- **Union-find.** Finding a parent no longer needs a branch. Union and connected checks follow long paths in place instead of calling a separate method, so the test loops keep their values in CPU registers.

The R-tree code is written for CPUs with AVX-512, like the one we test on. On other CPUs it gives the same results, but it may be slower there; we have not measured that.

## How we test

- Both C# versions are built the same way (NativeAOT, tuned for speed and for this CPU), so only the code is different. The other languages use the build commands in [`bench.py`](bench.py).
- Each program runs alone, on one fixed CPU core.
- For each data structure, the 12 programs run in order, then in reverse order, then in order again. Each run does every test once to warm up and once for timing. That gives 3 timings per test.
- With `--quiet-gate`, the script waits before each run until the computer is almost idle: at least 90% idle overall, and the test core at least 97% idle, for 3 seconds in a row. It also watches the computer during each run. If the other cores got busy, that run is thrown away and done again.
- Every run must give exactly the same results as the original C# code. The two C# versions are also compared with 1, 17 and 100,000 items.
- Scoring: each test uses the middle of its 3 timings (the median). A data structure's score combines its 10 tests, and the overall score combines the 9 data structures. Both use a geometric mean, so making any test twice as fast counts the same.

## Run it yourself

Install Python 3.10 or newer, the .NET 11 SDK, GCC, Clang, Rust, Zig, Go, Swift, a Java JDK, Node.js, Bun and Python. Then run this, changing 6 to a CPU core your computer has:

```sh
taskset -c 6 python3 bench.py --native-aot --full-references --interleave --quiet-gate 6 --repetitions 1 --output run.json
python3 tools/make_results.py run.json
```

The first command saves every timing. The second turns them into `docs/data/results.json` for the report.

## Test a new C# change

A full run takes hours, mostly because of Python, Node.js and Bun. To test a new C# change, edit the file in `csharp/` and save it as a patch, then time only C#, plus a few other programs as a check. Keep every run you make:

```sh
python3 tools/patch.py --save hashmap
mkdir -p runs
taskset -c 6 python3 bench.py --native-aot --languages c,swift,zig --structures hashmap --interleave --quiet-gate 6 --repetitions 1 --output runs/csharp-1.json
python3 tools/update_csharp.py runs/*.json
python3 tools/readme_results.py
```

Each run records fingerprints (SHA-256) of the exact code it built, and the tool only uses runs that timed the code in the current patch, with the same test size, build settings and CPU core as the full run. C# original, C, Swift and Zig are the check: their average change from the full run shows how the computer behaves today. The average change must be under 5%, and each check program must be within 3% of that average. Every run that passes is used: its C# times are adjusted by its own average change, and the times of all passing runs are pooled. Data structures without a passing run keep their old times.

## Rebuild the C# files

The files in `csharp/` are made from the patches. The patch tool downloads each original file from the benchmark site, and checks that both the original and the result match their recorded fingerprints (SHA-256):

```sh
python3 tools/patch.py           # write all 9 files into csharp/
python3 tools/patch.py --check   # check that csharp/ matches the patches
```

[Original benchmark](https://ben-chmarks.com/gemini-neon/)
