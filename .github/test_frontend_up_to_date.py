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
        inputs = items["CollectUpToDateCheckInputDesignTime"]["Items"]
        guides = {key(path) for path in (ROOT / "docs").rglob("*.md")
                  if not {"archive", ".vitepress", "node_modules"}.intersection(path.relative_to(ROOT).parts)}
        guides.add(key(ROOT / "build/CompileSkillGuides.cs"))
        assert guides <= {key(item["Identity"]) for item in inputs}, "Missing guide inputs"
        return ([item for item in inputs if key(item["Identity"]) not in guides],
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

    resources = {key(item["Identity"]) for item in inputs if not item.get("Set")}
    expected = set()
    for module, entry in [("maieutics-web", "index.html.gz"),
                          ("maieutics-output-renderer", "service.js.gz")]:
        embedded = ROOT / "deno" / module / "dist/embedded"
        files = {key(path) for path in embedded.rglob("*") if path.is_file()}
        assert key(embedded / entry) in files, f"Missing compressed resource for {module}"
        expected.update(files)
    packer_sets = {item.get("Set") for item in sources
                   if key(item["Identity"]) == key(ROOT / "deno/pack_assets.ts")}
    assert packer_sets == sets, "Asset packing must invalidate both projects"
    assert resources == expected and resources, "Embedded assets missing from the default .NET input set"
    for overrides in [{"BuildFrontend": "false"},
                      {"BuildFrontend": "auto", "DenoExecutable": scratch / "missing-deno"}]:
        disabled_inputs, disabled_outputs = host(**overrides)
        assert not disabled_outputs, "Disabled generation still declares frontend outputs"
        assert {key(item["Identity"]) for item in disabled_inputs} == resources

    external_assets = collect(
        PROJECT,
        "PackageMaieuticsAssets",
        "EmbeddedResource;Content",
        {"BuildFrontend": "false", "AssetPackagingMode": "External"},
    )
    external_embedded = [
        item.get("LogicalName", "")
        for item in external_assets.get("EmbeddedResource", [])
        if item.get("LogicalName", "").startswith(("Browser/", "Deno/", "Skills/"))
    ]
    assert not external_embedded, f"External packaging mode still embedded assets: {external_embedded}"
    external_links = {item.get("Link", "").replace("\\", "/") for item in external_assets.get("Content", [])}
    assert "share/maieutics/Browser/index.html.gz" in external_links, "Missing external browser asset"
    assert "share/maieutics/Deno/maieutics-output-renderer/service.js.gz" in external_links, (
        "Missing external output renderer asset"
    )
    assert "share/maieutics/Deno/maieutics-deno-repl/deno.json" in external_links, "Missing external Deno asset"
    assert "share/maieutics/Skills/index.tsv" in external_links, "Missing external skill index"

    invalid = scratch / "invalid.md"
    invalid.write_text(
        "---\ndescription: Invalid guide\nmaieutics:\n  skill: sample\n  appliesTo:\n"
        '    outputTargets: ["Undefined"]\n---\nBody\n', encoding="utf-8",
    )
    injection = scratch / "guide.targets"
    injection.write_text(
        '<Project><Target Name="InjectGuide" BeforeTargets="CompileDocumentationSkills">'
        '<ItemGroup><GuidePage Include="' + escape(str(invalid)) + '"/></ItemGroup>'
        '</Target></Project>', encoding="utf-8",
    )
    result = subprocess.run(
        ["dotnet", "msbuild", str(PROJECT), "-t:CompileDocumentationSkills",
         "-p:BuildFrontend=false", f"-p:CustomAfterMicrosoftCommonTargets={injection}",
         f"-p:IntermediateOutputPath={scratch / 'skills'}/"],
        cwd=ROOT, text=True, capture_output=True, timeout=60,
    )
    assert result.returncode and "Unknown value in outputTargets" in result.stdout + result.stderr, (
        result.stdout, result.stderr
    )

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

print("Frontend IDE metadata: hooks, source declarations, resources, missing outputs, "
      "cold and optional modes passed")
