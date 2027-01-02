namespace Maieutics.Permissions;

internal static class PermissionEnvironment
{
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "TMPDIR", "TMP", "TEMP", "TERM",
        "SHELL", "IFS", "BASH_ENV", "ENV", "ZDOTDIR", "NODE_OPTIONS", "NODE_TLS_REJECT_UNAUTHORIZED",
        "PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP", "RUBYOPT", "PERL5OPT",
        "JAVA_TOOL_OPTIONS", "_JAVA_OPTIONS", "JDK_JAVA_OPTIONS",
        "DOTNET_STARTUP_HOOKS", "RUSTC_WRAPPER", "RUSTC_WORKSPACE_WRAPPER",
        "DENO_TLS_CA_STORE", "DENO_CERT",
        "GIT_SSH", "GIT_SSH_COMMAND", "GIT_EXEC_PATH", "GIT_TEMPLATE_DIR", "GIT_ASKPASS",
        "GIT_CONFIG", "GIT_EXTERNAL_DIFF", "GIT_PROXY_COMMAND", "GIT_SSL_CAINFO", "GIT_SSL_NO_VERIFY",
        "SSH_ASKPASS", "SSH_AUTH_SOCK", "XDG_CONFIG_HOME", "XDG_STATE_HOME",
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "CURL_CA_BUNDLE", "NODE_EXTRA_CA_CERTS"
    };

    internal static bool IsAllowedName(string name) =>
        name.Length is > 0 and <= 128 && (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_') && !Protected.Contains(name) &&
        !name.StartsWith("LD_", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("GIT_CONFIG_", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("DENO_PERMISSION_", StringComparison.OrdinalIgnoreCase);
}
