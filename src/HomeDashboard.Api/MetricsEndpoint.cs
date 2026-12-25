using System.Globalization;
using System.Text;
using HomeDashboard.Contracts;

namespace HomeDashboard.Api;

/// <summary>Prometheus text exposition for host telemetry and service health.</summary>
internal static class PrometheusSnapshot
{
    public static string Render(SystemStats stats, IReadOnlyList<ServiceCard> services)
    {
        var builder = new StringBuilder();
        AddGauge(builder, "homedashboard_cpu_percent", "Host CPU usage percent.", stats.CpuPercent);
        AddGauge(builder, "homedashboard_memory_used_percent", "Host memory usage percent.", stats.MemoryUsedPercent);
        AddGauge(builder, "homedashboard_uptime_seconds", "Host uptime in seconds.", stats.UptimeSeconds);
        AddGauge(builder, "homedashboard_network_receive_bytes_per_second", "Host inbound bytes per second.", stats.NetworkReceiveBytesPerSecond);
        AddGauge(builder, "homedashboard_network_send_bytes_per_second", "Host outbound bytes per second.", stats.NetworkSendBytesPerSecond);
        foreach (var disk in stats.Disks)
        {
            AddGauge(builder, "homedashboard_disk_used_percent", "Disk usage percent.",
                disk.TotalBytes > 0 ? (disk.TotalBytes - disk.FreeBytes) * 100.0 / disk.TotalBytes : 0,
                ("disk", disk.Name));
        }
        foreach (var service in services)
        {
            AddGauge(builder, "homedashboard_service_up", "Service reachability.",
                service.Status == ServiceStatus.Online ? 1 : 0,
                ("service", service.Id), ("status", service.Status.ToString()));
        }
        return builder.ToString();
    }

    private static void AddGauge(StringBuilder builder, string name, string help, double value, params (string Name, string Value)[] labels)
    {
        builder.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        builder.Append("# TYPE ").Append(name).Append(" gauge\n");
        builder.Append(name);
        if (labels.Length > 0)
        {
            builder.Append('{');
            for (var i = 0; i < labels.Length; i++)
            {
                if (i > 0) builder.Append(',');
                builder.Append(labels[i].Name).Append("=\"").Append(Escape(labels[i].Value)).Append('"');
            }
            builder.Append('}');
        }
        builder.Append(' ').Append(value.ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
