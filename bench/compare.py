#!/usr/bin/env python3
"""Compare released executables on the same files, verifying output before timing."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import random
import shutil
import statistics
import subprocess
import tempfile
import time

# Each row names the corpus, CLI arguments and expected exit code. For printed
# rows use ASCII data and request both fields since ngrep and rg differ by default.
CASES = [
    ("literal-miss", "log", ["-F", "nonexistent-pattern"], 1),
    ("literal-tail", "log", ["-n", "--column", "-F", "only-at-end"], 0),
    ("sparse-rows", "log", ["-n", "--column", "-F", "ERROR"], 0),
    ("dense-rows", "log", ["-n", "--column", "-F", "worker"], 0),
    ("dense-count", "log", ["-F", "-c", "worker"], 0),
    ("limited-count", "log", ["-F", "-c", "-m", "6000", "worker"], 0),
    ("inverse-count", "log", ["-F", "-v", "-c", "worker"], 0),
    ("quiet-tail", "log", ["-F", "-q", "only-at-end"], 0),
    ("folded-miss", "log", ["-i", "-c", "absent"], 1),
    ("folded-count", "log", ["-i", "-c", "info"], 0),
    ("multiple-rows", "log", ["-n", "--column", "-F", "-e", "ERROR", "-e", "DEBUG"], 0),
    ("alternation", "log", ["-c", "INFO|DEBUG"], 0),
    ("literal-gap", "log", ["-c", "ERROR.*status"], 0),
    ("prefix-class", "log", ["-c", "item=[0-9]+"], 0),
    ("class-run", "short", ["-c", "[0-9]+"], 0),
    ("class-boundary", "log", ["-c", "[a-z]+[0-9]+"], 1),
    ("anchored-miss", "log", ["-c", "^[A-Z]+[0-9]+$"], 1),
    ("anchored-hit", "ids", ["-c", "^[a-z]+[0-9]+$"], 0),
    ("utf8-count", "unicode", ["-F", "-c", "请求"], 0),
    ("utf8-miss", "unicode", ["-F", "-c", "不存在"], 1),
    ("tiny-miss", "tiny", ["-F", "-c", "absent"], 1),
    ("tiny-count", "tiny", ["-F", "-c", "public"], 0),
    ("tiny-list", "tiny", ["-F", "-l", "public"], 0),
    ("source-count", "source", ["-F", "-c", "return"], 0),
    ("source-miss", "source", ["-F", "-c", "noSuchSymbol_x4Qv03"], 1),
]


def generate(root):
    with (root / "log").open("wb") as log:
        for i in range(360000):
            level = "ERROR" if i % 1000 == 999 else "DEBUG" if i % 5 == 0 else "INFO "
            log.write((f"2026-10-21 13:23:45 {level} worker={i % 32:02} item={i:06} "
                       "GET /data/users status=200\n").encode("ascii"))
        log.write(b"final marker only-at-end\n")
    with (root / "log").open("rb") as log:
        (root / "short").write_bytes(log.read(75000 * 75))
    (root / "unicode").write_bytes("2026 收到消息 request 请求 用户 ID=10000 处理完成\n".encode() * 350000)
    (root / "ids").write_bytes(b"abc123\nnot-an-id\nfoo456\nabc\n" * 150000)
    for i in range(100):
        folder = root / "tiny" / f"d{i:02}"
        folder.mkdir(parents=True)
        for j in range(50):
            (folder / f"f{j:02}.cs").write_bytes(b"    public static void Invoke(string arg) { /* test */ }\n" * 40)

    # Replay the project's own sources in a separate tree, excluding generated code.
    source = Path(__file__).resolve().parents[1] / "src" / "Ngrep"
    bodies = [p.read_bytes() for p in sorted(source.rglob("*.cs"))
              if not {"bin", "obj"}.intersection(p.relative_to(source).parts)]
    if not bodies:
        raise RuntimeError("Run from a checkout containing src/Ngrep.")
    corpus = b"\n".join(bodies)
    (root / "source").mkdir()
    for i in range(16):
        (root / "source" / f"unit{i:02}.cs").write_bytes(corpus * 4)
    return hashlib.sha256(corpus).hexdigest()


def executable(name):
    path = shutil.which(name)
    if not path:
        raise SystemExit(f"Executable not found: {name}")
    return str(Path(path).resolve())


def run(command, cwd, expected, capture=False):
    start = time.perf_counter_ns()
    p = subprocess.run(command, cwd=cwd, stdin=subprocess.DEVNULL, stderr=subprocess.PIPE,
                       stdout=subprocess.PIPE if capture else subprocess.DEVNULL, timeout=120)
    elapsed = (time.perf_counter_ns() - start) / 1e6
    if p.returncode != expected or p.stderr:
        raise RuntimeError(f"{command} returned {p.returncode} (expected {expected}): {p.stderr[:500]!r}")
    return p.stdout if capture else elapsed


def canonical(output, tree):
    if os.name == "nt":
        output = output.replace(b"\r\n", b"\n")
    if not tree:
        return output
    # Only path/count reports are used on directories. Keep duplicate lines.
    paths = [line.replace(b"\\", b"/").removeprefix(b"./") for line in output.splitlines()]
    return b"\n".join(sorted(paths))


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("ngrep", help="optimized Native AOT executable")
    ap.add_argument("--baseline", help="optional original Native AOT executable")
    ap.add_argument("--control", help="optional original executable with the new GC setting")
    ap.add_argument("--rg", default="rg")
    ap.add_argument("--runs", default=9, type=int)
    ap.add_argument("--jobs", default=4, type=int)
    ap.add_argument("--json", type=Path, help="save command arguments and all samples")
    args = ap.parse_args()
    if args.jobs < 1 or args.runs < 1:
        ap.error("jobs and runs must be positive")
    tools = {"before": executable(args.baseline)} if args.baseline else {}
    if args.control:
        tools["control"] = executable(args.control)
    tools.update(ngrep=executable(args.ngrep), rg=executable(args.rg))
    versions = {key: subprocess.check_output([path, "--version"]).decode().splitlines()[0]
                for key, path in tools.items()}
    hashes = {k: hashlib.sha256(Path(v).read_bytes()).hexdigest() for k, v in tools.items()}
    report = dict(platform=platform.platform(), versions=versions, executable_sha256=hashes,
                  jobs=args.jobs, runs=args.runs, cases=[])
    print(versions)
    print(f"Warm cache, process wall time (median ms), {args.runs} runs, -j {args.jobs}")
    print(f"{'case':<20}" + "".join(f"{key:>10}" for key in tools) + f"{'rg/ngrep':>11}")
    rng = random.Random(5903)
    with tempfile.TemporaryDirectory(prefix="ngrep-compare-") as temp:
        root = Path(temp)
        report["source_sha256"] = generate(root)
        for name, corpus, flags, expected in CASES:
            data = root / corpus
            tree = data.is_dir()
            cwd, path = (data, ".") if tree else (root, corpus)
            argv = ["--no-config", "--no-ignore", "--color", "never", "-j", str(args.jobs), *flags, path]
            samples = {key: [] for key in tools}
            digests = {}
            for key, binary in tools.items():
                output = run([binary, *argv], cwd, expected, capture=True)
                digests[key] = hashlib.sha256(canonical(output, tree)).hexdigest()
            if len(set(digests.values())) != 1:
                raise RuntimeError(f"Output mismatch for {name}: {digests}")
            for binary in tools.values():
                run([binary, *argv], cwd, expected)
            order = list(tools)
            for i in range(args.runs):
                if i % len(tools) == 0:
                    rng.shuffle(order)
                for key in order:
                    samples[key].append(run([tools[key], *argv], cwd, expected))
                order = order[1:] + order[:1]
            ms = {k: statistics.median(v) for k, v in samples.items()}
            ratio = ms["rg"] / ms["ngrep"]
            print(f"{name:<20}" + "".join(f"{v:10.2f}" for v in ms.values()) + f"{ratio:10.2f}x", flush=True)
            report["cases"].append(dict(name=name, corpus=corpus, argv=argv, exit=expected,
                                        stdout_sha256=digests["rg"], samples_ms=samples, median_ms=ms))
    if args.json:
        args.json.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
