"""Validate offline allocation-stack evidence and print non-additive hotspot signals."""
import argparse
import hashlib
import json
import math
from pathlib import Path

COHORTS = ("seq1-explicit", "par1-explicit")
SIGNALS = {
    "sink-executor": "SinkExecutor",
    "semaphore": "SemaphoreSlim",
    "state-machine-box": "GetStateMachineBox",
    "worker": "PipelineWorker",
    "producer": "PipelineProducer",
    "envelope": "ProcessingEnvelope",
    "benchmark": "RuntimeIoAllocationBenchmarks",
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def integer(value, minimum=0):
    return type(value) is int and value >= minimum


def verify(report, trace_hash):
    require(report["traceSha256"] == trace_hash, "Wrong raw trace hash")
    require(integer(report["processId"], 1), "Invalid process id")
    start, end = report["startMs"], report["endMs"]
    require(all(type(v) in (int, float) and math.isfinite(v) for v in (start, end))
            and 0 <= start < end, "Invalid marker interval")
    require(type(report["eventsLostReportedByReader"]) is int
            and report["eventsLostReportedByReader"] == 0, "Reader reported event loss")
    for key in ("beforeTicks", "afterTicks", "foreignTicks", "missingStacks", "missingStackWeightBytes"):
        require(integer(report[key]), f"Invalid {key}")
    groups = report["groups"]
    require(isinstance(groups, list) and groups, "Missing groups")
    total_ticks = total_weight = missing_ticks = missing_weight = 0
    unknown_ticks = unknown_weight = unresolved_ticks = unresolved_weight = 0
    keys = set()
    for row in groups:
        require(isinstance(row["type"], str) and row["type"], "Missing sampled type")
        stack = row["stack"]
        require(isinstance(stack, list) and all(isinstance(frame, str) and frame for frame in stack),
                "Malformed stack")
        key = (row["type"], tuple(stack))
        require(key not in keys, "Duplicate stack/type group")
        keys.add(key)
        ticks, weight = row["ticks"], row["intervalWeightBytes"]
        require(integer(ticks, 1) and integer(weight, 1), "Invalid group counters")
        total_ticks += ticks
        total_weight += weight
        if not stack:
            missing_ticks += ticks
            missing_weight += weight
        if "(unknown)" in stack:
            unknown_ticks += ticks
            unknown_weight += weight
        if not any(frame != "(unknown)" for frame in stack):
            unresolved_ticks += ticks
            unresolved_weight += weight
    require(integer(report["ticks"], 1) and total_ticks == report["ticks"], "Tick sum mismatch")
    require(integer(report["intervalWeightBytes"], 1) and total_weight == report["intervalWeightBytes"],
            "Weight sum mismatch")
    require(missing_ticks == report["missingStacks"] and missing_weight == report["missingStackWeightBytes"],
            "Missing-stack accounting mismatch")
    require(unresolved_ticks < total_ticks, "No symbol-resolved stacks")
    require(isinstance(report["readerVersion"], str) and report["readerVersion"], "Missing reader version")
    return {
        "ticks": total_ticks, "intervalWeightBytes": total_weight,
        "missingStackWeightFraction": missing_weight / total_weight,
        "unknownFrameTicks": unknown_ticks,
        "unknownFrameWeightFraction": unknown_weight / total_weight,
        "fullyUnresolvedTicks": unresolved_ticks,
        "fullyUnresolvedWeightFraction": unresolved_weight / total_weight,
        "signals": {
            name: {
                "ticks": sum(row["ticks"] for row in groups
                             if any(needle in frame for frame in row["stack"])),
                "intervalWeightFraction": sum(row["intervalWeightBytes"] for row in groups
                                              if any(needle in frame for frame in row["stack"])) / total_weight,
            }
            for name, needle in SIGNALS.items()
        },
        "topGroups": sorted(groups, key=lambda row: row["intervalWeightBytes"], reverse=True)[:10],
    }


def self_test():
    from copy import deepcopy
    fixture = {
        "traceSha256": "hash", "processId": 123, "startMs": 1.0, "endMs": 2.0,
        "eventsLostReportedByReader": 0, "readerVersion": "3.1.21",
        "beforeTicks": 1, "afterTicks": 2, "foreignTicks": 0,
        "ticks": 3, "intervalWeightBytes": 30, "missingStacks": 1,
        "missingStackWeightBytes": 10,
        "groups": [
            {"type": "sample", "stack": ["SemaphoreSlim.Wait", "SinkExecutor.WriteAsync"],
             "ticks": 2, "intervalWeightBytes": 20},
            {"type": "sample", "stack": [], "ticks": 1, "intervalWeightBytes": 10},
        ],
    }
    result = verify(fixture, "hash")
    require(result["signals"]["semaphore"]["intervalWeightFraction"] == 2 / 3, "Signal error")
    for key, value in (("traceSha256", "wrong"), ("eventsLostReportedByReader", 1),
                       ("endMs", 0), ("ticks", 4), ("intervalWeightBytes", 29),
                       ("missingStacks", 0), ("missingStackWeightBytes", 11)):
        bad = deepcopy(fixture)
        bad[key] = value
        try:
            verify(bad, "hash")
        except ValueError:
            continue
        raise AssertionError(f"Mutation escaped: {key}")
    bad = deepcopy(fixture)
    bad["groups"].append(deepcopy(bad["groups"][0]))
    try:
        verify(bad, "hash")
    except ValueError:
        pass
    else:
        raise AssertionError("Duplicate group escaped")
    # Unknown frames are a quality signal, not malformed evidence.
    mixed = deepcopy(fixture)
    mixed["groups"][0]["stack"].append("(unknown)")
    result = verify(mixed, "hash")
    require(result["unknownFrameTicks"] == 2
            and result["unknownFrameWeightFraction"] == 2 / 3
            and result["fullyUnresolvedWeightFraction"] == 1 / 3,
            "Unknown symbol accounting mismatch")
    for stack in (["(unknown)"], [""]):
        bad = deepcopy(fixture)
        bad["groups"][0]["stack"] = stack
        try:
            verify(bad, "hash")
        except ValueError:
            continue
        raise AssertionError(f"Unusable stack escaped: {stack!r}")
    print("Stack verifier: positive and mixed-symbol fixtures; ten negative mutations passed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--profile-dir", type=Path)
    args = parser.parse_args()
    if args.self_test:
        self_test()
        return
    if args.profile_dir is None:
        parser.error("--profile-dir is required")
    root = args.profile_dir
    manifest = json.loads((root / "manifest.json").read_text(encoding="utf-8"))
    rows = [r for r in manifest["traces"] if r["profile"] == "gc-verbose"]
    require(len(rows) == 2 and {r["cohort"] for r in rows} == set(COHORTS), "Wrong allocation cohort coverage")
    summary = {}
    for cohort in COHORTS:
        row = next(r for r in rows if r["cohort"] == cohort)
        stem = f"{cohort}-allocations"
        require(row["trace"] == stem + ".nettrace" and row["childReport"] == stem + ".json", "Wrong file names")
        raw, child = root / row["trace"], root / row["childReport"]
        trace_hash = digest(raw)
        require(trace_hash == row["traceSha256"] and raw.stat().st_size == row["traceBytes"], "Raw trace mismatch")
        require(digest(child) == row["childReportSha256"], "Child report mismatch")
        child_report = json.loads(child.read_text(encoding="utf-8"))
        require(child_report["cohort"] == cohort
                and child_report["coreSha256"] == manifest["coreSha256"]
                and child_report["benchmarkSha256"] == manifest["benchmarkSha256"]
                and child_report["verifiedItems"] == manifest["repetitions"] * 10000,
                "Child workload mismatch")
        path = root / f"{stem}-stacks.json"
        report = json.loads(path.read_text(encoding="utf-8"))
        result = verify(report, trace_hash)
        summary[cohort] = {
            "traceSha256": trace_hash, "stackReportSha256": digest(path),
            "verifiedItems": child_report["verifiedItems"], **result,
        }
        print(json.dumps({"cohort": cohort, **{k: v for k, v in result.items() if k != "topGroups"}}, indent=2))
    with (root / "allocation-stack-summary.json").open("x", encoding="utf-8") as out:
        json.dump({"measurement": "Sampled interval weights; overlapping stack signals, not causal allocation attribution",
                   "cohorts": summary}, out, indent=2)
        out.write("\n")
    print("Verified both marker-filtered allocation-stack reports; manual attribution review required.")


if __name__ == "__main__":
    main()
