using System.Net;
using SteamKit2;
using WorkshopVault.Core;
using Xunit;

namespace WorkshopVault.Tests;

public sealed class WorkshopErrorTests
{
    [Theory]
    [InlineData(EResult.FileNotFound, false, WorkshopErrorKind.NotFound)]
    [InlineData(EResult.AccessDenied, true, WorkshopErrorKind.RequiresLogin)]
    [InlineData(EResult.AccessDenied, false, WorkshopErrorKind.AccessDenied)]
    [InlineData(EResult.Expired, false, WorkshopErrorKind.AuthExpired)]
    [InlineData(EResult.Revoked, false, WorkshopErrorKind.AuthExpired)]
    [InlineData(EResult.InvalidPassword, false, WorkshopErrorKind.AuthFailed)]
    [InlineData(EResult.RateLimitExceeded, false, WorkshopErrorKind.RateLimited)]
    [InlineData(EResult.Timeout, false, WorkshopErrorKind.Timeout)]
    public void FromSteamResult_MapsActionableKinds(EResult result, bool anon, WorkshopErrorKind expected)
    {
        var ex = WorkshopException.FromSteamResult(result, "TestOp", publishedFileId: 42, isAnonymous: anon);
        Assert.Equal(expected, ex.Kind);
        Assert.Equal((int)result, ex.SteamResultCode);
        Assert.Equal(42UL, ex.PublishedFileId);
    }

    [Fact]
    public void FromHttpStatus_MapsPurgedManifestAndRateLimit()
    {
        var purged = WorkshopException.FromHttpStatus(HttpStatusCode.NotFound, "DownloadManifest", 42, 999);
        Assert.Equal(WorkshopErrorKind.PurgedOrUnavailableManifest, purged.Kind);

        var limited = WorkshopException.FromHttpStatus(HttpStatusCode.TooManyRequests, "DownloadChunk");
        Assert.Equal(WorkshopErrorKind.RateLimited, limited.Kind);
    }

    [Fact]
    public void Constructor_RedactsUrlQueryTokens()
    {
        var ex = new WorkshopException(
            WorkshopErrorKind.NetworkError,
            "Failed fetching https://cdn.steamcontent.com/depot/1/chunk/abc?auth=SECRETTOKEN123&sig=xyz");
        Assert.DoesNotContain("SECRETTOKEN123", ex.Message);
        Assert.Contains("?[redacted]", ex.Message);
    }
}
