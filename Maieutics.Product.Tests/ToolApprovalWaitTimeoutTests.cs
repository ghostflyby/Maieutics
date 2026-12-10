using Maieutics.Frontend;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Product.Tests;

/// <summary>The configured approval wait budget falls back to the presenter default for a
/// missing, non-positive, or unconvertible value instead of failing the configuration bind.</summary>
public sealed class ToolApprovalWaitTimeoutTests
{
    [Fact]
    public void AnUnparsableValueKeepsTheDefault()
    {
        var configuration = Build("not-a-duration");

        Assert.Equal(
            FrontendToolApprovalPresenter.DefaultWaitTimeout,
            ToolApprovalWaitTimeout.Read(configuration));
    }

    [Fact]
    public void AMissingOrNonPositiveValueKeepsTheDefault()
    {
        Assert.Equal(
            FrontendToolApprovalPresenter.DefaultWaitTimeout,
            ToolApprovalWaitTimeout.Read(Build(null)));
        Assert.Equal(
            FrontendToolApprovalPresenter.DefaultWaitTimeout,
            ToolApprovalWaitTimeout.Read(Build("00:00:00")));
    }

    [Fact]
    public void APositiveValueIsReadVerbatim()
    {
        Assert.Equal(TimeSpan.FromSeconds(7), ToolApprovalWaitTimeout.Read(Build("00:00:07")));
    }

    private static IConfiguration Build(string? value)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maieutics:Agent:ToolApproval:WaitTimeout"] = value
            })
            .Build();
    }
}
