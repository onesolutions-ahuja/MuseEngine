using Microsoft.Extensions.Configuration;
using Platform.Modules.Assets;

namespace Platform.Tests;

/// <summary>
/// The assets library's pure rules, without a database: which types
/// it stores, how it names files on disk, and where the files live.
/// The database round trip is covered by AssetsDbTests.
/// </summary>
public sealed class AssetsTests
{
    [Theory]
    [InlineData("image/png", "logo.png", "image/png")]
    [InlineData("image/jpeg", "photo.jpg", "image/jpeg")]
    [InlineData("image/jpeg", "photo.jpeg", "image/jpeg")]
    [InlineData("image/gif", "anim.gif", "image/gif")]
    [InlineData("image/webp", "shot.webp", "image/webp")]
    [InlineData("image/svg+xml", "icon.svg", "image/svg+xml")]
    public void ResolveMimeType_AllowedTypes_AreAccepted(string? contentType, string fileName, string expected)
    {
        Assert.Equal(expected, AssetsService.ResolveMimeType(contentType, fileName));
    }

    [Fact]
    public void ResolveMimeType_UnknownContentType_FallsBackToExtension()
    {
        // The browser's content type is a hint, not the truth: a PNG
        // with no (or a wrong) content type is still a PNG.
        Assert.Equal("image/png", AssetsService.ResolveMimeType(null, "logo.png"));
        Assert.Equal("image/png", AssetsService.ResolveMimeType("application/octet-stream", "logo.png"));
    }

    [Theory]
    [InlineData("application/octet-stream", "setup.exe")]
    [InlineData("application/x-msdownload", "setup.exe")]
    [InlineData("application/zip", "files.zip")]
    [InlineData("text/html", "page.html")]
    [InlineData(null, "noextension")]
    public void ResolveMimeType_DisallowedTypes_AreRefused(string? contentType, string fileName)
    {
        Assert.Null(AssetsService.ResolveMimeType(contentType, fileName));
    }

    [Fact]
    public void StorageKeyFor_UsesGeneratedName_NeverTheUploadedName()
    {
        var tenantId = Guid.NewGuid();
        var assetId = Guid.NewGuid();

        // Even a hostile file name lands as a plain generated name
        // under the tenant folder — no "..", no second extension.
        Assert.Equal($"{tenantId:D}/{assetId:D}.png", AssetsService.StorageKeyFor(tenantId, assetId, "image/png"));
        Assert.Equal($"{tenantId:D}/{assetId:D}.jpg", AssetsService.StorageKeyFor(tenantId, assetId, "image/jpeg"));
    }

    [Fact]
    public void MaxFileSize_IsTenMegabytes()
    {
        Assert.Equal(10L * 1024 * 1024, AssetsService.MaxFileSizeBytes);
    }

    [Fact]
    public void ResolveRootPath_UsesConfiguration_OrDefaultsToAssets()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Assets:RootPath"] = "/tmp/test-assets" })
            .Build();
        Assert.Equal("/tmp/test-assets", AssetsService.ResolveRootPath(configured));

        var empty = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        Assert.EndsWith("assets", AssetsService.ResolveRootPath(empty));
    }
}
