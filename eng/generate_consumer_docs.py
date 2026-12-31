#!/usr/bin/env python3
"""Check the small application indexes or build the full offline DocFX bundle."""
import argparse
from collections import Counter
import json
from pathlib import Path
import posixpath
import re
import sys
from urllib.parse import urlsplit
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
DOCS = ROOT / "docs"
SCENARIOS = "tests/Consumers/Scenarios"

# Point to real, registered NuGet consumers. Never scan arbitrary checkouts,
# logs or maintainer evidence for material to include in a public bundle.
RECIPES = (
    ("Describe and run a pipeline with Native AOT", "core-nativeaot", "Program.cs", "definition.Describe("),
    ("Filter nulls, observe values and batch after a stage", "transforms-direct", "Program.cs", ".ReadValuesAsync()"),
    ("Read and write caller-owned channels", "channels-direct", "Program.cs", ".ToChannel("),
    ("Filter a channel and check logging privacy", "channel-logging-composition", "Program.cs", ".WhereNotNull("),
    ("Import a picked NDJSON stream with generated metadata", "json-nativeaot", "StreamImport.cs", ".FromNdjsonStream("),
    ("Cancel, reopen and replace a file", "json-nativeaot", "Program.cs", "PipelineStream.ReplaceFileAsync("),
    ("Test a pipeline without a test framework dependency", "testing-direct", "Program.cs", "TestPipelineRunner.RunAsync("),
    ("Validate CSV and stream valid rows to NDJSON", "postgresql-system-validation", "Workloads.cs", "StreamingWithRecoveryAsync"),
    ("Batch validated CSV rows for PostgreSQL COPY", "postgresql-system-validation", "Workloads.cs", "CsvToPostgreSqlAsync"),
    ("Retry mapping between HTTP JSON and a database sink", "postgresql-system-validation", "Workloads.cs", "HttpAsync"),
    ("Check hosted service readiness and shutdown", "postgresql-system-validation", "Workloads.cs", "HostedAsync"),
    ("Replay dead letters with trace correlation", "postgresql-system-validation", "Workloads.cs", "RecoveryAsync"),
)

GUIDES = (
    "getting-started.md", "recipes/compiled-examples.md", "reference/api-overview.md", "recipes/bounded-output.md",
    "recipes/native-streams.md", "recipes/testing-pipelines.md", "recipes/graceful-shutdown.md",
    "recipes/retry-timeout-deadletter.md", "runtime-contracts.md", "aot-compatibility.md",
    "postgresql.md", "transforms.md", "channels.md", "recipes/troubleshooting.md",
    "recipes/cookbook.md", "recipes/production.md", "recipes/native-ui.md",
    "reference/api-selection.md", "reference/anti-patterns.md",
)


def read(path):
    return path.read_text(encoding="utf-8-sig")


def encode(value):
    return json.dumps(value, ensure_ascii=False, indent=2) + "\n"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def diagnostics(source, guide):
    codes = re.findall(r'"(SPF[0-9]+)"', source)
    rows = re.findall(r"^\| `(SPF[0-9]+)` \| ([^|\n]+) \| ([^|\n]+) \|$", guide, re.MULTILINE)
    require(codes and len(codes) == len(set(codes)) and Counter(codes) == Counter(r[0] for r in rows),
            "Each PipelineFlowWarning code must have exactly one row in bounded-output.md.")
    return [{"code": code, "condition": condition, "action": action} for code, condition, action in rows]


def active_api(shipped, unshipped):
    def lines(text):
        return {s.strip() for s in text.splitlines() if s.strip() and not s.startswith("#")}

    current = lines(unshipped)
    removed = {s.removeprefix("*REMOVED*") for s in current if s.startswith("*REMOVED*")}
    return sorted((lines(shipped) - removed) | {s for s in current if not s.startswith("*REMOVED*")})


def package_api(package):
    name = package["id"]
    require(re.fullmatch(r"SmartPipe(?:\.[A-Za-z0-9]+)+", name), "Unexpected package ID.")
    files = [f"src/{name}/PublicAPI.{state}.txt" for state in ("Shipped", "Unshipped")]
    require(files == package["apiFiles"], f"Check API manifest ownership for {name}.")
    signatures = active_api(*(read(ROOT / f) for f in files))
    require(signatures and set(package["entryPoints"]) <= set(signatures),
            f"Missing or removed entry point in {name}.")
    return {"id": name, "signatures": signatures}


def recipes(scenarios):
    result = []
    for task, key, file, marker in RECIPES:
        scenario = scenarios[key]
        project = scenario["templatePath"]
        require(re.fullmatch(rf"{SCENARIOS}/[a-z0-9.-]+/Consumer\.csproj", project),
                f"Unexpected example location for {key}.")
        source = Path(project).with_name(file)
        require(marker in read(ROOT / source), f"Missing {marker} in {source}.")
        result.append({"task": task, "scenario": key, "project": project,
                       "source": source.as_posix(), "find": marker})
    return result


def examples(scenarios, registered, packages):
    apps = []
    for path, task, output in (
        ("EvenSquares.cs", "Filter, transform and stream values", ["4", "16", "36"]),
        ("BatchTotals.cs", "Group values including the final partial batch", ["3, 3"]),
        ("native/Import.cs", "Cancel a staged NDJSON import and reopen the picked stream",
         ["Cancelled after 1 row. Previous export preserved.", "Published 2 rows."]),
    ):
        source = ROOT / "examples" / path
        projects = re.findall(r"^#:project (.+)$", read(source), re.M)
        require(projects, f"No project reference in {path}.")
        ids = []
        for project in projects:
            name = Path(project).stem
            require(name in packages and (source.parent / project).resolve() ==
                    ROOT / "src" / name / (name + ".csproj"), f"Unexpected example reference in {path}.")
            ids.append(name)
        apps.append({"task": task, "source": "examples/" + path, "packages": ids,
                     "command": f"dotnet run --file examples/{path} -c Release", "stdout": output})
    consumers = []
    for item in registered:
        scenario = scenarios[item["scenario"]]
        consumers.append({**item, "mode": scenario["mode"], "packages": scenario["packageIds"]})
    return {"fileApps": apps, "packageConsumers": consumers}


def verify_configuration(schema, signatures, prefix):
    """Match the JSON profile to active public options. Clock is injected in code."""
    require(schema.get("x-smartpipe-versionPrefix") == prefix and schema.get("x-smartpipe-schemaVersion") == 1,
            "Check the configuration schema version.")
    sections = schema["$defs"]
    for name in ("PipelineRuntimeOptions", "AdaptiveParallelismOptions", "ObserverDispatchOptions",
                 "TimedAttemptAdmissionOptions", "RetryBudgetOptions"):
        section = schema if name == "PipelineRuntimeOptions" else sections[name]
        properties = {match[1] for line in signatures
                      if (match := re.match(rf"SmartPipe\.Core\.{name}\.(\w+)\.get ->", line))}
        if name == "PipelineRuntimeOptions":
            properties.discard("Clock")
        require(properties and properties == set(section["properties"]) and not section["additionalProperties"],
                f"Configuration schema does not match {name}.")
    observers = sections["ObserverDispatchOptions"]["properties"]
    enums = {}
    for name, field in (
        ("PipelineOutputPolicy", schema["properties"]["OutputPolicy"]),
        ("ObserverDispatchMode", observers["Mode"]),
        ("ObserverFailureMode", observers["FailureMode"]),
        ("TimedAttemptAdmissionMode", sections["TimedAttemptAdmissionOptions"]["properties"]["Mode"]),
    ):
        values = {match[1]: int(match[2]) for line in signatures
                  if (match := re.match(rf"SmartPipe\.Core\.{name}\.(\w+) = (\d+) ->", line))}
        require(values and set(values) == set(field["enum"]), f"Configuration schema does not match {name}.")
        enums[name] = values
    return enums["PipelineOutputPolicy"]


def migration_map(prefix, previous, policies, apis):
    index = read(DOCS / "reference/compatibility/README.md")
    transitions = []
    for start, end in re.findall(r"^\| (\d+\.\d+\.\d+) \| (\d+\.\d+\.\d+)\b", index, re.M):
        step = {"from": start, "to": end,
                "guide": f"docs/migration/{end}-integration-packages.md",
                "matrix": f"docs/reference/compatibility/{start}-to-{end}.md",
                "notes": f"docs/releases/{end}.md"}
        for path in (step["guide"], step["matrix"], step["notes"]):
            require((ROOT / path).is_file(), f"Missing migration resource {path}.")
        transitions.append(step)
    require(transitions and (transitions[0]["from"], transitions[0]["to"]) == (previous, prefix)
            and all(a["from"] == b["to"] for a, b in zip(transitions, transitions[1:])),
            "Check the ordered compatibility table against the current version and baseline.")

    steps = {step["to"]: step for step in transitions}
    require({"2.2.0", "2.3.0"} <= steps.keys(), "Missing API migration guides.")
    for version, package, former, replacements, review in (
        ("2.2.0", "SmartPipe.Extensions.Http", ["HttpSelector<T>", "HttpClientFactorySelector<T>"],
         ["HttpPipelineComponents.Source"], "Select a response reader and check client ownership."),
        ("2.2.0", "SmartPipe.Extensions.Http", ["HttpSink<T>", "HttpClientFactorySink<T>"],
         ["HttpPipelineComponents.Sink"], "Create a fresh request and content for each attempt."),
        ("2.2.0", "SmartPipe.Extensions.Http.Json", ["HttpSelectorStreamingMode"],
         ["HttpJsonResponseReaders.JsonArray", "HttpJsonResponseReaders.Ndjson"], "Choose the wire format."),
        ("2.2.0", "SmartPipe.Extensions.Polly", ["PollyResilienceTransform<T>"],
         ["PollyPipelineComponents.Decorate"], "Review inner transform ownership and layered retries."),
        ("2.3.0", "SmartPipe.Core", ["breaker.AllowRequest()", "TryAcquireHalfOpenProbe",
                                    "breaker.RecordSuccess()", "breaker.RecordFailure()"],
         ["CircuitBreaker.AcquirePermit", "CircuitBreakerPermit.RecordSuccess", "CircuitBreakerPermit.RecordFailure"],
         "Check IsAllowed, report the outcome once on the same permit and dispose it. Closed calls can enter too."),
    ):
        step = steps[version]
        guide = read(ROOT / step["guide"])
        require(all(name in guide for name in former), f"Check former API names in {step['guide']}.")
        for method in replacements:
            target = re.escape(f"{package}.{method}")
            require(any(re.match(rf"^(?:static )?{target}[(<]", line) for line in apis.get(package, [])),
                    f"Missing migration target {package}.{method}.")
        step.setdefault("apiChanges", []).append({"former": former, "package": package,
                                                  "entryPoints": replacements, "reviewRequired": True,
                                                  "review": review})

    config = read(DOCS / "configuration.md")
    rows = re.findall(r"^\| `(\w+)` \((\d+)\) \| `(\w+)` \((\d+)\) \|$", config, re.M)
    require(len(rows) == 4 and {int(row[1]) for row in rows} == set(range(4))
            and all(policies.get(new) == int(number) for _, _, new, number in rows),
            "Check historical OutputMode mappings against PipelineOutputPolicy.")
    section = config.partition("### Runtime option migration")[2].partition("## Stage Failure Options")[0]
    renames = dict(re.findall(r"^\| `([\w.]+)` \| `([\w.]+)` \|$", section, re.M))
    require(set(renames) == {"MaxDegreeOfParallelism", "AdaptiveParallelism.SampleInterval",
                             "AdaptiveParallelism.Cooldown"}, "Check runtime option renames.")
    steps["2.3.0"]["runtimeOptions"] = {
        "source": "docs/configuration.md#runtime-option-migration",
        "reviewRequired": True,
        "renames": renames,
        "orderingMode": {"Unordered": "Remove OrderingMode.",
                         "PreserveInputOrder": "Remove OrderingMode and set MaxConcurrency to 1."},
        "outputModeToOutputPolicy": [
            {"oldName": old, "oldValue": int(value), "newName": new, "newValue": int(number)}
            for old, value, new, number in rows],
        "conflicts": "Keep explicit OutputPolicy. Resolve mixed worker limits before deleting legacy keys."
    }
    return {"transitions": list(reversed(transitions))}


def compatibility(catalog, scenarios):
    result = []
    for scenario in scenarios.values():
        entry = {"id": scenario["id"], "mode": scenario["mode"], "packages": scenario["packageIds"]}
        if scenario.get("alsoRunOnNet11"):
            entry["alsoRunOnNet11"] = True
        if "category" in scenario:
            entry["category"] = scenario["category"]
        if scenario.get("baselineVersion"):
            entry["binaryBaseline"] = scenario["baselineVersion"]
        if "expectedPublishDiagnostic" in scenario:
            entry["expectedDiagnostic"] = scenario["expectedPublishDiagnostic"]["code"]
        result.append(entry)
    return {"targetFramework": catalog["targetFramework"],
            "aotContracts": {p["id"]: p["aotContract"] for p in catalog["packages"]},
            "configuredChecks": result}


def overview(prefix, previous):
    return f"""# SmartPipe

> Typed .NET streaming pipelines. This checkout targets {prefix} with a {previous} compatibility baseline.
> Check the application's installed version. A version prefix alone does not establish publication.

## Application development

- [Start here](getting-started.md)
- [Select an API for generated code](reference/api-selection.md)
- [Review generated code for common mistakes](reference/anti-patterns.md)
- [Connect a native view to a cancellable import](recipes/native-ui.md)
- [Choose an API and find a recipe](recipes/cookbook.md)
- [Configure a workload and check deployment readiness](recipes/production.md)
- [Choose the owning package and inspect signatures](reference/api-overview.md)
- [Output, backpressure and preflight warnings](recipes/bounded-output.md)
- [Import streams, cancellation and ownership](recipes/native-streams.md)
- [Test a pipeline](recipes/testing-pipelines.md)
- [Troubleshoot a pipeline](recipes/troubleshooting.md)
- [Compare versions and migration paths](reference/compatibility/README.md)
- [Native AOT and trimming by package](aot-compatibility.md)

## Machine-readable reference

- [Packages and API entry points](reference/packages.json)
- [Package catalog schema](reference/packages.schema.json)
- [File apps, expected output and required packages](reference/examples.json)
- [Runtime configuration schema](reference/configuration.schema.json)
- [Version transitions and option migrations](reference/migration-map.json)
- [Consumer recipe lookup](reference/recipes.json)
- [Warning codes and actions](reference/diagnostics.json)
- [Configured consumer checks, not test results](reference/compatibility.json)

Paths inside the JSON files are relative to the repository root.
Use the XML documentation and assemblies for the installed version.
Compile generated code and check the complete application on its target platform.
"""


def site_links(output, source, text):
    """Resolve inline links from a guide's directory before collecting it at the site root."""
    root = output.resolve()

    def rewrite(match):
        link = match["link"]
        if link is None:  # Code fence or inline sample
            return match[0]
        url = urlsplit(link)
        if url.scheme or url.netloc:
            return match[0]
        path = posixpath.join(posixpath.dirname(source), url.path) if url.path else source
        path = posixpath.normpath(path)
        # DocFX publishes the repository README at the site root, alongside docs/index.md.
        if path == "../README.md":
            path = "README.md"
        if path.endswith(".md"):
            path = path[:-3] + ".html"
        target = (root / path).resolve()
        require(target.is_relative_to(root) and target.is_file(), f"Missing site resource {link} in {source}.")
        if url.fragment and path.endswith(".html"):
            require(f'id="{url.fragment}"' in read(target), f"Missing site anchor {link} in {source}.")
        return "](" + url._replace(path=path).geturl() + match["title"] + ")"

    return re.sub(
        r"^ {0,3}(?P<fence>`{3,}|~{3,}).*?^ {0,3}(?P=fence)[ \t]*$"
        # Code spans can wrap lines, but cannot cross a blank line or close on a shorter run.
        r"|(?<![\\`])(?P<ticks>`+)(?!`)(?:(?!\n[ \t]*\r?\n).)*?(?<!`)(?P=ticks)(?!`)"
        r"|\]\((?P<link>[^\s)]+)"
        r"""(?P<title>(?:[ \t]+(?:"[^"\n]*"|'[^'\n]*'|\([^()\n]*\)))?)\)""",
        rewrite, text, flags=re.MULTILINE | re.DOTALL)


def verify_navigation(output, required):
    """Check the rendered DocFX menu and the pages available to public search."""
    def topics(node):
        if href := node.get("topicHref"):
            url = urlsplit(href)
            if not url.scheme and not url.netloc and url.path:
                yield posixpath.normpath(url.path)
        for item in node.get("items", []):
            yield from topics(item)

    pages = Counter(topics(json.loads(read(output / "toc.json"))))
    for path, count in pages.items():
        require(count == 1, f"DocFX menu has duplicate topic {path}.")
        require((output / path).is_file(), f"Broken DocFX menu target {path}.")
    for source in required:
        page = Path(source).with_suffix(".html").as_posix()
        require(page in pages, f"DocFX menu is missing {page}.")
    for folder in ("maintainers", "superpowers"):
        internal = next((output / folder).rglob("*.html"), None)
        require(internal is None, f"Internal page in public site: {internal}.")


def generate(write, site):
    catalog = json.loads(read(DOCS / "reference/packages.json"))
    all_scenarios = json.loads(read(ROOT / "eng/consumer-scenarios.json"))["scenarios"]
    scenarios = {s["id"]: s for s in all_scenarios if s["set"] == "current"}
    versions = ET.parse(ROOT / "eng/SmartPipe.Versions.props")
    prefix = versions.findtext(".//SmartPipeVersionPrefix")
    previous = versions.findtext(".//SmartPipePreviousStableVersion")
    require(prefix and previous, "Missing package version metadata.")
    header = {"schemaVersion": 1, "versionPrefix": prefix, "previousStableVersion": previous}
    codes = diagnostics(read(ROOT / "src/SmartPipe.Core/PipelineFlowWarning.cs"),
                        read(DOCS / "recipes/bounded-output.md"))
    manifest = [package_api(package) for package in catalog["packages"]]
    apis = {entry["id"]: entry["signatures"] for entry in manifest}
    policies = verify_configuration(json.loads(read(DOCS / "reference/configuration.schema.json")),
                                    apis["SmartPipe.Core"], prefix)
    registered = recipes(scenarios)
    files = {
        "llms.txt": overview(prefix, previous),
        "reference/diagnostics.json": encode({**header, "diagnostics": codes}),
        "reference/recipes.json": encode({**header, "recipes": registered}),
        "reference/examples.json": encode({**header, "targetFramework": catalog["targetFramework"],
                                            **examples(scenarios, registered, apis)}),
        "reference/migration-map.json": encode({**header, **migration_map(prefix, previous, policies, apis)}),
        "reference/compatibility.json": encode({**header, **compatibility(catalog, scenarios)}),
    }
    for path, content in files.items():
        target = DOCS / path
        if write:
            target.write_text(content, encoding="utf-8", newline="\n")
        else:
            require(target.exists() and read(target) == content,
                    f"Stale {path}. Run python3 eng/generate_consumer_docs.py --write.")
    if site:
        output = DOCS / "_site"
        verify_navigation(output, ("index.md", "reference/compatibility/README.md", *GUIDES))
        for path in ["reference/packages.json", "reference/packages.schema.json", "reference/configuration.schema.json",
                     *(p for p in files if p != "llms.txt")]:
            require(read(output / path) == read(DOCS / path), f"Missing or stale DocFX resource {path}.")
        index = site_links(output, "llms.txt", files["llms.txt"]) + """
## Offline reference

- [Public signatures by package](reference/api-index.json)
- [Collected application guides](llms-full.txt)
"""
        full = index + "".join(
            f"\n---\n\nSource: docs/{path}\n\n{site_links(output, path, read(DOCS / path).strip())}\n"
            for path in GUIDES)
        for path, text in [("reference/api-index.json", encode({**header, "packages": manifest})),
                           ("llms-full.txt", full), ("llms.txt", index)]:
            (output / path).write_text(text, encoding="utf-8", newline="\n")
    print(f"Verified {len(manifest)} packages, {len(scenarios)} scenarios, {len(RECIPES)} recipes and {len(codes)} warnings.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--check", action="store_true", help="Check committed indexes (default).")
    modes.add_argument("--write", action="store_true", help="Refresh committed indexes.")
    modes.add_argument("--site", action="store_true", help="Check indexes and augment a fresh docs/_site.")
    args = parser.parse_args()
    try:
        generate(args.write, args.site)
    except (KeyError, OSError, ValueError, ET.ParseError) as error:
        sys.exit(f"Consumer documentation failed. {error}")
