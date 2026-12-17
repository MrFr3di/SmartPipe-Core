"""SPX-04B.2a paired, unprofiled screening of one runtime candidate.

Run from a checkout containing this script. Build baseline and candidate from
clean separate worktrees with the same SDK/configuration; this runner checks
the committed benchmark sources, exact DLL hashes and runtime report identity.
A screening pass is not acceptance; review host isolation and correctness.
"""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import statistics
import subprocess

PRIMARY = "par1-explicit"
COHORTS = {
    "seq1-explicit": (1, 1, True, False, 0, True),
    "seq4-explicit": (4, 1, True, False, 0, True),
    "seq16-explicit": (16, 1, True, False, 0, True),
    "par1-explicit": (1, 4, True, False, 0, True),
    "par4-explicit": (4, 4, True, False, 0, True),
    "par1-async": (1, 4, True, True, 0, True),
    "seq1-output": (1, 1, False, False, 0, True),
    "seq1-observer": (1, 1, True, False, 1, True),
    "seq1-default": (1, 1, True, False, 0, False),
}
FIELDS = ("stages", "concurrency", "hasSink", "asyncTransform", "observers", "explicitCorrelation")
MICRO = {"source-default", "source-explicit", "stage-lineage-off", "stage-lineage-full", "record-processed"}
METRICS = ("bytesPerItem", "itemsPerSecond", "p99Microseconds")
ENV_FIELDS = ("framework", "os", "architecture", "processors", "stopwatchFrequency")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def git(root, *args):
    return subprocess.check_output(["git", "-C", str(root), *args], text=True, timeout=30).strip()


def finite_positive(x):
    return type(x) in (int, float) and math.isfinite(x) and x > 0


def verify(report, hashes):
    require((report["operations"], report["repetitions"], report["warmups"]) == (10000, 3, 3), "Workload size changed")
    require((report["coreSha256"], report["benchmarkSha256"]) == hashes, "Assembly identity mismatch")
    env = tuple(report[k] for k in ENV_FIELDS)
    require(all(isinstance(x, str) and x for x in env[:3]) and all(type(x) is int and x > 0 for x in env[3:]), "Invalid runtime environment")
    micro = report["micro"]
    require(len(micro) == 15 and {(r["name"], r["repetition"]) for r in micro} ==
            {(n, i) for n in MICRO for i in range(3)}, "Micro coverage mismatch")
    for row in micro:
        require(row["operations"] == 10000 and row["checksum"] == 50005000 and
                type(row["allocatedBytes"]) is int and row["allocatedBytes"] >= 0 and
                finite_positive(row["elapsedMs"]), "Invalid micro row")
    rows = report["runtime"]
    require(len(rows) == 27 and {(r["cohort"]["name"], r["repetition"]) for r in rows} ==
            {(n, i) for n in COHORTS for i in range(3)}, "Runtime coverage mismatch")
    for row in rows:
        cohort = row["cohort"]
        spec = tuple(cohort[k] for k in FIELDS)
        expected = COHORTS[cohort["name"]]
        require(spec == expected and all(type(x) is type(y) for x, y in zip(spec, expected)), "Cohort mismatch")
        require(row["operations"] == 10000 and type(row["allocatedBytes"]) is int and
                row["allocatedBytes"] > 0 and finite_positive(row["elapsedMs"]) and
                finite_positive(row["p99Microseconds"]), "Invalid runtime row")
    medians = {}
    for name in COHORTS:
        group = [r for r in rows if r["cohort"]["name"] == name]
        medians[name] = {
            "bytesPerItem": statistics.median(r["allocatedBytes"] / 10000 for r in group),
            "itemsPerSecond": statistics.median(10000000 / r["elapsedMs"] for r in group),
            "p99Microseconds": statistics.median(r["p99Microseconds"] for r in group),
        }
    return env, medians


def paired_ratios(baseline, candidate):
    return {n: {m: candidate[n][m] / baseline[n][m] for m in METRICS} for n in COHORTS}


def summarize(pairs):
    require(len(pairs) >= 7 and len(pairs) % 2 == 1, "Require odd number of at least seven pairs")
    summary = {}
    for n in COHORTS:
        summary[n] = {}
        for m in METRICS:
            values = [p[n][m] for p in pairs]
            require(all(finite_positive(x) for x in values), "Invalid ratio")
            summary[n][m] = {
                "median": statistics.median(values), "min": min(values), "max": max(values),
                "ratios": values,
            }
    primary = summary[PRIMARY]
    benefit = primary["bytesPerItem"]["median"] <= .85 or primary["itemsPerSecond"]["median"] >= 1.10
    # Guard all primary and control metrics, including p99. Any median breach
    # is HOLD; no attempt to interpret it as a statistically proven regression.
    regressions = [
        f"{n}/{m}" for n in COHORTS for m in METRICS
        if (summary[n][m]["median"] < .95 if m == "itemsPerSecond" else summary[n][m]["median"] > 1.05)
    ]
    return {"screen": "PASS_REVIEW_REQUIRED" if benefit and not regressions else "HOLD",
            "primaryBenefit": benefit, "medianGuardBreaches": regressions, "cohorts": summary}


def summarize_noise(pairs):
    """Same-binary A/A calibration, never a performance acceptance."""
    cohorts = summarize(pairs)["cohorts"]
    excursions = [
        f"{n}/{m}" for n in COHORTS for m in METRICS
        if not .95 <= cohorts[n][m]["median"] <= 1.05
    ]
    return {"screen": "AA_NOISY_HOLD" if excursions else "AA_MEDIANS_WITHIN_BAND_REVIEW_REQUIRED",
            "medianNoiseExcursions": excursions, "cohorts": cohorts}


def self_test():
    from copy import deepcopy
    rows = []
    for name, spec in COHORTS.items():
        for i in range(3):
            rows.append({"cohort": {"name": name, **dict(zip(FIELDS, spec))},
                         "repetition": i, "operations": 10000, "allocatedBytes": 10000000,
                         "elapsedMs": 20.0, "p99Microseconds": 50.0})
    report = {"operations": 10000, "repetitions": 3, "warmups": 3,
              "coreSha256": "core", "benchmarkSha256": "bench",
              "framework": ".NET", "os": "Linux", "architecture": "X64",
              "processors": 4, "stopwatchFrequency": 1000000, "runtime": rows,
              "micro": [{"name": n, "repetition": i, "operations": 10000, "checksum": 50005000,
                         "allocatedBytes": 0, "elapsedMs": 1.0} for n in MICRO for i in range(3)]}
    _, baseline = verify(report, ("core", "bench"))
    candidate = deepcopy(baseline)
    candidate[PRIMARY]["bytesPerItem"] *= .84
    require(summarize([paired_ratios(baseline, candidate)] * 7)["screen"] == "PASS_REVIEW_REQUIRED", "Benefit fixture failed")
    candidate["seq1-output"]["p99Microseconds"] *= 1.06
    require(summarize([paired_ratios(baseline, candidate)] * 7)["screen"] == "HOLD", "Regression fixture failed")
    require(summarize([paired_ratios(baseline, baseline)] * 7)["screen"] == "HOLD", "No benefit fixture failed")
    for kind in ("hash", "coverage", "cohort", "nan", "micro"):
        bad = deepcopy(report)
        if kind == "hash":
            bad["coreSha256"] = "wrong"
        elif kind == "coverage":
            bad["runtime"].pop()
        elif kind == "cohort":
            bad["runtime"][0]["cohort"]["concurrency"] = 2
        elif kind == "nan":
            bad["runtime"][0]["elapsedMs"] = float("nan")
        else:
            bad["micro"][0]["checksum"] = 0
        try:
            verify(bad, ("core", "bench"))
        except ValueError:
            continue
        raise AssertionError(f"Mutation escaped: {kind}")
    same = [paired_ratios(baseline, baseline)] * 7
    require(summarize_noise(same)["screen"] == "AA_MEDIANS_WITHIN_BAND_REVIEW_REQUIRED",
            "A/A identical fixture failed")
    for factor in (.94, 1.06):
        noisy = deepcopy(baseline)
        noisy["seq1-explicit"]["itemsPerSecond"] *= factor
        result = summarize_noise([paired_ratios(baseline, noisy)] * 7)
        require(result["screen"] == "AA_NOISY_HOLD" and
                result["medianNoiseExcursions"] == ["seq1-explicit/itemsPerSecond"],
                "A/A symmetric noise fixture failed")
    print("Paired screening: benefit, no-benefit, regression and five negative fixtures passed; A/A three fixtures passed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--aa", action="store_true", help="Same exact root, HEAD and binaries; noise calibration only")
    parser.add_argument("--baseline-root", type=Path)
    parser.add_argument("--candidate-root", type=Path)
    parser.add_argument("--baseline-head")
    parser.add_argument("--candidate-head")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--host-label")
    parser.add_argument("--pairs", type=int, default=7)
    args = parser.parse_args()
    if args.self_test:
        self_test()
        return
    require(all((args.baseline_root, args.candidate_root, args.baseline_head,
                 args.candidate_head, args.output, args.host_label)), "Missing required arguments")
    require(7 <= args.pairs <= 21 and args.pairs % 2 == 1, "Require 7..21 odd pairs")
    roots = {"baseline": args.baseline_root.resolve(strict=True), "candidate": args.candidate_root.resolve(strict=True)}
    heads = {"baseline": args.baseline_head, "candidate": args.candidate_head}
    if args.aa:
        require(roots["baseline"] == roots["candidate"] and heads["baseline"] == heads["candidate"],
                "A/A requires the same exact root and HEAD")
    else:
        require(roots["baseline"] != roots["candidate"], "Separate worktrees required")
        require(heads["baseline"] != heads["candidate"], "Distinct commits required")
    dlls = {}
    hashes = {}
    path = Path("benchmarks/SmartPipe.Benchmarks/bin/Release/net10.0/SmartPipe.Benchmarks.dll")
    for role, root in roots.items():
        require(git(root, "rev-parse", "HEAD") == heads[role], f"Wrong {role} HEAD")
        require(not git(root, "status", "--porcelain", "--untracked-files=normal"), f"Dirty {role} worktree")
        dlls[role] = (root / path).resolve(strict=True)
        hashes[role] = (digest(dlls[role].with_name("SmartPipe.Core.dll")), digest(dlls[role]))
    if args.aa:
        require(hashes["baseline"] == hashes["candidate"], "A/A binary identity mismatch")
    else:
        require(hashes["baseline"][0] != hashes["candidate"][0], "Core binary did not change")
    # Compare committed workload bytes, not benchmark DLL hashes: deterministic
    # binaries may carry commit-specific metadata and project references.
    for rel in ("benchmarks/SmartPipe.Benchmarks/RuntimeIoBenchmarks.cs",
                "benchmarks/SmartPipe.Benchmarks/SpxRuntimeCostReport.cs",
                "benchmarks/SmartPipe.Benchmarks/Program.cs",
                "benchmarks/SmartPipe.Benchmarks/SmartPipe.Benchmarks.csproj",
                "benchmarks/SmartPipe.Benchmarks/packages.lock.json", "global.json", "Directory.Build.props",
                "Directory.Packages.props"):
        require(digest(roots["baseline"] / rel) == digest(roots["candidate"] / rel),
                f"Workload/build input changed: {rel}")
    out = args.output.resolve()
    require(all(not out.is_relative_to(root) for root in roots.values()), "Output must be outside worktrees")
    out.mkdir(parents=True, exist_ok=False)
    (out / "dotnet-info.txt").write_bytes(subprocess.check_output(["dotnet", "--info"], timeout=30))
    pairs = []
    reports = []
    common_env = None
    for i in range(args.pairs):
        medians = {}
        order = ("baseline", "candidate") if i % 2 == 0 else ("candidate", "baseline")
        for role in order:
            report_path = out / f"pair-{i:02}-{role}.json"
            completed = subprocess.run(["dotnet", str(dlls[role]), "--spx-runtime-cost", str(report_path)],
                                       cwd=roots[role], stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                       stdin=subprocess.DEVNULL, timeout=180, check=False)
            (out / f"pair-{i:02}-{role}.log").write_bytes(completed.stdout)
            require(completed.returncode == 0, f"{role} process failed in pair {i}")
            env, medians[role] = verify(json.loads(report_path.read_text(encoding="utf-8")), hashes[role])
            if common_env is None:
                common_env = env
            require(env == common_env, "Runtime environment changed during comparison")
            reports.append({"pair": i, "role": role, "file": report_path.name, "sha256": digest(report_path)})
            require((digest(dlls[role].with_name("SmartPipe.Core.dll")), digest(dlls[role])) == hashes[role],
                    "Binaries changed during measurement")
        pairs.append(paired_ratios(medians["baseline"], medians["candidate"]))
        print(f"Verified pair {i + 1}/{args.pairs}: {order}", flush=True)
    for role, root in roots.items():
        require(git(root, "rev-parse", "HEAD") == heads[role] and not git(root, "status", "--porcelain", "--untracked-files=normal"),
                "Worktree changed during measurement")
        require((digest(dlls[role].with_name("SmartPipe.Core.dll")), digest(dlls[role])) == hashes[role],
                "Binaries changed during comparison")
    result = summarize_noise(pairs) if args.aa else summarize(pairs)
    result.update({"heads": heads, "hashes": hashes, "hostLabel": args.host_label,
                   "host": platform.platform(), "logicalCpuCount": os.cpu_count(),
                   "runtimeEnvironment": dict(zip(ENV_FIELDS, common_env)), "reports": reports,
                   "mode": "aa" if args.aa else "ab",
                   "measurement": "Median of paired process medians, candidate/baseline. Unprofiled screening only."})
    with (out / "summary.json").open("x", encoding="utf-8") as stream:
        json.dump(result, stream, indent=2)
        stream.write("\n")
    print(result["screen"], "manual host and correctness review required")


if __name__ == "__main__":
    main()
