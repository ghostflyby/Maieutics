"""Exercise the IDE collection hooks without compiling, including a cold module."""

import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parent.parent
PROJECT = ROOT / "Maieutics/Maieutics.csproj"


def collect(project, target, items, properties, target_results=False):
    query = f"-getTargetResult:{target.replace(';', ',')}" if target_results else f"-getItem:{items}"
    result = subprocess.run(
        ["dotnet", "msbuild", str(project), f"-t:{target}", query]
        + [f"-p:{key}={value}" for key, value in properties.items()],
        cwd=ROOT, text=True, capture_output=True, timeout=60,
    )
    if result.returncode:
        raise RuntimeError(f"Design-time metadata collection failed:\n{result.stdout}\n{result.stderr}")
    return json.loads(result.stdout)["TargetResults" if target_results else "Items"]


def key(path):
    return os.path.normcase(str(Path(path).resolve()))


def snapshot():
    directories = [ROOT / "build/dist"] + list((ROOT / "deno").glob("*/dist"))
    return {
        key(path): (path.stat().st_size, path.stat().st_mtime_ns)
        for directory in directories for path in directory.rglob("*") if path.is_file()
    }


with tempfile.TemporaryDirectory(prefix="maieutics-up-to-date-") as directory:
    scratch = Path(directory)
    # The public CPS collection targets return these items; only VS supplies the targets themselves.
    hooks = scratch / "design-time.targets"
    hooks.write_text('''<Project>
      <Target Name="CollectUpToDateCheckInputDesignTime" Returns="@(UpToDateCheckInput)" />
      <Target Name="CollectUpToDateCheckOutputDesignTime" Returns="@(UpToDateCheckOutput)" />
    </Project>''', encoding="utf-8")
    properties = {
        "DesignTimeBuild": "true",
        # An accidental compiler launch fails: Python is not a Deno executable.
        "DenoExecutable": sys.executable,
        "CustomAfterMicrosoftCommonTargets": hooks,
    }

    def host(**overrides):
        before = snapshot()
        items = collect(
            PROJECT,
            "CollectUpToDateCheckInputDesignTime;CollectUpToDateCheckOutputDesignTime",
            "", properties | overrides, target_results=True,
        )
        assert snapshot() == before, "Design-time collection modified build state or outputs"
        return (items["CollectUpToDateCheckInputDesignTime"]["Items"],
                items["CollectUpToDateCheckOutputDesignTime"]["Items"])

    inputs, outputs = host(BuildFrontend="true")
    sets = {item.get("Set") for item in outputs}
    assert sets == {"Deno:maieutics-web", "Deno:maieutics-output-renderer"}, f"Incorrect module sets: {sets}"
    assert all(Path(item["Identity"]).is_absolute() for item in inputs + outputs)
    sources = [item for item in inputs if item.get("Set")]
    lockfile_sets = {item.get("Set") for item in sources
                     if key(item["Identity"]) == key(ROOT / "deno/deno.lock")}
    assert lockfile_sets == sets, "Shared inputs lost their module-specific sets in target returns"
    assert all("dist" not in Path(item["Identity"]).parts for item in sources)
    assert all(not item["Identity"].endswith("_test.ts") for item in sources)
    assert any(item["Identity"].endswith("base.css") for item in sources), "Upstream CSS missing"

    for module, name in [("maieutics-web", "application.ts"),
                         ("maieutics-output-renderer", "styles.host.css")]:
        path = ROOT / "deno" / module / name
        group = "Deno:" + module
        matching = [item for item in sources if key(item["Identity"]) == key(path)]
        assert any(item.get("Set") == group for item in matching), f"Untracked source: {path}"
        stamps = [Path(item["Identity"]).stat().st_mtime_ns for item in outputs
                  if item.get("Set") == group and Path(item["Identity"]).exists()]
        assert stamps, "Build frontend assets before testing their design-time contract"
        original = path.stat()
        try:
            os.utime(path, ns=(original.st_atime_ns, max(stamps) + 1_000_000_000))
            refreshed, _ = host(BuildFrontend="true")
            assert any(key(item["Identity"]) == key(path) and item.get("Set") == group
                       for item in refreshed), "Changed source vanished from the IDE inputs"
            assert path.stat().st_mtime_ns > max(stamps), "Source change cannot invalidate outputs"
        finally:
            os.utime(path, ns=(original.st_atime_ns, original.st_mtime_ns))

    resources = {key(item["Identity"]) for item in inputs if not item.get("Set")}
    expected = {key(path) for pattern in ["maieutics-web/dist/**/*",
                                         "maieutics-output-renderer/dist/runtime/**/*"]
                for path in (ROOT / "deno").glob(pattern) if path.is_file()}
    assert resources == expected and resources, "Embedded assets must invalidate the .NET assembly"
    for overrides in [{"BuildFrontend": "false"},
                      {"BuildFrontend": "auto", "DenoExecutable": scratch / "missing-deno"}]:
        disabled_inputs, disabled_outputs = host(**overrides)
        assert not disabled_outputs, "Unavailable generation must not cause perpetual builds"
        assert {key(item["Identity"]) for item in disabled_inputs} == resources

    module = scratch / "module"
    module.mkdir()
    fixture = module / "cold.proj"
    fixture.write_text('<Project><Import Project="' + escape(str(ROOT / "build/Deno.Build.targets"))
                       + '" /></Project>', encoding="utf-8")
    state = scratch / "state"

    def cold():
        return collect(fixture, "GetUpToDateCheckItems", "_DenoUpToDateCheckItem",
                       properties | {"DenoIntermediateDirectory": state})["_DenoUpToDateCheckItem"]

    manifest = state / "outputs.list"
    assert any(key(item["Identity"]) == key(manifest) for item in cold())
    assert not state.exists(), "Cold design-time collection created an intermediate directory"
    state.mkdir()
    missing = module / "dist/missing.js"
    manifest.write_text(str(missing) + "\n", encoding="utf-8")
    assert any(key(item["Identity"]) == key(missing) and item.get("DenoCheckType") == "Output"
               for item in cold()), "Missing output was silently filtered from IDE checks"
    source = module / "new.ts"
    source.write_text("export {};", encoding="utf-8")
    assert any(key(item["Identity"]) == key(source) for item in cold())
    source.unlink()
    assert not any(key(item["Identity"]) == key(source) for item in cold())

print("Frontend IDE inputs/outputs: hooks, source changes, resources, missing outputs, "
      "cold and optional modes passed")
