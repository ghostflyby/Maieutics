# Frontend builds

`Frontend.proj` integrates frontend dependencies and incremental compilation with .NET builds. All
generated files live in ignored module `dist/` directories. Dependency direction is one-way:
MSBuild invokes native Deno tasks. Deno build/check/test/package entry points use Deno directly and
require no .NET SDK.

```sh
dotnet msbuild build/Frontend.proj                  # all frontend artifacts
dotnet msbuild build/Frontend.proj -t:BuildKernel   # embedded browser and SSR assets
dotnet msbuild build/Frontend.proj -t:BuildExtension
dotnet msbuild build/Frontend.proj -t:PackageExtension
dotnet msbuild build/Frontend.proj -t:Clean
```

`Maieutics.csproj` imports `Frontend.targets`, builds kernel assets before resource-path assignment,
and registers their unchanged manifest names. `dotnet build`, `test` and `publish` therefore work
without a manual frontend build. Design-time builds do not start compilers. The shared frontend
project removes configuration/framework/RID properties when called by the executable because its
outputs are independent of those properties. Normal MSBuild graph scheduling shares that project
between configurations.

Targets declare compiler stages and owned directories. After each successful compilation, MSBuild
scans those directories and writes an output file list under ignored `build/dist/`. Subsequent builds
read that generated list as incremental outputs: deleting any recorded file rebuilds its stage.
There is no maintained output-filename table or rebuilt-artifact comparison. Input globs include all
source file types; a membership list also invalidates compilation after source addition or removal.
Rebuilding first removes the stage's owned directories so retired outputs cannot survive. `Clean`
removes generated directories; it does not remove authored CSS, icons, catalogs or license sources.

Deno owns its compiler diagnostic format and exit codes. MSBuild preserves external output verbatim
instead of reinterpreting dependency bundler warnings as C# diagnostics; any nonzero compiler exit
still fails the target. C# and NativeAOT warning policies remain unchanged.

The renderer separates intermediate worker modules (`dist/build/`), embedded resources
(`dist/runtime/`) and offline smoke bundles (`dist/test/`). Resource globs run after compilation and
collect only runtime assets. The Deno check/test entry points prepare the generated Vue worker
before reading it. Extension host code imports the shared Form Actor source directly; page CSS,
translated catalogs and license copies are staged by native Deno tasks under the extension's
`dist/` before build/test/package. Deno-only CI jobs install Deno; .NET jobs also install the .NET
SDK and invoke the same compiler tasks through MSBuild. Runtime packages remain offline and
self-contained. `deno task clean` removes module outputs without invoking MSBuild.
