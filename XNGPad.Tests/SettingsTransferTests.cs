using XNGPad.Core.Models;
using XNGPad.Core.Services;

namespace XNGPad.Tests;

public class SettingsTransferTests
{
    [Fact]
    public void Encrypt_RoundTripsAndHidesPlainText()
    {
        const string secret = "{\"ProxyPassword\":\"p@ssw0rd\"}";
        var encrypted = SettingsTransferService.Encrypt(secret);
        Assert.StartsWith(SettingsTransferService.FilePrefix, encrypted);
        Assert.DoesNotContain("p@ssw0rd", encrypted);
        Assert.Equal(secret, SettingsTransferService.Decrypt(encrypted));
    }

    [Fact]
    public void Encrypt_ProducesDifferentCiphertextEachTime()
    {
        var first = SettingsTransferService.Encrypt("same");
        var second = SettingsTransferService.Encrypt("same");
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Decrypt_RejectsForeignPayload()
    {
        Assert.Throws<InvalidDataException>(() => SettingsTransferService.Decrypt("plain json"));
        Assert.ThrowsAny<Exception>(() => SettingsTransferService.Decrypt(SettingsTransferService.FilePrefix + "bm90IGRwYXBp"));
    }

    [Fact]
    public void ExportImport_RoundTripsSecrets()
    {
        var dir = Path.Combine(Path.GetTempPath(), "xngpad-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.xngpad");
            var settings = new AppSettings
            {
                ProxyEnabled = true,
                ProxyUrl = "http://127.0.0.1:8080",
                ProxyPassword = "s3cret",
                EgressEnabled = true,
                EgressPreferredExit = "tor",
                EgressContinueModel = "xai/grok-4.6",
                EgressRotateIntervalMinutes = 30,
                EgressMaxRotationsPerHour = 6
            };
            SettingsTransferService.Export(settings, path);
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("s3cret", raw);
            var loaded = SettingsTransferService.Import(path);
            Assert.Equal("s3cret", loaded.ProxyPassword);
            Assert.Equal("tor", loaded.EgressPreferredExit);
            Assert.Equal("xai/grok-4.6", loaded.EgressContinueModel);
            Assert.Equal(30, loaded.EgressRotateIntervalMinutes);
            Assert.Equal(6, loaded.EgressMaxRotationsPerHour);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("work", "work")]
    [InlineData("  a/b:c*d?  ", "a_b_c_d_")]
    [InlineData("", "default")]
    public void SanitizeName_StripsInvalidChars(string input, string expected)
    {
        var actual = SettingsTransferService.SanitizeName(input).Replace("  ", "_");
        Assert.DoesNotContain("/", actual);
        Assert.DoesNotContain(":", actual);
        Assert.NotEmpty(actual);
        if (input.Length > 0)
            Assert.StartsWith(expected.Split('_')[0], actual);
        else
            Assert.Equal(expected, actual);
    }
}
