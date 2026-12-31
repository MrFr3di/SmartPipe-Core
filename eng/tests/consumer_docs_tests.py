"""Regression cases for documentation consumed by applications and code generators."""
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import generate_consumer_docs as docs
import build_versioned_docs as versions


class VersionedDocumentationTests(unittest.TestCase):
    def test_archive_pins_github_links_and_install_instructions_to_the_snapshot(self):
        repo = "https://github.com/MrFr3di/SmartPipe-Core/"
        text = (f"[one]({repo}tree/main/examples) [two]({repo}blob/main/README.md) "
                f"[old]({repo}blob/v1.0.0/README.md)\n"
                "To use the 2.4.0\nrelease specifically, add `--version 2.4.0` to each command.")
        archived = versions.snapshot_text("docs/getting-started.md", text, "2.4.1", "2.4.0")
        self.assertIn(f"{repo}tree/v2.4.1/examples", archived)
        self.assertIn(f"{repo}blob/v2.4.1/README.md", archived)
        self.assertIn(f"{repo}blob/v1.0.0/README.md", archived)
        self.assertIn("add `--version 2.4.1` to each command", archived)

    def test_links_keep_nested_pages_and_fall_back_to_the_other_home(self):
        with TemporaryDirectory() as directory:
            current = Path(directory)
            stable = current / "versions/2.3.1"
            for root in (current, stable):
                (root / "reference").mkdir(parents=True)
                for path in ("index.html", "reference/shared.html"):
                    (root / path).write_text('<article data-uid="">Example</article>', encoding="utf-8")
            new = current / "reference/new.html"
            new.write_text("<article>New</article>", encoding="utf-8")
            self.assertEqual(2, versions.add_switches(stable, current, "stable", "development"))
            self.assertEqual(3, versions.add_switches(current, stable, "development", "stable"))
            self.assertIn('href="../../../reference/shared.html"', docs.read(stable / "reference/shared.html"))
            self.assertIn('href="../versions/2.3.1/reference/shared.html"', docs.read(current / "reference/shared.html"))
            self.assertIn('<article>\n<nav aria-label="Documentation version"', docs.read(new))
            self.assertIn('href="../versions/2.3.1/index.html">stable home</a>', docs.read(new))
            with self.assertRaisesRegex(ValueError, "fresh DocFX"):
                versions.add_switches(current, stable, "development", "stable")

    def test_missing_home_cannot_create_a_broken_version_link(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            with self.assertRaisesRegex(ValueError, "Missing version home"):
                versions.version_link(root / "guide.html", root, root / "stable", "dev", "stable")

    def test_only_duplicate_empty_overload_group_anchors_are_collapsed(self):
        anchor = '<a id="Group_" data-uid="Group*" data-overload></a>'
        first = '<h3 id="Group_int">Method(int)</h3>'
        second = '<h3 id="Group_bool">Method(bool)</h3>'
        self.assertEqual(anchor + first + second, versions.unique_overloads(anchor + first + anchor + second))

    def test_release_archive_and_package_digests_are_both_required(self):
        from hashlib import sha256
        from zipfile import ZipFile

        with TemporaryDirectory() as directory:
            root = Path(directory)
            archive = root / "123.zip"
            package = "SmartPipe.Core.2.3.1.nupkg"
            with ZipFile(archive, "w") as producer:
                producer.writestr("artifacts/packages/" + package, b"wrong bytes")
            artifact = {"name": "nuget-packages-2.3.1", "id": 123, "digest": "wrong"}
            evidence = {"artifacts": [artifact], "releaseAssets": {package: "wrong"}}
            with self.assertRaisesRegex(ValueError, "Digest mismatch for 123.zip"):
                versions.release_assemblies(root, evidence, ["SmartPipe.Core"], "2.3.1", root / "first")
            artifact["digest"] = "sha256:" + sha256(archive.read_bytes()).hexdigest()
            with self.assertRaisesRegex(ValueError, "Digest mismatch for SmartPipe.Core"):
                versions.release_assemblies(root, evidence, ["SmartPipe.Core"], "2.3.1", root / "second")


class ConsumerDocumentationTests(unittest.TestCase):
    def test_schema_rejects_stale_options_enum_names_and_versions(self):
        reference = docs.DOCS / "reference"
        catalog = json.loads(docs.read(reference / "packages.json"))
        core = next(p for p in catalog["packages"] if p["id"] == "SmartPipe.Core")
        signatures = docs.package_api(core)["signatures"]
        schema = json.loads(docs.read(reference / "configuration.schema.json"))
        version = schema["x-smartpipe-versionPrefix"]
        with self.assertRaisesRegex(ValueError, "schema version"):
            docs.verify_configuration(schema, signatures, "0.0.0")
        for field in ("Clock", "OutputMode"):
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "PipelineRuntimeOptions"):
                docs.verify_configuration({**schema, "properties": {**schema["properties"], field: {}}},
                                          signatures, version)
        schema["$defs"]["ObserverDispatchOptions"]["properties"]["Mode"]["enum"].pop()
        with self.assertRaisesRegex(ValueError, "ObserverDispatchMode"):
            docs.verify_configuration(schema, signatures, version)

    def test_migrations_keep_historical_delivery_semantics(self):
        data = json.loads(docs.read(docs.DOCS / "reference/migration-map.json"))
        steps = {step["to"]: step for step in data["transitions"]}
        self.assertEqual(data["previousStableVersion"], steps[data["versionPrefix"]]["from"])
        options = steps["2.3.0"]["runtimeOptions"]
        self.assertEqual({0: 0, 1: 4, 2: 3, 3: 5},
                         {row["oldValue"]: row["newValue"] for row in options["outputModeToOutputPolicy"]})
        self.assertEqual({"MaxDegreeOfParallelism": "MaxConcurrency",
                          "AdaptiveParallelism.Cooldown": "AdaptiveParallelism.AdjustmentCooldown",
                          "AdaptiveParallelism.SampleInterval": "AdaptiveParallelism.EvaluationInterval"},
                         options["renames"])
        self.assertTrue(options["reviewRequired"])
        for version in ("2.2.0", "2.3.0"):
            self.assertTrue(steps[version]["apiChanges"])
            for change in steps[version]["apiChanges"]:
                self.assertTrue(change["reviewRequired"])

    def test_removed_migration_target_is_rejected(self):
        original = docs.package_api

        def without_permit(package):
            entry = original(package)
            entry["signatures"] = [s for s in entry["signatures"] if ".AcquirePermit(" not in s]
            return entry

        with patch.object(docs, "package_api", without_permit), self.assertRaisesRegex(
                ValueError, "Missing migration target .*AcquirePermit"):
            docs.generate(False, False)

    def test_example_reference_must_resolve_to_the_indexed_project(self):
        project = "#:project ../unrelated/SmartPipe.Core.csproj"
        with patch.object(docs, "read", return_value=project), self.assertRaisesRegex(
                ValueError, "Unexpected example reference"):
            docs.examples({}, [], {"SmartPipe.Core"})

    def test_cli_examples_match_the_documented_commands(self):
        data = json.loads(docs.read(docs.DOCS / "reference/examples.json"))
        guide = docs.read(docs.DOCS / "recipes/compiled-examples.md")
        for app in data["fileApps"]:
            self.assertIn(app["command"], guide.splitlines())
        native = next(app for app in data["fileApps"] if app["source"] == "examples/native/Import.cs")
        self.assertIn("\n".join(native["stdout"]), docs.read(docs.DOCS / "recipes/native-ui.md"))

    def test_examples_are_the_programs_shown_to_readers(self):
        for sample, page in (("EvenSquares", docs.ROOT / "README.md"),
                             ("BatchTotals", docs.DOCS / "recipes/compiled-examples.md")):
            with self.subTest(sample=sample):
                app = docs.read(docs.ROOT / "examples" / (sample + ".cs"))
                reference, _, code = app.partition("\n\n")
                self.assertTrue(reference.startswith("#:project "))
                self.assertIn(f"```csharp\n{code}```", docs.read(page))

    def test_offline_recipe_can_link_to_the_packaged_readme(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "README.html").write_text('<h2 id="example">Example</h2>', encoding="utf-8")
            self.assertEqual("[See](README.html#example)", docs.site_links(
                root, "recipes/examples.md", "[See](../../README.md#example)"))
            with self.assertRaisesRegex(ValueError, "Missing site resource"):
                docs.site_links(root, "recipes/examples.md", "[See](../../../README.md)")

    def test_navigation_includes_each_guide_once_across_nested_sections(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "start.html").touch()
            guide = {"topicHref": "start.html"}
            items = [{"items": [guide]}, {"topicHref": "https://example.org/help"}]
            toc = root / "toc.json"
            toc.write_text(json.dumps({"items": items}), encoding="utf-8")
            docs.verify_navigation(root, ["start.md"])
            with self.assertRaisesRegex(ValueError, "missing.*other.html"):
                docs.verify_navigation(root, ["other.md"])
            toc.write_text(json.dumps({"items": [guide, *items]}), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "duplicate.*start.html"):
                docs.verify_navigation(root, ["start.md"])

    def test_navigation_rejects_broken_topics_and_internal_pages_outside_the_menu(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "toc.json").write_text('{"items":[{"topicHref":"start.html"}]}', encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "start.html"):
                docs.verify_navigation(root, [])
            (root / "start.html").touch()
            for name in ("maintainers", "superpowers"):
                page = root / name / "archive" / "notes.html"
                page.parent.mkdir(parents=True)
                page.touch()
                with self.assertRaisesRegex(ValueError, name):
                    docs.verify_navigation(root, [])
                page.unlink()

    def test_offline_guide_rebases_pages_fragments_and_resources_from_its_original_directory(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "recipes").mkdir()
            (root / "recipes/start.html").write_text('<h2 id="here">Start</h2>', encoding="utf-8")
            (root / "recipes/other.html").write_text('<h2 id="test">Test</h2>', encoding="utf-8")
            (root / "data.json").write_text('[]', encoding="utf-8")
            source = "[See](other.md?view=1#test) [Jump](#here) [Data](../data.json)"
            expected = "[See](recipes/other.html?view=1#test) [Jump](recipes/start.html#here) [Data](data.json)"
            self.assertEqual(expected, docs.site_links(root, "recipes/start.md", source))

    def test_offline_guide_preserves_titles_and_validates_their_targets(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "page.html").write_text('<h2 id="test">Example</h2>', encoding="utf-8")
            for title in ('"See also (example)"', "'Other page'", "(An example)"):
                with self.subTest(title=title):
                    self.assertEqual(f"[See](page.html#test {title})", docs.site_links(
                        root, "recipes/start.md", f"[See](../page.md#test {title})"))
                    with self.assertRaisesRegex(ValueError, "missing"):
                        docs.site_links(root, "recipes/start.md", f"[Missing](../page.md#missing {title})")

    def test_inline_code_cannot_hide_links_in_another_paragraph(self):
        for separator in ("\n\n", "\n \t\n", "\r\n\r\n"):
            with self.subTest(separator=separator), self.assertRaisesRegex(ValueError, "missing.md"):
                docs.site_links(Path("."), "guide.md", f"Unpaired `{separator}[Broken](missing.md) `ok`")

    def test_inline_code_can_wrap_within_a_paragraph_and_include_shorter_runs(self):
        source = "``Example `\n[Sample](missing.md) ``"
        self.assertEqual(source, docs.site_links(Path("."), "guide.md", source))

    def test_offline_guide_leaves_external_links_and_code_samples_intact(self):
        source = ("[GitHub](https://github.com/org/project/README.md) `[Example](none.md)`\n"
                  "```md\n[Example](none.md)\n```\n~~~markdown\n[Example](none.md)\n~~~")
        self.assertEqual(source, docs.site_links(Path("."), "recipes/start.md", source))

    def test_offline_guide_rejects_missing_page_fragment_and_outside_resource(self):
        with TemporaryDirectory() as directory:
            root = Path(directory) / "site"
            root.mkdir()
            (root / "guide.html").write_text("<h1>Start</h1>", encoding="utf-8")
            (root.parent / "private.json").write_text("[]", encoding="utf-8")
            for link in ("missing.md", "#missing", "../private.json"):
                with self.subTest(link=link), self.assertRaisesRegex(ValueError, "guide.md"):
                    docs.site_links(root, "guide.md", f"[Broken]({link})")

    def test_removed_apis_and_directives_are_omitted(self):
        signatures = docs.active_api("#nullable enable\nOld\nKept\n", "#nullable enable\n*REMOVED*Old\nNew\n")
        self.assertEqual(["Kept", "New"], signatures)

    def test_missing_duplicate_or_unknown_diagnostic_is_rejected(self):
        row = "| `SPF001` | condition | action |\n"
        for text in ("", row * 2, row.replace("001", "002")):
            with self.subTest(text=text), self.assertRaises(ValueError):
                docs.diagnostics('new("SPF001", "Message")', text)

    def test_removed_entry_point_fails_even_if_still_in_shipped_manifest(self):
        package = {"id": "SmartPipe.Core", "entryPoints": ["Old"],
                   "apiFiles": ["src/SmartPipe.Core/PublicAPI.Shipped.txt", "src/SmartPipe.Core/PublicAPI.Unshipped.txt"]}
        with patch.object(docs, "read", side_effect=["Old\nKept", "*REMOVED*Old"]), self.assertRaises(ValueError):
            docs.package_api(package)

    def test_registration_must_contain_the_example(self):
        with patch.object(docs, "RECIPES", [("task", "test", "Program.cs", "Missing()")]):
            scenario = {"templatePath": "tests/Consumers/Scenarios/core-direct/Consumer.csproj"}
            with self.assertRaises(ValueError):
                docs.recipes({"test": scenario})

    def test_check_refuses_to_change_stale_indexes(self):
        read = docs.read

        def stale(path):
            return "out of date" if path.name == "recipes.json" else read(path)

        with patch.object(docs, "read", stale), self.assertRaisesRegex(ValueError, "Stale reference/recipes.json"):
            docs.generate(False, False)

    def test_schema_models_the_catalog(self):
        reference = docs.DOCS / "reference"
        catalog = json.loads(docs.read(reference / "packages.json"))
        schema = json.loads(docs.read(reference / "packages.schema.json"))
        self.assertEqual(set(catalog), set(schema["required"]))
        for key in ("schemaVersion", "versionSource", "targetFramework"):
            self.assertEqual(catalog[key], schema["properties"][key]["const"])
        item = schema["$defs"]["package"]
        for package in catalog["packages"]:
            self.assertLessEqual(set(item["required"]), set(package))
            self.assertLessEqual(set(package), set(item["properties"]))
            for key, prop in item["properties"].items():
                if "enum" in prop:
                    self.assertIn(package[key], prop["enum"])

    def test_expected_warning_is_kept_separate_from_successful_scenarios(self):
        entry = {"id": "trim", "mode": "publish-trimmed", "packageIds": ["SmartPipe.Core"],
                 "expectedPublishDiagnostic": {"code": "IL2026"}}
        result = docs.compatibility({"targetFramework": "net10.0", "packages": []}, {"trim": entry})
        self.assertEqual("IL2026", result["configuredChecks"][0]["expectedDiagnostic"])
        self.assertNotIn("alsoRunOnNet11", result["configuredChecks"][0])


if __name__ == "__main__":
    unittest.main()
