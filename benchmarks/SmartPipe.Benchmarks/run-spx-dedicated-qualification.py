"""Run the frozen SPX-04B.2c dedicated-host experiment; never auto-promote."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import zipfile

BASE = "eb0278393c6631f032a7f5adc6a6a41e6268bfdf"
CAND = "584bd7613265d654466400f64639f1d427975c62"
TOOLS = "9903fd1e8b854283a8c34d1458e8cdfb8a45f072"
SDK = "10.0.404"
PAIRS = 11
PROJECT = Path("benchmarks/SmartPipe.Benchmarks/SmartPipe.Benchmarks.csproj")
DLL = PROJECT.parent / "bin/Release/net10.0/SmartPipe.Benchmarks.dll"
RUNNER = "run-spx-runtime-ab.py"
REPLAY = "verify-spx-runtime-ab-evidence.py"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def write_json(path, data):
    with path.open("x", encoding="utf-8") as stream:
        json.dump(data, stream, indent=2)
        stream.write("\n")


def capture(args, cwd, env, log, timeout):
    with log.open("xb") as stream:
        result = subprocess.run([str(x) for x in args], cwd=cwd, env=env,
                                stdin=subprocess.DEVNULL, stdout=stream,
                                stderr=subprocess.STDOUT, timeout=timeout)
    if result.returncode:
        raise RuntimeError(f"Command failed ({result.returncode}): {args[0]}; see {log}")


def git(repo, *args):
    return subprocess.check_output(["git", "-C", str(repo), *args], timeout=60)


def binaries(root):
    dll = root / DLL
    return [digest(dll.with_name("SmartPipe.Core.dll")), digest(dll)]


def package(source, target, prefix=""):
    with zipfile.ZipFile(target, "x", zipfile.ZIP_DEFLATED) as archive:
        for path in sorted(source.rglob("*")):
            if path.is_file():
                archive.write(path, prefix + path.relative_to(source).as_posix())
    with zipfile.ZipFile(target) as archive:
        require(archive.testzip() is None, "Archive CRC failure")
    return digest(target)


def decision(aa, ab):
    require(aa["mode"] == "aa" and ab["mode"] == "ab", "Wrong qualification modes")
    require(aa["pairs"] == ab["pairs"] == PAIRS, "Wrong qualification pair count")
    require(aa["screen"] in ("AA_NOISY_HOLD", "AA_MEDIANS_WITHIN_BAND_REVIEW_REQUIRED"),
            "Invalid A/A screen")
    require(ab["screen"] in ("HOLD", "PASS_REVIEW_REQUIRED"), "Invalid A/B screen")
    return ("REVIEW_REQUIRED" if aa["screen"] == "AA_MEDIANS_WITHIN_BAND_REVIEW_REQUIRED"
            and ab["screen"] == "PASS_REVIEW_REQUIRED" else "HOLD")


def self_test():
    from tempfile import TemporaryDirectory
    aa = {"mode": "aa", "pairs": 11, "screen": "AA_MEDIANS_WITHIN_BAND_REVIEW_REQUIRED"}
    ab = {"mode": "ab", "pairs": 11, "screen": "PASS_REVIEW_REQUIRED"}
    require(decision(aa, ab) == "REVIEW_REQUIRED", "Positive decision failed")
    require(decision({**aa, "screen": "AA_NOISY_HOLD"}, ab) == "HOLD", "Noise hold escaped")
    require(decision(aa, {**ab, "screen": "HOLD"}) == "HOLD", "Regression hold escaped")
    for bad in ({**aa, "pairs": 7}, {**aa, "mode": "ab"}, {**aa, "screen": "PASS"}):
        try:
            decision(bad, ab)
        except ValueError:
            continue
        raise AssertionError("Invalid phase escaped")
    with TemporaryDirectory() as temp:
        root = Path(temp)
        source = root / "source"
        source.mkdir()
        (source / "report.json").write_text("{}", encoding="utf-8")
        target = root / "phase.zip"
        require(package(source, target, "runtime-ab/") == digest(target), "Digest mismatch")
        with zipfile.ZipFile(target) as archive:
            require(archive.read("runtime-ab/report.json") == b"{}", "Archive content mismatch")
        try:
            package(source, target)
        except FileExistsError:
            pass
        else:
            raise AssertionError("Overwrite escaped")
    print("Dedicated launcher: three decision cases, three invalid phases, ZIP and no-overwrite checks passed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--repo", type=Path, help="Existing Git clone containing the three frozen commits")
    parser.add_argument("--output", type=Path, help="New directory outside the clone")
    parser.add_argument("--host-note", help="Operator declaration: CPU, power mode, background load and isolation")
    args = parser.parse_args()
    if args.self_test:
        self_test()
        return
    require(args.repo and args.output and args.host_note and args.host_note.strip(),
            "--repo, --output and --host-note are required")
    repo = Path(git(args.repo.resolve(strict=True), "rev-parse", "--show-toplevel").decode().strip()).resolve()
    out = args.output.resolve()
    require(not out.is_relative_to(repo) and not repo.is_relative_to(out), "Output must be outside the clone")
    for head in (BASE, CAND, TOOLS):
        require(git(repo, "rev-parse", head + "^{commit}").decode().strip() == head, "Frozen commit unavailable")
    require(git(repo, "rev-parse", CAND + "^").decode().strip() == BASE, "Unexpected candidate parent")
    require(not any(os.environ.get(k, "") not in ("", "0") for k in
                    ("CORECLR_ENABLE_PROFILING", "COR_ENABLE_PROFILING", "DOTNET_STARTUP_HOOKS",
                     "DOTNET_DiagnosticPorts")), "Profiler/startup hook/diagnostic port configured")
    env = os.environ.copy()
    env["NUGET_PACKAGES"] = str(out / "nuget")
    out.mkdir(parents=True, exist_ok=False)
    evidence = out / "evidence"
    evidence.mkdir()
    tools = evidence / "tools"
    tools.mkdir()
    for name in (RUNNER, REPLAY):
        (tools / name).write_bytes(git(repo, "show", f"{TOOLS}:{PROJECT.parent.as_posix()}/{name}"))
    (tools / Path(__file__).name).write_bytes(Path(__file__).read_bytes())
    roots = {"baseline": out / "baseline", "candidate": out / "candidate"}
    heads = {"baseline": BASE, "candidate": CAND}
    write_json(evidence / "host.json", {
        "operatorDeclaration": args.host_note, "platform": platform.platform(),
        "processor": platform.processor(), "logicalCpuCount": os.cpu_count(),
        "python": sys.version, "heads": heads, "toolsHead": TOOLS, "sdk": SDK,
        "pairsPerPhase": PAIRS, "hostIsolationVerified": False,
        "runtimeOverrides": {k: os.environ[k] for k in
                             ("DOTNET_TieredCompilation", "DOTNET_TieredPGO", "DOTNET_ReadyToRun",
                              "COMPlus_TieredCompilation", "COMPlus_TieredPGO", "COMPlus_ReadyToRun",
                              "DOTNET_PROCESSOR_COUNT", "DOTNET_gcServer", "COMPlus_gcServer")
                             if k in os.environ},
        "toolSha256": {p.name: digest(p) for p in tools.iterdir()},
    })
    if platform.system() == "Windows":
        capture(["powercfg", "/getactivescheme"], repo, env, evidence / "power.txt", 30)
    for role, root in roots.items():
        capture(["git", "worktree", "add", "--detach", root, heads[role]], repo, env,
                evidence / f"{role}-checkout.log", 180)
        require(subprocess.check_output(["dotnet", "--version"], cwd=root, env=env,
                                       timeout=30).decode().strip() == SDK, "Wrong pinned SDK")
        capture(["dotnet", "restore", PROJECT, "--locked-mode", "-p:DisableImplicitLibraryPacksFolder=true"],
                root, env, evidence / f"{role}-restore.log", 900)
        capture(["dotnet", "build", PROJECT, "-c", "Release", "--no-restore", "-warnaserror"],
                root, env, evidence / f"{role}-build.log", 900)
    capture(["dotnet", "build-server", "shutdown"], roots["baseline"], env, evidence / "build-server.log", 120)
    identities = {role: binaries(root) for role, root in roots.items()}
    require(identities["baseline"][0] != identities["candidate"][0], "Core binary did not change")
    results = {}
    common_runtime = None
    for mode in ("aa", "ab"):
        other = "baseline" if mode == "aa" else "candidate"
        phase = evidence / mode
        command = [sys.executable, tools / RUNNER]
        if mode == "aa":
            command.append("--aa")
        command += ["--baseline-root", roots["baseline"], "--candidate-root", roots[other],
                    "--baseline-head", BASE, "--candidate-head", heads[other], "--pairs", PAIRS,
                    "--host-label", f"dedicated-local-{mode}", "--output", phase]
        print(f"Starting fixed {mode.upper()} phase ({PAIRS} pairs)", flush=True)
        capture(command, roots["baseline"], env, evidence / f"{mode}-launcher.log", 7200)
        summary = json.loads((phase / "summary.json").read_text(encoding="utf-8"))
        require(summary["hashes"] == {"baseline": identities["baseline"], "candidate": identities[other]},
                "Binary identity changed across phases")
        runtime = summary["runtimeEnvironment"]
        if common_runtime is None:
            common_runtime = runtime
        require(runtime == common_runtime, "Runtime environment changed across phases")
        archive = evidence / f"{mode}.zip"
        sha = package(phase, archive, "runtime-ab/")
        replay = evidence / f"{mode}-replay.json"
        capture([sys.executable, tools / REPLAY, "--zip", archive, "--sha256", sha,
                 "--baseline-head", BASE, "--candidate-head", heads[other]],
                roots["baseline"], env, replay, 120)
        results[mode] = json.loads(replay.read_text(encoding="utf-8"))
        results[mode]["archiveSha256"] = sha
        require(identities == {role: binaries(root) for role, root in roots.items()},
                "Binaries changed between phases")
    result = decision(results["aa"], results["ab"])
    write_json(evidence / "qualification.json", {
        "decision": result, "automaticPromotion": False, "hostIsolationVerified": False,
        "heads": heads, "hashes": identities,
        "aa": results["aa"], "ab": results["ab"],
    })
    bundle = out / "spx-dedicated-evidence.zip"
    sha = package(evidence, bundle)
    (out / "spx-dedicated-evidence.sha256").write_text(sha + "  " + bundle.name + "\n", encoding="ascii")
    print(result, "manual review required; evidence:", bundle, "SHA256:", sha, flush=True)


if __name__ == "__main__":
    main()
