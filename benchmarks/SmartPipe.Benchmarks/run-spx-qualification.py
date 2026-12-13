#!/usr/bin/env python3
"""SPX-02C: serial paired screening / operator-controlled host qualification.

Uses existing SmartPipe workloads; never changes runtime or accepts a release.
No external Python packages. Requires Python 3.10+, Git and the pinned .NET SDK.
"""
import argparse
import copy
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import shutil
import statistics
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
BENCH = ROOT / "benchmarks/SmartPipe.Benchmarks"
MIB = 1024 * 1024
ARMS = ("count4", "count16", "count128", "weighted")
PROFILES = ("payload", "clustered", "paged")
TIMING_KEYS = ("completedPerSecond", "p95Microseconds", "p99Microseconds",
               "allocatedBytes", "cpuMs", "drainAfterSourceExhaustedMs",
               "peakOutstandingPayloadBytes")
MEMORY_KEYS = ("sampledManagedHeapBytes", "sampledWorkingSetBytes",
               "peakOutstandingPayloadBytes", "memorySamples")


def run(args, cwd=ROOT, env=None, capture=False, timeout=600):
    return subprocess.run([str(x) for x in args], cwd=cwd, env=env,
                          check=True, text=True, capture_output=capture,
                          timeout=timeout).stdout


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2, allow_nan=False) + "\n",
                    encoding="utf-8")


def build(out):
    project = BENCH / "SmartPipe.Benchmarks.csproj"
    run(["dotnet", "restore", project, "--locked-mode",
         "-p:DisableImplicitLibraryPacksFolder=true"])
    run(["dotnet", "build", project, "-c", "Release", "--no-restore", "-warnaserror"])
    source = BENCH / "bin/Release/net10.0/SmartPipe.Benchmarks.dll"
    # Build outside the repository so CPM and Directory.Build.props do not leak
    # into the isolated published-package consumer.
    with tempfile.TemporaryDirectory(prefix="spx-published-") as temp:
        published = Path(temp)
        harness = BENCH / "SpxPracticalBaseline.cs"
        (published / harness.name).write_bytes(harness.read_bytes())
        (published / "global.json").write_bytes((ROOT / "global.json").read_bytes())
        (published / "Published.csproj").write_text(
            """<Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup>
        <OutputType>Exe</OutputType>
        <TargetFramework>net10.0</TargetFramework>
        <ImplicitUsings>enable</ImplicitUsings>
        <Nullable>enable</Nullable>
        <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
        <NuGetAudit>true</NuGetAudit>
        <NuGetAuditMode>all</NuGetAuditMode>
      </PropertyGroup>
      <ItemGroup>
        <PackageReference Include="SmartPipe.Core" Version="[2.3.0]" />
        <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="[10.0.12]" />
      </ItemGroup>
    </Project>
    """, encoding="utf-8")
        (published / "Program.cs").write_text(
            """using SmartPipe.Benchmarks;
    if (args is not ["--spx-baseline", var engine, var scenario, var mode, var path])
        throw new ArgumentException("Expected baseline arguments.");
    await SpxPracticalBaseline.WriteAsync(engine, scenario, mode, path);
    """, encoding="utf-8")
        cache = published / "packages"
        env = dict(os.environ, NUGET_PACKAGES=str(cache))
        for lock in ("--use-lock-file", "--locked-mode"):
            run(["dotnet", "restore", "Published.csproj", lock,
                 "--source", "https://api.nuget.org/v3/index.json",
                 "-p:DisableImplicitLibraryPacksFolder=true"], cwd=published, env=env)
        run(["dotnet", "build", "Published.csproj", "-c", "Release", "--no-restore",
             "-warnaserror"], cwd=published, env=env)
        nupkg = cache / "smartpipe.core/2.3.0/smartpipe.core.2.3.0.nupkg"
        write_json(out / "published-build-evidence.json",
                   {"packageSha256": sha(nupkg),
                    "lock": json.loads((published / "packages.lock.json").read_text()),
                    "harnessSha256": sha(published / harness.name)})
        destination = out / "published-bin"
        shutil.copytree(published / "bin/Release/net10.0", destination)
        return source, destination / "Published.dll"


def configuration(profile, arm):
    if profile == "cheap":
        return "cheap", arm, {"Count": 10000, "Capacity": 128,
                               "Payload": False, "Io": False,
                               "Pattern": "regular", "PagePauseMs": 0}
    capacity = {"count4": 4, "count16": 16, "count128": 128, "weighted": 128}[arm]
    return profile + str(capacity), ("weighted" if arm == "weighted" else "source"), {
        "Count": 512, "Capacity": capacity, "Payload": True, "Io": False,
        "Pattern": "regular" if profile == "payload" else profile,
        "PagePauseMs": 40 if profile == "paged" else 0}


def verify(row, profile, arm, mode, core_hash):
    scenario, engine, spec = configuration(profile, arm)
    limit = 4 * MIB if arm == "weighted" else None
    if (row["scenario"], row["engine"], row["mode"], row["spec"],
            row["workers"], row["inputWeightLimit"]) != (scenario, engine, mode, spec, 4, limit):
        raise ValueError("Workload, engine, capacity or budget mismatch")
    if row["coreAssemblySha256"].lower() != core_hash:
        raise ValueError("Core binary identity mismatch")
    result = row["result"]
    count = spec["Count"]
    if tuple(result[k] for k in ("offered", "accepted", "completed", "attempts", "dropped", "failed", "retries",
                                  "peakConcurrentSinkWrites")) != (count, count, count, count, 0, 0, 0, 1):
        raise ValueError("Incorrect accounting or sink serialization")
    if result["attemptsById"] != [1] * count or not 1 <= result["peakActiveAttempts"] <= 4:
        raise ValueError("Incorrect attempt identity or concurrency")
    ticks = sorted(result["latencyTicks"])
    frequency = row["stopwatchFrequency"]
    if len(ticks) != count or ticks[0] < 0 or frequency <= 0:
        raise ValueError("Invalid raw latency")
    for q, key in ((0.95, "p95Microseconds"), (0.99, "p99Microseconds")):
        expected = ticks[math.ceil(q * count) - 1] * 1_000_000 / frequency
        if not math.isclose(result[key], expected, rel_tol=1e-12, abs_tol=1e-9):
            raise ValueError("Invalid percentile")
    bound = 0 if not spec["Payload"] else (limit or spec["Capacity"] * MIB) + 5 * MIB
    if not 0 <= result["peakOutstandingPayloadBytes"] <= bound:
        raise ValueError("Outstanding payload bound violated")
    for key in TIMING_KEYS:
        if not math.isfinite(result[key]) or result[key] < 0:
            raise ValueError("Invalid timing metric: " + key)
    if result["completedPerSecond"] <= 0 or result["elapsedSeconds"] <= 0:
        raise ValueError("Nonpositive throughput")
    if not math.isclose(result["completedPerSecond"], count / result["elapsedSeconds"], rel_tol=1e-12):
        raise ValueError("Throughput inconsistent with elapsed time")
    if mode == "memory":
        if result["memorySamples"] < 1:
            raise ValueError("Missing memory samples")
        for key in MEMORY_KEYS:
            if not math.isfinite(result[key]) or result[key] < 0:
                raise ValueError("Invalid memory metric: " + key)
    elif result["memorySamples"] != 0 or result["sampledManagedHeapBytes"] is not None or result["sampledWorkingSetBytes"] is not None:
        raise ValueError("Memory sampling must not run in timing mode")
    return result


def describe(values):
    return {"median": statistics.median(values), "min": min(values), "max": max(values)}


def self_test():
    scenario, engine, spec = configuration("clustered", "weighted")
    count = spec["Count"]
    ticks = list(range(1, count + 1))
    row = {
        "scenario": scenario, "engine": engine, "mode": "timing", "spec": spec,
        "workers": 4, "inputWeightLimit": 4 * MIB, "coreAssemblySha256": "a" * 64,
        "stopwatchFrequency": 1_000_000,
        "result": {
            "offered": count, "accepted": count, "completed": count, "attempts": count,
            "dropped": 0, "failed": 0, "retries": 0, "peakConcurrentSinkWrites": 1,
            "attemptsById": [1] * count, "peakActiveAttempts": 4, "latencyTicks": ticks,
            "p95Microseconds": ticks[math.ceil(0.95 * count) - 1],
            "p99Microseconds": ticks[math.ceil(0.99 * count) - 1],
            "completedPerSecond": count / 2, "elapsedSeconds": 2,
            "allocatedBytes": 1000, "cpuMs": 100,
            "drainAfterSourceExhaustedMs": 10, "peakOutstandingPayloadBytes": 9 * MIB,
            "memorySamples": 0, "sampledManagedHeapBytes": None, "sampledWorkingSetBytes": None,
        },
    }
    verify(row, "clustered", "weighted", "timing", "a" * 64)
    mutations = (
        (("inputWeightLimit",), 5 * MIB),
        (("coreAssemblySha256",), "b" * 64),
        (("spec", "Capacity"), 16),
        (("result", "attemptsById", 0), 2),
        (("result", "peakConcurrentSinkWrites"), 2),
        (("result", "peakOutstandingPayloadBytes"), 9 * MIB + 1),
        (("result", "p99Microseconds"), 0),
        (("result", "memorySamples"), 1),
        (("result", "completedPerSecond"), 1),
    )
    for fields, value in mutations:
        changed = copy.deepcopy(row)
        target = changed
        for field in fields[:-1]:
            target = target[field]
        target[fields[-1]] = value
        try:
            verify(changed, "clustered", "weighted", "timing", "a" * 64)
        except ValueError:
            continue
        raise AssertionError(f"Evidence verifier accepted mutation {fields}")
    print("SPX qualification verifier: positive fixture and nine negative mutations passed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--source-dll", type=Path)
    parser.add_argument("--published-dll", type=Path)
    parser.add_argument("--repetitions", type=int, default=7)
    parser.add_argument("--memory-repetitions", type=int, default=3)
    parser.add_argument("--host-label", default="operator-unqualified")
    args = parser.parse_args()
    self_test()
    if args.self_test:
        return
    if args.output is None:
        parser.error("--output is required for qualification.")
    if args.repetitions < 3 or args.memory_repetitions < 1:
        parser.error("At least three timing and one memory repetition required.")
    if bool(args.source_dll) != bool(args.published_dll):
        parser.error("Specify both existing DLLs or neither to build both.")
    head = run(["git", "rev-parse", "HEAD"], capture=True).strip()
    if run(["git", "status", "--porcelain", "--untracked-files=no"], capture=True).strip():
        raise ValueError("Tracked checkout must be clean.")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    if args.source_dll:
        source, published = args.source_dll.resolve(), args.published_dll.resolve()
    else:
        source, published = build(out)
    core = {"source": sha(source.parent / "SmartPipe.Core.dll"),
            "published": sha(published.parent / "SmartPipe.Core.dll")}
    if core["source"] == core["published"]:
        raise ValueError("Expected distinct source and published Core binaries.")
    manifest = {"head": head, "hostLabel": args.host_label, "platform": platform.platform(),
                "processor": platform.processor(), "logicalCpus": os.cpu_count(),
                "python": sys.version, "dotnetInfo": run(["dotnet", "--info"], capture=True),
                "coreSha256": core, "sourceDllSha256": sha(source),
                "publishedDllSha256": sha(published), "repetitions": args.repetitions,
                "memoryRepetitions": args.memory_repetitions,
                "harnessSha256": sha(BENCH / "SpxPracticalBaseline.cs"),
                "weightedHarnessSha256": sha(BENCH / "SpxWeightedBaseline.cs"),
                "runnerSha256": sha(Path(__file__)),
                "buildProvenance": "existing DLLs supplied by operator or CI" if args.source_dll else "built from clean checkout and isolated NuGet restore",
                "hostQualification": "operator-declared only; no automatic promotion"}
    write_json(out / "environment.json", manifest)
    raw = out / "raw"
    raw.mkdir()
    results = {}
    order = []
    cohorts = [(profile, ARMS) for profile in PROFILES] + [("cheap", ("source", "published"))]
    for profile, arms in cohorts:
        for mode, repeats in (("timing", args.repetitions), ("memory", args.memory_repetitions)):
            if profile == "cheap" and mode == "memory":
                continue
            for repetition in range(repeats):
                # Rotate and reverse in alternate blocks to distribute order effects.
                offset = repetition % len(arms)
                rotated = arms[offset:] + arms[:offset]
                if (repetition // len(arms)) % 2:
                    rotated = rotated[::-1]
                for arm in rotated:
                    scenario, engine, _ = configuration(profile, arm)
                    path = raw / f"{profile}-{arm}-{mode}-{repetition}.json"
                    dll = published if engine == "published" else source
                    command = ["dotnet", dll, "--spx-weighted-qualification", scenario, mode, path] if engine == "weighted" else [
                        "dotnet", dll, "--spx-baseline", engine, scenario, mode, path]
                    run(command, timeout=120)
                    row = json.loads(path.read_text(encoding="utf-8"))
                    result = verify(row, profile, arm, mode, core["published" if engine == "published" else "source"])
                    results.setdefault((profile, arm, mode), []).append(result)
                    order.append(path.name)
    if run(["git", "rev-parse", "HEAD"], capture=True).strip() != head or run(
            ["git", "status", "--porcelain", "--untracked-files=no"], capture=True).strip():
        raise ValueError("Checkout changed during qualification.")
    groups = []
    for (profile, arm, mode), values in results.items():
        keys = TIMING_KEYS if mode == "timing" else MEMORY_KEYS
        groups.append({"profile": profile, "arm": arm, "mode": mode,
                       "metrics": {key: describe([r[key] for r in values]) for key in keys}})
    ratios = []
    for profile in PROFILES:
        for control in ARMS[:-1]:
            for mode in ("timing", "memory"):
                keys = ("completedPerSecond", "p99Microseconds", "allocatedBytes",
                        "peakOutstandingPayloadBytes") if mode == "timing" else MEMORY_KEYS[:-1]
                candidate = results[(profile, "weighted", mode)]
                baseline = results[(profile, control, mode)]
                ratios.append({"profile": profile, "control": control, "mode": mode,
                               "weightedOverControl": {key: describe([a[key] / b[key] for a, b in zip(candidate, baseline)])
                                                       for key in keys if all(b[key] > 0 for b in baseline)}})
    disabled = {key: describe([a[key] / b[key] for a, b in zip(results[("cheap", "source", "timing")],
                results[("cheap", "published", "timing")])])
                for key in ("completedPerSecond", "allocatedBytes", "p99Microseconds")
                if all(b[key] > 0 for b in results[("cheap", "published", "timing")])}
    expected = len(PROFILES) * len(ARMS) * (args.repetitions + args.memory_repetitions) + 2 * args.repetitions
    if len(order) != expected or len(set(order)) != expected:
        raise ValueError("Incomplete evidence")
    summary = {"head": head, "reports": expected, "executionOrder": order,
               "groups": groups, "pairedRatios": ratios, "disabledSourceOverPublished": disabled,
               "acceptance": "HOLD: inspect host, paired variation, practical benefit and API contract"}
    write_json(out / "summary.json", summary)
    print(f"Verified {expected} SPX-02C reports; no automatic performance acceptance.")
    for group in groups:
        metrics = {k: round(v["median"], 3) for k, v in group["metrics"].items()}
        print(group["profile"], group["arm"], group["mode"], json.dumps(metrics))
    print("Disabled path source/published ratios:", json.dumps(disabled))


if __name__ == "__main__":
    main()
