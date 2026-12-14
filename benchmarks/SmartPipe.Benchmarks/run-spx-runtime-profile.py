"""Collect separate EventPipe allocation and sampled-thread traces for SPX-04B.1.

The traces are diagnostic, not timing or promotion evidence. Use the same built
benchmark DLL for both cohorts and retain the child reports and trace hashes.
"""
import argparse
import hashlib
import json
import math
from pathlib import Path
import subprocess

COHORTS = {"seq1-explicit": 1, "par1-explicit": 4}
PROFILES = {
    "allocations": "gc-verbose",
    "thread-time": "dotnet-sampled-thread-time,dotnet-common",
}
TOOL_VERSION = "10.0.750501"


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def run(command, log):
    completed = subprocess.run(
        [str(part) for part in command], stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=180, check=False,
    )
    log.write_bytes(completed.stdout)
    if completed.returncode != 0:
        raise RuntimeError(f"Command failed ({completed.returncode}); see {log}")


def verify(report, cohort, repetitions, core_hash, benchmark_hash):
    expected = {
        "cohort": cohort, "concurrency": COHORTS[cohort], "stages": 1,
        "hasSink": True, "asyncTransform": False, "observers": 0,
        "explicitCorrelation": True, "warmups": 3, "repetitions": repetitions,
        "itemsPerRun": 10000, "verifiedItems": repetitions * 10000,
        "coreSha256": core_hash, "benchmarkSha256": benchmark_hash,
    }
    for key, value in expected.items():
        actual = report.get(key)
        if type(actual) is not type(value) or actual != value:
            raise ValueError(f"Invalid {key}: {actual!r}, expected {value!r}")
    elapsed = report.get("elapsedMs")
    if type(elapsed) not in (int, float) or not math.isfinite(elapsed) or elapsed <= 0:
        raise ValueError("Invalid measured interval")
    if type(report.get("processors")) is not int or report["processors"] < 1:
        raise ValueError("Invalid processor count")
    for key in ("framework", "architecture"):
        if not isinstance(report.get(key), str) or not report[key]:
            raise ValueError(f"Missing environment field: {key}")


def self_test():
    report = {
        "cohort": "seq1-explicit", "concurrency": 1, "stages": 1,
        "hasSink": True, "asyncTransform": False, "observers": 0,
        "explicitCorrelation": True, "warmups": 3, "repetitions": 16,
        "itemsPerRun": 10000, "verifiedItems": 160000, "elapsedMs": 1.0,
        "coreSha256": "a", "benchmarkSha256": "b",
        "processors": 4, "framework": ".NET", "architecture": "X64",
    }
    verify(report, "seq1-explicit", 16, "a", "b")
    for key, bad in (
        ("cohort", "par1-explicit"), ("concurrency", True),
        ("hasSink", False), ("verifiedItems", 159999),
        ("coreSha256", "wrong"), ("benchmarkSha256", "wrong"),
        ("elapsedMs", float("nan")), ("processors", 0),
    ):
        try:
            verify({**report, key: bad}, "seq1-explicit", 16, "a", "b")
        except ValueError:
            continue
        raise AssertionError(f"Mutation escaped: {key}")
    print("SPX profile verifier: positive fixture and eight negative mutations passed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--trace-tool", type=Path)
    parser.add_argument("--dll", type=Path)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--repetitions", type=int, default=64)
    args = parser.parse_args()
    if args.self_test:
        self_test()
        return
    if not all((args.trace_tool, args.dll, args.output)):
        parser.error("--trace-tool, --dll and --output are required")
    if not 16 <= args.repetitions <= 256:
        parser.error("repetitions must be in [16, 256]")
    dll = args.dll.resolve(strict=True)
    core = dll.with_name("SmartPipe.Core.dll")
    trace_tool = args.trace_tool.resolve(strict=True)
    root = args.output.resolve()
    root.mkdir(parents=True, exist_ok=False)
    core_hash, benchmark_hash = digest(core), digest(dll)
    run([trace_tool, "--version"], root / "tool-version.txt")
    if TOOL_VERSION not in (root / "tool-version.txt").read_text(encoding="utf-8"):
        raise ValueError("Unexpected dotnet-trace version")
    run(["dotnet", "--info"], root / "dotnet-info.txt")
    rows = []
    for mode, profile in PROFILES.items():
        for cohort in COHORTS:
            stem = f"{cohort}-{mode}"
            trace = root / f"{stem}.nettrace"
            report_path = root / f"{stem}.json"
            command = [
                trace_tool, "collect", "--profile", profile,
                "--providers", "SmartPipe-SPX-Profile:0xFFFFFFFFFFFFFFFF:4",
                "--output", trace, "--", "dotnet", "exec", dll,
                "--spx-runtime-profile", cohort, args.repetitions, report_path,
            ]
            run(command, root / f"{stem}-collect.log")
            report = json.loads(report_path.read_text(encoding="utf-8"))
            verify(report, cohort, args.repetitions, core_hash, benchmark_hash)
            if trace.stat().st_size == 0:
                raise ValueError("Empty trace")
            if mode == "thread-time":
                for inclusive in (False, True):
                    log = root / f"{stem}-{'inclusive' if inclusive else 'exclusive'}.txt"
                    command_report = [trace_tool, "report", trace, "topN", "-n", "30"]
                    if inclusive:
                        command_report.append("--inclusive")
                    run(command_report, log)
                    if not log.read_bytes().strip():
                        raise ValueError("Empty sampled-thread report")
            rows.append({
                "cohort": cohort, "profile": profile, "trace": trace.name,
                "traceBytes": trace.stat().st_size, "traceSha256": digest(trace),
                "childReport": report_path.name, "childReportSha256": digest(report_path),
            })
            print(f"Verified {stem}: {report['verifiedItems']} items, {trace.stat().st_size} trace bytes")
    if digest(core) != core_hash or digest(dll) != benchmark_hash:
        raise ValueError("Benchmark binaries changed during collection")
    (root / "manifest.json").write_text(json.dumps({
        "measurement": "EventPipe diagnostics only; not a performance comparison",
        "coreSha256": core_hash, "benchmarkSha256": benchmark_hash,
        "repetitions": args.repetitions, "toolVersion": TOOL_VERSION, "traces": rows,
    }, indent=2) + "\n", encoding="utf-8")
    print("Verified four diagnostic trace/child-report pairs; manual stack review required.")


if __name__ == "__main__":
    main()
