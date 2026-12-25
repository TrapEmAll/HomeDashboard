using System.Text;
using Microsoft.Extensions.Options;

namespace HomeDashboard.Api;

/// <summary>Pushes newly observed dashboard alerts to the configured ntfy topic.</summary>
public sealed class PushAlertService(
    DiscordCommandRouter router,
    ICommandCenterService commandCenter,
    IHttpClientFactory clients,
    IOptions<DashboardOptions> options,
    ILogger<PushAlertService> logger) : BackgroundService
{
    private string? lastNotice;
    private DateTimeOffset lastPlexDeliveredAt = DateTimeOffset.UtcNow;
    private DateTimeOffset nextPlexCheckAt = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(5, options.Value.AlertNotifyIntervalMinutes));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PushAsync(stoppingToken);
                await PushPlexEventsAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The ntfy alert push failed.");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Delivers recent Plex inbox events when the ntfy integration is opted in.</summary>
    private async Task PushPlexEventsAsync(CancellationToken cancellationToken)
    {
        var configuration = commandCenter.GetNtfyConfiguration();
        if (configuration is null || !configuration.PlexNotifications) return;
        if (DateTimeOffset.UtcNow < nextPlexCheckAt) return;
        nextPlexCheckAt = DateTimeOffset.UtcNow.AddMinutes(Math.Max(5, options.Value.AlertNotifyIntervalMinutes));

        var events = commandCenter.GetRecentSourceNotifications("Plex", lastPlexDeliveredAt, 10);
        if (events.Count == 0) return;

        var message = string.Join("\n", events.Select(item => $"{item.Title}: {item.Message}".Trim(' ', ':')));
        await PostToNtfyAsync(configuration, message, "HomeDashboard activity", cancellationToken);
        lastPlexDeliveredAt = events[^1].CreatedAt;
    }

    private async Task PostToNtfyAsync(NtfyConfiguration configuration, string message, string title, CancellationToken cancellationToken)
    {
        var client = clients.CreateClient("push-alerts");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(configuration.BaseUrl), configuration.Topic))
        {
            Content = new StringContent(message, Encoding.UTF8, "text/plain")
        };
        request.Headers.TryAddWithoutValidation("X-Title", title);
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task PushAsync(CancellationToken cancellationToken)
    {
        var configuration = commandCenter.GetNtfyConfiguration();
        if (configuration is null) return;
        var notice = await router.GetAlertsNoticeAsync(cancellationToken);
        if (notice is null)
        {
            // An empty alert set clears the baseline so a recurring alert is announced again.
            lastNotice = null;
            return;
        }
        if (notice == lastNotice) return;

        await PostToNtfyAsync(configuration, notice, "HomeDashboard alerts", cancellationToken);
        lastNotice = notice;
        logger.LogInformation("Pushed an alert notice to ntfy topic {Topic}.", configuration.Topic);
    }
}
