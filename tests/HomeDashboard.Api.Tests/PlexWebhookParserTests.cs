using System.Text.Json;
using HomeDashboard.Api;
using HomeDashboard.Contracts;
using Xunit;

namespace HomeDashboard.Api.Tests;

public sealed class PlexWebhookParserTests
{
    private const string PlaybackStarted = """
        {
          "event": "playback.started",
          "Account": { "title": "alice" },
          "Device": { "title": "Living room TV" },
          "Server": { "title": "server-pc" },
          "Metadata": { "title": "Breaking Bad S01E01", "librarySectionTitle": "TV Shows" }
        }
        """;

    [Fact]
    public void Parse_maps_playback_events_to_watch_notifications()
    {
        var webhook = PlexWebhookParser.Parse(PlaybackStarted);

        Assert.NotNull(webhook);
        Assert.Equal("Plex", webhook.Source);
        Assert.Equal("playback.started", webhook.Event);
        Assert.Equal("alice started Breaking Bad S01E01", webhook.Title);
        Assert.Equal("server-pc · TV Shows · Living room TV", webhook.Message);
        Assert.Equal(NotificationSeverity.Info, webhook.Severity);
    }

    [Fact]
    public void Parse_falls_back_to_event_name_for_other_events()
    {
        const string payload = """{"event": "media.scrobble", "Server": {"title": "server-pc"}}""";

        var webhook = PlexWebhookParser.Parse(payload);

        Assert.NotNull(webhook);
        Assert.Equal("media.scrobble", webhook.Title);
        Assert.Equal("server-pc", webhook.Message);
    }

    [Fact]
    public void Parse_returns_null_without_event_name()
    {
        Assert.Null(PlexWebhookParser.Parse("""{"Server": {"title": "server-pc"}}"""));
        Assert.ThrowsAny<JsonException>(() => PlexWebhookParser.Parse("not json at all {"));
    }
}
