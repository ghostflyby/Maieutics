using System.Collections.Immutable;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Prompts;
using Maieutics.Skills;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

public sealed class SkillCatalogTests : IAsyncDisposable
{
    private readonly string _workspaceRoot =
        Path.Combine(Path.GetTempPath(), $"maieutics-skill-ws-{Guid.NewGuid():N}");

    private readonly string _userRoot =
        Path.Combine(Path.GetTempPath(), $"maieutics-skill-user-{Guid.NewGuid():N}");

    public async ValueTask DisposeAsync()
    {
        await TempArea.DeleteAsync(_workspaceRoot, CancellationToken.None);
        await TempArea.DeleteAsync(_userRoot, CancellationToken.None);
    }

    private static void WriteSkill(string root, string name, string description)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "SKILL.md"),
            $"---\nname: {name}\ndescription: {description}\n---\n\nBody of {name}.\n");
    }

    private SkillCatalog CreateCatalog(FakeTimeProvider clock, bool userSource = true)
    {
        var roots = new List<(SkillSource, string)> { (SkillSource.Workspace, _workspaceRoot) };
        if (userSource)
            roots.Add((SkillSource.User, _userRoot));
        return SkillCatalog.Create(roots, clock, NullLogger<SkillCatalog>.Instance);
    }

    /// <summary>Waits out a watcher-driven rebuild under the test's cancellation budget via
    /// the shared signal-driven helper (see <see cref="SkillCatalogTestWaits.AwaitAsync"/>).</summary>
    private static async Task AwaitSkillsAsync(
        SkillCatalog catalog,
        FakeTimeProvider clock,
        Func<SkillCatalogSnapshot, bool> predicate)
    {
        await SkillCatalogTestWaits.AwaitAsync(
            catalog, clock, predicate, TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = 30_000)]
    public async Task WorkspaceSkillShadowsTheUserNameWithADiagnostic()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "shared", "workspace wins");
        WriteSkill(_userRoot, "shared", "user loses");
        WriteSkill(_userRoot, "user-only", "user contributes");
        await using var catalog = CreateCatalog(new FakeTimeProvider());

        var snapshot = catalog.Current;

        Assert.Equal(2, snapshot.Skills.Count());
        Assert.Equal(SkillSource.Workspace, snapshot.Skills.Single(skill => skill.Name == "shared").Source);
        Assert.Contains(snapshot.Diagnostics, diagnostic =>
            diagnostic.Contains("shared") && diagnostic.Contains("shadowed"));
    }

    [Fact(Timeout = 30_000)]
    public async Task InRootDuplicateNamesShadowWithADiagnostic()
    {
        WriteSkill(_workspaceRoot, "alpha", "first");
        // Two different directories declaring the same frontmatter name.
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "beta"));
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "beta", "SKILL.md"), "---\nname: alpha\ndescription: second\n---\nBody.\n", TestContext.Current.CancellationToken);
        await using var catalog = CreateCatalog(new FakeTimeProvider(), userSource: false);

        var snapshot = catalog.Current;

        Assert.Equal("first", Assert.Single(snapshot.Skills, skill => skill.Name == "alpha").Description);
        Assert.Contains(snapshot.Diagnostics, diagnostic =>
            diagnostic.Contains("alpha") && diagnostic.Contains("shadowed"));
    }

    [Fact(Timeout = 30_000)]
    public async Task WatchedChangeRebuildsTheSnapshotAfterTheDebounce()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "initial", "the first skill");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "initial");

        WriteSkill(_workspaceRoot, "added", "arrived after start");

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.Any(skill => skill.Name == "added"));

        Assert.Equal(2, catalog.Current.Skills.Count());
    }

    [Fact(Timeout = 30_000)]
    public async Task AWriteBurstCollapsesIntoFewRebuilds()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "initial", "the first skill");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        var rebuildsBefore = catalog.RebuildCount;

        for (var index = 0; index < 5; index++)
            WriteSkill(_workspaceRoot, $"burst-{index}", $"burst skill {index}");

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.Count(skill => skill.Name.StartsWith("burst-", StringComparison.Ordinal)) == 5);

        // The burst coalesces: well below one rebuild per written file. The generous
        // bound keeps CI flake out while still failing if debouncing regresses to
        // per-event rescans.
        Assert.InRange(catalog.RebuildCount - rebuildsBefore, 1, 3);
        Assert.Equal(6, catalog.Current.Skills.Count());
    }

    [Fact(Timeout = 30_000)]
    public async Task DisposalStopsTheWatchers()
    {
        WriteSkill(_workspaceRoot, "initial", "the first skill");
        var clock = new FakeTimeProvider();
        var catalog = CreateCatalog(clock, userSource: false);
        await catalog.DisposeAsync();

        WriteSkill(_workspaceRoot, "added", "arrived after disposal");

        // The watchers are gone, so no debounce registration can ever arrive: give the
        // filesystem a bounded window in which a regression would have to fire, then assert
        // the snapshot is unchanged. This is a genuine quiet-period assertion, not a poll
        // for a signal (there is none to await after disposal).
        await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
        clock.Advance(SkillCatalog.RescanDebounce);

        Assert.Single(catalog.Current.Skills, skill => skill.Name == "initial");
    }

    [Fact(Timeout = 30_000)]
    public async Task DisposalIsIdempotent()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "initial", "the first skill");
        var catalog = CreateCatalog(new FakeTimeProvider(), userSource: false);

        await catalog.DisposeAsync();
        await catalog.DisposeAsync();
    }

    /// <summary>Writes a skill into a nested directory of the workspace root (the flat
    /// <see cref="WriteSkill"/> helper only writes top-level directories).</summary>
    private void WriteSkillAt(string relativeDirectory, string name, string description)
    {
        var directory = Path.Combine(_workspaceRoot, relativeDirectory);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "SKILL.md"),
            $"---\nname: {name}\ndescription: {description}\n---\n\nBody of {name}.\n");
    }

    [Fact(Timeout = 30_000)]
    public async Task EditingOneSkillBodyRescansOnlyThatSkillDirectory()
    {
        for (var index = 0; index < 12; index++)
            WriteSkill(_workspaceRoot, $"skill-{index:D2}", $"skill {index}");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Equal(12, catalog.Current.Skills.Count());

        var visitsBefore = catalog.DirectoryVisits;
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "skill-06", "SKILL.md"), "---\nname: skill-06\ndescription: the edited body\n---\nBody.\n", TestContext.Current.CancellationToken);

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.Single(skill => skill.Name == "skill-06").Description == "the edited body");

        // A full-tree walk of twelve skills costs fourteen directory visits (root file
        // probe, root listing, one probe per skill directory); the differential path
        // revalidates only the edited skill's directory, a handful of visits at most.
        Assert.True(catalog.DirectoryVisits - visitsBefore < 10);
    }

    [Fact(Timeout = 30_000)]
    public async Task AMidTreeBoundarySkillMdPreemptsTheDeeperSkill()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkillAt(Path.Combine("category", "deep"), "deep-skill", "the deep skill");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "deep-skill");

        WriteSkillAt("category", "shallow-skill", "claims the whole category");

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.Any(skill => skill.Name == "shallow-skill") &&
            snapshot.Skills.All(skill => skill.Name != "deep-skill"));

        // The new boundary SKILL.md claims the category: the deeper old skill was a
        // resource the moment the boundary appeared and must leave the catalog.
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "shallow-skill");
    }

    [Fact(Timeout = 30_000)]
    public async Task RemovingTheBoundarySkillMdReexposesTheDeeperSkill()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkillAt("category", "shallow-skill", "claims the whole category");
        WriteSkillAt(Path.Combine("category", "deep"), "deep-skill", "the deep skill");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "shallow-skill");

        File.Delete(Path.Combine(_workspaceRoot, "category", "SKILL.md"));

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.Any(skill => skill.Name == "deep-skill") &&
            snapshot.Skills.All(skill => skill.Name != "shallow-skill"));

        Assert.Single(catalog.Current.Skills, skill => skill.Name == "deep-skill");
    }

    [Fact(Timeout = 30_000)]
    public async Task ASkillAddedDeepInTheTreeIsDiscovered()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "top-level", "the flat skill");
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "category"));
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "top-level");

        WriteSkillAt(Path.Combine("category", "nested"), "nested-skill", "arrived deep in the tree");

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.Any(skill => skill.Name == "nested-skill"));

        Assert.Equal(2, catalog.Current.Skills.Count());
    }

    [Fact(Timeout = 30_000)]
    public async Task ADeletedSkillDirectoryLeavesTheCatalog()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "alpha", "the first skill");
        WriteSkill(_workspaceRoot, "beta", "the surviving skill");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Equal(2, catalog.Current.Skills.Count());

        Directory.Delete(Path.Combine(_workspaceRoot, "alpha"), recursive: true);

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.All(skill => skill.Name != "alpha"));

        Assert.Single(catalog.Current.Skills, skill => skill.Name == "beta");
    }

    [Fact(Timeout = 30_000)]
    public async Task ARenamedSkillDirectoryMovesToItsNewPath()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "alpha", "the renamed skill");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "alpha");

        Directory.Move(Path.Combine(_workspaceRoot, "alpha"), Path.Combine(_workspaceRoot, "beta"));

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.Any(skill =>
                skill.Name == "alpha" &&
                skill.BodyPath == Path.Combine(_workspaceRoot, "beta", "SKILL.md")));

        // The catalog name travels with the frontmatter; only the body location moves.
        Assert.Equal(Path.Combine(_workspaceRoot, "beta", "SKILL.md"), Assert.Single(catalog.Current.Skills, skill => skill.Name == "alpha").BodyPath);
    }

    [Fact(Timeout = 30_000)]
    public async Task ARenameAcrossTheRootBoundaryRecordsOnlyTheInsideHalf()
    {
        WriteSkill(_workspaceRoot, "alpha", "the moved skill");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "alpha");

        // The Windows rename-out shape: the Renamed event reports the destination
        // outside the watched root. The out-of-root half holds no state of this root
        // and must be dropped — walking it as a region would plant an inert phantom
        // entry (a permanent diagnostic occupying the per-root bound) that no later
        // event of this root can release.
        var outside = Path.Combine(Path.GetTempPath(), $"maieutics-skill-away-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(outside, "alpha"));
        await File.WriteAllTextAsync(Path.Combine(outside, "alpha", "SKILL.md"), "---\nname: stowaway\ndescription: lives outside the root\n---\nBody.\n", TestContext.Current.CancellationToken);
        try
        {
            Directory.Move(Path.Combine(_workspaceRoot, "alpha"), Path.Combine(outside, "moved"));
            catalog.RecordWatchedRename(
                Path.Combine(_workspaceRoot, "alpha"),
                Path.Combine(outside, "moved"));

            await AwaitSkillsAsync(catalog, clock, snapshot => snapshot.Skills.IsEmpty);
            Assert.Empty(catalog.Current.Diagnostics);

            // The rename-in shape is the mirror: only the half inside the root is
            // recorded, and the moved-in skill is discovered through it.
            Directory.Move(Path.Combine(outside, "moved"), Path.Combine(_workspaceRoot, "beta"));
            catalog.RecordWatchedRename(
                Path.Combine(outside, "moved"),
                Path.Combine(_workspaceRoot, "beta"));

            await AwaitSkillsAsync(catalog, clock, snapshot =>
                snapshot.Skills.Any(skill => skill.Name == "alpha"));
            Assert.Empty(catalog.Current.Diagnostics);
            Assert.Equal(Path.Combine(_workspaceRoot, "beta", "SKILL.md"), Assert.Single(catalog.Current.Skills, skill => skill.Name == "alpha").BodyPath);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ACasedEventPathRevalidatesTheKnownSkillDirectory()
    {
        if (OperatingSystem.IsLinux())
            Assert.Skip("The watched-path comparison is ordinal on Linux by design.");

        WriteSkill(_workspaceRoot, "alpha", "before the cased touch");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "alpha");

        // A mutator touching the tree through a differently-cased spelling of the same
        // directory (case-insensitive volume): the event must match the known key and
        // revalidate it — not plant an out-of-root phantom beside the stale entry.
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "alpha", "SKILL.md"), "---\nname: alpha\ndescription: the edited body\n---\nBody.\n", TestContext.Current.CancellationToken);
        catalog.RecordWatchedChange(Path.Combine(_workspaceRoot, "ALPHA", "SKILL.md"));

        await AwaitSkillsAsync(catalog, clock, snapshot =>
            snapshot.Skills.Any(skill => skill is { Name: "alpha", Description: "the edited body" }));
        Assert.Empty(catalog.Current.Diagnostics);
        Assert.Single(catalog.Current.Skills);
    }

    [Fact(Timeout = 30_000)]
    public async Task TheInitialScanCommitsEachSkillDirectoryProgressivelyInPrecedenceOrder()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "ws-only", "workspace contributes");
        WriteSkill(_workspaceRoot, "shared", "the workspace winner");
        WriteSkill(_userRoot, "shared", "the user's transient view");
        WriteSkill(_userRoot, "user-only", "user contributes");
        var commits = new List<SkillCatalogSnapshot>();
        var clock = new FakeTimeProvider();
        await using var catalog = SkillCatalog.Create(
            new List<(SkillSource, string)> { (SkillSource.Workspace, _workspaceRoot), (SkillSource.User, _userRoot) },
            clock,
            NullLogger<SkillCatalog>.Instance,
            commits.Add);

        // One commit per discovered skill directory: the catalog goes live skill by
        // skill during the initial scan, not only at its end.
        Assert.Equal(4, commits.Count());
        Assert.NotEmpty(commits[0].Skills);

        // Every intermediate state is a valid merged snapshot and the active set only
        // grows (a later lower-source same-name entry arrives shadowed, never
        // unshadowed first): the higher-precedence root commits before the lower one,
        // so no transient ever shows the user's "shared" as the winner.
        for (var index = 1; index < commits.Count; index++)
            Assert.Subset(commits[index].Skills.Select(static skill => skill.Name).ToHashSet(), commits[index - 1].Skills.Select(static skill => skill.Name).ToHashSet());
        foreach (var state in commits)
            if (state.Skills.Any(skill => skill.Name == "shared"))
                Assert.Equal(SkillSource.Workspace, state.Skills.Single(skill => skill.Name == "shared").Source);

        Assert.Equal(3, commits[^1].Skills.Count());
        Assert.Equal(3, catalog.Current.Skills.Count());
        Assert.Single(catalog.Current.Diagnostics, diagnostic =>
            diagnostic.Contains("shared") && diagnostic.Contains("shadowed"));
    }

    [Fact(Timeout = 30_000)]
    public async Task RenamingTheSkillFileAwayRemovesTheSkill()
    {
        _ = TestContext.Current.CancellationToken;
        WriteSkill(_workspaceRoot, "alpha", "the first skill");
        var clock = new FakeTimeProvider();
        await using var catalog = CreateCatalog(clock, userSource: false);
        Assert.Single(catalog.Current.Skills, skill => skill.Name == "alpha");

        File.Move(
            Path.Combine(_workspaceRoot, "alpha", "SKILL.md"),
            Path.Combine(_workspaceRoot, "alpha", "renamed.md"));

        await AwaitSkillsAsync(catalog, clock, snapshot => snapshot.Skills.IsEmpty);

        Assert.Empty(catalog.Current.Skills);
    }
}

public sealed class SkillPromptComposerTests
{
    [Fact]
    public void EmptyCatalogLeavesThePromptNull()
    {
        Assert.Null(SkillPromptComposer.Compose("base prompt", SkillCatalogSnapshot.Empty));
    }

    [Fact]
    public void CompositionGroupsBySourceAndPointsAtSkillUris()
    {
        var snapshot = new SkillCatalogSnapshot(
        [
            new SkillDescriptor("alpha", "workspace skill", SkillSource.Workspace, "/ws"),
            new SkillDescriptor("beta", "user skill", SkillSource.User, "/user")
        ], []);

        var composed = SkillPromptComposer.Compose("base prompt", snapshot);

        Assert.StartsWith("base prompt", composed ?? throw new InvalidOperationException("the assertion subject is null"));
        Assert.Contains("## Skills", composed);
        Assert.Contains("### Workspace skills", composed);
        Assert.Contains("### User skills", composed);
        Assert.Contains("- alpha: workspace skill (skill://alpha)", composed);
        Assert.Contains("- beta: user skill (skill://beta)", composed);
    }

    [Fact]
    public void NullBasePromptComposesTheSectionAlone()
    {
        var snapshot = new SkillCatalogSnapshot(
        [
            new SkillDescriptor("alpha", "workspace skill", SkillSource.Workspace, "/ws")
        ], []);

        var composed = SkillPromptComposer.Compose(null, snapshot);

        Assert.StartsWith("## Skills", composed ?? throw new InvalidOperationException("the assertion subject is null"));
    }

    [Fact]
    public void AnOverBudgetCatalogTruncatesWithAVisibleOmissionLine()
    {
        var skills = Enumerable.Range(0, SkillPromptComposer.MaximumComposedEntries + 20)
            .Select(index => new SkillDescriptor(
                $"skill-{index:D4}",
                "description",
                SkillSource.Workspace,
                $"/ws/{index:D4}"))
            .ToArray();
        var snapshot = new SkillCatalogSnapshot([.. skills], []);

        var composed = SkillPromptComposer.Compose(null, snapshot);

        Assert.Contains("- skill-0000: description (skill://skill-0000)", composed);
        Assert.Contains("20 more skill(s) omitted", composed);
        Assert.DoesNotContain("skill-0147", composed);
        Assert.True(composed is { Length: <= SkillPromptComposer.MaximumComposedCharacters + 4096 });
    }
}

public sealed class SkillResourceProviderTests : IAsyncDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"maieutics-skill-plane-{Guid.NewGuid():N}");

    public async ValueTask DisposeAsync()
    {
        await TempArea.DeleteAsync(_root, CancellationToken.None);
    }

    private SkillCatalog CreateCatalog()
    {
        Directory.CreateDirectory(Path.Combine(_root, "alpha"));
        File.WriteAllText(
            Path.Combine(_root, "alpha", "SKILL.md"),
            "---\nname: alpha\ndescription: a skill\n---\n\nThe body.\n");
        return SkillCatalog.Create(
            [(SkillSource.Workspace, _root)],
            new FakeTimeProvider(),
            NullLogger<SkillCatalog>.Instance);
    }

    [Fact(Timeout = 30_000)]
    public async Task ServesTheCurrentBodyFromDisk()
    {
        await using var catalog = CreateCatalog();
        var provider = new SkillResourceProvider(catalog);

        var result = await provider.ReadAsync(
            "skill://alpha",
            new ResourceReadRequest(long.MaxValue),
            TestContext.Current.CancellationToken);

        using var reader = new StreamReader(result.Content);
        Assert.Contains("The body.", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        Assert.Equal("text/markdown", result.MimeType);
    }

    [Fact(Timeout = 30_000)]
    public async Task RejectsEveryMalformedSkillUriShape()
    {
        await using var catalog = CreateCatalog();
        var provider = new SkillResourceProvider(catalog);

        foreach (var uri in new[]
                     {
                         "skill://Alpha",
                         "skill://alpha/",
                         "skill://alpha//extra",
                         "skill://alpha/../secret",
                         "skill://alpha/reference/%2e%2e/secret",
                         "skill://alpha?q=1",
                         "skill://alpha#frag",
                         "not-a-uri",
                         "skill://"
                     })
        {
            var act = () => provider.ReadAsync(uri, new ResourceReadRequest(long.MaxValue), TestContext.Current.CancellationToken);
            Assert.Equal("resource_invalid_uri", (await Assert.ThrowsAnyAsync<ResourceException>(async () => { await act.Invoke(); })).Code);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ServesCompanionSubDocumentsConfinedToSkillDirectory()
    {
        var token = TestContext.Current.CancellationToken;
        await using var catalog = CreateCatalog();
        var refDir = Directory.CreateDirectory(Path.Combine(_root, "alpha", "reference", "tools")).FullName;
        await File.WriteAllTextAsync(Path.Combine(_root, "alpha", "reference", "tools.md"), "# Tools index\n", token);
        await File.WriteAllTextAsync(Path.Combine(refDir, "step.md"), "Step detail.\n", token);
        var provider = new SkillResourceProvider(catalog);

        var indexResult = await provider.ReadAsync("skill://alpha/reference/tools.md", new ResourceReadRequest(long.MaxValue), token);
        using (var reader = new StreamReader(indexResult.Content))
        {
            Assert.Contains("# Tools index", await reader.ReadToEndAsync(token));
            Assert.Equal("text/markdown", indexResult.MimeType);
        }

        var nestedResult = await provider.ReadAsync("skill://alpha/reference/tools/step.md", new ResourceReadRequest(long.MaxValue), token);
        using (var reader = new StreamReader(nestedResult.Content))
        {
            Assert.Contains("Step detail.", await reader.ReadToEndAsync(token));
        }

        var missing = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
            await provider.ReadAsync("skill://alpha/reference/missing.md", new ResourceReadRequest(long.MaxValue), token));
        Assert.Equal("resource_not_found", missing.Code);

        var directory = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
            await provider.ReadAsync("skill://alpha/reference", new ResourceReadRequest(long.MaxValue), token));
        Assert.Equal("resource_not_found", directory.Code);

        if (!OperatingSystem.IsWindows())
        {
            var outsideDir = Path.Combine(Path.GetTempPath(), $"maieutics-skill-sub-out-{Guid.NewGuid():N}");
            Directory.CreateDirectory(outsideDir);
            try
            {
                var secret = Path.Combine(outsideDir, "secret.md");
                await File.WriteAllTextAsync(secret, "outside", token);
                File.CreateSymbolicLink(Path.Combine(_root, "alpha", "escape.md"), secret);
                Directory.CreateSymbolicLink(Path.Combine(_root, "alpha", "escape-dir"), outsideDir);

                var escapedFile = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                    await provider.ReadAsync("skill://alpha/escape.md", new ResourceReadRequest(long.MaxValue), token));
                Assert.Equal("resource_not_found", escapedFile.Code);

                var escapedDir = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                    await provider.ReadAsync("skill://alpha/escape-dir/secret.md", new ResourceReadRequest(long.MaxValue), token));
                Assert.Equal("resource_not_found", escapedDir.Code);
            }
            finally
            {
                Directory.Delete(outsideDir, recursive: true);
            }
        }
    }

    private static void CreateDirectoryLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
            WindowsJunction.Create(linkPath, targetPath);
        else
            Directory.CreateSymbolicLink(linkPath, targetPath);
    }

    private static void DeleteDirectoryLinkIfPresent(string path)
    {
        if (!Directory.Exists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            Directory.Delete(path, recursive: false);
    }

    [Fact(Timeout = 30_000)]
    public async Task RejectsSkillDirectoryAndAncestorSwappedWithSymlinkAfterDiscovery()
    {
        var token = TestContext.Current.CancellationToken;
        var nestedRoot = Path.Combine(Path.GetTempPath(), $"maieutics-skill-swap-root-{Guid.NewGuid():N}");
        var outsideDir = Path.Combine(Path.GetTempPath(), $"maieutics-skill-swap-out-{Guid.NewGuid():N}");
        var groupDir = Path.Combine(nestedRoot, "group");
        var skillDir = Path.Combine(groupDir, "alpha");
        Directory.CreateDirectory(Path.Combine(skillDir, "reference"));
        Directory.CreateDirectory(Path.Combine(outsideDir, "alpha", "reference"));
        Directory.CreateDirectory(Path.Combine(outsideDir, "reference"));
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "SKILL.md"),
                "---\nname: alpha\ndescription: nested skill\n---\nInside body.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "reference", "tools.md"),
                "Inside ref.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(outsideDir, "SKILL.md"),
                "Stolen direct body.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(outsideDir, "reference", "tools.md"),
                "Stolen direct ref.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(outsideDir, "alpha", "SKILL.md"),
                "Stolen ancestor body.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(outsideDir, "alpha", "reference", "tools.md"),
                "Stolen ancestor ref.\n",
                token);

            await using var catalog = SkillCatalog.Create(
                [(SkillSource.Workspace, nestedRoot)],
                new FakeTimeProvider(),
                NullLogger<SkillCatalog>.Instance);
            var provider = new SkillResourceProvider(catalog);

            // Swap the skill directory itself with a symlink/junction outside the root.
            Directory.Delete(skillDir, recursive: true);
            CreateDirectoryLink(skillDir, outsideDir);

            var swappedBody = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", swappedBody.Code);

            var swappedSub = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha/reference/tools.md", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", swappedSub.Code);

            // Remove the junction separately before deleting the parent directory on Windows.
            DeleteDirectoryLinkIfPresent(skillDir);
            Directory.Delete(groupDir, recursive: true);
            CreateDirectoryLink(groupDir, outsideDir);

            var swappedAncestorBody = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", swappedAncestorBody.Code);

            var swappedAncestorSub = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha/reference/tools.md", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", swappedAncestorSub.Code);
        }
        finally
        {
            DeleteDirectoryLinkIfPresent(skillDir);
            DeleteDirectoryLinkIfPresent(groupDir);
            await TempArea.DeleteAsync(nestedRoot, CancellationToken.None);
            await TempArea.DeleteAsync(outsideDir, CancellationToken.None);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task RejectsDeclaredRootReplacedOrRelinkedAfterDiscoveryAndRescan()
    {
        var token = TestContext.Current.CancellationToken;
        var rootDir = Path.Combine(Path.GetTempPath(), $"maieutics-skill-root-pin-{Guid.NewGuid():N}");
        var replacementDir = Path.Combine(Path.GetTempPath(), $"maieutics-skill-root-rep-{Guid.NewGuid():N}");
        var backupDir = Path.Combine(Path.GetTempPath(), $"maieutics-skill-root-bak-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(rootDir, "alpha", "reference"));
        Directory.CreateDirectory(Path.Combine(replacementDir, "alpha", "reference"));
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(rootDir, "alpha", "SKILL.md"),
                "---\nname: alpha\ndescription: pinned root skill\n---\nOriginal body.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(rootDir, "alpha", "reference", "tools.md"),
                "Original ref.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(replacementDir, "alpha", "SKILL.md"),
                "---\nname: alpha\ndescription: pinned root skill\n---\nReplaced body.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(replacementDir, "alpha", "reference", "tools.md"),
                "Replaced ref.\n",
                token);

            var clock = new FakeTimeProvider();
            await using var catalog = SkillCatalog.Create(
                [(SkillSource.Workspace, rootDir)],
                clock,
                NullLogger<SkillCatalog>.Instance);
            var provider = new SkillResourceProvider(catalog);

            // Replace the declared root itself with a symlink/junction to another tree.
            Directory.Move(rootDir, backupDir);
            CreateDirectoryLink(rootDir, replacementDir);

            var relinkedBody = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", relinkedBody.Code);

            var relinkedSub = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha/reference/tools.md", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", relinkedSub.Code);

            // Replace the declared root with a brand-new real directory (different identity).
            DeleteDirectoryLinkIfPresent(rootDir);
            Directory.Move(replacementDir, rootDir);

            var swappedRootBody = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", swappedRootBody.Code);

            var swappedRootSub = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha/reference/tools.md", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", swappedRootSub.Code);

            // Trigger a watcher rescan on the replaced root: rescans must keep the original
            // pinned root identity and never re-authorize the replacement directory.
            var debounceArmed = catalog.WatcherDebounceRegistered;
            var nextSnapshot = catalog.WaitForNextSnapshotAsync();
            catalog.RecordWatchedChange(Path.Combine(rootDir, "alpha", "SKILL.md"));
            await debounceArmed.WaitAsync(token);
            clock.Advance(SkillCatalog.RescanDebounce + TimeSpan.FromMilliseconds(50));
            await nextSnapshot.WaitAsync(token);

            Assert.Empty(await provider.ListAsync(token));
            var afterRescanBody = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", afterRescanBody.Code);
        }
        finally
        {
            DeleteDirectoryLinkIfPresent(rootDir);
            await TempArea.DeleteAsync(rootDir, CancellationToken.None);
            await TempArea.DeleteAsync(replacementDir, CancellationToken.None);
            await TempArea.DeleteAsync(backupDir, CancellationToken.None);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ServesInRootSymlinkedSkillBodyAndCompanionWhileRejectingEscapesAndBrokenLinks()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("File symbolic links require elevated privileges or Developer Mode on Windows.");

        var token = TestContext.Current.CancellationToken;
        var realRootDir = Path.Combine(Path.GetTempPath(), $"maieutics-skill-inroot-real-{Guid.NewGuid():N}");
        var aliasRootDir = Path.Combine(Path.GetTempPath(), $"maieutics-skill-inroot-alias-{Guid.NewGuid():N}");
        var alphaDir = Directory.CreateDirectory(Path.Combine(realRootDir, "alpha")).FullName;
        var alphaRefDir = Directory.CreateDirectory(Path.Combine(alphaDir, "reference")).FullName;
        var betaDir = Directory.CreateDirectory(Path.Combine(realRootDir, "beta")).FullName;
        var chainDir = Directory.CreateDirectory(Path.Combine(realRootDir, "chain")).FullName;
        var brokenDir = Directory.CreateDirectory(Path.Combine(realRootDir, "broken")).FullName;
        Directory.CreateSymbolicLink(aliasRootDir, realRootDir);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(alphaDir, "guide.md"),
                "---\nname: alpha\ndescription: symlinked guide\n---\nGuide body.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(alphaRefDir, "guide.md"),
                "Reference guide.\n",
                token);
            File.CreateSymbolicLink(Path.Combine(alphaDir, "SKILL.md"), "guide.md");
            File.CreateSymbolicLink(Path.Combine(alphaRefDir, "link.md"), "../guide.md");
            File.CreateSymbolicLink(Path.Combine(alphaRefDir, "broken-dotdot.md"), "missing/../guide.md");
            File.CreateSymbolicLink(Path.Combine(alphaRefDir, "loop-a.md"), "loop-b.md");
            File.CreateSymbolicLink(Path.Combine(alphaRefDir, "loop-b.md"), "loop-a.md");

            // Absolute symlink spelled through the symlinked declared root alias.
            await File.WriteAllTextAsync(
                Path.Combine(betaDir, "guide.md"),
                "---\nname: beta\ndescription: absolute alias link\n---\nBeta body.\n",
                token);
            File.CreateSymbolicLink(
                Path.Combine(betaDir, "SKILL.md"),
                Path.Combine(aliasRootDir, "beta", "guide.md"));
            File.CreateSymbolicLink(Path.Combine(alphaRefDir, "escape-skill.md"), "../../beta/guide.md");

            // Multi-hop symlink chain (> 8 hops, within OS/platform limit).
            await File.WriteAllTextAsync(
                Path.Combine(chainDir, "target.md"),
                "---\nname: chain\ndescription: multi-hop link\n---\nChain body.\n",
                token);
            var previousTarget = "target.md";
            for (var hop = 1; hop <= 12; hop++)
            {
                var hopName = $"hop-{hop}.md";
                File.CreateSymbolicLink(Path.Combine(chainDir, hopName), previousTarget);
                previousTarget = hopName;
            }
            File.CreateSymbolicLink(Path.Combine(chainDir, "SKILL.md"), previousTarget);

            // Broken missing/../guide.md skill body must be rejected consistently.
            await File.WriteAllTextAsync(
                Path.Combine(brokenDir, "guide.md"),
                "---\nname: broken\ndescription: broken path\n---\nShould never read.\n",
                token);
            File.CreateSymbolicLink(Path.Combine(brokenDir, "SKILL.md"), "missing/../guide.md");

            await using var catalog = SkillCatalog.Create(
                [(SkillSource.Workspace, aliasRootDir)],
                new FakeTimeProvider(),
                NullLogger<SkillCatalog>.Instance);
            var provider = new SkillResourceProvider(catalog);

            var listed = await provider.ListAsync(token);
            Assert.Equal(
                ["skill://alpha", "skill://beta", "skill://chain"],
                listed.Select(static e => e.Uri).OrderBy(static u => u, StringComparer.Ordinal).ToArray());

            var alphaBody = await provider.ReadAsync("skill://alpha", new ResourceReadRequest(long.MaxValue), token);
            using (var reader = new StreamReader(alphaBody.Content))
                Assert.Contains("Guide body.", await reader.ReadToEndAsync(token));

            var betaBody = await provider.ReadAsync("skill://beta", new ResourceReadRequest(long.MaxValue), token);
            using (var reader = new StreamReader(betaBody.Content))
                Assert.Contains("Beta body.", await reader.ReadToEndAsync(token));

            var chainBody = await provider.ReadAsync("skill://chain", new ResourceReadRequest(long.MaxValue), token);
            using (var reader = new StreamReader(chainBody.Content))
                Assert.Contains("Chain body.", await reader.ReadToEndAsync(token));

            var companion = await provider.ReadAsync("skill://alpha/reference/link.md", new ResourceReadRequest(long.MaxValue), token);
            using (var reader = new StreamReader(companion.Content))
                Assert.Contains("Guide body.", await reader.ReadToEndAsync(token));

            var brokenDotDot = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha/reference/broken-dotdot.md", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", brokenDotDot.Code);

            var siblingEscape = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha/reference/escape-skill.md", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", siblingEscape.Code);

            var loopError = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
                await provider.ReadAsync("skill://alpha/reference/loop-a.md", new ResourceReadRequest(long.MaxValue), token));
            Assert.Equal("resource_not_found", loopError.Code);
        }
        finally
        {
            DeleteDirectoryLinkIfPresent(aliasRootDir);
            await TempArea.DeleteAsync(realRootDir, CancellationToken.None);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task RepointingSymlinkedRootAliasDoesNotMixMetadataAndBodyOnRescan()
    {
        var token = TestContext.Current.CancellationToken;
        var firstRoot = Path.Combine(Path.GetTempPath(), $"maieutics-skill-alias-first-{Guid.NewGuid():N}");
        var secondRoot = Path.Combine(Path.GetTempPath(), $"maieutics-skill-alias-second-{Guid.NewGuid():N}");
        var aliasRoot = Path.Combine(Path.GetTempPath(), $"maieutics-skill-alias-link-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(firstRoot, "example"));
        Directory.CreateDirectory(Path.Combine(firstRoot, "only-in-first"));
        Directory.CreateDirectory(Path.Combine(secondRoot, "example"));
        Directory.CreateDirectory(Path.Combine(secondRoot, "injected"));
        CreateDirectoryLink(aliasRoot, firstRoot);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(firstRoot, "example", "SKILL.md"),
                "---\nname: example\ndescription: first\n---\nBody first.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(firstRoot, "only-in-first", "SKILL.md"),
                "---\nname: only-in-first\ndescription: pinned original\n---\nStill present.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(secondRoot, "example", "SKILL.md"),
                "---\nname: example\ndescription: second\n---\nBody second.\n",
                token);
            await File.WriteAllTextAsync(
                Path.Combine(secondRoot, "injected", "SKILL.md"),
                "---\nname: injected\ndescription: injected\n---\nInjected body.\n",
                token);

            var clock = new FakeTimeProvider();
            await using var catalog = SkillCatalog.Create(
                [(SkillSource.Workspace, aliasRoot)],
                clock,
                NullLogger<SkillCatalog>.Instance);
            var provider = new SkillResourceProvider(catalog);

            var before = (await provider.ListAsync(token))
                .OrderBy(static entry => entry.Uri, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(["skill://example", "skill://only-in-first"], before.Select(static e => e.Uri));
            Assert.Equal("first", before[0].Description);

            // Repoint the configured alias to a different directory (missing `only-in-first`
            // and adding `injected`) and trigger a rescan.
            DeleteDirectoryLinkIfPresent(aliasRoot);
            CreateDirectoryLink(aliasRoot, secondRoot);

            var debounceArmed = catalog.WatcherDebounceRegistered;
            var nextSnapshot = catalog.WaitForNextSnapshotAsync();
            catalog.RecordWatchedChange(Path.Combine(aliasRoot, "example", "SKILL.md"));
            catalog.RecordWatchedChange(Path.Combine(aliasRoot, "only-in-first", "SKILL.md"));
            catalog.RecordWatchedChange(Path.Combine(aliasRoot, "injected", "SKILL.md"));
            await debounceArmed.WaitAsync(token);
            clock.Advance(SkillCatalog.RescanDebounce + TimeSpan.FromMilliseconds(50));
            await nextSnapshot.WaitAsync(token);

            var after = (await provider.ListAsync(token))
                .OrderBy(static entry => entry.Uri, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(["skill://example", "skill://only-in-first"], after.Select(static e => e.Uri));
            Assert.Equal("first", after[0].Description);
            Assert.Equal("pinned original", after[1].Description);

            var read = await provider.ReadAsync("skill://example", new ResourceReadRequest(long.MaxValue), token);
            using (var reader = new StreamReader(read.Content))
                Assert.Contains("Body first.", await reader.ReadToEndAsync(token));

            var original = await provider.ReadAsync("skill://only-in-first", new ResourceReadRequest(long.MaxValue), token);
            using (var reader = new StreamReader(original.Content))
                Assert.Contains("Still present.", await reader.ReadToEndAsync(token));
        }
        finally
        {
            DeleteDirectoryLinkIfPresent(aliasRoot);
            await TempArea.DeleteAsync(firstRoot, CancellationToken.None);
            await TempArea.DeleteAsync(secondRoot, CancellationToken.None);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task RejectsUnixFifoCompanionWithoutBlocking()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Named FIFOs are POSIX-only.");

        var token = TestContext.Current.CancellationToken;
        await using var catalog = CreateCatalog();
        var fifoPath = Path.Combine(_root, "alpha", "pipe.md");
        using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "mkfifo",
            ArgumentList = { fifoPath },
            UseShellExecute = false
        }))
        {
            Assert.NotNull(process);
            await process.WaitForExitAsync(token);
            Assert.Equal(0, process.ExitCode);
        }

        var provider = new SkillResourceProvider(catalog);
        var error = await Assert.ThrowsAnyAsync<ResourceException>(async () =>
            await provider.ReadAsync("skill://alpha/pipe.md", new ResourceReadRequest(1024), token));
        Assert.Equal("resource_not_found", error.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task UnknownSkillIsATypedNotFound()
    {
        await using var catalog = CreateCatalog();
        var provider = new SkillResourceProvider(catalog);

        var act = () => provider.ReadAsync(
            "skill://absent",
            new ResourceReadRequest(long.MaxValue),
            TestContext.Current.CancellationToken);

        Assert.Equal("resource_not_found", (await Assert.ThrowsAnyAsync<ResourceException>(async () => { await act.Invoke(); })).Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task DeletedBodyIsATypedNotFound()
    {
        await using var catalog = CreateCatalog();
        File.Delete(Path.Combine(_root, "alpha", "SKILL.md"));
        var provider = new SkillResourceProvider(catalog);

        var act = () => provider.ReadAsync(
            "skill://alpha",
            new ResourceReadRequest(long.MaxValue),
            TestContext.Current.CancellationToken);

        Assert.Equal("resource_not_found", (await Assert.ThrowsAnyAsync<ResourceException>(async () => { await act.Invoke(); })).Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task CatalogListsActiveSkillsOnly()
    {
        Directory.CreateDirectory(Path.Combine(_root, "inert"));
        await File.WriteAllTextAsync(Path.Combine(_root, "inert", "SKILL.md"), "---\nname: inert\n---\nNo description.\n", TestContext.Current.CancellationToken);
        await using var catalog = CreateCatalog();
        var provider = new SkillResourceProvider(catalog);

        var entries = await provider.ListAsync(TestContext.Current.CancellationToken);

        Assert.Equal("skill://alpha", Assert.Single(entries).Uri);
    }

    [Fact(Timeout = 30_000)]
    public async Task BodyRelinkedOutsideTheRootAfterDiscoveryIsATypedNotFound()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The test exercises symlink semantics, which are POSIX-only.");


        var outsideDirectory = Path.Combine(Path.GetTempPath(), $"maieutics-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDirectory);
        try
        {
            await using var catalog = CreateCatalog();
            var provider = new SkillResourceProvider(catalog);
            var bodyPath = Path.Combine(_root, "alpha", "SKILL.md");
            File.Delete(bodyPath);
            await File.WriteAllTextAsync(Path.Combine(outsideDirectory, "SKILL.md"), "Stolen body.\n", TestContext.Current.CancellationToken);
            File.CreateSymbolicLink(bodyPath, Path.Combine(outsideDirectory, "SKILL.md"));

            var act = () => provider.ReadAsync(
                "skill://alpha",
                new ResourceReadRequest(long.MaxValue),
                TestContext.Current.CancellationToken);

            Assert.Equal("resource_not_found", (await Assert.ThrowsAnyAsync<ResourceException>(async () => { await act.Invoke(); })).Code);
        }
        finally
        {
            Directory.Delete(outsideDirectory, recursive: true);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task OversizedBodyServingIsRefused()
    {
        await using var catalog = CreateCatalog();
        var provider = new SkillResourceProvider(catalog);
        await File.WriteAllBytesAsync(Path.Combine(_root, "alpha", "SKILL.md"), new byte[16 * 1024], TestContext.Current.CancellationToken);

        var act = () => provider.ReadAsync(
            "skill://alpha",
            new ResourceReadRequest(1024),
            TestContext.Current.CancellationToken);

        Assert.Equal("resource_too_large", (await Assert.ThrowsAnyAsync<ResourceException>(async () => { await act.Invoke(); })).Code);
    }
}

public sealed class SkillsProfileProviderTests : IAsyncDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"maieutics-skill-prompt-{Guid.NewGuid():N}");

    public async ValueTask DisposeAsync()
    {
        await TempArea.DeleteAsync(_root, CancellationToken.None);
    }

    [Fact(Timeout = 30_000)]
    public async Task RebuiltCatalogAppearsOnlyWhenTheBuiltInReaderIsAvailable()
    {
        Directory.CreateDirectory(_root);
        var clock = new FakeTimeProvider();
        await using var catalog = SkillCatalog.Create(
            [(SkillSource.Workspace, _root)], clock, NullLogger<SkillCatalog>.Instance);
        var readText = CreateReader();
        var composer = new PromptOrchestrator([new SkillsPromptContributor(catalog, readText)]);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        Assert.Empty(await ComposeAsync(composer, [readText], deadline.Token));

        Directory.CreateDirectory(Path.Combine(_root, "alpha"));
        await File.WriteAllTextAsync(Path.Combine(_root, "alpha", "SKILL.md"),
            "---\nname: alpha\ndescription: arrived later\n---\nBody.\n", deadline.Token);
        await SkillCatalogTestWaits.AwaitAsync(catalog, clock, snapshot => !snapshot.Skills.IsEmpty, deadline.Token);

        var composed = Assert.Single(await ComposeAsync(composer, [readText], deadline.Token));
        Assert.Contains("## Skills", composed);
        Assert.Contains("skill://alpha", composed);
        Assert.Empty(await ComposeAsync(composer, [], deadline.Token));
        Assert.Empty(await ComposeAsync(composer, [CreateReader()], deadline.Token));

        static AIFunction CreateReader() => AIFunctionFactory.Create(
            (string uri) => uri, new AIFunctionFactoryOptions { Name = "read_text" });
    }

    private static async Task<ImmutableArray<string>> ComposeAsync(
        PromptOrchestrator orchestrator,
        IReadOnlyList<AIFunction> tools,
        CancellationToken cancellationToken)
    {
        var request = new AgentPromptComposeRequest(
            AgentSessionId.Create(), AgentRunKind.Root, tools, AgentModelCapabilities.None, null, null);
        var result = await orchestrator.ComposeAsync(
            PromptComposeContext.Create(request, null), basePrompt: null,
            maxInstructionCharacters: 65_536, cancellationToken);
        return result.Sections;
    }
}

public sealed class SkillsOptionsTests
{
    [Fact]
    public void RelativeRootsAreRejected()
    {
        var options = new SkillsOptions { WorkspaceRoot = "relative/path" };
        var act = () => options.Validate();
        var assertion31 = Assert.ThrowsAny<InvalidOperationException>(() => act.Invoke());
        Assert.Matches("(?is)^.*absolute.*$", assertion31.Message);

        var userOptions = new SkillsOptions { UserRoot = "relative/path" };
        var actUser = () => userOptions.Validate();
        var assertion32 = Assert.ThrowsAny<InvalidOperationException>(() => actUser.Invoke());
        Assert.Matches("(?is)^.*absolute.*$", assertion32.Message);
    }

    [Fact]
    public void DefaultsValidate()
    {
        new SkillsOptions().Validate();
    }
}
