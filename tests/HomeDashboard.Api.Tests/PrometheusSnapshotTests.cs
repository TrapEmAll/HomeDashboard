using System.Globalization;
using HomeDashboard.Api;
using HomeDashboard.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeDashboard.Api.Tests;

public sealed class PrometheusSnapshotTests
{
    [Fact]
    public void Render_exposes_host_and_service_gauges()
    {
        var stats = new SystemStats("server", 12.5, 45.0,
            [new DiskStats("C", 1_000, 400)], DateTimeOffset.UtcNow, UptimeSeconds: 12_345,
            NetworkReceiveBytesPerSecond: 1_500, NetworkSendBytesPerSecond: 2_500);
        var services = new ServiceCard[]
        {
            new("plex", "Plex", ServiceKind.Plex, "Media", null, ServiceStatus.Online, false, DateTimeOffset.UtcNow, "ok", []),
            new("sonarr", "Sonarr", ServiceKind.Sonarr, "TV", null, ServiceStatus.Offline, false, DateTimeOffset.UtcNow, "down", [])
        };

        var text = PrometheusSnapshot.Render(stats, services);

        Assert.Contains("homedashboard_cpu_percent 12.5\n", text, StringComparison.Ordinal);
        Assert.Contains("homedashboard_memory_used_percent 45\n", text, StringComparison.Ordinal);
        Assert.Contains("homedashboard_uptime_seconds 12345\n", text, StringComparison.Ordinal);
        Assert.Contains("homedashboard_disk_used_percent{disk=\"C\"} 60\n", text, StringComparison.Ordinal);
        Assert.Contains("homedashboard_service_up{service=\"plex\",status=\"Online\"} 1\n", text, StringComparison.Ordinal);
        Assert.Contains("homedashboard_service_up{service=\"sonarr\",status=\"Offline\"} 0\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_escapes_label_values()
    {
        var stats = new SystemStats("server", 0, 0, [new DiskStats("a\"\\b", 100, 0)], DateTimeOffset.UtcNow);

        var text = PrometheusSnapshot.Render(stats, []);

        Assert.Contains("disk=\"a\\\"\\\\b\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metrics_gate_rejects_missing_key_and_accepts_bearer()
    {
        var validator = new ApiKeyValidator(Options.Create(new DashboardSecurityOptions { DashboardApiKey = "dashboard-key" }));
        var sessions = new InMemoryBrowserSessionStore(Options.Create(new DashboardSecurityOptions()));

        var rejected = await InvokeAsync(validator, sessions, request => request.Headers["X-HomeDashboard-Key"] = "wrong-key");
        Assert.Equal(401, rejected.Response.StatusCode);

        var accepted = await InvokeAsync(validator, sessions, request =>
        {
            request.Headers.Authorization = new Microsoft.Extensions.Primitives.StringValues("Bearer dashboard-key");
        });
        Assert.Equal(200, accepted.Response.StatusCode);
        Assert.True(accepted.Items["next-invoked"] is true);
    }

    private static async Task<HttpContext> InvokeAsync(
        ApiKeyValidator validator, IBrowserSessionStore sessions, Action<HttpRequest> configure)
    {
        var context = new DefaultHttpContext();
        configure(context.Request);
        context.Request.Path = "/metrics";
        var nextInvoked = false;
        context.Items["next-invoked"] = false;
        var middleware = new ApiKeyMiddleware(async _ =>
        {
            nextInvoked = true;
            context.Items["next-invoked"] = true;
            await Task.CompletedTask;
        });
        await middleware.InvokeAsync(context, validator, sessions, Options.Create(new DashboardSecurityOptions()));
        Assert.Equal(nextInvoked, context.Items["next-invoked"]);
        return context;
    }
}
