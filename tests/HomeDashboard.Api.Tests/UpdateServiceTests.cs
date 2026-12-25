using System.Net;
using HomeDashboard.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeDashboard.Api.Tests;

public sealed class UpdateServiceTests
{
    [Fact]
    public async Task Update_check_flags_available_when_head_revision_differs()
    {
        var service = CreateUpdateService("""{"sha":"abc123def456","commit":{"committer":{"date":"2026-12-25T10:00:00Z"}}}""");

        var status = await service.CheckNowAsync(CancellationToken.None);

        Assert.True(status.UpdateAvailable);
        Assert.Equal("abc123def456", status.LatestRevision);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero), status.LatestCommitAt);
        Assert.Null(status.Error);
    }

    [Fact]
    public async Task Update_check_reports_error_when_github_is_unreachable()
    {
        var service = CreateUpdateService("""{"unexpected": true}""", statusCode: HttpStatusCode.InternalServerError);

        var status = await service.CheckNowAsync(CancellationToken.None);

        Assert.False(status.UpdateAvailable);
        Assert.NotNull(status.Error);
    }

    private static UpdateService CreateUpdateService(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        var handler = new StubHttpHandler(json, statusCode);
        var factory = new StubHttpClientFactory(new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") });
        return new UpdateService(factory,
            Options.Create(new UpdateOptions { Repository = "TrapEmAll/HomeDashboard", Branch = "main" }),
            NullLogger<UpdateService>.Instance);
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHttpHandler(string json, HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(statusCode) { Content = new StringContent(json) });
    }
}
