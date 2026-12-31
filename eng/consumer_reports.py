"""Verify the exact set of consumer reports in a CI workspace or an archived run."""
from __future__ import annotations

import argparse
import json
from pathlib import Path


def verify_reports(manifest, reports, version, mode):
    """Read (relative POSIX path, JSON bytes) pairs under the consumer report root."""
    expected = {}
    for scenario in manifest["scenarios"]:
        if (scenario.get("category") == "postgresql") != (mode == "postgresql"):
            continue
        key = scenario["id"]
        expected[key] = scenario
        if mode == "release" and scenario.get("alsoRunOnNet11"):
            expected["net11/" + key] = scenario

    if not expected or mode not in ("current", "release", "postgresql"):
        raise ValueError(f"No consumer inventory for {mode}")

    count = 0
    for path, data in reports:
        # A run ID must not let two reports satisfy the same scenario.
        parts = path.split("/")
        key = "/".join(parts[:-2])
        scenario = expected.pop(key, None)
        if not scenario or parts[-1] != "result.json" or parts[-2] in ("", ".", ".."):
            raise ValueError(f"Unexpected or duplicate consumer report {path}")
        report = json.loads(data)
        if (report.get("schemaVersion") != 1 or report.get("scenario") != scenario["id"]
                or report.get("status") != "passed" or report.get("packageVersion") != version
                or report.get("restoreLocked") is not scenario["runSecondLockedRestore"]
                or sorted(report.get("observedSmartPipeDependencies", []))
                != sorted(scenario["expectedSmartPipeDependencies"])):
            raise ValueError(f"Consumer report does not match the manifest for {key}")

        verify_commands(key, scenario, report.get("commands", []))
        count += 1

    if expected:
        raise ValueError("Missing consumer reports for " + ", ".join(sorted(expected)))
    return count


def verify_commands(key, scenario, events):
    processes = [event for event in events if event["phase"] == "process"]
    commands = [event["command"].replace("\\", "/").strip() for event in processes]
    build = 2 if scenario["runSecondLockedRestore"] else 1
    if (len(commands) <= build + 1 or any(event["exitCode"] != 0 for event in processes)
            or not all(cmd.startswith("dotnet restore ") for cmd in commands[:build])
            or (build == 2 and "--locked-mode" not in commands[1].split())):
        raise ValueError(f"Incomplete or failed consumer commands for {key}")

    mode = scenario["mode"]
    if mode in ("publish-trimmed", "publish-native-aot"):
        native = mode == "publish-native-aot"
        if (not commands[build].startswith("dotnet publish ")
                or "-p:PublishTrimmed=true" not in commands[build].split()
                or ("-p:PublishAot=true" in commands[build].split()) != native
                or "/publish/" not in commands[build + 1]
                or commands[build + 1].startswith("dotnet ") == native):
            raise ValueError(f"Missing {mode} execution evidence for {key}")
        # A diagnostic is a separate, intentionally unsuccessful publish.
        if scenario.get("expectedPublishDiagnostic") and not any(
                event["phase"] == "expected-publish-diagnostic" and event["exitCode"] != 0 for event in events):
            raise ValueError(f"Missing expected publish diagnostic for {key}")
        return

    # A copy of the .NET 10 report cannot stand in for the .NET 11 execution.
    net11 = key.startswith("net11/")
    framework = "net11.0" if net11 else "net10.0"
    if (not commands[build].startswith("dotnet build ")
            or any(("-p:TargetFramework=net11.0" in cmd.split()) != net11 for cmd in commands[:build + 1])
            or not commands[-1].startswith("dotnet ") or f"/{framework}/" not in commands[-1]):
        raise ValueError(f"Missing {framework} execution evidence for {key}")
    if mode == "binary-compatibility" and not any(
            event["phase"] == "binary-runtime-replacement" and event["exitCode"] == 0 for event in events):
        raise ValueError(f"Missing binary runtime replacement for {key}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", required=True, choices=["current", "release", "postgresql"])
    parser.add_argument("--version", required=True)
    args = parser.parse_args()
    root = Path("artifacts/consumers")
    inventory = json.loads(Path("eng/consumer-scenarios.json").read_bytes())
    entries = ((p.relative_to(root).as_posix(), p.read_bytes()) for p in root.rglob("result.json"))
    verified = verify_reports(inventory, entries, args.version, args.mode)
    print(f"Verified {verified} consumer reports for {args.version} ({args.mode}).")
