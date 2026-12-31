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
        {"name": "XNGPad.exe", "browser_download_url": "https://example.com/XNGPad.exe"}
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
}
