using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeDashboard.Contracts;
using Microsoft.Extensions.Options;

namespace HomeDashboard.Api;

public sealed class SetupService(
    IOptions<DashboardOptions> dashboardOptions,
    IOptions<DashboardSecurityOptions> securityOptions,
    IAgentCommandStore auditStore,
    ILocalSettingsWriter settingsWriter,
    IAgentLocalSettingsWriter? agentSettingsWriter = null) : ISetupService
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public SetupStatus GetStatus()
    {
        var security = securityOptions.Value;
        var dashboard = dashboardOptions.Value;
        var hasDashboardPasswordHash = !string.IsNullOrWhiteSpace(security.DashboardPasswordHash);
        var hasDashboardPassword = !IsPlaceholder(security.DashboardPassword);
        var usesPlaceholders = IsPlaceholder(security.DashboardApiKey)
            || IsPlaceholder(security.AgentApiKey)
            || !hasDashboardPasswordHash && !hasDashboardPassword;

        return new SetupStatus(
            !usesPlaceholders,
            usesPlaceholders,
            false,
            dashboard.DefaultAgentId,
            dashboard.Services.Count,
            dashboard.NewsFeeds.Count);
    }

    public async Task<SetupStatus> SaveAsync(SetupRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.DashboardPassword))
        {
            throw new InvalidOperationException("Dashboard password is required.");
        }

        var dashboardApiKey = UseOrGenerate(request.DashboardApiKey);
        var agentApiKey = UseOrGenerate(request.AgentApiKey);
        var defaultAgentId = string.IsNullOrWhiteSpace(request.DefaultAgentId) ? "server-pc" : request.DefaultAgentId.Trim();
        var settings = new
        {
            Security = new
            {
                DashboardApiKey = dashboardApiKey,
                AgentApiKey = agentApiKey,
                DashboardPassword = "",
                DashboardPasswordHash = ApiKeyValidator.HashSecret(request.DashboardPassword),
                securityOptions.Value.SessionCookieName,
                securityOptions.Value.SessionDuration
            },
            Dashboard = new
            {
                DefaultAgentId = defaultAgentId,
                dashboardOptions.Value.DataPath,
                dashboardOptions.Value.AgentHistoryLimit,
                dashboardOptions.Value.IncludeRecommendedFeeds,
                dashboardOptions.Value.NetworkProbeTarget,
                dashboardOptions.Value.NetworkProbeIntervalSeconds,
                dashboardOptions.Value.HostDetailRefreshSeconds,
                Services = request.Services.Select(ToService).ToArray(),
                NewsFeeds = request.NewsFeeds.Select(ToFeed).ToArray()
            }
        };

        // First-run setup legitimately rewrites Security from the request; the merge keeps
        // unrelated keys such as TOTP enrollment.
        var settingsNode = JsonSerializer.SerializeToNode(settings, SerializerOptions)!;
        var root = File.Exists(LocalSettingsPath.FilePath)
            ? JsonNode.Parse(await File.ReadAllTextAsync(LocalSettingsPath.FilePath, cancellationToken))
            : null;
        root = LocalSettingsPath.MergeSections(root, settingsNode);
        await settingsWriter.WriteAsync(root.ToJsonString(), cancellationToken);
        if (agentSettingsWriter is not null)
        {
            await agentSettingsWriter.WriteAsync(defaultAgentId, agentApiKey, cancellationToken);
        }

        auditStore.AddAuditEvent(new AuditEvent(
            Guid.NewGuid().ToString("n"),
            AuditEventType.SetupSaved,
            "Setup configuration was saved. Restart the API to load all new values.",
            null,
            null,
            "setup",
            DateTimeOffset.UtcNow));

        return GetStatus() with { RequiresRestart = true };
    }

    public DashboardSettings GetSettings()
    {
        var dashboard = dashboardOptions.Value;
        return new DashboardSettings(
            dashboard.DefaultAgentId,
            dashboard.IncludeRecommendedFeeds,
            dashboard.Services.Select(service => new ServiceSetting(
                service.Id,
                service.Name,
                service.Kind,
                service.Description,
                service.Url?.ToString(),
                service.HealthUrl?.ToString(),
                !string.IsNullOrWhiteSpace(service.ApiKey),
                service.RestartEnabled)).ToArray(),
            dashboard.NewsFeeds.Where(feed => feed?.Url is not null).Select(feed => new NewsFeedSetting(
                feed.Name,
                feed.Url.ToString(),
                feed.Kind,
                feed.Category,
                feed.ProviderUrl?.ToString())).ToArray());
    }

    public async Task<DashboardSettings> UpdateSettingsAsync(
        UpdateDashboardSettingsRequest request,
        CancellationToken cancellationToken)
    {
        ValidateSettings(request);

        var dashboard = dashboardOptions.Value;
        var security = securityOptions.Value;
        var existingServices = dashboard.Services.ToDictionary(service => service.Id, StringComparer.OrdinalIgnoreCase);
        var services = request.Services.Select(service =>
        {
            existingServices.TryGetValue(service.Id, out var existing);
            var apiKey = service.ClearApiKey
                ? null
                : string.IsNullOrWhiteSpace(service.ApiKey) ? existing?.ApiKey : service.ApiKey.Trim();

            return new
            {
                Id = service.Id.Trim(),
                Name = service.Name.Trim(),
                Kind = service.Kind.ToString(),
                Description = service.Description.Trim(),
                Url = NormalizeOptionalUri(service.Url, $"URL for {service.Name}"),
                HealthUrl = NormalizeOptionalUri(service.HealthUrl, $"health URL for {service.Name}"),
                ApiKey = apiKey,
                service.RestartEnabled
            };
        }).ToArray();

        var feeds = request.NewsFeeds.Select(feed => new
        {
            Name = feed.Name.Trim(),
            Url = NormalizeRequiredUri(feed.Url, $"feed URL for {feed.Name}"),
            Kind = feed.Kind.ToString(),
            Category = string.IsNullOrWhiteSpace(feed.Category) ? "Technology" : feed.Category.Trim(),
            ProviderUrl = NormalizeOptionalUri(feed.ProviderUrl, $"provider URL for {feed.Name}")
        }).ToArray();

        var settings = new
        {
            Security = new
            {
                security.DashboardApiKey,
                security.AgentApiKey,
                security.DashboardPassword,
                security.DashboardPasswordHash,
                security.TotpSecret,
                security.SessionCookieName,
                security.SessionDuration
            },
            Dashboard = new
            {
                DefaultAgentId = request.DefaultAgentId.Trim(),
                dashboard.DataPath,
                dashboard.AgentHistoryLimit,
                request.IncludeRecommendedFeeds,
                dashboard.NetworkProbeTarget,
                dashboard.NetworkProbeIntervalSeconds,
                dashboard.HostDetailRefreshSeconds,
                Services = services,
                NewsFeeds = feeds
            }
        };

        // Merge into the existing local file so sections saved elsewhere (Update, quiet
        // hours, TOTP enrollment) survive a settings save. Security values come from the
        // options bound at startup, so keys the file has changed since (rotated
        // credentials) are pruned from the save instead of overwriting the rotation.
        var settingsNode = JsonSerializer.SerializeToNode(settings, SerializerOptions)!;
        var root = File.Exists(LocalSettingsPath.FilePath)
            ? JsonNode.Parse(await File.ReadAllTextAsync(LocalSettingsPath.FilePath, cancellationToken))
            : null;
        if (root?["Security"] is System.Text.Json.Nodes.JsonObject existingSecurity
            && settingsNode["Security"] is System.Text.Json.Nodes.JsonObject incomingSecurity)
        {
            foreach (var key in incomingSecurity.ToArray())
            {
                if (existingSecurity[key.Key] is { } current && !System.Text.Json.Nodes.JsonNode.DeepEquals(current, key.Value))
                {
                    incomingSecurity.Remove(key.Key);
                }
            }
        }
        root = LocalSettingsPath.MergeSections(root, settingsNode);
        await settingsWriter.WriteAsync(root.ToJsonString(), cancellationToken);
        if (agentSettingsWriter is not null && !string.IsNullOrWhiteSpace(security.AgentApiKey))
        {
            await agentSettingsWriter.WriteAsync(request.DefaultAgentId.Trim(), security.AgentApiKey, cancellationToken);
        }
        auditStore.AddAuditEvent(new AuditEvent(
            Guid.NewGuid().ToString("n"),
            AuditEventType.SetupSaved,
            "Dashboard settings were updated. Restart the API to load the changes.",
            null,
            null,
            "dashboard",
            DateTimeOffset.UtcNow));

        return new DashboardSettings(
            request.DefaultAgentId.Trim(),
            request.IncludeRecommendedFeeds,
            request.Services.Select(service => new ServiceSetting(
                service.Id.Trim(),
                service.Name.Trim(),
                service.Kind,
                service.Description.Trim(),
                NormalizeOptionalUri(service.Url, $"URL for {service.Name}"),
                NormalizeOptionalUri(service.HealthUrl, $"health URL for {service.Name}"),
                !service.ClearApiKey && (!string.IsNullOrWhiteSpace(service.ApiKey) || existingServices.GetValueOrDefault(service.Id)?.ApiKey is not null),
                service.RestartEnabled)).ToArray(),
            feeds.Select(feed => new NewsFeedSetting(feed.Name, feed.Url, Enum.Parse<NewsContentKind>(feed.Kind), feed.Category, feed.ProviderUrl)).ToArray(),
            true);
    }

    private static void ValidateSettings(UpdateDashboardSettingsRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.DefaultAgentId))
        {
            throw new InvalidOperationException("Default agent ID is required.");
        }

        if (request.Services is null || request.NewsFeeds is null)
        {
            throw new InvalidOperationException("Services and custom feeds are required.");
        }

        if (request.Services.Any(service => string.IsNullOrWhiteSpace(service.Id) || string.IsNullOrWhiteSpace(service.Name)))
        {
            throw new InvalidOperationException("Every service needs an ID and name.");
        }

        if (request.Services.Select(service => service.Id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Services.Count)
        {
            throw new InvalidOperationException("Service IDs must be unique.");
        }

        if (request.NewsFeeds.Any(feed => string.IsNullOrWhiteSpace(feed.Name) || string.IsNullOrWhiteSpace(feed.Url)))
        {
            throw new InvalidOperationException("Every custom feed needs a name and URL.");
        }
    }

    private static object ToService(ServiceSetupRequest service)
        => new
        {
            service.Id,
            service.Name,
            Kind = service.Kind.ToString(),
            service.Description,
            Url = NormalizeUri(service.Url),
            HealthUrl = NormalizeUri(service.HealthUrl),
            service.ApiKey,
            service.RestartEnabled
        };

    private static object ToFeed(NewsFeedSetupRequest feed)
        => new
        {
            feed.Name,
            Url = NormalizeUri(feed.Url)
        };

    private static string? NormalizeUri(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri.ToString() : null;

    private static string? NormalizeOptionalUri(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return NormalizeRequiredUri(value, fieldName);
    }

    private static string NormalizeRequiredUri(string value, string fieldName)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException($"{fieldName} must be a valid HTTP or HTTPS URL.");
        }

        return uri.ToString();
    }

    private static string UseOrGenerate(string? value)
        => string.IsNullOrWhiteSpace(value) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) : value;

    private static bool IsPlaceholder(string? value)
        => string.IsNullOrWhiteSpace(value) || value.StartsWith("change-me", StringComparison.OrdinalIgnoreCase);
}

public interface ILocalSettingsWriter
{
    Task WriteAsync(string json, CancellationToken cancellationToken);
}

/// <summary>Resolves appsettings.Local.json; containers point this at a persistent volume via HOMEDASHBOARD_CONFIG_DIR.</summary>
public static class LocalSettingsPath
{
    public static string Directory { get; } =
        Environment.GetEnvironmentVariable("HOMEDASHBOARD_CONFIG_DIR") is { Length: > 0 } configured
            ? configured
            : AppContext.BaseDirectory;

    public static string FilePath => Path.Combine(Directory, "appsettings.Local.json");

    /// <summary>
    /// Upserts the keys of every section present in the settings document into the existing
    /// one, so values written between saves (rotated credentials, TOTP enrollment, the
    /// Update section, quiet hours) survive. Unwritten keys are never replaced.
    /// </summary>
    internal static JsonNode MergeSections(JsonNode? existing, JsonNode settings)
    {
        var root = existing ?? new JsonObject();
        foreach (var section in settings.AsObject())
        {
            if (section.Value is not JsonObject incomingSection) continue;
            var target = root[section.Key] as JsonObject ?? new JsonObject();
            foreach (var key in incomingSection)
            {
                target[key.Key] = key.Value?.DeepClone();
            }
            root[section.Key] = target;
        }
        return root;
    }
}

public sealed class LocalSettingsWriter : ILocalSettingsWriter
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task WriteAsync(string json, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        var path = LocalSettingsPath.FilePath;
        var temporaryPath = $"{path}.{Guid.NewGuid():n}.tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken);
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            gate.Release();
        }
    }
}

public interface IAgentLocalSettingsWriter
{
    Task WriteAsync(string agentId, string apiKey, CancellationToken cancellationToken);
}

public sealed class AgentLocalSettingsWriter : IAgentLocalSettingsWriter
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private static readonly JsonSerializerOptions AgentSerializerOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task WriteAsync(string agentId, string apiKey, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        var agentDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "agent"));
        var path = Path.Combine(agentDirectory, "appsettings.Local.json");
        var temporaryPath = $"{path}.{Guid.NewGuid():n}.tmp";
        try
        {
            Directory.CreateDirectory(agentDirectory);
            var root = File.Exists(path)
                ? JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken)) as JsonObject ?? new JsonObject()
                : new JsonObject();
            var agent = root["Agent"] as JsonObject ?? new JsonObject();
            root["Agent"] = agent;
            agent["AgentId"] = agentId;
            agent["ApiKey"] = apiKey;
            agent["DashboardApiUrl"] ??= "http://localhost:5000";
            await File.WriteAllTextAsync(temporaryPath, root.ToJsonString(AgentSerializerOptions), cancellationToken);
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
            gate.Release();
        }
    }
}
