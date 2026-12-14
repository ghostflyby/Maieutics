namespace Maieutics.Agent;

/// <summary>The bounded, safe terminal report retained for a child run.</summary>
/// <param name="RunId">The child run identifier.</param>
/// <param name="Status">The child's terminal status.</param>
/// <param name="Report">The child's final answer preview, when present.</param>
/// <param name="ReportTruncated">Whether the preview was shortened.</param>
/// <param name="Usage">The provider-reported token usage.</param>
internal sealed record AgentChildRunReport(
    Guid RunId,
    AgentSubagentStatus Status,
    string? Report,
    bool ReportTruncated,
    AgentTurnUsage? Usage)
{
    internal const int MaximumReportCharacters = 2_000;
    internal const int MaximumReportsPerTurn = 64;
    internal const int MaximumSessionReports = 256;

    internal static AgentChildRunReport FromResult(AgentSubagentResult result)
    {
        var report = result.Report;
        var truncated = false;
        if (report is { Length: > MaximumReportCharacters })
        {
            var end = MaximumReportCharacters;
            if (char.IsHighSurrogate(report[end - 1])) end--;
            report = report[..end];
            truncated = true;
        }

        return new AgentChildRunReport(result.RunId.Value, result.Status, report, truncated,
            AgentTurnUsage.FromDetails(result.Usage));
    }
}

internal interface IDetachedReportStore
{
    void SaveDetachedReport(AgentSessionId sessionId, AgentChildRunReport report);
}
