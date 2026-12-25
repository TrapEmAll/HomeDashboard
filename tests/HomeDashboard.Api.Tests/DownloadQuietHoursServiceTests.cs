using HomeDashboard.Api;
using HomeDashboard.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeDashboard.Api.Tests;

public sealed class DownloadQuietHoursServiceTests
{
    [Theory]
    [InlineData("02:00", "23:00", "06:00", true)]   // window spans midnight, 2am inside
    [InlineData("18:00", "23:00", "12:00", false)]  // outside the overnight span
    [InlineData("23:00", "02:00", "23:30", true)]   // normal window, inside
    [InlineData("23:00", "02:00", "12:00", false)]  // normal window, outside
    [InlineData("06:00", "06:00", "06:30", true)]   // start of a normal window
    public void Window_predicate_handles_overnight_spans(string now, string start, string end, bool expected)
    {
        var inside = DownloadQuietHoursService.IsInsideWindow(TimeOnly.Parse(now), TimeOnly.Parse(start), TimeOnly.Parse(end));

        Assert.Equal(expected, inside);
    }

    [Fact]
    public async Task Entering_the_window_pauses_active_torrents_and_resume_reverses_it()
    {
        var operations = new StubOperationsService([("hash-1", "downloading"), ("hash-2", "stoppedUP")]);
        var audits = new StubCommandStore();
        var service = CreateService(operations, audits, start: "01:00", end: "05:00");

        await service.ApplyForTest(now: new TimeOnly(2, 0)); // entering the window
        Assert.Equal(["hash-1"], operations.Paused);
        Assert.Empty(operations.Resumed);

        await service.ApplyForTest(now: new TimeOnly(3, 0)); // still inside: no repeated control calls
        Assert.Single(operations.Paused);

        await service.ApplyForTest(now: new TimeOnly(12, 0)); // leaving the window
        Assert.Equal(["hash-1"], operations.Resumed);

        Assert.Contains(audits.Events, item => item.Message.Contains("paused 1 of 1"));
        Assert.Contains(audits.Events, item => item.Message.Contains("resumed 1 torrents"));
    }

    [Fact]
    public async Task Failed_pauses_are_retried_on_the_next_tick()
    {
        var operations = new StubOperationsService([("hash-1", "downloading")]) { PauseSucceeds = false };
        var service = CreateService(operations, new StubCommandStore(), start: "01:00", end: "05:00");

        await service.ApplyForTest(now: new TimeOnly(2, 0));
        Assert.Empty(operations.Paused);

        operations.PauseSucceeds = true;
        await service.ApplyForTest(now: new TimeOnly(2, 5));
        Assert.Equal(["hash-1"], operations.Paused);
    }

    [Fact]
    public async Task Torrents_added_mid_window_are_paired_with_the_owner_set()
    {
        var operations = new StubOperationsService([("hash-1", "downloading")]);
        var service = CreateService(operations, new StubCommandStore(), start: "01:00", end: "05:00");

        await service.ApplyForTest(now: new TimeOnly(2, 0));
        Assert.Equal(["hash-1"], operations.Paused);

        operations.Torrents.Add(("hash-2", "downloading"));
        await service.ApplyForTest(now: new TimeOnly(2, 5));
        Assert.Equal(["hash-1", "hash-2"], operations.Paused);
    }

    [Fact]
    public async Task Failed_resumes_are_kept_for_retry_and_vanished_torrents_are_dropped()
    {
        var operations = new StubOperationsService([("hash-1", "downloading"), ("hash-2", "downloading")]);
        var service = CreateService(operations, new StubCommandStore(), start: "01:00", end: "05:00");
        await service.ApplyForTest(now: new TimeOnly(2, 0));
        Assert.Equal(["hash-1", "hash-2"], operations.Paused);

        operations.ResumeSucceeds = false;
        await service.ApplyForTest(now: new TimeOnly(12, 0));
        Assert.Empty(operations.Resumed);

        operations.ResumeSucceeds = true;
        operations.Torrents.RemoveAt(1); // hash-2 finished or was removed while paused
        await service.ApplyForTest(now: new TimeOnly(12, 5));
        Assert.Equal(["hash-1"], operations.Resumed);
    }

    private static DownloadQuietHoursService CreateService(
        StubOperationsService operations, StubCommandStore audits, string start, string end)
        => new(operations, audits, Options.Create(new DashboardOptions
        {
            DownloadQuietHoursEnabled = true,
            DownloadQuietHoursStart = TimeOnly.Parse(start),
            DownloadQuietHoursEnd = TimeOnly.Parse(end)
        }), NullLogger<DownloadQuietHoursService>.Instance);

    private sealed class StubCommandStore : IAgentCommandStore
    {
        public List<AuditEvent> Events { get; } = [];

        public AgentCommand Enqueue(string agentId, string serviceId, RestartRequest request) => throw new NotSupportedException();
        public AgentCommand? DequeueNext(string agentId) => null;
        public void Complete(string agentId, string commandId, AgentCommandCompletion completion) { }
        public IReadOnlyList<AgentCommand> GetRecentCommands(int count) => [];
        public IReadOnlyList<AuditEvent> GetRecentAuditEvents(int count) => Events;
        public void AddAuditEvent(AuditEvent auditEvent) => Events.Add(auditEvent);
    }

    private sealed class StubOperationsService(IReadOnlyList<(string Id, string Status)> initialTorrents) : IOperationsService
    {
        public List<(string Id, string Status)> Torrents { get; } = [.. initialTorrents];
        public List<string> Paused { get; } = [];
        public List<string> Resumed { get; } = [];
        public bool PauseSucceeds { get; set; } = true;
        public bool ResumeSucceeds { get; set; } = true;

        public Task<OperationsSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
            => Task.FromResult(new OperationsSnapshot(DateTimeOffset.UtcNow, [], [], [],
                Torrents.Select(item => new DownloadQueueItem(item.Id, "qBittorrent", item.Id, item.Status, 10, null, null, null, null, true, true)).ToArray(),
                [], [], [], [], new UpdateSummary("1.0", "main", new Uri("https://example.com"), null, false, null),
                new ArrOperationsSummary([], [], [], [])));

        public Task<bool> ControlDownloadAsync(DownloadControlRequest request, CancellationToken cancellationToken)
        {
            if (request.Action == DownloadControlAction.Pause)
            {
                if (!PauseSucceeds) return Task.FromResult(false);
                Paused.Add(request.ItemId);
            }
            if (request.Action == DownloadControlAction.Resume)
            {
                if (!ResumeSucceeds) return Task.FromResult(false);
                Resumed.Add(request.ItemId);
            }
            return Task.FromResult(true);
        }

        public Task<ArrCommandResult> RunArrCommandAsync(ArrCommandRequest request, string actor, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public IReadOnlyList<MaintenanceWindow> GetMaintenance() => [];
        public MaintenanceWindow AddMaintenance(CreateMaintenanceWindowRequest request, string actor) => throw new NotSupportedException();
        public bool RemoveMaintenance(string id) => throw new NotSupportedException();
        public void ReplaceMaintenance(IReadOnlyList<MaintenanceWindow> windows) { }
        public Task<ServiceDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
