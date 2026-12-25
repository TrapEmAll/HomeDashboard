using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeDashboard.Api;

public sealed class UpdateOptions
{
    public string Repository { get; init; } = "TrapEmAll/HomeDashboard";
    public string Branch { get; init; } = "main";
    public int CheckIntervalMinutes { get; init; } = 30;
}

public sealed record BuildInfo(
    string Repository,
    string Branch,
    string Revision,
    DateTimeOffset? BuiltAtUtc);

public sealed record UpdateStatus(
    bool UpdateAvailable,
    string CurrentRevision,
    string? LatestRevision,
    DateTimeOffset? LatestCommitAt,
    DateTimeOffset? CheckedAt,
    string? Error,
    DateTimeOffset? InitiatedAt,
    string? InitiatedError,
    bool LatestIsTag = false);

public interface IUpdateService
{
    UpdateStatus GetStatus();
    Task<UpdateStatus> CheckNowAsync(CancellationToken cancellationToken);
    UpdateStatus Apply();
}

/// <summary>
/// Checks GitHub for a newer source revision and launches the elevated
/// tools\open-elevated-update.ps1 updater, which refreshes the source checkout,
/// republishes the package and reinstalls the Windows services.
/// </summary>
public sealed class UpdateService(
    IHttpClientFactory clients,
    IOptions<UpdateOptions> options,
    ILogger<UpdateService> logger) : BackgroundService, IUpdateService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object gate = new();
    private UpdateStatus status = new(false, "unknown", null, null, null, null, null, null);

    public UpdateStatus GetStatus()
        => status;

    public async Task<UpdateStatus> CheckNowAsync(CancellationToken cancellationToken)
    {
        var current = LoadBuildInfo();
        var config = options.Value;
        UpdateStatus next;
        try
        {
            var client = clients.CreateClient("update-check");
            string? latest;
            DateTimeOffset? publishedAt;
            var isTag = false;
            using var releaseResponse = await client.GetAsync(
                $"https://api.github.com/repos/{config.Repository}/releases/latest", cancellationToken);
            if (releaseResponse.IsSuccessStatusCode)
            {
                var release = await releaseResponse.Content.ReadFromJsonAsync<GitHubRelease>(JsonOptions, cancellationToken)
                    ?? throw new InvalidOperationException("The GitHub response did not contain a release.");
                latest = release.TagName;
                publishedAt = release.PublishedAt;
                isTag = true;
            }
            else if (releaseResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // No published releases yet; fall back to the head of the configured branch.
                using var response = await client.GetAsync(
                    $"https://api.github.com/repos/{config.Repository}/commits/{config.Branch}", cancellationToken);
                response.EnsureSuccessStatusCode();
                var payload = await response.Content.ReadFromJsonAsync<GitHubCommit>(JsonOptions, cancellationToken)
                    ?? throw new InvalidOperationException("The GitHub response did not contain a commit.");
                latest = payload.Sha;
                publishedAt = payload.Commit?.Committer?.Date;
            }
            else
            {
                releaseResponse.EnsureSuccessStatusCode();
                throw new InvalidOperationException($"GitHub returned {(int)releaseResponse.StatusCode}.");
            }

            next = new UpdateStatus(
                latest is not null && !string.Equals(current.Revision, latest, StringComparison.OrdinalIgnoreCase),
                current.Revision, latest, publishedAt, DateTimeOffset.UtcNow, null, status.InitiatedAt, status.InitiatedError, isTag);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "HomeDashboard update check against {Repository}/{Branch} failed.", config.Repository, config.Branch);
            next = status with { CheckedAt = DateTimeOffset.UtcNow, Error = "The update check could not reach GitHub." };
        }

        lock (gate)
        {
            status = next;
        }
        return status;
    }

    public UpdateStatus Apply()
    {
        var config = options.Value;
        var updater = FindUpdaterScript();
        if (updater is null)
        {
            var missing = status with
            {
                InitiatedAt = DateTimeOffset.UtcNow,
                InitiatedError = "The updater script was not found. Run tools\\open-elevated-update.ps1 from the HomeDashboard source checkout instead."
            };
            lock (gate) status = missing;
            return missing;
        }

        try
        {
            var arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{updater}\" -Repository \"{config.Repository}\" -Branch \"{config.Branch}\"";
            if (status.LatestIsTag && status.LatestRevision is not null)
            {
                arguments += $" -Tag \"{status.LatestRevision}\"";
            }
            Process.Start(new ProcessStartInfo("powershell.exe", arguments) { UseShellExecute = true, Verb = "runas" });
            logger.LogInformation("Launched the elevated HomeDashboard updater from {Updater}.", updater);
            var initiated = status with { InitiatedAt = DateTimeOffset.UtcNow, InitiatedError = null };
            lock (gate) status = initiated;
            return initiated;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The elevated HomeDashboard updater did not start.");
            var failed = status with
            {
                InitiatedAt = DateTimeOffset.UtcNow,
                InitiatedError = "The update was cancelled or Windows refused the administrator prompt."
            };
            lock (gate) status = failed;
            return failed;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        status = new UpdateStatus(false, LoadBuildInfo().Revision, null, null, null, null, null, null);
        var interval = TimeSpan.FromMinutes(Math.Max(5, options.Value.CheckIntervalMinutes));
        if (options.Value.CheckIntervalMinutes <= 0) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            await CheckNowAsync(stoppingToken);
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

    private BuildInfo LoadBuildInfo()
    {
        var config = options.Value;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "build-info.json");
            if (!File.Exists(path))
            {
                return new BuildInfo(config.Repository, config.Branch, "dev", null);
            }

            var info = JsonSerializer.Deserialize<BuildInfo>(File.ReadAllText(path), JsonOptions);
            if (info is null || string.IsNullOrWhiteSpace(info.Revision))
            {
                return new BuildInfo(config.Repository, config.Branch, "unknown", null);
            }

            return info with { Repository = string.IsNullOrWhiteSpace(info.Repository) ? config.Repository : info.Repository };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The build information file could not be read.");
            return new BuildInfo(config.Repository, config.Branch, "unknown", null);
        }
    }

    /// <summary>The packaged layout keeps tools\ next to outputs\, three levels above the API directory.</summary>
    private static string? FindUpdaterScript()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "tools", "open-elevated-update.ps1");
            if (!File.Exists(candidate)) continue;
            var root = Path.GetDirectoryName(directory.FullName);
            if (root is not null && File.Exists(Path.Combine(root, "tools", "update-homedashboard.ps1")))
            {
                return candidate;
            }
        }

        return null;
    }

    private sealed record GitHubRelease(
        [property: System.Text.Json.Serialization.JsonPropertyName("tag_name")] string? TagName,
        [property: System.Text.Json.Serialization.JsonPropertyName("published_at")] DateTimeOffset? PublishedAt);

    private sealed record GitHubCommit(string? Sha, GitHubCommitDetails? Commit);

    private sealed record GitHubCommitDetails(GitHubCommitSignature? Committer);

    private sealed record GitHubCommitSignature(DateTimeOffset? Date);
}
