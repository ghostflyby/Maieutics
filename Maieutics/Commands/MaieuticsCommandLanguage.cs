using Maieutics.Configuration;

namespace Maieutics.Commands;

/// <summary>
///     The protocol-neutral Maieutics command language: cell detection, argument
///     normalization, and completion. Shared by every frontend (the retired Jupyter
///     kernel, web frontend); adapters translate their own cursor and result shapes.
/// </summary>
internal static class MaieuticsCommandLanguage
{
    internal const string LegacyRoot = "%maieutics";
    private const string CanonicalAuthCommand = "%auth";
    private const string CanonicalMcpCommand = "%mcp";
    private const string CanonicalModelCommand = "%model";
    private const string CanonicalPermissionsCommand = "%permissions";
    private const string CanonicalPluginCommand = "%plugin";
    private const string CanonicalPromptsCommand = "%prompts";
    private const string CanonicalSessionCommand = "%session";
    private const string CanonicalCompactCommand = "/compact";
    private const string CanonicalStatusCommand = "%status";
    private const string CanonicalWorkspaceCommand = "%workspace";
    private const string SlashLeader = "/";
    internal const string Auth = "auth";
    internal const string Mcp = "mcp";
    internal const string Model = "model";
    internal const string Permissions = "permissions";
    internal const string Plugin = "plugin";
    internal const string Prompts = "prompts";
    internal const string Session = "session";
    internal const string Status = "status";
    internal const string Workspace = "workspace";
    internal const string Approve = "approve";
    internal const string Allow = "allow";
    internal const string Clear = "clear";
    internal const string Current = "current";
    internal const string Deny = "deny";
    internal const string Open = "open";
    internal const string Close = "close";
    internal const string Compact = "compact";
    internal const string Fork = "fork";
    internal const string List = "list";
    internal const string Review = "review";
    internal const string Revoke = "revoke";
    internal const string Use = "use";
    internal const string Reset = "reset";
    internal const string New = "new";
    internal const string Repair = "repair";
    internal const string Resume = "resume";
    internal const string Rename = "rename";
    internal const string Gc = "gc";
    internal const string Available = "available";
    internal const string RefreshFlag = "--refresh";
    internal const string Login = "login";
    internal const string Logout = "logout";
    internal const string ChatGpt = "chatgpt";
    internal const string DeviceFlag = "--device";

    private static readonly string[] CommandPrefixes =
    [
        CanonicalAuthCommand, CanonicalMcpCommand, CanonicalModelCommand, CanonicalPermissionsCommand, CanonicalPluginCommand,
        CanonicalPromptsCommand, CanonicalSessionCommand, CanonicalStatusCommand, CanonicalWorkspaceCommand, LegacyRoot,
        CanonicalCompactCommand
    ];

    private static readonly string[] RootCompletionMatches =
    [
        CanonicalAuthCommand, CanonicalMcpCommand, CanonicalModelCommand, CanonicalPermissionsCommand, CanonicalPluginCommand,
        CanonicalPromptsCommand, CanonicalSessionCommand, CanonicalStatusCommand, CanonicalWorkspaceCommand, LegacyRoot,
        CanonicalCompactCommand
    ];

    private static readonly string[] SlashCompletionMatches =
        [CanonicalAuthCommand, CanonicalMcpCommand, CanonicalModelCommand, CanonicalPermissionsCommand, CanonicalPluginCommand, CanonicalPromptsCommand, CanonicalSessionCommand, CanonicalStatusCommand, CanonicalWorkspaceCommand, CanonicalCompactCommand];

    private static readonly string[] RootCommandMatches = [Auth, Mcp, Model, Permissions, Plugin, Prompts, Session, Workspace];
    private static readonly string[] AuthCommandMatches = [Status, Login, Logout];
    private static readonly string[] AuthProviderMatches = [ChatGpt];
    private static readonly string[] McpCommandMatches = [List];
    private static readonly string[] ModelCommandMatches = [Current, List, Use, Reset, Available];
    private static readonly string[] PermissionsCommandMatches = [Current, Allow, Deny, Clear];
    private static readonly string[] PluginCommandMatches = [Approve, List, Review, Revoke];
    private static readonly string[] SessionCommandMatches = [Compact, Current, Fork, Gc, List, New, Rename, Repair, Resume];
    private static readonly string[] WorkspaceCommandMatches = [Current, Open, Close];

    internal static bool IsCommandCell(string code)
    {
        ArgumentNullException.ThrowIfNull(code);

        var trimmed = code.AsSpan().TrimStart();
        if (trimmed.IsEmpty) return false;

        var firstTokenEnd = 0;
        while (firstTokenEnd < trimmed.Length && !char.IsWhiteSpace(trimmed[firstTokenEnd])) firstTokenEnd++;

        var firstToken = trimmed[..firstTokenEnd];
        foreach (var prefix in CommandPrefixes)
            if (firstToken.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    internal static string[]? NormalizeCommandArguments(string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (arguments.Length == 0) return null;

        if (arguments[0].Equals(CanonicalCompactCommand, StringComparison.OrdinalIgnoreCase))
            return arguments.Length == 1 ? [LegacyRoot, Session, Compact] : null;

        if (arguments[0].Equals(CanonicalAuthCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Auth, .. arguments[1..]];

        if (arguments[0].Equals(CanonicalModelCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Model, .. arguments[1..]];

        if (arguments[0].Equals(CanonicalMcpCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Mcp, .. arguments[1..]];

        if (arguments[0].Equals(CanonicalPluginCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Plugin, .. arguments[1..]];

        if (arguments[0].Equals(CanonicalPromptsCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Prompts, .. arguments[1..]];

        if (arguments[0].Equals(CanonicalPermissionsCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Permissions, .. arguments[1..]];

        if (arguments[0].Equals(CanonicalStatusCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Status, .. arguments[1..]];

        if (arguments[0].Equals(CanonicalSessionCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Session, .. arguments[1..]];

        if (arguments[0].Equals(CanonicalWorkspaceCommand, StringComparison.OrdinalIgnoreCase))
            return [LegacyRoot, Workspace, .. arguments[1..]];

        if (arguments[0].Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase))
            if (arguments.Length >= 2 &&
                (arguments[1].Equals(Auth, StringComparison.OrdinalIgnoreCase) ||
                 arguments[1].Equals(Mcp, StringComparison.OrdinalIgnoreCase) ||
                 arguments[1].Equals(Model, StringComparison.OrdinalIgnoreCase) ||
                 arguments[1].Equals(Permissions, StringComparison.OrdinalIgnoreCase) ||
                 arguments[1].Equals(Plugin, StringComparison.OrdinalIgnoreCase) ||
                 arguments[1].Equals(Prompts, StringComparison.OrdinalIgnoreCase) ||
                 arguments[1].Equals(Session, StringComparison.OrdinalIgnoreCase) ||
                 arguments[1].Equals(Workspace, StringComparison.OrdinalIgnoreCase)))
                return [.. arguments];

        return null;
    }

    /// <summary>Computes command completions. The cursor is a UTF-16 code-unit offset and the
    /// returned token range uses the same units, so frontends without a code-point cursor
    /// contract need no conversion.</summary>
    internal static MaieuticsCommandCompletion Complete(
        string code,
        int utf16Cursor,
        IReadOnlyList<MaieuticsModelProfileInfo> profiles,
        IReadOnlyList<MaieuticsModelProfileInfo> automaticProfiles,
        IReadOnlyList<string> sourceIds)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentOutOfRangeException.ThrowIfNegative(utf16Cursor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(utf16Cursor, code.Length);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(automaticProfiles);
        ArgumentNullException.ThrowIfNull(sourceIds);

        var cursorIndex = utf16Cursor;
        var tokenStart = cursorIndex;
        while (tokenStart > 0 && !char.IsWhiteSpace(code[tokenStart - 1])) tokenStart--;

        var tokenEnd = cursorIndex;
        while (tokenEnd < code.Length && !char.IsWhiteSpace(code[tokenEnd])) tokenEnd++;

        var prefix = code[tokenStart..cursorIndex];
        var token = code[tokenStart..tokenEnd];
        var precedingTokens = code[..tokenStart]
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var matches = precedingTokens.Length == 0 && token.StartsWith(SlashLeader, StringComparison.Ordinal)
            ? CompleteSlashDiscovery(token)
            : CompletePrefixed(precedingTokens, prefix, token, profiles, automaticProfiles, sourceIds);

        return new MaieuticsCommandCompletion(matches, tokenStart, tokenEnd);
    }

    private static string[] CompleteSlashDiscovery(string token)
    {
        var commandName = token[SlashLeader.Length..];
        return SlashCompletionMatches
            .Where(candidate => candidate.AsSpan(1).StartsWith(commandName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static string[] CompletePrefixed(
        string[] precedingTokens,
        string prefix,
        string token,
        IReadOnlyList<MaieuticsModelProfileInfo> profiles,
        IReadOnlyList<MaieuticsModelProfileInfo> automaticProfiles,
        IReadOnlyList<string> sourceIds)
    {
        var candidates = CompleteCandidates(precedingTokens, profiles, automaticProfiles, sourceIds);
        if (precedingTokens.Length == 0 &&
            prefix.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
            token.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase))
            candidates = RootCommandMatches.Select(command => $"{LegacyRoot} {command}");

        return candidates
            .Where(static candidate => !string.IsNullOrWhiteSpace(candidate))
            .Where(candidate => candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static candidate => candidate, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<string> CompleteCandidates(
        string[] precedingTokens,
        IReadOnlyList<MaieuticsModelProfileInfo> profiles,
        IReadOnlyList<MaieuticsModelProfileInfo> automaticProfiles,
        IReadOnlyList<string> sourceIds)
    {
        return precedingTokens switch
        {
            [] => RootCompletionMatches,
            [var command] when command.Equals(CanonicalAuthCommand, StringComparison.OrdinalIgnoreCase) =>
                AuthCommandMatches,
            [var command, var subcommand]
                when command.Equals(CanonicalAuthCommand, StringComparison.OrdinalIgnoreCase) &&
                     (subcommand.Equals(Login, StringComparison.OrdinalIgnoreCase) ||
                      subcommand.Equals(Logout, StringComparison.OrdinalIgnoreCase)) =>
                AuthProviderMatches,
            [var command, var subcommand, var provider]
                when command.Equals(CanonicalAuthCommand, StringComparison.OrdinalIgnoreCase) &&
                     subcommand.Equals(Login, StringComparison.OrdinalIgnoreCase) &&
                     provider.Equals(ChatGpt, StringComparison.OrdinalIgnoreCase) =>
                [DeviceFlag],
            [var command] when command.Equals(CanonicalMcpCommand, StringComparison.OrdinalIgnoreCase) =>
                McpCommandMatches,
            [var command] when command.Equals(CanonicalModelCommand, StringComparison.OrdinalIgnoreCase) =>
                ModelCommandMatches,
            [var command] when command.Equals(CanonicalPluginCommand, StringComparison.OrdinalIgnoreCase) =>
                PluginCommandMatches,
            [var command] when command.Equals(CanonicalPermissionsCommand, StringComparison.OrdinalIgnoreCase) =>
                PermissionsCommandMatches,
            [var command] when command.Equals(CanonicalSessionCommand, StringComparison.OrdinalIgnoreCase) =>
                SessionCommandMatches,
            [var command] when command.Equals(CanonicalWorkspaceCommand, StringComparison.OrdinalIgnoreCase) =>
                WorkspaceCommandMatches,
            [var command, var subcommand]
                when command.Equals(CanonicalModelCommand, StringComparison.OrdinalIgnoreCase) &&
                     subcommand.Equals(Use, StringComparison.OrdinalIgnoreCase) =>
                ProfileCandidates(profiles, automaticProfiles),
            [var command, var subcommand]
                when command.Equals(CanonicalModelCommand, StringComparison.OrdinalIgnoreCase) &&
                     subcommand.Equals(Available, StringComparison.OrdinalIgnoreCase) =>
                new[] { RefreshFlag }.Concat(sourceIds),
            [var command] when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) =>
                RootCommandMatches,
            [var command, var family]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Auth, StringComparison.OrdinalIgnoreCase) =>
                AuthCommandMatches,
            [var command, var family, var subcommand]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Auth, StringComparison.OrdinalIgnoreCase) &&
                     (subcommand.Equals(Login, StringComparison.OrdinalIgnoreCase) ||
                      subcommand.Equals(Logout, StringComparison.OrdinalIgnoreCase)) =>
                AuthProviderMatches,
            [var command, var family]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Mcp, StringComparison.OrdinalIgnoreCase) =>
                McpCommandMatches,
            [var command, var family]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Model, StringComparison.OrdinalIgnoreCase) =>
                ModelCommandMatches,
            [var command, var family]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Plugin, StringComparison.OrdinalIgnoreCase) =>
                PluginCommandMatches,
            [var command, var family]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Permissions, StringComparison.OrdinalIgnoreCase) =>
                PermissionsCommandMatches,
            [var command, var family]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Session, StringComparison.OrdinalIgnoreCase) =>
                SessionCommandMatches,
            [var command, var family]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Workspace, StringComparison.OrdinalIgnoreCase) =>
                WorkspaceCommandMatches,
            [var command, var family, var subcommand]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Model, StringComparison.OrdinalIgnoreCase) &&
                     subcommand.Equals(Use, StringComparison.OrdinalIgnoreCase) =>
                ProfileCandidates(profiles, automaticProfiles),
            [var command, var family, var subcommand]
                when command.Equals(LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                     family.Equals(Model, StringComparison.OrdinalIgnoreCase) &&
                     subcommand.Equals(Available, StringComparison.OrdinalIgnoreCase) =>
                new[] { RefreshFlag }.Concat(sourceIds),
            _ => []
        };
    }

    private static IEnumerable<string> ProfileCandidates(
        IReadOnlyList<MaieuticsModelProfileInfo> profiles,
        IReadOnlyList<MaieuticsModelProfileInfo> automaticProfiles)
    {
        return profiles
            .Where(static profile => !profile.IsAutomatic)
            .SelectMany(static profile => new[] { profile.Id, profile.Model })
            .Concat(profiles
                .Where(static profile => profile.IsAutomatic)
                .Select(static profile => profile.Id))
            .Concat(automaticProfiles.Select(static profile => profile.Id))
            .Concat(automaticProfiles
                .GroupBy(static profile => profile.Model, StringComparer.OrdinalIgnoreCase)
                .Where(static group => group.Count() == 1)
                .Select(static group => group.Key));
    }
}

/// <summary>Represents one completion answer in UTF-16 code-unit offsets.</summary>
internal sealed record MaieuticsCommandCompletion(string[] Matches, int TokenStart, int TokenEnd);
