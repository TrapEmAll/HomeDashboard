using System.Net;
using HomeDashboard.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeDashboard.Api.Tests;

public sealed class UpdateServiceTests
{
    [Fact]
    public async Task Update_check_prefers_the_latest_release_tag()
    {
        var service = CreateUpdateService(
            releaseJson: """{"tag_name":"v1.2.0","published_at":"2026-12-25T10:00:00Z"}""",
            commitJson: """{"sha":"abc123def456","commit":{"committer":{"date":"2026-12-25T10:00:00Z"}}}""",
            releaseStatusCode: HttpStatusCode.OK);

        var status = await service.CheckNowAsync(CancellationToken.None);

        Assert.True(status.UpdateAvailable);
        Assert.Equal("v1.2.0", status.LatestRevision);
        Assert.True(status.LatestIsTag);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero), status.LatestCommitAt);
        Assert.Null(status.Error);
    }

    [Fact]
    public async Task Update_check_falls_back_to_head_revision_without_releases()
    {
        var service = CreateUpdateService(
            releaseJson: """{}""",
            commitJson: """{"sha":"abc123def456","commit":{"committer":{"date":"2026-12-25T10:00:00Z"}}}""",
            releaseStatusCode: HttpStatusCode.NotFound);

        var status = await service.CheckNowAsync(CancellationToken.None);

        Assert.True(status.UpdateAvailable);
        Assert.Equal("abc123def456", status.LatestRevision);
        Assert.False(status.LatestIsTag);
        Assert.Null(status.Error);
    }

    [Fact]
    public async Task Update_check_reports_error_when_github_is_unreachable()
    {
        var service = CreateUpdateService(
            releaseJson: """{}""",
            commitJson: """{}""",
            releaseStatusCode: HttpStatusCode.InternalServerError);

        var status = await service.CheckNowAsync(CancellationToken.None);

        Assert.False(status.UpdateAvailable);
        Assert.NotNull(status.Error);
    }

    private static UpdateService CreateUpdateService(
        string releaseJson, string commitJson, HttpStatusCode releaseStatusCode = HttpStatusCode.OK,
        HttpStatusCode commitStatusCode = HttpStatusCode.OK)
    {
        var handler = new StubHttpHandler(releaseJson, commitJson, releaseStatusCode, commitStatusCode);
        var factory = new StubHttpClientFactory(new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") });
        return new UpdateService(factory,
            Options.Create(new UpdateOptions { Repository = "TrapEmAll/HomeDashboard", Branch = "main" }),
            NullLogger<UpdateService>.Instance);
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHttpHandler(string releaseJson, string commitJson, HttpStatusCode releaseStatusCode, HttpStatusCode commitStatusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isRelease = request.RequestUri?.AbsolutePath.Contains("/releases/", StringComparison.OrdinalIgnoreCase) == true;
            return Task.FromResult(new HttpResponseMessage(isRelease ? releaseStatusCode : commitStatusCode)
            {
                Content = new StringContent(isRelease ? releaseJson : commitJson)
            });
        }
    }
}
