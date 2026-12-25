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
            await ResumeOwnedAsync(cancellationToken);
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

        if (nowWindow)
        {
            // Reconcile every tick: pause anything active that we do not own yet, so failed
            // pauses and torrents added mid-window are picked up on the next pass.
            var snapshot = await operations.GetSnapshotAsync(cancellationToken);
            var targets = snapshot.Downloads
                .Where(item => item.Source.Equals("qBittorrent", StringComparison.OrdinalIgnoreCase) && ActiveStates.Contains(item.Status))
                .Select(item => item.Id)
                .ToArray();
            string[] owned;
            lock (gate) owned = pausedQuietHours.ToArray();
            var paused = 0;
            foreach (var hash in targets.Except(owned, StringComparer.OrdinalIgnoreCase))
            {
                if (!await operations.ControlDownloadAsync(new DownloadControlRequest("qBittorrent", hash, DownloadControlAction.Pause), cancellationToken))
                {
                    continue;
                }
                paused++;
                lock (gate) pausedQuietHours.Add(hash);
            }

            if (entered && (paused > 0 || targets.Length > 0))
            {
                auditStore.AddAuditEvent(new AuditEvent(Guid.NewGuid().ToString("n"), AuditEventType.QuietHoursApplied,
                    $"Quiet hours started: paused {paused} of {targets.Length} active torrents.", null, null,
                    "quiet-hours", DateTimeOffset.UtcNow, null, true));
                logger.LogInformation("Quiet hours started; paused {Paused} of {Total} active torrents.", paused, targets.Length);
            }
        }
        else if (left || inWindow is false && pausedQuietHours.Count > 0)
        {
            await ResumeOwnedAsync(cancellationToken);
        }
    }

    private async Task ResumeOwnedAsync(CancellationToken cancellationToken)
    {
        string[] owned;
        lock (gate)
        {
            if (pausedQuietHours.Count == 0) return;
            owned = pausedQuietHours.ToArray();
        }

        // Torrents that vanished from the queue finished or were removed; stop owning them.
        var snapshot = await operations.GetSnapshotAsync(cancellationToken);
        var present = snapshot.Downloads
            .Where(item => item.Source.Equals("qBittorrent", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var resumed = 0;
        foreach (var hash in owned)
        {
            if (!present.Contains(hash))
            {
                lock (gate) pausedQuietHours.Remove(hash);
                continue;
            }

            if (!await operations.ControlDownloadAsync(new DownloadControlRequest("qBittorrent", hash, DownloadControlAction.Resume), cancellationToken))
            {
                // Keep the hash so the next pass retries the resume.
                continue;
            }

            resumed++;
            lock (gate) pausedQuietHours.Remove(hash);
        }

        if (resumed > 0)
        {
            auditStore.AddAuditEvent(new AuditEvent(Guid.NewGuid().ToString("n"), AuditEventType.QuietHoursApplied,
                $"Quiet hours ended: resumed {resumed} torrents.", null, null, "quiet-hours", DateTimeOffset.UtcNow, null, true));
            logger.LogInformation("Quiet hours ended; resumed {Resumed} torrents.", resumed);
        }
    }

    internal static bool IsInsideWindow(TimeOnly now, TimeOnly start, TimeOnly end)
        => start <= end ? now >= start && now < end : now >= start || now < end;
}
