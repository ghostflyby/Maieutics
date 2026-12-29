# Build configuration

## Deno builds in MSBuild

Each Deno module that generates artifacts has a small `.proj` beside its `deno.json`. The project
imports `Deno.Build.targets` and declares its inputs and optional packaging/resource settings.
Native Deno tasks own the compiler commands and stage ordering; they remain independent of .NET.

`Frontend.proj` discovers these projects with `../deno/*/*.proj` and only aggregates Build, Package
and Clean. The executable's `Frontend.targets` references the browser and renderer projects, asks
for their embedded resources before resource-path assignment, and preserves the existing resource
names. Building the executable does not build the VS Code extension.
Design-time builds do not start compilers. Configuration/framework/RID properties are removed from
build-only references because Deno outputs are independent of those properties.

```sh
dotnet msbuild build/Frontend.proj                         # all artifact projects
dotnet msbuild deno/maieutics-web/maieutics-web.proj        # one module
dotnet msbuild deno/maieutics-vscode/maieutics-vscode.proj -t:Package
dotnet msbuild build/Frontend.proj -t:Clean                # all artifact projects
cd deno && deno task build                                # native workspace build
```

The native workspace build uses `--members --if-present build:dist`. Only artifact members declare
`build:dist`; the root does not, preventing missing member tasks from falling back recursively to
the root build. Member `build` remains a standalone alias for its complete artifact set. Actual
compiler commands live in `build:dist` or named worker/style/media phases; there is no generic
`compile` forwarding layer. MSBuild calls `build:dist` directly. The renderer orders worker,
stylesheet and runtime compilation in its own task. Shared browser source libraries (`maieutics-ui`,
`maieutics-output-client`, `maieutics-frontend`) are compiled directly by their consuming hosts
rather than emitting intermediate `dist/` bundles. Test bundling and VSIX packaging are separate
operations.

Vite builds all JavaScript artifacts across the workspace: browser-facing entries for the Web UI
(`maieutics-web`) and the VS Code conversation webview (`maieutics-vscode`), the VS Code CJS
extension host and test bundles, the Deno output renderer runtime and SSR worker
(`maieutics-output-renderer`), and the `maieutics-ui` loopback development server (`deno task dev`).
Each buildable module owns a thin `vite.config.ts`, with shared browser, Deno ESM, and Node CJS
settings in `deno/vite.ts`. The Deno tasks lock the build tooling through `deno.lock` and enable a
local `node_modules` only for Vite. Deno's resolution plugin uses the workspace import mappings for
the shared source graph. Vite builds on Deno with no separate Node installation. Type checks still
run through `deno task check`.

Page builds process HTML and CSS in Vite while preserving the host's stable filenames. Independent
Web UI component and worker entries remain individually loadable ESM files. The VS Code webview
build owns `dist/webview/`; language bundles and licenses are staged by the extension's `prepare`
and `build:licenses` tasks. Use `deno task dev` from the UI module for the loopback Vite
development server. The authenticated Web UI is served by the executable from its embedded or
external (`share/maieutics/`) production build.

Project declarations use:

| Setting                                       | Responsibility                                                                                                                |
| --------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------- |
| `DenoSourceDirectory`                         | Shared source directories in addition to the owning module.                                                                   |
| `DenoInputExclude`                            | Exclusions from source-directory globs; explicit `DenoInput` entries can select the required upstream files.                  |
| `DenoInput`                                   | Additional input files, such as the repository license.                                                                       |
| `ProjectReference`                            | Dependencies whose generated outputs must be built and tracked as inputs. Direct source consumption needs no build reference. |
| `DenoBuildTask`                               | Native task to build; defaults to `build:dist`.                                                                               |
| `DenoPackageTask`, `DenoBuildTestsTask`       | Optional native packaging and test-bundling tasks.                                                                            |
| `DenoResourceDirectory`, `DenoResourcePrefix` | Runtime resources the module exports for executable embedding.                                                                |

The common targets include the module's own files, project/build definitions, workspace import map
and lockfile. Source globs exclude generated outputs, dependency caches and tests. Shared source
inputs are conservative directory scopes, not a compiler import graph. Explicit `DenoInput` and
referenced outputs are retained even inside an otherwise excluded directory. New unrelated modules
and renderer-only edits do not invalidate browser/webview builds.

All generated artifacts stay under module `dist/`. Incremental file lists live in ignored
`build/dist/<project-name>/`: input membership catches additions/removals, and automatically scanned
output lists detect missing files. Rebuilding removes only the owning module's `dist/`, preventing
retired outputs from surviving. MSBuild keeps no output-filename tables or rebuilt-artifact
comparisons; release verification separately declares the extension package's required entry points.
Executable clean visits only its two resource dependencies; aggregate clean visits every project.

`Frontend.targets` supplies `UpToDateCheckInput` and `UpToDateCheckOutput` through Visual Studio's
`CollectUpToDateCheckInputDesignTime` / `CollectUpToDateCheckOutputDesignTime` hooks. Each module's
read-only `GetUpToDateCheckItems` reuses the normal source declarations and recorded output list,
including missing outputs. The output-list file itself is required, so a clean checkout also needs
a build. Inputs and outputs use a separate `Set` per module, avoiding comparisons with unrelated
modules' older outputs. Generated-file references export their dependency checks recursively.

Existing embedded resources additionally enter the .NET project's default input set: a standalone
Deno build must invalidate the consuming assembly even when its source-to-bundle checks pass.
With `BuildFrontend=false` or auto detection finding no Deno, only those existing resources are
registered; unavailable generation does not force a perpetual rebuild. Collection starts no compiler
and writes no manifests or outputs. The design-time hooks and item contracts are tested through
MSBuild on CI. These checks verify metadata declarations and read-only collection, not the IDE's
timestamp decisions or build scheduling. The Visual Studio/Rider GUI is not tested on this macOS host.

`BuildFrontend` controls generation and packaging:

| Value            | Behavior                                                                             |
| ---------------- | ------------------------------------------------------------------------------------ |
| `auto` (default) | Build when Deno is found on PATH or at `DenoExecutable`; otherwise preserve outputs. |
| `false`          | Skip generation and packaging without probing or starting Deno.                      |
| `true`           | Require Deno and fail if it cannot be found.                                         |

```sh
dotnet build Maieutics.slnx -p:BuildFrontend=false
dotnet publish Maieutics/Maieutics.csproj -p:BuildFrontend=true
```

Detection checks files without running a version probe. A present Deno whose compilation fails still
fails the build. Resource collection runs after the module build and also returns existing runtime
resources when generation is skipped. Empty checkouts can compile for C# analysis without those
assets; browser/SSR runtime acceptance requires generated resources. InspectCode and CodeQL
explicitly disable generation and install no Deno. Explicit Clean still removes outputs.

The renderer exports only `dist/runtime/`; intermediate workers and smoke bundles remain separate.
The common targets preserve Deno diagnostics verbatim and fail on a nonzero compiler exit. C# and
NativeAOT warning policies are unchanged. Runtime packages remain offline and self-contained.

## Asset packaging mode (`Embedded` vs `External`)

`AssetPackagingMode` controls how `Maieutics` packages its Web UI, output renderer, Deno runtime
modules, built-in plugins, and compiled documentation skills:

| Value                | Behavior                                                                                                        |
| -------------------- | --------------------------------------------------------------------------------------------------------------- |
| `Embedded` (default) | Embeds all runtime assets as `.NET` manifest resources for single-file NativeAOT distribution.                  |
| `External`           | Omits manifest resources and copies the same logical asset tree to `share/maieutics/` alongside the executable. |

```sh
dotnet publish Maieutics/Maieutics.csproj -c Release -p:PublishAot=true -p:AssetPackagingMode=External -o publish
```

At runtime, `BundledAssets` resolves assets from `MAIEUTICS_SHARE_DIR` (if rooted and present),
`<realExeDir>/../share/maieutics` (Unix FHS / Homebrew Cellar layout, following symlinks),
`<exeDir>/share/maieutics` (portable side-by-side layout), and finally embedded assembly resources.

A Homebrew formula template using `AssetPackagingMode=External` (installing the binary into `bin/`
and runtime assets into `share/maieutics/`) lives at
[`packaging/homebrew/maieutics.rb`](../packaging/homebrew/maieutics.rb). For local deployment and
verification from a working checkout, copy the template into a local tap (for example
`brew tap-new --no-git <user>/local`) and point `url` at `file:///path/to/Maieutics` with
`using: :git`.

## .NET package versions

[`Directory.Packages.props`](../Directory.Packages.props) is the repository's NuGet Central Package
Management catalog. Declare package versions there, and keep each project's `PackageReference`
without a version. Conditions, asset metadata and the decision to reference a package belong in the
owning project. The catalog does not add references to other projects or enable transitive pinning.
The SDK version remains in `global.json`; this catalog manages NuGet package references.

The existing root NuGet entry in [Dependabot configuration](../.github/dependabot.yml) covers the
central catalog and solution projects; CPM needs no additional ecosystem or directory entry. The
.NET CI cache keys include both project files and `Directory.Packages.props` so version changes
invalidate the cache.

## Upstream source submodules

Initialize dependencies after cloning with `git submodule update --init` (or clone with
`--recurse-submodules`). The output renderer uses VitePress from a pinned submodule, extracts its
selected TypeScript into `dist/build/`, and reads upstream CSS directly. Its module project excludes
the upstream tree from default source globs and selects the upstream inputs needed for builds,
without tracking Git metadata, docs or upstream tests. Dependabot checks submodule updates weekly.
Deno excludes upstream trees from local formatting, linting, type discovery and tests; updates are
validated through the product's renderer tests and offline bundles. C# analysis that sets
`BuildFrontend=false` needs no submodule checkout.
