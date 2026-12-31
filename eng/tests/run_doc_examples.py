"""Execute the documented file apps from the checkout, without interpreting shell commands."""
import json
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]


def main():
    catalog = json.loads((ROOT / "docs/reference/examples.json").read_text(encoding="utf-8"))
    apps = catalog["fileApps"]
    if not apps:
        raise SystemExit("No documented file apps.")
    for app in apps:
        source = app["source"]
        path = (ROOT / source).resolve()
        args = ["dotnet", "run", "--file", source, "-c", "Release"]
        if (not path.is_relative_to(ROOT / "examples") or path.suffix != ".cs"
                or app["command"] != " ".join(args)):
            raise SystemExit(f"Unexpected example command for {source}")
        result = subprocess.run(args, cwd=ROOT, timeout=180, stdout=subprocess.PIPE, text=True)
        if result.returncode or result.stdout.splitlines() != app["stdout"]:
            print(result.stdout, file=sys.stderr)
            raise SystemExit(f"Expected {app['stdout']} from {source} (exit {result.returncode})")
        print(f"Verified {source}")


if __name__ == "__main__":
    main()
