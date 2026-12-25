using HomeDashboard.Contracts;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HomeDashboard.Api.Tests;

public sealed class DashboardOptionsLoaderTests
{
    [Fact]
    public void Load_repairs_legacy_urls_and_skips_invalid_entries()
    {
        var values = new Dictionary<string, string?>
        {
            ["Dashboard:DefaultAgentId"] = "media-pc",
            ["Dashboard:AgentHistoryLimit"] = "invalid",
            ["Dashboard:NetworkProbeTarget"] = " 1.1.1.1 ",
            ["Dashboard:NetworkProbeIntervalSeconds"] = "45",
            ["Dashboard:HostDetailRefreshSeconds"] = "90",
            ["Dashboard:Services:0:Id"] = "plex",
            ["Dashboard:Services:0:Name"] = "Plex",
            ["Dashboard:Services:0:Kind"] = "not-a-kind",
            ["Dashboard:Services:0:Url"] = "[http://localhost:32400/](http://localhost:32400/)",
            ["Dashboard:Services:1:Id"] = "PLEX",
            ["Dashboard:Services:1:Name"] = "Duplicate",
            ["Dashboard:NewsFeeds:0:Name"] = "Legacy feed",
            ["Dashboard:NewsFeeds:0:Url"] = "[https://example.com/feed.xml](https://example.com/feed.xml)",
            ["Dashboard:NewsFeeds:0:Kind"] = "unexpected",
            ["Dashboard:NewsFeeds:1:Name"] = "Broken feed",
            ["Dashboard:NewsFeeds:1:Url"] = "not a URL"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var options = DashboardOptionsLoader.Load(configuration.GetSection("Dashboard"));

        Assert.Equal("media-pc", options.DefaultAgentId);
        Assert.Equal(120, options.AgentHistoryLimit);
        Assert.Equal("1.1.1.1", options.NetworkProbeTarget);
        Assert.Equal(45, options.NetworkProbeIntervalSeconds);
        Assert.Equal(90, options.HostDetailRefreshSeconds);
        var service = Assert.Single(options.Services);
        Assert.Equal(ServiceKind.Generic, service.Kind);
        Assert.Equal("http://localhost:32400/", service.Url!.AbsoluteUri);
        var feed = Assert.Single(options.NewsFeeds);
        Assert.Equal(NewsContentKind.Article, feed.Kind);
        Assert.Equal("https://example.com/feed.xml", feed.Url.AbsoluteUri);
    }

    [Fact]
    public void Load_reads_notification_and_quiet_hours_keys()
    {
        var values = new Dictionary<string, string?>
        {
            ["Dashboard:AlertNotifyIntervalMinutes"] = "15",
            ["Dashboard:DownloadQuietHoursEnabled"] = "true",
            ["Dashboard:DownloadQuietHoursStart"] = "23:30",
            ["Dashboard:DownloadQuietHoursEnd"] = "06:00",
            ["Dashboard:Services:0:Id"] = "plex",
            ["Dashboard:Services:0:Name"] = "Plex"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var options = DashboardOptionsLoader.Load(configuration.GetSection("Dashboard"));

        Assert.Equal(15, options.AlertNotifyIntervalMinutes);
        Assert.True(options.DownloadQuietHoursEnabled);
        Assert.Equal(new TimeOnly(23, 30), options.DownloadQuietHoursStart);
        Assert.Equal(new TimeOnly(6, 0), options.DownloadQuietHoursEnd);
    }
}
