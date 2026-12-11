using Microsoft.Extensions.Configuration;

namespace Maieutics.Frontend;

/// <summary>
///     The configured budget one approval request waits for a human before denying itself.
///     The value is read from <c>Maieutics:Agent:ToolApproval:WaitTimeout</c>; an accepted
///     configuration reload replaces it, so a long review no longer needs a restart to get a
///     longer budget. A missing, non-positive, or unparsable value keeps the default instead of
///     disabling the wait: a zero budget would deny every request before a user could see it.
/// </summary>
internal sealed class ToolApprovalWaitTimeout(TimeSpan initial)
{
    private long _ticks = initial.Ticks;

    /// <summary>The current wait budget.</summary>
    internal TimeSpan Value => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    /// <summary>Replaces the wait budget; a non-positive value keeps the current one.</summary>
    internal void Update(TimeSpan value)
    {
        if (value <= TimeSpan.Zero) return;
        Interlocked.Exchange(ref _ticks, value.Ticks);
    }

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
