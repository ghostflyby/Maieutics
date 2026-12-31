using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Maieutics.Execution;

/// <summary>One affected path's porcelain-v2 status inside a repository.</summary>
internal sealed record WorkspaceGitPath(
    string Path,
    string Status,
    bool Staged,
    bool Unstaged,
    bool Untracked,
    bool Conflicted);

/// <summary>One repository containing affected workspace files: its whole-tree cleanliness,
/// branch position, and the subset of status entries that names the checkpoint's paths.</summary>
internal sealed record WorkspaceGitRepository(
    string Root,
    string Name,
    bool Clean,
    bool Truncated,
    string? Branch,
    int? Ahead,
    int? Behind,
    IReadOnlyList<WorkspaceGitPath> Affected);

/// <summary>A read-only Git status probe over the workspace and its checked-out repositories.</summary>
internal sealed record WorkspaceGitStatus(
    bool Available,
    string? Detail,
    IReadOnlyList<WorkspaceGitRepository> Repositories);

/// <summary>
///     Runs <c>git status --porcelain=v2 --branch</c> against the repositories that contain the
///     named physical paths. The probe is read-only: optional locks and terminal prompts are
///     disabled, output is bounded, and no command writes to the repository or its index.
/// </summary>
internal static class WorkspaceGitProbe
{
    private const int MaximumOutputBytes = 512 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    internal static async Task<WorkspaceGitStatus> InspectAsync(
        WorkspaceSnapshot workspace,
        IReadOnlyList<string> physicalPaths,
        CancellationToken cancellationToken)
    {
        var paths = physicalPaths.Count > 0
            ? physicalPaths
            : [workspace.RootPath, .. workspace.Links?.Records.Select(static record => record.Target) ?? []];
        var repositories = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (FindRepository(path) is not { } root) continue;
            if (!repositories.TryGetValue(root, out var affected))
            {
                affected = [];
                repositories.Add(root, affected);
            }
            if (Relative(root, path) is { } relative) affected.Add(relative);
        }

        var results = new List<WorkspaceGitRepository>(repositories.Count);
        try
        {
            foreach (var (root, affected) in repositories.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                var status = await RunStatusAsync(root, cancellationToken).ConfigureAwait(false);
                if (status is null)
                    return new WorkspaceGitStatus(false, "git_unavailable", []);
                results.Add(Parse(root, status.Output, status.Truncated, affected));
            }
        }
        catch (Win32Exception)
        {
            return new WorkspaceGitStatus(false, "git_unavailable", []);
        }

        return new WorkspaceGitStatus(true, repositories.Count == 0 ? "not_a_git_repository" : null, results);
    }

    private static string? FindRepository(string path)
    {
        var current = Directory.Exists(path)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
            : Path.GetDirectoryName(Path.GetFullPath(path));
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(Path.Combine(current, ".git")) || File.Exists(Path.Combine(current, ".git")))
                return current;
            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal)) return null;
            current = parent;
        }

        return null;
    }

    private static string? Relative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path)).Replace('\\', '/');
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith("../", StringComparison.Ordinal)) return null;
        return relative == "." ? "" : relative;
    }

    private static async Task<GitRun?> RunStatusAsync(string root, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.ArgumentList.Add("--no-optional-locks");
        info.ArgumentList.Add("-C");
        info.ArgumentList.Add(root);
        info.ArgumentList.Add("status");
        info.ArgumentList.Add("--porcelain=v2");
        info.ArgumentList.Add("-z");
        info.ArgumentList.Add("--branch");
        info.ArgumentList.Add("--untracked-files=normal");
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_PAGER"] = "cat";
        info.Environment["LC_ALL"] = "C";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var process = new Process();
        process.StartInfo = info;
        if (!process.Start()) return null;
        var stdout = ReadBoundedAsync(process.StandardOutput, MaximumOutputBytes, timeout.Token);
        var stderr = ReadBoundedAsync(process.StandardError, 8 * 1024, timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            _ = await stderr.ConfigureAwait(false);
            return process.ExitCode == 0 ? new GitRun(output.Text, output.Truncated) : null;
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested) throw;
            return null;
        }
    }

    private static async Task<BoundedText> ReadBoundedAsync(StreamReader reader, int maximumBytes,
        CancellationToken cancellationToken)
    {
        var builder = new System.Text.StringBuilder(Math.Min(maximumBytes, 64 * 1024));
        var buffer = System.Buffers.ArrayPool<char>.Shared.Rent(8192);
        try
        {
            var total = 0;
            var truncated = false;
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, 8192), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > maximumBytes)
                {
                    var room = Math.Max(0, maximumBytes - (total - read));
                    if (room > 0) builder.Append(buffer, 0, Math.Min(room, read));
                    truncated = true;
                    continue;
                }
                builder.Append(buffer, 0, read);
            }

            return new BoundedText(builder.ToString(), truncated);
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    private static WorkspaceGitRepository Parse(string root, string output, bool truncated,
        IReadOnlyList<string> affectedPaths)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var wanted = new HashSet<string>(affectedPaths, comparer);
        var found = new Dictionary<string, WorkspaceGitPath>(comparer);
        string? branch = null;
        int? ahead = null, behind = null;
        var entries = 0;
        var tokens = output.Split('\0');
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.Length == 0) continue;
            if (token.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                var value = token["# branch.head ".Length..];
                branch = value == "(detached)" ? null : value;
                continue;
            }
            if (token.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = token["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0].StartsWith('+') && parts[1].StartsWith('-') &&
                    int.TryParse(parts[0][1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var aheadValue) &&
                    int.TryParse(parts[1][1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var behindValue))
                {
                    ahead = aheadValue;
                    behind = behindValue;
                }
                continue;
            }
            if (token.StartsWith("? ", StringComparison.Ordinal))
            {
                entries++;
                Add(new WorkspaceGitPath(token[2..], "??", false, false, true, false));
                continue;
            }
            if (token.StartsWith("! ", StringComparison.Ordinal)) continue;
            if (token[0] is '1' or '2' or 'u')
            {
                entries++;
                var fields = token.Split(' ', token[0] == '2' ? 10 : token[0] == 'u' ? 11 : 9);
                if (fields.Length < 2 || fields[1].Length < 2) continue;
                var code = fields[1];
                var path = token[0] == '2' ? fields[9] : token[0] == 'u' ? fields[10] : fields[8];
                if (token[0] == '2' && index + 1 < tokens.Length) index++;
                Add(new WorkspaceGitPath(path, code, code[0] != '.', code[1] != '.',
                    code == "??", code[0] == 'U' || code[1] == 'U' ||
                                  code is "AA" or "DD"));
            }
        }

        foreach (var path in wanted)
            if (!found.ContainsKey(path))
                found[path] = new WorkspaceGitPath(path, "", false, false, false, false);
        var affected = found.Values
            .Where(entry => wanted.Contains(entry.Path))
            .OrderBy(static entry => entry.Path, comparer)
            .ToArray();
        return new WorkspaceGitRepository(root, Path.GetFileName(root), entries == 0 && !truncated, truncated,
            branch, ahead, behind, affected);

        void Add(WorkspaceGitPath entry)
        {
            if (wanted.Contains(entry.Path)) found[entry.Path] = entry;
        }
    }

    private sealed record GitRun(string Output, bool Truncated);
    private sealed record BoundedText(string Text, bool Truncated);
}
