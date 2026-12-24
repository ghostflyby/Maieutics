using Maieutics.Configuration;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Frontend;

/// <summary>
///     The configured budget one approval request waits for a human before denying itself.
///     The value is read from <c>Maieutics:Agent:ToolApproval:WaitTimeout</c> via the active
///     configuration snapshot, so an accepted reload takes effect immediately without a restart.
///     A missing, non-positive, or unparsable value keeps the default instead of disabling the
///     wait: a zero budget would deny every request before a user could see it.
/// </summary>
internal sealed class ToolApprovalWaitTimeout
{
    private readonly Func<TimeSpan> _read;

    public ToolApprovalWaitTimeout(IMaieuticsRuntimeConfiguration configuration) =>
        _read = () => configuration.ToolApprovalWaitTimeout;

    internal ToolApprovalWaitTimeout(TimeSpan fixedValue) =>
        _read = () => fixedValue;

    /// <summary>The current wait budget.</summary>
    internal TimeSpan Value => _read();

    /// <summary>Reads the configured budget, falling back to the presenter's default when the
    /// value is missing, non-positive, or cannot be converted to a duration. The bind failure
    /// is contained here so an invalid value cannot reject an otherwise valid configuration
    /// reload; the documented contract is a default fallback, not a startup/reload failure.</summary>
    internal static TimeSpan Read(IConfiguration configuration)
    {
        TimeSpan? configured;
        try
        {
            configured = configuration.GetValue<TimeSpan?>("Maieutics:Agent:ToolApproval:WaitTimeout");
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or FormatException or ArgumentException or
                NotSupportedException or OverflowException)
        {
            return FrontendToolApprovalPresenter.DefaultWaitTimeout;
        }

        return configured is { } value && value > TimeSpan.Zero
            ? value
            : FrontendToolApprovalPresenter.DefaultWaitTimeout;
    }
}
