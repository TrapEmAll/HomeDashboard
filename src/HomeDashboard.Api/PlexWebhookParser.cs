using System.Text.Json;
using HomeDashboard.Contracts;

namespace HomeDashboard.Api;

/// <summary>Maps Plex webhook payloads to command-center inbox notifications.</summary>
internal static class PlexWebhookParser
{
    public static CommandCenterWebhook? Parse(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var eventName = GetString(root, "event");
        if (string.IsNullOrWhiteSpace(eventName)) return null;

        var account = GetChildString(root, "Account", "title");
        var device = GetChildString(root, "Device", "title");
        var server = GetChildString(root, "Server", "title");
        var library = GetChildString(root, "Metadata", "librarySectionTitle");
        var title = GetChildString(root, "Metadata", "title");

        if (eventName.StartsWith("playback", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(title))
        {
            var verb = eventName switch
            {
                "playback.started" => "started",
                "playback.paused" => "paused",
                "playback.resumed" => "resumed",
                "playback.stopped" => "stopped",
                _ => "is streaming"
            };
            var message = Join(server, library, device);
            return new CommandCenterWebhook("Plex", eventName, $"{account ?? "Someone"} {verb} {title}",
                message.Length == 0 ? null : message, NotificationSeverity.Info);
        }

        var fallback = Join(account, title, server);
        return new CommandCenterWebhook("Plex", eventName, eventName,
            fallback.Length == 0 ? null : fallback, NotificationSeverity.Info);
    }

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var found)
            && found.ValueKind == JsonValueKind.String ? found.GetString() : null;

    private static string? GetChildString(JsonElement element, string child, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(child, out var nested)
            ? GetString(nested, property) : null;

    private static string Join(params string?[] parts)
        => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
}
