using System.Globalization;
using System.Text;
using HomeDashboard.Contracts;

namespace HomeDashboard.Api;

/// <summary>Prometheus text exposition for host telemetry and service health.</summary>
internal static class PrometheusSnapshot
{
    public static string Render(SystemStats stats, IReadOnlyList<ServiceCard> services)
    {
        var families = new Dictionary<string, (string Help, List<((string Name, string Value)[] Labels, double Value)> Samples)>();
        void Add(string name, string help, double value, params (string Name, string Value)[] labels)
        {
            if (!families.TryGetValue(name, out var family))
            {
                family = (help, []);
                families[name] = family;
            }
            family.Samples.Add((labels, value));
        }

        Add("homedashboard_cpu_percent", "Host CPU usage percent.", stats.CpuPercent);
        Add("homedashboard_memory_used_percent", "Host memory usage percent.", stats.MemoryUsedPercent);
        Add("homedashboard_uptime_seconds", "Host uptime in seconds.", stats.UptimeSeconds);
        Add("homedashboard_network_receive_bytes_per_second", "Host inbound bytes per second.", stats.NetworkReceiveBytesPerSecond);
        Add("homedashboard_network_send_bytes_per_second", "Host outbound bytes per second.", stats.NetworkSendBytesPerSecond);
        foreach (var disk in stats.Disks)
        {
            Add("homedashboard_disk_used_percent", "Disk usage percent.",
                disk.TotalBytes > 0 ? (disk.TotalBytes - disk.FreeBytes) * 100.0 / disk.TotalBytes : 0,
                ("disk", disk.Name));
        }
        foreach (var service in services)
        {
            Add("homedashboard_service_up", "Service reachability.",
                service.Status == ServiceStatus.Online ? 1 : 0,
                ("service", service.Id), ("status", service.Status.ToString()));
        }

        var builder = new StringBuilder();
        foreach (var (name, family) in families)
        {
            builder.Append("# HELP ").Append(name).Append(' ').Append(family.Help).Append('\n');
            builder.Append("# TYPE ").Append(name).Append(" gauge\n");
            foreach (var (labels, value) in family.Samples)
            {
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
        }
        return builder.ToString();
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
