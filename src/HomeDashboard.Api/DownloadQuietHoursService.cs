using HomeDashboard.Contracts;
using Microsoft.Extensions.Options;

namespace HomeDashboard.Api;

/// <summary>
/// Pauses actively downloading qBittorrent torrents during the configured quiet window
/// and resumes exactly the ones it paused when the window ends.
/// </summary>
public sealed class DownloadQuietHoursService(
    IOperationsService operations,
    IAgentCommandStore auditStore,
    IOptions<DashboardOptions> options,
    ILogger<DownloadQuietHoursService> logger) : BackgroundService
{
    private static readonly IReadOnlySet<string> ActiveStates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "downloading", "stalledDL", "forcedDL", "metaDL", "queuedDL", "checkingDL"
    };

    private readonly object gate = new();
    private readonly HashSet<string> pausedQuietHours = new(StringComparer.OrdinalIgnoreCase);
    private bool inWindow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ApplyAsync(stoppingToken);
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The download quiet-hours pass failed.");
                try
                {
                    await timer.WaitForNextTickAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    internal Task ApplyForTest(CancellationToken cancellationToken = default, TimeOnly? now = null) => ApplyAsync(cancellationToken, now);

    private async Task ApplyAsync(CancellationToken cancellationToken, TimeOnly? currentTime = null)
    {
        var quiet = options.Value;
        if (!quiet.DownloadQuietHoursEnabled || quiet.DownloadQuietHoursStart is null || quiet.DownloadQuietHoursEnd is null)
        {
            await ResumeAllAsync("Quiet hours were disabled.", cancellationToken);
            return;
        }

        var nowWindow = IsInsideWindow(currentTime ?? TimeOnly.FromDateTime(DateTime.Now), quiet.DownloadQuietHoursStart.Value, quiet.DownloadQuietHoursEnd.Value);
        bool entered;
        bool left;
        lock (gate)
        {
            entered = nowWindow && !inWindow;
            left = !nowWindow && inWindow;
            inWindow = nowWindow;
        }

        if (entered)
        {
            var snapshot = await operations.GetSnapshotAsync(cancellationToken);
            var targets = snapshot.Downloads
                .Where(item => item.Source.Equals("qBittorrent", StringComparison.OrdinalIgnoreCase) && ActiveStates.Contains(item.Status))
                .Select(item => item.Id)
                .ToArray();
            lock (gate) pausedQuietHours.Clear();
            var paused = 0;
            foreach (var hash in targets)
            {
                if (!await operations.ControlDownloadAsync(new DownloadControlRequest("qBittorrent", hash, DownloadControlAction.Pause), cancellationToken))
                {
                    continue;
                }
                paused++;
                lock (gate) pausedQuietHours.Add(hash);
            }

            if (paused > 0 || targets.Length > 0)
            {
                auditStore.AddAuditEvent(new AuditEvent(Guid.NewGuid().ToString("n"), AuditEventType.QuietHoursApplied,
                    $"Quiet hours started: paused {paused} of {targets.Length} active torrents.", null, null,
                    "quiet-hours", DateTimeOffset.UtcNow, null, true));
                logger.LogInformation("Quiet hours started; paused {Paused} of {Total} active torrents.", paused, targets.Length);
            }
        }
        else if (left)
        {
            await ResumeAllAsync("Quiet hours ended: resumed {0} torrents.", cancellationToken);
        }
    }

    private async Task ResumeAllAsync(string message, CancellationToken cancellationToken)
    {
        string[] hashes;
        lock (gate)
        {
            if (pausedQuietHours.Count == 0) return;
            hashes = pausedQuietHours.ToArray();
            pausedQuietHours.Clear();
        }

        var resumed = 0;
        foreach (var hash in hashes)
        {
            if (await operations.ControlDownloadAsync(new DownloadControlRequest("qBittorrent", hash, DownloadControlAction.Resume), cancellationToken))
            {
                resumed++;
            }
        }

        if (resumed > 0)
        {
            auditStore.AddAuditEvent(new AuditEvent(Guid.NewGuid().ToString("n"), AuditEventType.QuietHoursApplied,
                string.Format(message, resumed), null, null, "quiet-hours", DateTimeOffset.UtcNow, null, true));
            logger.LogInformation(message, resumed);
        }
    }

    internal static bool IsInsideWindow(TimeOnly now, TimeOnly start, TimeOnly end)
        => start <= end ? now >= start && now < end : now >= start || now < end;
}
