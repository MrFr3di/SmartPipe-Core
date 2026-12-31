#!/usr/bin/env python3
"""Add the previous stable release to a fresh DocFX preview without building old code."""
from hashlib import sha256
from html import escape
from io import BytesIO
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile

from generate_consumer_docs import DOCS, ROOT, active_api, encode, read, require, verify_navigation


def verified_archive(data, digest, name):
    require("sha256:" + sha256(data).hexdigest() == digest, f"Digest mismatch for {name}.")
    return ZipFile(BytesIO(data))


def release_assemblies(folder, evidence, packages, version, destination):
    """Only copy explicitly named assemblies and XML comments from the retained producer archive."""
    matches = [a for a in evidence["artifacts"] if a["name"] == f"nuget-packages-{version}"]
    require(len(matches) == 1, f"Expected one producer archive for {version}.")
    artifact = matches[0]
    source = folder / f"{int(artifact['id'])}.zip"
    expected = {f"{name}.{version}.nupkg" for name in packages}
    require(expected and expected == {n for n in evidence["releaseAssets"] if n.endswith(".nupkg")},
            "Release assets do not match the stable package graph.")
    destination.mkdir()
    with verified_archive(source.read_bytes(), artifact["digest"], source.name) as producer:
        for name in packages:
            filename = f"{name}.{version}.nupkg"
            content = producer.read("artifacts/packages/" + filename)
            with verified_archive(content, evidence["releaseAssets"][filename], filename) as package:
                for extension in ("dll", "xml"):
                    member = f"{name}.{extension}"
                    (destination / member).write_bytes(package.read("lib/net10.0/" + member))


def compiler_references(destination):
    """Resolve external type names using the current locked build. Never reference development SmartPipe DLLs."""
    destination.mkdir()
    for assets in sorted((ROOT / "src").glob("SmartPipe.*/obj/project.assets.json")):
        data = json.loads(read(assets))
        for key, entry in data["targets"]["net10.0"].items():
            if entry["type"] != "package" or key.startswith("SmartPipe."):
                continue
            for path in entry.get("compile", {}):
                if not path.endswith(".dll"):
                    continue
                target = destination / Path(path).name
                if target.exists():
                    continue
                paths = (Path(root) / data["libraries"][key]["path"] / path for root in data["packageFolders"])
                source = next((p for p in paths if p.is_file()), None)
                require(source, f"Restore the solution first. Missing reference {key}.")
                shutil.copyfile(source, target)


def snapshot_text(path, text, version, previous):
    text = re.sub(r"(https://github\.com/MrFr3di/SmartPipe-Core/(?:tree|blob)/)main/",
                  rf"\g<1>v{version}/", text)
    if path == "docs/toc.yml":
        text = text.replace("  - name: Integration package catalog\n    href: reference/packages.md\n", "")
    if path == "docs/getting-started.md" and previous:
        text = text.replace(f"To use the {previous}\nrelease specifically, add `--version {previous}`",
                            f"To install this snapshot, add `--version {version}`")
    return text


def stable_sources(root, sha, version):
    # Read only text inputs. Never execute build files, generators or templates from a historical revision.
    files = ["README.md", "CONTRIBUTING.md", "SECURITY.md", "SUPPORT.md", "VERSIONING.md", "CHANGELOG.md"]
    archive = subprocess.check_output(
        ["git", "archive", "--format=zip", sha, "--", *files, "docs", "eng/package-graph.json",
         "eng/SmartPipe.Versions.props", "src/*/PublicAPI.*.txt"], cwd=ROOT)
    with ZipFile(BytesIO(archive)) as source:
        props = ET.fromstring(source.read("eng/SmartPipe.Versions.props"))
        require(props.findtext(".//SmartPipeVersionPrefix") == version, "Stable source version mismatch.")
        packages = [item["id"] for item in json.loads(source.read("eng/package-graph.json"))["packages"]]
        manifest = []
        for name in packages:
            require(re.fullmatch(r"SmartPipe(?:\.[A-Za-z0-9]+)+", name), "Unexpected stable package ID.")
            signatures = active_api(*(source.read(f"src/{name}/PublicAPI.{state}.txt").decode("utf-8-sig")
                                      for state in ("Shipped", "Unshipped")))
            require(signatures, f"Missing stable signatures for {name}.")
            manifest.append({"id": name, "signatures": signatures})
        for path in source.namelist():
            if path not in files and path != "docs/toc.yml" and not (
                    path.startswith("docs/") and path.endswith(".md")
                    and not path.startswith(("docs/maintainers/", "docs/superpowers/"))):
                continue
            text = source.read(path).decode("utf-8-sig")
            text = snapshot_text(path, text, version, props.findtext(".//SmartPipePreviousStableVersion"))
            target = root / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text(text, encoding="utf-8")
    return {"schemaVersion": 1, "versionPrefix": version,
            "previousStableVersion": props.findtext(".//SmartPipePreviousStableVersion"), "packages": manifest}


def build_stable(root, version, evidence):
    manifest = stable_sources(root, evidence["sha"], version)
    docs = root / "docs"
    packages = [item["id"] for item in manifest["packages"]]
    release_assemblies(ROOT / "evidence" / version, evidence, packages, version, docs / "lib")
    compiler_references(docs / "refs")
    config = json.loads(read(DOCS / "docfx.json"))
    config["metadata"] = [{"src": [{"files": ["lib/*.dll"]}], "references": [{"files": ["refs/*.dll"]}],
                           "dest": "api", "disableGitFeatures": True, "namespaceLayout": "nested",
                           "memberLayout": "samePage", "allowCompilationErrors": False}]
    config["build"].pop("resource", None)
    config["build"]["disableGitFeatures"] = True
    config["build"]["globalMetadata"]["_appTitle"] = f"SmartPipe {version} · previous release"
    project = docs / "docfx.json"
    project.write_text(encode(config), encoding="utf-8")
    subprocess.run(["dotnet", "tool", "run", "docfx", "--", str(project), "--warningsAsErrors"],
                   cwd=ROOT, check=True)
    output = docs / "_site"
    verify_navigation(output, ["index.md", "getting-started.md", "reference/packages.md"])
    (output / "reference/api-index.json").write_text(encode(manifest), encoding="utf-8")
    return output


def version_link(page, current, other, label, alternative):
    relative = page.relative_to(current)
    target = other / relative
    if not target.is_file():
        target = other / "index.html"
        alternative += " home"
    require(target.is_file(), f"Missing version home in {other}.")
    href = escape(Path(os.path.relpath(target, page.parent)).as_posix(), quote=True)
    return (f'<nav aria-label="Documentation version" class="d-flex flex-wrap gap-3 align-items-center mb-3">'
            f'<strong class="badge text-bg-secondary">{escape(label)}</strong>'
            f'<a href="{href}">{escape(alternative)}</a></nav>')


def unique_overloads(text):
    """DocFX emits the same empty group anchor before each overload. Keep the first destination."""
    seen = set()

    def first(match):
        if match[0] in seen:
            return ""
        seen.add(match[0])
        return match[0]

    return re.sub(r'<a id="[^"]+" data-uid="[^"]+\*" data-overload></a>', first, text)


def add_switches(current, other, label, alternative):
    count = 0
    for page in current.rglob("*.html"):
        if page.name == "toc.html" or "versions" in page.relative_to(current).parts:
            continue
        text = unique_overloads(read(page))
        tag = re.search(r'<article\b[^>]*>', text)
        require(tag and 'aria-label="Documentation version"' not in text, f"Expected fresh DocFX article in {page}.")
        nav = version_link(page, current, other, label, alternative)
        page.write_text(text[:tag.end()] + "\n" + nav + text[tag.end():], encoding="utf-8")
        count += 1
    require(count, f"No documentation pages in {current}.")
    return count


def main():
    site = DOCS / "_site"
    index = json.loads(read(site / "reference/api-index.json"))
    dev, stable = index["versionPrefix"], index["previousStableVersion"]
    for version in (dev, stable):
        require(re.fullmatch(r"\d+\.\d+\.\d+", version), "Invalid version prefix.")
    require(dev != stable and not (site / "versions").exists(), "Start with a clean current site.")
    evidence = json.loads(read(ROOT / "evidence" / stable / "index.json"))
    require(evidence["tag"] == "v" + stable and re.fullmatch(r"[a-f0-9]{40}", evidence["sha"]),
            "Check the stable release evidence.")
    commit = subprocess.check_output(["git", "rev-parse", "--verify", f"refs/tags/v{stable}^{{commit}}"],
                                     cwd=ROOT, text=True).strip()
    require(commit == evidence["sha"], f"Release tag v{stable} differs from the preserved SHA.")
    snapshot = site / "versions" / stable
    with TemporaryDirectory(prefix="smartpipe-docs-") as directory:
        shutil.copytree(build_stable(Path(directory), stable, evidence), snapshot)
    for folder in (site, snapshot):
        for name in ("index.html", "index.json", "xrefmap.yml", "reference/api-index.json"):
            require((folder / name).is_file(), f"Missing {folder / name}.")
    labels = [f"{stable} · previous release", f"{dev} · current"]
    released = add_switches(snapshot, site, *labels)
    preview = add_switches(site, snapshot, *reversed(labels))
    versions = {"schemaVersion": 1, "versions": [
        {"version": stable, "channel": "stable", "root": f"versions/{stable}/", "commit": commit},
        {"version": dev, "channel": "current", "root": "./",
         "commit": subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()}
    ]}
    (site / "versions.json").write_text(encode(versions), encoding="utf-8")
    print(f"Version links added to {released} previous and {preview} current articles.")


if __name__ == "__main__":
    try:
        main()
    except (BadZipFile, KeyError, OSError, ValueError, ET.ParseError, subprocess.CalledProcessError) as error:
        sys.exit(f"Versioned documentation failed. Check the build, release evidence and local tags. {error}")
