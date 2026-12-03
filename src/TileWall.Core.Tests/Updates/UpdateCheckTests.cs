using System.Net;
using System.Text;
using TileWall.Core.Updates;
using Xunit;

namespace TileWall.Core.Tests.Updates;

public sealed class UpdateCheckTests
{
    [Theory]
    [InlineData("V1.64", "1.6.4.0")]
    [InlineData("V1.70", "1.7.0.0")]
    [InlineData("V1.100", "1.10.0.0")]
    [InlineData("V0.03", "0.0.3.0")]
    [InlineData("V65535.655359", "65535.65535.9.0")]
    [InlineData("V65536.01", null)]
    [InlineData("V1.655360", null)]
    [InlineData("V1.064", null)]
    [InlineData("v1.64", null)]
    [InlineData("V1.64Preview", null)]
    [InlineData("V1.64/../other", null)]
    [InlineData(null, null)]
    public void OfficialTagRoundTrips(string? tag, string? version)
    {
        Assert.Equal(version, GitHubReleaseUpdate.ParseTag(tag)?.ToString());
        Assert.Equal(version is null ? null : $"https://github.com/GitRuozhi/TileWall/releases/tag/{tag}",
            GitHubReleaseUpdate.ReleasePage(tag)?.AbsoluteUri);
    }

    [Theory]
    [InlineData("V1.70", "1.6.9.0", true)]
    [InlineData("V1.70", "1.7.0.0", false)]
    [InlineData("V1.70", "1.7.0.1", false)]
    [InlineData("V1.99", "1.10.0.0", false)]
    [InlineData("V2.00", "1.99.9.0", true)]
    public async Task GitHubComparesFourNumericComponents(string tag, string fileVersion, bool newer)
    {
        using var client = CreateClient(new StringContent($$"""{"tag_name":"{{tag}}","draft":false,"prerelease":false}"""));
        var result = await GitHubReleaseUpdate.CheckAsync(client, Version.Parse(fileVersion), CancellationToken.None);
        Assert.Equal(newer ? new UpdateNotice(UpdateChannel.GitHub, tag) : null, result);
    }

    [Theory]
    [InlineData("{\"tag_name\":\"V9.99\"}", HttpStatusCode.Forbidden)]
    [InlineData("{\"tag_name\":\"V9.99\",\"prerelease\":true}", HttpStatusCode.OK)]
    [InlineData("{\"tag_name\":\"V9.99\",\"draft\":true}", HttpStatusCode.OK)]
    [InlineData("{\"tag_name\":1}", HttpStatusCode.OK)]
    [InlineData("{", HttpStatusCode.OK)]
    public async Task GitHubIgnoresFailedOrInvalidMetadata(string body, HttpStatusCode status)
    {
        using var client = CreateClient(new StringContent(body), status);
        Assert.Null(await GitHubReleaseUpdate.CheckAsync(client, new Version(1, 6, 4, 0), CancellationToken.None));
    }

    [Fact]
    public async Task GitHubBoundsChunkedResponseWithoutContentLength()
    {
        var payload = Encoding.UTF8.GetBytes("{\"tag_name\":\"V9.99\"}" + new string(' ', GitHubReleaseUpdate.MaxResponseBytes));
        using var stream = new NonSeekableStream(payload);
        using var content = new StreamContent(stream);
        Assert.Null(content.Headers.ContentLength);
        using var client = CreateClient(content);
        Assert.Null(await GitHubReleaseUpdate.CheckAsync(client, new Version(1, 6, 4, 0), CancellationToken.None));
        Assert.Equal(GitHubReleaseUpdate.MaxResponseBytes + 1L, stream.BytesRead);
    }

    [Fact]
    public void ChannelRequiresTheStoreSignatureAndMainPackageFamily()
    {
        Assert.Equal(UpdateChannel.GitHub, UpdateCheck.ChannelFor(hasPackageIdentity: false));
        Assert.Equal(UpdateChannel.MicrosoftStore, UpdateCheck.ChannelFor(true, true, UpdateCheck.StorePackageFamily));
        Assert.Null(UpdateCheck.ChannelFor(true, false, UpdateCheck.StorePackageFamily));
        Assert.Null(UpdateCheck.ChannelFor(true, true, "DifferentPackage"));
    }

    [Fact]
    public void StoreReportsOnlyTheMainPackageUpdate()
    {
        Assert.Null(UpdateCheck.StoreNotice([]));
        Assert.Null(UpdateCheck.StoreNotice([("OptionalPackage", false), (UpdateCheck.StorePackageFamily, true)]));
        Assert.Equal(new UpdateNotice(UpdateChannel.MicrosoftStore),
            UpdateCheck.StoreNotice([("OptionalPackage", false), (UpdateCheck.StorePackageFamily, false)]));
    }

    [Fact]
    public async Task CancelingDuringStartupDelayDoesNotStartTheQuery()
    {
        using var request = new CancellationTokenSource();
        var queried = false;
        var work = UpdateCheck.AfterDelayAsync(UpdateCheck.StartupDelay, _ =>
        {
            queried = true;
            return Task.FromResult<UpdateNotice?>(new UpdateNotice(UpdateChannel.MicrosoftStore));
        }, request.Token);

        Assert.False(work.IsCompleted);
        Assert.False(queried);
        request.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.False(queried);
    }

    [Fact]
    public async Task AQueryResultThatArrivesAfterCancellationIsIgnored()
    {
        using var request = new CancellationTokenSource();
        var unfinishedQuery = new TaskCompletionSource<UpdateNotice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = UpdateCheck.AfterDelayAsync(TimeSpan.Zero, _ => unfinishedQuery.Task, request.Token);

        request.Cancel();
        unfinishedQuery.SetResult(new UpdateNotice(UpdateChannel.GitHub, "V1.70"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
    }

    private static HttpClient CreateClient(HttpContent content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(new ReleaseResponse(content, status));

    private sealed class ReleaseResponse(HttpContent content, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(GitHubReleaseUpdate.LatestRelease, request.RequestUri);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        internal long BytesRead { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing && CanRead) BytesRead = Position;
            base.Dispose(disposing);
        }
    }
}
