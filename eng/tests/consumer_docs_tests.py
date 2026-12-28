"""Regression cases for documentation consumed by applications and code generators."""
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import generate_consumer_docs as docs


class ConsumerDocumentationTests(unittest.TestCase):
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
