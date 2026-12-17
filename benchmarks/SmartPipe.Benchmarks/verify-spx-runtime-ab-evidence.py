"""Replay the immutable SPX A/B or A/A ZIP evidence without running .NET.

The expected ZIP SHA-256 must come from an independent artifact record.
Use the same workload oracle; recompute all paired ratios from raw reports.
No result of this command implies promotion or host isolation.
"""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import sys
import zipfile

sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("spx_ab", Path(__file__).with_name("run-spx-runtime-ab.py"))
ab = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ab)
require = ab.require


def sha(data):
    return hashlib.sha256(data).hexdigest()


def replay(z, prefix, expected_base, expected_candidate):
    require(len(z.namelist()) == len(set(z.namelist())), "Duplicate ZIP entries")
    require(z.testzip() is None, "ZIP CRC failure")
    summary = json.loads(z.read(prefix + "summary.json"))
    mode = summary.get("mode", "ab")
    require(mode in ("aa", "ab"), "Unknown mode")
    require(summary["heads"] == {"baseline": expected_base, "candidate": expected_candidate}, "Wrong HEADs")
    hashes = summary["hashes"]
    require(set(hashes) == {"baseline", "candidate"} and
            all(len(v) == 2 and all(re.fullmatch(r"[0-9a-f]{64}", h) for h in v) for v in hashes.values()),
            "Malformed binary hashes")
    if mode == "aa":
        require(expected_base == expected_candidate and hashes["baseline"] == hashes["candidate"], "Not A/A")
    else:
        require(expected_base != expected_candidate and hashes["baseline"][0] != hashes["candidate"][0], "Not A/B")
    rows = summary["reports"]
    require(len(rows) % 2 == 0, "Odd number of reports")
    count = len(rows) // 2
    require(7 <= count <= 21 and count % 2 == 1, "Invalid pair count")
    pairs = {}
    seen = set()
    for row in rows:
        i, role = row["pair"], row["role"]
        require(type(i) is int and 0 <= i < count and role in hashes and (i, role) not in seen,
                "Invalid or duplicate report identity")
        seen.add((i, role))
        name = f"pair-{i:02}-{role}.json"
        require(row["file"] == name, "Wrong report filename")
        raw = z.read(prefix + name)
        require(sha(raw) == row["sha256"], "Report hash mismatch")
        env, medians = ab.verify(json.loads(raw), tuple(hashes[role]))
        require(dict(zip(ab.ENV_FIELDS, env)) == summary["runtimeEnvironment"], "Environment mismatch")
        require(bool(z.read(prefix + name.replace(".json", ".log"))), "Missing process log")
        pairs.setdefault(i, {})[role] = medians
    require(seen == {(i, role) for i in range(count) for role in hashes}, "Incomplete pair coverage")
    raw_pairs = [ab.paired_ratios(pairs[i]["baseline"], pairs[i]["candidate"]) for i in range(count)]
    actual = ab.summarize_noise(raw_pairs) if mode == "aa" else ab.summarize(raw_pairs)
    require(all(summary[k] == v for k, v in actual.items()), "Summary differs from raw evidence")
    return {"mode": mode, "pairs": count, "reports": len(rows), "runtimeRows": len(rows) * 27,
            "microRows": len(rows) * 15, **actual}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--zip", type=Path, required=True)
    parser.add_argument("--sha256", required=True)
    parser.add_argument("--baseline-head", required=True)
    parser.add_argument("--candidate-head", required=True)
    parser.add_argument("--prefix", default="runtime-ab/")
    args = parser.parse_args()
    require(ab.digest(args.zip) == args.sha256, "ZIP SHA-256 mismatch")
    with zipfile.ZipFile(args.zip) as z:
        result = replay(z, args.prefix, args.baseline_head, args.candidate_head)
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
