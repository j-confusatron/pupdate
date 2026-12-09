using FluentAssertions;
using Newtonsoft.Json;
using Pannella.Models.Plugins;
using Pannella.Services;

namespace Pannella.Tests.Unit.Services;

public class PluginHostApprovalTests
{
    [Fact]
    public void NoNewHosts_WhenRequestedMatchesApproved()
    {
        PluginService.HostsNeedingApproval(new[] { "api.example.com" }, new[] { "api.example.com" })
            .Should().BeEmpty();
    }

    [Fact]
    public void NoNewHosts_WhenRequestedIsSubsetOfApproved()
    {
        PluginService.HostsNeedingApproval(new[] { "a.com", "b.com" }, new[] { "a.com" }).Should().BeEmpty();
    }

    [Fact]
    public void ReturnsOnlyHostsNotYetApproved()
    {
        PluginService.HostsNeedingApproval(new[] { "a.com" }, new[] { "a.com", "evil.example" })
            .Should().Equal("evil.example");
    }

    [Fact]
    public void WildcardIsTreatedAsNewHost()
    {
        PluginService.HostsNeedingApproval(new[] { "a.com" }, new[] { "*" }).Should().Equal("*");
    }

    [Fact]
    public void FreshInstall_EveryRequestedHostNeedsApproval()
    {
        PluginService.HostsNeedingApproval(new string[0], new[] { "a.com", "b.com" })
            .Should().Equal("a.com", "b.com");
    }

    [Fact]
    public void Comparison_IgnoresCaseWhitespaceAndDuplicates()
    {
        PluginService.HostsNeedingApproval(new[] { "API.Example.com " }, new[] { "api.example.com", " New.com", "new.com" })
            .Should().Equal("New.com");
    }

    [Fact]
    public void HandlesNullInputs()
    {
        PluginService.HostsNeedingApproval(null, null).Should().BeEmpty();
        PluginService.HostsNeedingApproval(null, new[] { "a.com" }).Should().Equal("a.com");
    }

    [Theory]
    [InlineData(new string[0], "none")]
    [InlineData(new[] { "a.com" }, "a.com")]
    [InlineData(new[] { "a.com", "b.com" }, "a.com, b.com")]
    public void FormatHosts_ListsHostsOrNone(string[] hosts, string expected)
    {
        PluginService.FormatHosts(hosts).Should().Be(expected);
    }

    [Fact]
    public void InstallInfo_RoundTripsApprovedHosts()
    {
        var info = new PluginInstallInfo { Repo = "o/r", ReleaseTag = "v1", ApprovedHosts = new List<string> { "a.com" } };

        var back = JsonConvert.DeserializeObject<PluginInstallInfo>(JsonConvert.SerializeObject(info));

        back.ApprovedHosts.Should().Equal("a.com");
    }

    [Fact]
    public void InstallInfo_FromBeforeApprovals_HasNullApprovedHosts()
    {
        const string legacy = """{ "repo": "o/r", "release_tag": "v1", "installed_at": "2026-01-01T00:00:00Z" }""";

        JsonConvert.DeserializeObject<PluginInstallInfo>(legacy).ApprovedHosts.Should().BeNull();
    }
}
