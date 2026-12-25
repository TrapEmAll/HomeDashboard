using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Xml.Linq;
using System.Xml;
using HomeDashboard.Contracts;
using Microsoft.Extensions.Options;
using Microsoft.Win32;

namespace HomeDashboard.Api;

public interface IDashboardService
{
    Task<DashboardSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
}

public interface IServiceStatusProvider
{
    Task<IReadOnlyList<ServiceCard>> GetServicesAsync(CancellationToken cancellationToken);
}

public interface ISystemStatsProvider
{
    SystemStats GetStats();
}

public interface INewsProvider
{
    Task<IReadOnlyList<NewsItem>> GetNewsAsync(CancellationToken cancellationToken);
}

public interface IRestartCoordinator
{
    RestartResult QueueRestart(string serviceId, RestartRequest request);
}

public interface IAgentSnapshotStore
{
    AgentSnapshot? GetLatest(string agentId);
    IReadOnlyList<AgentSummary> GetAll();
    IReadOnlyList<AgentHistoryPoint> GetHistory(string agentId);
    void Save(AgentSnapshot snapshot);
}

public interface IAgentCommandStore
{
    AgentCommand Enqueue(string agentId, string serviceId, RestartRequest request);
    AgentCommand EnqueueMachine(string agentId, AgentCommandKind kind, RestartRequest request)
        => throw new NotSupportedException("Machine commands are not supported by this command store.");
    AgentCommand? DequeueNext(string agentId);
    void Complete(string agentId, string commandId, AgentCommandCompletion completion);
    IReadOnlyList<AgentCommand> GetRecentCommands(int count);
    IReadOnlyList<AuditEvent> GetRecentAuditEvents(int count);
    void AddAuditEvent(AuditEvent auditEvent);
}

public interface ISetupService
{
    SetupStatus GetStatus();
    DashboardSettings GetSettings();
    Task<SetupStatus> SaveAsync(SetupRequest request, CancellationToken cancellationToken);
    Task<DashboardSettings> UpdateSettingsAsync(UpdateDashboardSettingsRequest request, CancellationToken cancellationToken);
}

public sealed class DashboardService(
    IServiceStatusProvider serviceStatusProvider,
    ISystemStatsProvider systemStatsProvider,
    INewsProvider newsProvider,
    IAgentSnapshotStore agentSnapshotStore,
    IAgentCommandStore commandStore,
    IOptions<DashboardOptions> options,
    ILogger<DashboardService> logger) : IDashboardService
{
    private readonly SemaphoreSlim snapshotLock = new(1, 1);
    private DashboardSnapshot? cachedSnapshot;
    private DateTimeOffset snapshotExpiresAt = DateTimeOffset.MinValue;

    public async Task<DashboardSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        if (cachedSnapshot is not null && DateTimeOffset.UtcNow < snapshotExpiresAt)
        {
            return cachedSnapshot;
        }

        await snapshotLock.WaitAsync(cancellationToken);
        try
        {
            if (cachedSnapshot is not null && DateTimeOffset.UtcNow < snapshotExpiresAt)
            {
                return cachedSnapshot;
            }

            cachedSnapshot = await BuildSnapshotAsync(cancellationToken);
            snapshotExpiresAt = DateTimeOffset.UtcNow.AddSeconds(5);
            return cachedSnapshot;
        }
        finally
        {
            snapshotLock.Release();
        }
    }

    private async Task<DashboardSnapshot> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        var servicesTask = GetServicesSafelyAsync(cancellationToken);
        var newsTask = GetNewsSafelyAsync(cancellationToken);
        var latestAgent = agentSnapshotStore.GetLatest(options.Value.DefaultAgentId);
        var activeAgent = latestAgent?.CapturedAt >= DateTimeOffset.UtcNow.AddMinutes(-2) ? latestAgent : null;
        var configuredServices = await servicesTask;
        var services = MergeServices(configuredServices, activeAgent?.Services);
        var apiSystem = GetSystemStatsSafely();
        var system = activeAgent?.System ?? apiSystem;
        var agents = agentSnapshotStore.GetAll();
        var news = await GetNewsWithinDisplayBudgetAsync(newsTask, cancellationToken);

        return new DashboardSnapshot(
            DateTimeOffset.UtcNow,
            services,
            system,
            news,
            agents,
            BuildNotifications(system, services, agents),
            commandStore.GetRecentAuditEvents(8),
            apiSystem);
    }

    private async Task<IReadOnlyList<ServiceCard>> GetServicesSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await serviceStatusProvider.GetServicesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Service status collection failed; returning the dashboard without service results");
            return [];
        }
    }

    private async Task<IReadOnlyList<NewsItem>> GetNewsSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await newsProvider.GetNewsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "News collection failed; returning the dashboard without news");
            return [];
        }
    }

    private SystemStats GetSystemStatsSafely()
    {
        try
        {
            return systemStatsProvider.GetStats();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "System statistics collection failed; returning an empty local snapshot");
            return new SystemStats(Environment.MachineName, 0, 0, [], DateTimeOffset.UtcNow);
        }
    }

    private static async Task<IReadOnlyList<NewsItem>> GetNewsWithinDisplayBudgetAsync(
        Task<IReadOnlyList<NewsItem>> newsTask,
        CancellationToken cancellationToken)
    {
        try
        {
            return await newsTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
        catch (TimeoutException)
        {
            _ = newsTask.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return [];
        }
    }

    private static IReadOnlyList<ServiceCard> MergeServices(
        IReadOnlyList<ServiceCard> configuredServices,
        IReadOnlyList<ServiceCard>? agentServices)
    {
        if (agentServices is null || agentServices.Count == 0)
        {
            return configuredServices;
        }

        var merged = configuredServices.ToDictionary(service => service.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var agentService in agentServices)
        {
            merged[agentService.Id] = agentService;
        }

        return merged.Values.OrderBy(service => service.Name).ToArray();
    }

    internal static IReadOnlyList<DashboardNotification> BuildNotifications(
        SystemStats system,
        IReadOnlyList<ServiceCard> services,
        IReadOnlyList<AgentSummary> agents)
    {
        var notifications = new List<DashboardNotification>();
        var now = DateTimeOffset.UtcNow;

        foreach (var service in services.Where(service => service.Status is ServiceStatus.Offline or ServiceStatus.Degraded))
        {
            notifications.Add(new DashboardNotification(
                $"service-{service.Id}",
                service.Status == ServiceStatus.Offline ? NotificationSeverity.Critical : NotificationSeverity.Warning,
                $"{service.Name} is {service.Status}",
                service.StatusMessage ?? "Service needs attention.",
                now));
        }

        foreach (var service in services)
        {
            var expiryMetric = service.Metrics.FirstOrDefault(metric => metric.Label.Equals("TLS", StringComparison.OrdinalIgnoreCase));
            if (expiryMetric is null || !DateTimeOffset.TryParseExact(expiryMetric.Value, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expiry))
            {
                continue;
            }

            var remaining = expiry - now;
            if (remaining <= TimeSpan.FromDays(14))
            {
                notifications.Add(new DashboardNotification(
                    $"cert-{service.Id}",
                    remaining <= TimeSpan.Zero ? NotificationSeverity.Critical : NotificationSeverity.Warning,
                    $"{service.Name} TLS certificate {(remaining <= TimeSpan.Zero ? "expired" : "expires soon")}",
                    remaining <= TimeSpan.Zero
                        ? $"The certificate expired {-remaining.TotalDays:0} days ago."
                        : $"The certificate expires in {remaining.TotalDays:0} days.",
                    now));
            }
        }

        foreach (var disk in system.Disks)
        {
            var usedPercent = disk.TotalBytes > 0 ? (double)(disk.TotalBytes - disk.FreeBytes) / disk.TotalBytes * 100 : 0;
            if (usedPercent >= 90)
            {
                notifications.Add(new DashboardNotification(
                    $"disk-{disk.Name}",
                    NotificationSeverity.Critical,
                    $"Disk {disk.Name} is almost full",
                    $"{usedPercent:0}% used.",
                    now));
            }
        }

        foreach (var agent in agents.Where(agent => agent.Status != ServiceStatus.Online))
        {
            notifications.Add(new DashboardNotification(
                $"agent-{agent.AgentId}",
                NotificationSeverity.Warning,
                $"Agent {agent.AgentId} is stale",
                $"Last seen {agent.LastSeenAt.LocalDateTime}.",
                now));
        }

        return notifications.Take(12).ToArray();
    }
}

public sealed class FileDashboardStateStore : IAgentSnapshotStore, IAgentCommandStore
{
    private readonly object gate = new();
    private readonly JsonSerializerOptions serializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private readonly string statePath;
    private readonly int historyLimit;
    private DashboardState state;

    public FileDashboardStateStore(IOptions<DashboardOptions> options)
    {
        statePath = Path.GetFullPath(options.Value.DataPath, AppContext.BaseDirectory);
        historyLimit = Math.Max(options.Value.AgentHistoryLimit, 10);
        state = Load();
    }

    public AgentSnapshot? GetLatest(string agentId)
    {
        lock (gate)
        {
            return state.Snapshots.GetValueOrDefault(agentId);
        }
    }

    public IReadOnlyList<AgentSummary> GetAll()
    {
        lock (gate)
        {
            return state.Snapshots.Values
                .OrderBy(snapshot => snapshot.AgentId)
                .Select(snapshot => new AgentSummary(
                    snapshot.AgentId,
                    snapshot.System.Hostname,
                    snapshot.CapturedAt,
                    snapshot.CapturedAt < DateTimeOffset.UtcNow.AddMinutes(-2) ? ServiceStatus.Degraded : ServiceStatus.Online,
                    snapshot.Services.Count))
                .ToArray();
        }
    }

    public IReadOnlyList<AgentHistoryPoint> GetHistory(string agentId)
    {
        lock (gate)
        {
            return state.History.TryGetValue(agentId, out var history) ? history.ToArray() : [];
        }
    }

    public void Save(AgentSnapshot snapshot)
    {
        lock (gate)
        {
            state.Snapshots[snapshot.AgentId] = snapshot;
            if (!state.History.TryGetValue(snapshot.AgentId, out var history))
            {
                history = [];
                state.History[snapshot.AgentId] = history;
            }

            history.Add(new AgentHistoryPoint(
                snapshot.AgentId,
                snapshot.CapturedAt,
                snapshot.System.CpuPercent,
                snapshot.System.MemoryUsedPercent,
                snapshot.Services.Count(service => service.Status == ServiceStatus.Online),
                snapshot.Services.Count(service => service.Status == ServiceStatus.Degraded),
                snapshot.Services.Count(service => service.Status == ServiceStatus.Offline)));

            if (history.Count > historyLimit)
            {
                history.RemoveRange(0, history.Count - historyLimit);
            }

            AddAuditEventLocked(new AuditEvent(
                Guid.NewGuid().ToString("n"),
                AuditEventType.AgentSnapshotReceived,
                $"Agent {snapshot.AgentId} reported {snapshot.Services.Count} service(s).",
                null,
                snapshot.AgentId,
                "agent",
                DateTimeOffset.UtcNow));
            SaveLocked();
        }
    }

    public AgentCommand Enqueue(string agentId, string serviceId, RestartRequest request)
    {
        var command = new AgentCommand(
            Guid.NewGuid().ToString("n"),
            agentId,
            AgentCommandKind.RestartService,
            serviceId,
            request.RequestedBy,
            request.Reason,
            DateTimeOffset.UtcNow,
            AgentCommandState.Queued);

        lock (gate)
        {
            state.Commands.Add(command);
            TrimCommands(state.Commands);
            AddAuditEventLocked(new AuditEvent(
                Guid.NewGuid().ToString("n"),
                AuditEventType.RestartQueued,
                $"Restart queued for {serviceId} on agent {agentId}.",
                serviceId,
                agentId,
                request.RequestedBy,
                command.RequestedAt,
                command.Id));
            SaveLocked();
        }

        return command;
    }

    public AgentCommand EnqueueMachine(string agentId, AgentCommandKind kind, RestartRequest request)
    {
        if (kind == AgentCommandKind.RestartService)
        {
            throw new InvalidOperationException("Use the service restart queue for service commands.");
        }

        var command = new AgentCommand(Guid.NewGuid().ToString("n"), agentId, kind, "machine", request.RequestedBy,
            request.Reason, DateTimeOffset.UtcNow, AgentCommandState.Queued);
        lock (gate)
        {
            state.Commands.Add(command);
            TrimCommands(state.Commands);
            AddAuditEventLocked(new AuditEvent(Guid.NewGuid().ToString("n"), AuditEventType.RestartQueued,
                $"{kind} queued for agent {agentId}.", null, agentId, request.RequestedBy, command.RequestedAt, command.Id));
            SaveLocked();
        }
        return command;
    }

    public AgentCommand? DequeueNext(string agentId)
    {
        lock (gate)
        {
            var command = state.Commands
                .Where(candidate => candidate.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase)
                    && candidate.State == AgentCommandState.Queued)
                .OrderBy(candidate => candidate.RequestedAt)
                .FirstOrDefault();

            if (command is null)
            {
                return null;
            }

            var running = command with { State = AgentCommandState.Running, Message = "Agent is running the command." };
            ReplaceCommand(command.Id, running);
            SaveLocked();
            return running;
        }
    }

    public void Complete(string agentId, string commandId, AgentCommandCompletion completion)
    {
        lock (gate)
        {
            var command = state.Commands.FirstOrDefault(candidate =>
                candidate.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase)
                && candidate.Id.Equals(commandId, StringComparison.OrdinalIgnoreCase));
            if (command is null)
            {
                return;
            }

            ReplaceCommand(command.Id, command with
            {
                State = completion.Succeeded ? AgentCommandState.Succeeded : AgentCommandState.Failed,
                Message = completion.Message,
                CompletedAt = DateTimeOffset.UtcNow
            });
            AddAuditEventLocked(new AuditEvent(
                Guid.NewGuid().ToString("n"),
                AuditEventType.RestartCompleted,
                completion.Message,
                command.ServiceId,
                agentId,
                "agent",
                DateTimeOffset.UtcNow,
                command.Id,
                completion.Succeeded));
            SaveLocked();
        }
    }

    public IReadOnlyList<AgentCommand> GetRecentCommands(int count)
    {
        lock (gate)
        {
            return state.Commands
                .OrderByDescending(command => command.RequestedAt)
                .Take(count)
                .ToArray();
        }
    }

    public IReadOnlyList<AuditEvent> GetRecentAuditEvents(int count)
    {
        lock (gate)
        {
            return state.AuditEvents
                .OrderByDescending(auditEvent => auditEvent.OccurredAt)
                .Take(count)
                .ToArray();
        }
    }

    public void AddAuditEvent(AuditEvent auditEvent)
    {
        lock (gate)
        {
            AddAuditEventLocked(auditEvent);
            SaveLocked();
        }
    }

    private DashboardState Load()
    {
        if (!File.Exists(statePath))
        {
            return new DashboardState();
        }

        try
        {
            var json = File.ReadAllText(statePath);
            var loaded = JsonSerializer.Deserialize<DashboardState>(json, serializerOptions) ?? new DashboardState();
            foreach (var history in loaded.History.Values)
            {
                if (history.Count > historyLimit)
                {
                    history.RemoveRange(0, history.Count - historyLimit);
                }
            }
            if (loaded.AuditEvents.Count > 300)
            {
                loaded.AuditEvents.RemoveRange(0, loaded.AuditEvents.Count - 300);
            }
            TrimCommands(loaded.Commands);
            return loaded;
        }
        catch (JsonException)
        {
            return new DashboardState();
        }
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        var json = JsonSerializer.Serialize(state, serializerOptions);
        File.WriteAllText(statePath, json);
    }

    private void ReplaceCommand(string commandId, AgentCommand replacement)
    {
        var index = state.Commands.FindIndex(command => command.Id.Equals(commandId, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            state.Commands[index] = replacement;
        }
    }

    private void AddAuditEventLocked(AuditEvent auditEvent)
    {
        state.AuditEvents.Add(auditEvent);
        if (state.AuditEvents.Count > 300)
        {
            state.AuditEvents.RemoveRange(0, state.AuditEvents.Count - 300);
        }
    }

    private static void TrimCommands(List<AgentCommand> commands)
    {
        const int maximum = 300;
        if (commands.Count <= maximum)
        {
            return;
        }

        var removeCount = commands.Count - maximum;
        var removable = commands
            .Where(command => command.State is AgentCommandState.Succeeded or AgentCommandState.Failed)
            .OrderBy(command => command.RequestedAt)
            .Take(removeCount)
            .Select(command => command.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        commands.RemoveAll(command => removable.Contains(command.Id));
    }

    private sealed class DashboardState
    {
        public Dictionary<string, AgentSnapshot> Snapshots { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<AgentHistoryPoint>> History { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public List<AgentCommand> Commands { get; init; } = [];
        public List<AuditEvent> AuditEvents { get; init; } = [];
    }
}

public sealed class ConfiguredServiceStatusProvider(
    IOptions<DashboardOptions> options,
    IHttpClientFactory httpClientFactory) : IServiceStatusProvider
{
    public async Task<IReadOnlyList<ServiceCard>> GetServicesAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient("health-checks");
        var checks = options.Value.Services.Select(service => CheckServiceAsync(client, service, cancellationToken));
        return await Task.WhenAll(checks);
    }

    private static async Task<ServiceCard> CheckServiceAsync(
        HttpClient client,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {
        service = NormalizeServiceUris(service);
        var card = await CheckServiceCoreAsync(client, service, cancellationToken);
        return await WithCertificateStatusAsync(card, service, cancellationToken);
    }

    private static async Task<ServiceCard> CheckServiceCoreAsync(
        HttpClient client,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {

        if (service.Url is not null)
        {
            var integrationCard = await TryCheckIntegrationAsync(client, service, cancellationToken);
            if (integrationCard is not null)
            {
                return integrationCard;
            }
        }

        if (service.HealthUrl is null)
        {
            return ToCard(service, ServiceStatus.Unknown, "No health check configured.", []);
        }

        try
        {
            using var response = await client.GetAsync(BuildRequestUri(service.HealthUrl), cancellationToken);
            var status = response.IsSuccessStatusCode ? ServiceStatus.Online : ToStatus(response.StatusCode);
            return ToCard(service, status, $"Health check returned {(int)response.StatusCode}.", []);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ToCard(service, ServiceStatus.Degraded, "Health check timed out.", []);
        }
        catch (HttpRequestException ex)
        {
            return ToCard(service, ServiceStatus.Offline, ex.Message, []);
        }
    }

    internal static async Task<ServiceCard> WithCertificateStatusAsync(
        ServiceCard card,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {
        var uri = service.HealthUrl ?? service.Url;
        if (uri is null || uri.Scheme != "https") return card;

        try
        {
            var expiry = await GetCertificateExpiryAsync(uri, cancellationToken);
            if (expiry is null) return card;
            var metrics = card.Metrics
                .Where(metric => !metric.Label.Equals("TLS", StringComparison.OrdinalIgnoreCase))
                .ToList();
            metrics.Add(new ServiceMetric("TLS", expiry.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            return card with { Metrics = metrics };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The probe's own timeout must not abort the whole service snapshot.
            return card;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Certificate probing must never fail the health check itself.
            return card;
        }
    }

    internal static async Task<DateTimeOffset?> GetCertificateExpiryAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var tcp = new TcpClient();
        var connect = tcp.ConnectAsync(uri.Host, uri.Port > 0 ? uri.Port : 443, cancellationToken).AsTask();
        var completed = await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken));
        if (completed != connect) return null;
        await connect;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        await using var stream = new SslStream(tcp.GetStream());
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = uri.Host,
            RemoteCertificateValidationCallback = (_, _, _, _) => true
        }, timeout.Token);
        var certificate = new X509Certificate2(stream.RemoteCertificate!);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(certificate.NotAfter, TimeZoneInfo.Local));
    }

    private static async Task<ServiceCard?> TryCheckIntegrationAsync(
        HttpClient client,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {
        return service.Kind switch
        {
            ServiceKind.Plex => await CheckPlexAsync(client, service, cancellationToken),
            ServiceKind.Sonarr or ServiceKind.Radarr or ServiceKind.Lidarr or ServiceKind.Readarr or ServiceKind.Prowlarr
                => await CheckArrAsync(client, service, cancellationToken),
            ServiceKind.qBittorrent => await CheckQbittorrentAsync(client, service, cancellationToken),
            ServiceKind.SABnzbd => await CheckSabnzbdAsync(client, service, cancellationToken),
            ServiceKind.Jellyfin => await CheckJellyfinAsync(client, service, cancellationToken),
            _ => null
        };
    }

    private static async Task<ServiceCard> CheckPlexAsync(
        HttpClient client,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {
        var uri = BuildRequestUri(service.Url!, "/identity", string.IsNullOrWhiteSpace(service.ApiKey) ? null : $"X-Plex-Token={Uri.EscapeDataString(service.ApiKey)}");

        try
        {
            using var response = await client.GetAsync(uri, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return ToCard(service, ToStatus(response.StatusCode), $"Plex identity returned {(int)response.StatusCode}.", []);
            }

            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            var document = XDocument.Parse(xml);
            var root = document.Root;
            var version = root?.Attribute("version")?.Value;
            var machine = root?.Attribute("machineIdentifier")?.Value;
            var metrics = new List<ServiceMetric>();
            AddMetric(metrics, "Version", version);
            AddMetric(metrics, "Machine", Shorten(machine, 8));
            await AddPlexSessionsAsync(client, service, metrics, cancellationToken);
            return ToCard(service, ServiceStatus.Online, "Plex server API responded.", metrics);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            return ToCard(service, ServiceStatus.Offline, $"Plex check failed: {ex.Message}", []);
        }
    }

    private static async Task<ServiceCard?> CheckArrAsync(
        HttpClient client,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(service.ApiKey))
        {
            return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri(service.Url!, "/api/v3/system/status"));
        request.Headers.Add("X-Api-Key", service.ApiKey);

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return ToCard(service, ToStatus(response.StatusCode), $"{service.Kind} status returned {(int)response.StatusCode}.", []);
            }

            var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            var root = document!.RootElement;
            var version = ReadString(root, "version");
            var appName = ReadString(root, "appName") ?? service.Kind.ToString();
            var os = ReadString(root, "osName");
            var metrics = new List<ServiceMetric>();
            AddMetric(metrics, "Version", version);
            AddMetric(metrics, "OS", os);
            var healthIssues = await CountJsonArrayAsync(client, service, "/api/v3/health", cancellationToken);
            if (healthIssues is not null)
            {
                AddMetric(metrics, "Health Issues", healthIssues.Value.ToString());
            }

            var queueCount = await ReadJsonIntAsync(client, service, "/api/v3/queue/status", "totalCount", cancellationToken);
            if (queueCount is not null)
            {
                AddMetric(metrics, "Queue", queueCount.Value.ToString());
            }

            var status = healthIssues > 0 ? ServiceStatus.Degraded : ServiceStatus.Online;
            var message = healthIssues > 0 ? $"{appName} reported {healthIssues} health issue(s)." : $"{appName} API responded.";
            return ToCard(service, status, message, metrics);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return ToCard(service, ServiceStatus.Offline, $"{service.Kind} check failed: {ex.Message}", []);
        }
    }

    private static async Task<ServiceCard> CheckQbittorrentAsync(
        HttpClient client,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {
        try
        {
            var uri = BuildRequestUri(service.Url!, "/api/v2/app/version");
            var version = await client.GetStringAsync(uri, cancellationToken);
            var metrics = new List<ServiceMetric> { new("Version", version.Trim()) };
            await AddQbittorrentTransferAsync(client, service, metrics, cancellationToken);
            return ToCard(
                service,
                ServiceStatus.Online,
                "qBittorrent Web API responded.",
                metrics);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return ToCard(service, ServiceStatus.Offline, $"qBittorrent check failed: {ex.Message}", []);
        }
    }

    private static async Task<ServiceCard> CheckSabnzbdAsync(
        HttpClient client,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {
        var query = "mode=version&output=json";
        if (!string.IsNullOrWhiteSpace(service.ApiKey))
        {
            query += $"&apikey={Uri.EscapeDataString(service.ApiKey)}";
        }

        try
        {
            var uri = BuildRequestUri(service.Url!, "/api", query);
            var document = await client.GetFromJsonAsync<JsonDocument>(uri, cancellationToken);
            var version = ReadString(document!.RootElement, "version");
            var metrics = new List<ServiceMetric>();
            AddMetric(metrics, "Version", version);
            await AddSabnzbdQueueAsync(client, service, metrics, cancellationToken);
            return ToCard(
                service,
                ServiceStatus.Online,
                "SABnzbd API responded.",
                metrics);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return ToCard(service, ServiceStatus.Offline, $"SABnzbd check failed: {ex.Message}", []);
        }
    }

    private static async Task<ServiceCard> CheckJellyfinAsync(
        HttpClient client,
        ServiceDefinition service,
        CancellationToken cancellationToken)
    {
        try
        {
            var uri = BuildRequestUri(service.Url!, "/System/Info/Public");
            var document = await client.GetFromJsonAsync<JsonDocument>(uri, cancellationToken);
            var root = document!.RootElement;
            var version = ReadString(root, "Version");
            var serverName = ReadString(root, "ServerName");
            var metrics = new List<ServiceMetric>();
            AddMetric(metrics, "Version", version);
            AddMetric(metrics, "Server", serverName);
            await AddJellyfinSessionsAsync(client, service, metrics, cancellationToken);
            return ToCard(service, ServiceStatus.Online, "Jellyfin public system API responded.", metrics);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return ToCard(service, ServiceStatus.Offline, $"Jellyfin check failed: {ex.Message}", []);
        }
    }

    private static Uri BuildUri(Uri baseUri, string path, string? query = null)
    {
        var builder = new UriBuilder(new Uri(baseUri, path));
        if (!string.IsNullOrWhiteSpace(query))
        {
            builder.Query = query;
        }

        return builder.Uri;
    }

    private static Uri BuildRequestUri(Uri baseUri, string path, string? query = null)
        => PreferIpv4Loopback(BuildUri(baseUri, path, query));

    private static Uri BuildRequestUri(Uri uri)
        => PreferIpv4Loopback(uri);

    private static Uri PreferIpv4Loopback(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return uri;
        }

        var builder = new UriBuilder(uri)
        {
            Host = "127.0.0.1"
        };

        return builder.Uri;
    }

    private static async Task AddPlexSessionsAsync(
        HttpClient client,
        ServiceDefinition service,
        ICollection<ServiceMetric> metrics,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(service.ApiKey))
        {
            return;
        }

        try
        {
            var uri = BuildRequestUri(service.Url!, "/status/sessions", $"X-Plex-Token={Uri.EscapeDataString(service.ApiKey)}");
            var xml = await client.GetStringAsync(uri, cancellationToken);
            var count = XDocument.Parse(xml).Root?.Attribute("size")?.Value;
            AddMetric(metrics, "Streams", count);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
        }
    }

    private static async Task AddQbittorrentTransferAsync(
        HttpClient client,
        ServiceDefinition service,
        ICollection<ServiceMetric> metrics,
        CancellationToken cancellationToken)
    {
        try
        {
            var document = await client.GetFromJsonAsync<JsonDocument>(BuildRequestUri(service.Url!, "/api/v2/transfer/info"), cancellationToken);
            var root = document!.RootElement;
            AddMetric(metrics, "Down", FormatBytesPerSecond(ReadLong(root, "dl_info_speed")));
            AddMetric(metrics, "Up", FormatBytesPerSecond(ReadLong(root, "up_info_speed")));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
        }
    }

    private static async Task AddSabnzbdQueueAsync(
        HttpClient client,
        ServiceDefinition service,
        ICollection<ServiceMetric> metrics,
        CancellationToken cancellationToken)
    {
        var query = "mode=queue&output=json";
        if (!string.IsNullOrWhiteSpace(service.ApiKey))
        {
            query += $"&apikey={Uri.EscapeDataString(service.ApiKey)}";
        }

        try
        {
            var document = await client.GetFromJsonAsync<JsonDocument>(BuildRequestUri(service.Url!, "/api", query), cancellationToken);
            if (document!.RootElement.TryGetProperty("queue", out var queue))
            {
                AddMetric(metrics, "Queue", ReadString(queue, "noofslots"));
                AddMetric(metrics, "Speed", ReadString(queue, "kbpersec") is { } speed ? $"{speed} KB/s" : null);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
        }
    }

    private static async Task AddJellyfinSessionsAsync(
        HttpClient client,
        ServiceDefinition service,
        ICollection<ServiceMetric> metrics,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(service.ApiKey))
        {
            return;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri(service.Url!, "/Sessions"));
            request.Headers.Add("X-Emby-Token", service.ApiKey);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            AddMetric(metrics, "Sessions", document!.RootElement.GetArrayLength().ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
        }
    }

    private static async Task<int?> CountJsonArrayAsync(
        HttpClient client,
        ServiceDefinition service,
        string path,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri(service.Url!, path));
            request.Headers.Add("X-Api-Key", service.ApiKey);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            return document!.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.GetArrayLength() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private static async Task<int?> ReadJsonIntAsync(
        HttpClient client,
        ServiceDefinition service,
        string path,
        string propertyName,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildRequestUri(service.Url!, path));
            request.Headers.Add("X-Api-Key", service.ApiKey);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            return ReadInt(document!.RootElement, propertyName);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private static ServiceCard ToCard(
        ServiceDefinition service,
        ServiceStatus status,
        string message,
        IReadOnlyList<ServiceMetric> metrics)
        => new(
            service.Id,
            service.Name,
            service.Kind,
            service.Description,
            service.Url,
            status,
            service.RestartEnabled,
            DateTimeOffset.UtcNow,
            message,
            metrics);

    private static string? ReadString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int? ReadInt(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out var value)
            ? value
            : null;

    private static long? ReadLong(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.TryGetInt64(out var value)
            ? value
            : null;

    private static void AddMetric(ICollection<ServiceMetric> metrics, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            metrics.Add(new ServiceMetric(label, value));
        }
    }

    private static string? Shorten(string? value, int length)
        => string.IsNullOrWhiteSpace(value) || value.Length <= length ? value : value[..length];

    private static string? FormatBytesPerSecond(long? bytesPerSecond)
    {
        if (bytesPerSecond is null)
        {
            return null;
        }

        var units = new[] { "B/s", "KB/s", "MB/s", "GB/s" };
        var value = (double)bytesPerSecond.Value;
        var unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return $"{value:0.#} {units[unitIndex]}";
    }

    private static ServiceStatus ToStatus(HttpStatusCode statusCode)
        => (int)statusCode >= 500 ? ServiceStatus.Degraded : ServiceStatus.Offline;

    private static ServiceDefinition NormalizeServiceUris(ServiceDefinition service)
    {
        var url = NormalizeConfiguredUri(service.Url);
        var healthUrl = NormalizeConfiguredUri(service.HealthUrl);

        if (url == service.Url && healthUrl == service.HealthUrl)
        {
            return service;
        }

        return new ServiceDefinition
        {
            Id = service.Id,
            Name = service.Name,
            Kind = service.Kind,
            Description = service.Description,
            Url = url,
            HealthUrl = healthUrl,
            ApiKey = service.ApiKey,
            RestartEnabled = service.RestartEnabled
        };
    }

    private static Uri? NormalizeConfiguredUri(Uri? uri)
    {
        if (uri is null)
        {
            return null;
        }

        if (uri.IsAbsoluteUri)
        {
            return uri;
        }

        var value = uri.ToString().Trim();
        var markdownStart = value.IndexOf("](", StringComparison.Ordinal);
        if (value.StartsWith("[", StringComparison.Ordinal) && markdownStart > 0 && value.EndsWith(")", StringComparison.Ordinal))
        {
            value = value[(markdownStart + 2)..^1].Trim();
        }

        value = value.Trim('<', '>');
        return Uri.TryCreate(value, UriKind.Absolute, out var normalized) ? normalized : null;
    }
}

public sealed class LocalSystemStatsProvider : ISystemStatsProvider
{
    private sealed record NetworkCounters(
        long ReceivedBytes,
        long SentBytes,
        long ReceivedPackets,
        long SentPackets);

    private readonly string? configuredProbeTarget;
    private readonly TimeSpan probeInterval;
    private readonly TimeSpan hostDetailInterval;
    private readonly object networkLock = new();
    private readonly object detailLock = new();
    private readonly Dictionary<string, NetworkCounters> previousNetworkCounters = new(StringComparer.Ordinal);
    private IReadOnlyList<DiskStats> cachedDisks = [];
    private IReadOnlyList<ProcessStats> cachedTopProcesses = [];
    private bool cachedPendingReboot;
    private DateTimeOffset hostDetailsExpireAt = DateTimeOffset.MinValue;
    private DateTimeOffset lastSampledAt = DateTimeOffset.UtcNow;
    private TimeSpan lastProcessorTime = Process.GetCurrentProcess().TotalProcessorTime;
    private readonly PerformanceCounter? cpuCounter = CreateCpuCounter();
    private DateTimeOffset lastNetworkSampledAt = DateTimeOffset.UtcNow;
    private NetworkProbeStats? lastNetworkProbe;
    private DateTimeOffset nextNetworkProbeAt = DateTimeOffset.MinValue;
    private int networkProbeRunning;

    public LocalSystemStatsProvider()
        : this(Options.Create(new DashboardOptions()))
    {
    }

    public LocalSystemStatsProvider(IOptions<DashboardOptions> options)
    {
        configuredProbeTarget = string.IsNullOrWhiteSpace(options.Value.NetworkProbeTarget)
            ? null
            : options.Value.NetworkProbeTarget.Trim();
        probeInterval = TimeSpan.FromSeconds(Math.Clamp(options.Value.NetworkProbeIntervalSeconds, 10, 300));
        hostDetailInterval = TimeSpan.FromSeconds(Math.Clamp(options.Value.HostDetailRefreshSeconds, 15, 300));
        SeedNetworkCounters();
    }

    public SystemStats GetStats()
    {
        var details = GetHostDetails();

        var memoryUsed = GC.GetGCMemoryInfo();
        var memoryPercent = memoryUsed.TotalAvailableMemoryBytes > 0
            ? Math.Clamp((double)Process.GetCurrentProcess().WorkingSet64 / memoryUsed.TotalAvailableMemoryBytes * 100, 0, 100)
            : 0;

        var networkInterfaces = GetNetworkStats();
        var networkReceived = networkInterfaces.Sum(item => item.ReceiveBytesPerSecond);
        var networkSent = networkInterfaces.Sum(item => item.SendBytesPerSecond);
        ScheduleNetworkProbe();
        return new SystemStats(
            Environment.MachineName,
            (OperatingSystem.IsWindows() ? GetHostCpuPercent() : null) ?? GetProcessCpuPercent(),
            Math.Round(GetMemoryUsedPercent(memoryPercent), 1),
            details.Disks,
            DateTimeOffset.UtcNow,
            Environment.TickCount64 / 1000,
            Environment.OSVersion.VersionString,
            details.PendingReboot,
            networkReceived,
            networkSent,
            details.TopProcesses,
            networkInterfaces,
            lastNetworkProbe);
    }

    private (IReadOnlyList<DiskStats> Disks, IReadOnlyList<ProcessStats> TopProcesses, bool PendingReboot) GetHostDetails()
    {
        lock (detailLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= hostDetailsExpireAt)
            {
                cachedDisks = DriveInfo.GetDrives().Where(drive => drive.IsReady)
                    .Select(drive => new DiskStats(drive.Name, drive.TotalSize, drive.AvailableFreeSpace)).ToArray();
                cachedTopProcesses = GetTopProcesses();
                cachedPendingReboot = IsPendingReboot();
                hostDetailsExpireAt = now.Add(hostDetailInterval);
            }

            return (cachedDisks, cachedTopProcesses, cachedPendingReboot);
        }
    }

    private IReadOnlyList<NetworkInterfaceStats> GetNetworkStats()
    {
        lock (networkLock)
        {
            var now = DateTimeOffset.UtcNow;
            var elapsed = Math.Max((now - lastNetworkSampledAt).TotalSeconds, 0.1);
            var result = new List<NetworkInterfaceStats>();

            foreach (var item in GetActiveNetworkInterfaces())
            {
                try
                {
                    var stats = item.GetIPStatistics();
                    var counters = new NetworkCounters(
                        stats.BytesReceived,
                        stats.BytesSent,
                        stats.UnicastPacketsReceived,
                        stats.UnicastPacketsSent);
                    previousNetworkCounters.TryGetValue(item.Id, out var previous);
                    previousNetworkCounters[item.Id] = counters;

                    result.Add(new NetworkInterfaceStats(
                        item.Id,
                        item.Name,
                        item.Description,
                        item.NetworkInterfaceType.ToString(),
                        GetInterfaceAddress(item),
                        Math.Max(0, item.Speed),
                        Rate(counters.ReceivedBytes, previous?.ReceivedBytes, elapsed),
                        Rate(counters.SentBytes, previous?.SentBytes, elapsed),
                        RateDouble(counters.ReceivedPackets, previous?.ReceivedPackets, elapsed),
                        RateDouble(counters.SentPackets, previous?.SentPackets, elapsed),
                        stats.IncomingPacketsWithErrors,
                        stats.OutgoingPacketsWithErrors,
                        stats.IncomingPacketsDiscarded,
                        OperatingSystem.IsMacOS() ? 0 : stats.OutgoingPacketsDiscarded));
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
                {
                    // Interfaces can disappear between enumeration and counter collection.
                }
            }

            lastNetworkSampledAt = now;
            return result.OrderByDescending(item => item.ReceiveBytesPerSecond + item.SendBytesPerSecond).ToArray();
        }
    }

    private void SeedNetworkCounters()
    {
        foreach (var item in GetActiveNetworkInterfaces())
        {
            try
            {
                var stats = item.GetIPStatistics();
                previousNetworkCounters[item.Id] = new NetworkCounters(
                    stats.BytesReceived,
                    stats.BytesSent,
                    stats.UnicastPacketsReceived,
                    stats.UnicastPacketsSent);
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
            }
        }
    }

    private void ScheduleNetworkProbe()
    {
        if (DateTimeOffset.UtcNow < nextNetworkProbeAt || Interlocked.CompareExchange(ref networkProbeRunning, 1, 0) != 0)
        {
            return;
        }

        nextNetworkProbeAt = DateTimeOffset.UtcNow.Add(probeInterval);
        _ = ProbeNetworkAsync();
    }

    private async Task ProbeNetworkAsync()
    {
        try
        {
            var target = configuredProbeTarget ?? GetDefaultGateway();
            if (string.IsNullOrWhiteSpace(target))
            {
                return;
            }

            const int count = 4;
            var latencies = new List<long>(count);
            using var ping = new Ping();
            for (var attempt = 0; attempt < count; attempt++)
            {
                try
                {
                    var reply = await ping.SendPingAsync(target, 1000);
                    if (reply.Status == IPStatus.Success)
                    {
                        latencies.Add(reply.RoundtripTime);
                    }
                }
                catch (Exception ex) when (ex is PingException or InvalidOperationException)
                {
                }
            }

            lastNetworkProbe = new NetworkProbeStats(
                target,
                Math.Round((count - latencies.Count) / (double)count * 100, 1),
                latencies.Count == 0 ? null : Math.Round(latencies.Average(), 1),
                latencies.Count == 0 ? null : latencies.Min(),
                latencies.Count == 0 ? null : latencies.Max(),
                count,
                latencies.Count,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            Interlocked.Exchange(ref networkProbeRunning, 0);
        }
    }

    private static IReadOnlyList<NetworkInterface> GetActiveNetworkInterfaces()
        => NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up
                && item.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel)
            .ToArray();

    private static string? GetInterfaceAddress(NetworkInterface item)
        => item.GetIPProperties().UnicastAddresses
            .Select(address => address.Address)
            .FirstOrDefault(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && !IPAddress.IsLoopback(address))
            ?.ToString();

    private static string? GetDefaultGateway()
        => GetActiveNetworkInterfaces()
            .SelectMany(item => item.GetIPProperties().GatewayAddresses)
            .Select(item => item.Address)
            .FirstOrDefault(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && !address.Equals(IPAddress.Any))
            ?.ToString();

    private static long Rate(long current, long? previous, double elapsed)
        => previous.HasValue && current >= previous.Value ? Math.Max(0, (long)((current - previous.Value) / elapsed)) : 0;

    private static double RateDouble(long current, long? previous, double elapsed)
        => previous.HasValue && current >= previous.Value ? Math.Max(0, Math.Round((current - previous.Value) / elapsed, 1)) : 0;

    private static IReadOnlyList<ProcessStats> GetTopProcesses()
    {
        var largest = new PriorityQueue<ProcessStats, long>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var workingSet = process.WorkingSet64;
                if (largest.Count < 8 || largest.TryPeek(out _, out var smallest) && workingSet > smallest)
                {
                    if (largest.Count == 8)
                    {
                        largest.Dequeue();
                    }
                    largest.Enqueue(new ProcessStats(process.Id, process.ProcessName, workingSet, process.TotalProcessorTime), workingSet);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        return largest.UnorderedItems.Select(item => item.Element).OrderByDescending(item => item.WorkingSetBytes).ToArray();
    }

    private static bool IsPendingReboot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var windowsUpdate = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
            using var sessionManager = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager");
            return windowsUpdate is not null || sessionManager?.GetValue("PendingFileRenameOperations") is not null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private double? GetHostCpuPercent()
    {
        if (cpuCounter is null)
        {
            return null;
        }

        try
        {
            return Math.Round(Math.Clamp(cpuCounter.NextValue(), 0, 100), 1);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private double GetProcessCpuPercent()
    {
        var process = Process.GetCurrentProcess();
        var now = DateTimeOffset.UtcNow;
        var processorTime = process.TotalProcessorTime;
        var elapsed = (now - lastSampledAt).TotalMilliseconds;
        var used = (processorTime - lastProcessorTime).TotalMilliseconds;
        lastSampledAt = now;
        lastProcessorTime = processorTime;

        if (elapsed <= 0)
        {
            return 0;
        }

        return Math.Round(Math.Clamp(used / (elapsed * Environment.ProcessorCount) * 100, 0, 100), 1);
    }

    private static double GetMemoryUsedPercent(double fallback)
    {
        if (!OperatingSystem.IsWindows())
        {
            return fallback;
        }

        var status = new MemoryStatusEx();
        return GlobalMemoryStatusEx(status) ? status.MemoryLoad : fallback;
    }

    private static PerformanceCounter? CreateCpuCounter()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var counter = new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true);
            counter.NextValue();
            return counter;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx status);

    [StructLayout(LayoutKind.Sequential)]
    private sealed class MemoryStatusEx
    {
        public uint Length = (uint)Marshal.SizeOf<MemoryStatusEx>();
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }
}

public sealed class RssNewsProvider(
    IOptions<DashboardOptions> options,
    IHttpClientFactory httpClientFactory,
    ILogger<RssNewsProvider> logger) : INewsProvider
{
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private readonly SemaphoreSlim feedConcurrency = new(4, 4);
    private readonly ConcurrentDictionary<string, FeedCacheEntry> feedCache = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<NewsItem> cachedItems = [];
    private DateTimeOffset cacheExpiresAt = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<NewsItem>> GetNewsAsync(CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow < cacheExpiresAt)
        {
            return cachedItems;
        }

        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            if (DateTimeOffset.UtcNow < cacheExpiresAt)
            {
                return cachedItems;
            }

            var client = httpClientFactory.CreateClient("news");
            var feeds = GetFeeds();
            var batches = await Task.WhenAll(feeds.Select(feed => FetchFeedAsync(client, feed, cancellationToken)));
            var items = batches.SelectMany(batch => batch).ToArray();

            if (items.Length > 0 || cachedItems.Count == 0)
            {
                cachedItems = items
                    .OrderByDescending(item => item.PublishedAt ?? DateTimeOffset.MinValue)
                    .Take(80)
                    .ToArray();
            }

            cacheExpiresAt = DateTimeOffset.UtcNow.AddMinutes(items.Length > 0 ? 10 : 1);
            return cachedItems;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private IReadOnlyList<NewsFeedDefinition> GetFeeds()
    {
        var feeds = options.Value.IncludeRecommendedFeeds
            ? options.Value.NewsFeeds.Concat(RecommendedFeedCatalog.All)
            : options.Value.NewsFeeds;

        return feeds
            .Where(feed => feed?.Url is { IsAbsoluteUri: true })
            .GroupBy(feed => feed.Url.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private async Task<IReadOnlyList<NewsItem>> FetchFeedAsync(
        HttpClient client,
        NewsFeedDefinition feed,
        CancellationToken cancellationToken)
    {
        await feedConcurrency.WaitAsync(cancellationToken);
        try
        {
            var cacheKey = feed.Url.AbsoluteUri;
            feedCache.TryGetValue(cacheKey, out var previous);
            using var request = new HttpRequestMessage(HttpMethod.Get, feed.Url);
            if (!string.IsNullOrWhiteSpace(previous?.ETag)
                && EntityTagHeaderValue.TryParse(previous.ETag, out var entityTag))
            {
                request.Headers.IfNoneMatch.Add(entityTag);
            }
            if (previous?.LastModified is not null)
            {
                request.Headers.IfModifiedSince = previous.LastModified;
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotModified && previous is not null)
            {
                return previous.Items;
            }
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreComments = true,
                MaxCharactersInDocument = 8_000_000
            });
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
            var items = ParseFeed(feed.Name, document, feed.Kind, feed.Category, feed.ProviderUrl)
                .OrderByDescending(item => item.PublishedAt ?? DateTimeOffset.MinValue)
                .Take(feed.Kind == NewsContentKind.Podcast ? 6 : 8)
                .ToArray();
            feedCache[cacheKey] = new FeedCacheEntry(
                items,
                response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified);
            return items;
        }
        catch (Exception ex) when (
            ex is HttpRequestException or System.Xml.XmlException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to read news feed {FeedName}", feed.Name);
            return feedCache.TryGetValue(feed.Url.AbsoluteUri, out var stale) ? stale.Items : [];
        }
        finally
        {
            feedConcurrency.Release();
        }
    }

    internal static IReadOnlyList<NewsItem> ParseFeed(string source, XDocument document)
        => ParseFeed(source, document, NewsContentKind.Article, "Technology", null);

    internal static IReadOnlyList<NewsItem> ParseFeed(
        string source,
        XDocument document,
        NewsContentKind kind,
        string category,
        Uri? providerUrl)
    {
        var rssItems = document.Descendants("item").Select(item =>
        {
            var enclosure = item.Elements().FirstOrDefault(element => element.Name.LocalName == "enclosure");
            var mediaUrl = enclosure?.Attribute("type")?.Value.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true
                ? TryUri(enclosure.Attribute("url")?.Value)
                : null;
            var imageUrl = TryUri(item.Elements().FirstOrDefault(element =>
                    element.Name.LocalName is "image" or "thumbnail")?.Attribute("href")?.Value
                ?? item.Elements().FirstOrDefault(element => element.Name.LocalName == "thumbnail")?.Attribute("url")?.Value);
            return new NewsItem(
                source,
                LimitText(Read(item, "title"), 240) ?? "Untitled",
                TryUri(Read(item, "link")),
                TryDate(Read(item, "pubDate")),
                LimitText(Read(item, "description"), 1200),
                kind,
                category,
                providerUrl,
                mediaUrl,
                imageUrl,
                LimitText(ReadLocal(item, "duration"), 40));
        });

        XNamespace atom = "http://www.w3.org/2005/Atom";
        var atomItems = document.Descendants(atom + "entry").Select(entry =>
        {
            var links = entry.Elements(atom + "link").ToArray();
            return new NewsItem(
                source,
                LimitText(Read(entry, atom + "title"), 240) ?? "Untitled",
                TryUri(links.FirstOrDefault(link => link.Attribute("rel")?.Value != "enclosure")?.Attribute("href")?.Value),
                TryDate(Read(entry, atom + "updated") ?? Read(entry, atom + "published")),
                LimitText(Read(entry, atom + "summary"), 1200),
                kind,
                category,
                providerUrl,
                TryUri(links.FirstOrDefault(link => link.Attribute("rel")?.Value == "enclosure" && link.Attribute("type")?.Value.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)?.Attribute("href")?.Value),
                TryUri(entry.Elements().FirstOrDefault(element => element.Name.LocalName is "thumbnail" or "image")?.Attribute("url")?.Value),
                LimitText(ReadLocal(entry, "duration"), 40));
        });

        return rssItems.Concat(atomItems).ToArray();
    }

    private static string? Read(XElement element, XName name)
        => element.Element(name)?.Value.Trim();

    private static string? ReadLocal(XElement element, string localName)
        => element.Elements().FirstOrDefault(child => child.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))?.Value.Trim();

    private static Uri? TryUri(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;

    private static DateTimeOffset? TryDate(string? value)
        => DateTimeOffset.TryParse(value, out var date) ? date : null;

    private static string? LimitText(string? value, int maximum)
        => value is null || value.Length <= maximum ? value : value[..maximum];

    private sealed record FeedCacheEntry(
        IReadOnlyList<NewsItem> Items,
        string? ETag,
        DateTimeOffset? LastModified);
}

public sealed class RestartCoordinator(
    IOptions<DashboardOptions> options,
    IAgentCommandStore commandStore) : IRestartCoordinator
{
    public RestartResult QueueRestart(string serviceId, RestartRequest request)
    {
        var service = options.Value.Services.FirstOrDefault(candidate => candidate.Id.Equals(serviceId, StringComparison.OrdinalIgnoreCase));
        if (service is null)
        {
            AddRestartRejection(serviceId, request.RequestedBy, "Service is not configured.");
            return new RestartResult(serviceId, RestartState.Rejected, "Service is not configured.", DateTimeOffset.UtcNow);
        }

        if (!service.RestartEnabled)
        {
            AddRestartRejection(serviceId, request.RequestedBy, "Restart controls are disabled for this service.");
            return new RestartResult(serviceId, RestartState.Unsupported, "Restart controls are disabled for this service.", DateTimeOffset.UtcNow);
        }

        if (!request.Confirmed)
        {
            AddRestartRejection(serviceId, request.RequestedBy, "Restart was not confirmed.");
            return new RestartResult(serviceId, RestartState.Rejected, "Restart requires confirmation.", DateTimeOffset.UtcNow);
        }

        var command = commandStore.Enqueue(options.Value.DefaultAgentId, serviceId, request);
        return new RestartResult(
            serviceId,
            RestartState.Queued,
            $"Restart queued for agent {command.AgentId}.",
            command.RequestedAt,
            command.Id);
    }

    private void AddRestartRejection(string serviceId, string actor, string message)
        => commandStore.AddAuditEvent(new AuditEvent(
            Guid.NewGuid().ToString("n"),
            AuditEventType.RestartRejected,
            message,
            serviceId,
            options.Value.DefaultAgentId,
            actor,
            DateTimeOffset.UtcNow,
            null,
            false));
}
