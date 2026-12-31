using XNGPad.Core.Services;

namespace XNGPad.Tests;

public class UpdateServiceTests
{
    private const string Release = """
    {
      "tag_name": "v9.9.9",
      "name": "XNGPad 9.9.9",
      "assets": [
        {"name": "XNGPad-portable-9.9.9.zip", "browser_download_url": "https://example.com/portable.zip"},
        {"name": "XNGPad.exe", "browser_download_url": "https://example.com/XNGPad.exe", "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}
      ]
    }
    """;

    [Theory]
    [InlineData("1.5.4", "v1.5.4", 0)]
    [InlineData("1.5.4", "1.5.5", -1)]
    [InlineData("1.5.10", "1.5.9", 1)]
    [InlineData("v2.0", "1.9.9.9", 1)]
    public void CompareVersions_OrdersNumericParts(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(UpdateService.CompareVersions(a, b)));
    }

    [Fact]
    public void SelectUpdate_FindsNewerExeAsset()
    {
        var info = UpdateService.SelectUpdate("1.5.4", Release);
        Assert.NotNull(info);
        Assert.Equal("9.9.9", info!.Version);
        Assert.Equal("XNGPad.exe", info.AssetName);
        Assert.Equal("https://example.com/XNGPad.exe", info.DownloadUrl);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", info.Sha256);
    }

    [Fact]
    public void SelectUpdate_RequiresChecksum()
    {
        const string noDigest = """
        {"tag_name": "v9.9.9", "assets": [{"name": "XNGPad.exe", "browser_download_url": "https://example.com/XNGPad.exe"}]}
        """;
        Assert.Null(UpdateService.SelectUpdate("1.0.0", noDigest));
    }

    [Fact]
    public void SelectUpdate_IgnoresSameOrOlderVersion()
    {
        Assert.Null(UpdateService.SelectUpdate("9.9.9", Release));
        Assert.Null(UpdateService.SelectUpdate("10.0.0", Release));
    }

    [Fact]
    public void SelectUpdate_ReturnsNullWithoutExeAssetOrBadJson()
    {
        const string noExe = """
        {"tag_name": "v9.9.9", "assets": [{"name": "XNGPad-portable-9.9.9.zip", "browser_download_url": "https://example.com/a.zip"}]}
        """;
        Assert.Null(UpdateService.SelectUpdate("1.0.0", noExe));
        Assert.Null(UpdateService.SelectUpdate("1.0.0", "not json"));
    }

    [Fact]
    public void TryApplyPending_SwapsExeAndStartsNewVersion()
    {
        var dir = Path.Combine(Path.GetTempPath(), "xngpad-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "XNGPad.exe");
            var update = UpdateService.UpdateFilePath(exe);
            File.WriteAllText(exe, "old");
            File.WriteAllText(update, "new");
            string? launched = null;

            var applied = UpdateService.TryApplyPending(exe, path =>
            {
                launched = path;
                return null;
            });

            Assert.True(applied);
            Assert.Equal(exe, launched);
            Assert.Equal("new", File.ReadAllText(exe));
            Assert.Equal("old", File.ReadAllText(exe + ".old"));
            Assert.False(File.Exists(update));
            Assert.False(UpdateService.TryApplyPending(exe, _ => null));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class BytesHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            };
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task DownloadAsync_RejectsWrongChecksum()
    {
        var dir = Path.Combine(Path.GetTempPath(), "xngpad-dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var body = new byte[2048];
            Random.Shared.NextBytes(body);
            var info = new UpdateInfo("9.9.9", "v9.9.9", "XNGPad.exe", "https://example.com/XNGPad.exe",
                new string('0', 64));
            using var http = new HttpClient(new BytesHandler(body));
            var target = Path.Combine(dir, "XNGPad.update.exe");
            var ok = await UpdateService.DownloadAsync(http, info, target);
            Assert.False(ok);
            Assert.False(File.Exists(target));
            Assert.False(File.Exists(target + ".part"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadAsync_AcceptsMatchingChecksum()
    {
        var dir = Path.Combine(Path.GetTempPath(), "xngpad-dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var body = new byte[4096];
            Random.Shared.NextBytes(body);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)).ToLowerInvariant();
            var info = new UpdateInfo("9.9.9", "v9.9.9", "XNGPad.exe", "https://example.com/XNGPad.exe", hash);
            using var http = new HttpClient(new BytesHandler(body));
            var target = Path.Combine(dir, "XNGPad.update.exe");
            var ok = await UpdateService.DownloadAsync(http, info, target);
            Assert.True(ok);
            Assert.Equal(body, File.ReadAllBytes(target));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryApplyPending_RollsBackWhenNewBuildExits()
    {
        var dir = Path.Combine(Path.GetTempPath(), "xngpad-rb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "XNGPad.exe");
            var update = UpdateService.UpdateFilePath(exe);
            File.WriteAllText(exe, "old");
            File.WriteAllText(update, "new");
            var started = 0;
            var applied = UpdateService.TryApplyPending(exe, _ =>
            {
                started++;
                return System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c exit 1",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }, TimeSpan.FromSeconds(3));
            Assert.False(applied);
            Assert.Equal(1, started);
            Assert.Equal("old", File.ReadAllText(exe));
            Assert.False(File.Exists(update));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
