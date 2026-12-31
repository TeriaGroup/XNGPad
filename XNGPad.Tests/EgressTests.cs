using System.Text.Json;
using XNGPad.Core.Models;
using XNGPad.Core.Services;

namespace XNGPad.Tests;

public class EgressTests
{
    [Fact]
    public void EgressEnabled_RoutesThroughLocalSidecar()
    {
        var settings = new AppSettings
        {
            EgressEnabled = true,
            EgressPort = 43001,
            ProxyEnabled = true,
            ProxyUrl = "http://127.0.0.1:9999"
        };

        var env = ProxyConfig.EnvironmentVariables(settings);

        Assert.Equal("http://127.0.0.1:43001", env["HTTPS_PROXY"]);
        Assert.Equal(env["HTTPS_PROXY"], env["ALL_PROXY"]);
        Assert.Contains("127.0.0.1", env["NO_PROXY"]);
        Assert.Contains("localhost", env["NO_PROXY"]);
    }

    [Fact]
    public void EgressDisabled_KeepsSingleProxyBehaviour()
    {
        var settings = new AppSettings
        {
            EgressEnabled = false,
            ProxyEnabled = true,
            ProxyUrl = "http://127.0.0.1:7890"
        };

        var env = ProxyConfig.EnvironmentVariables(settings);

        Assert.Equal("http://127.0.0.1:7890", env["HTTPS_PROXY"]);
    }

    [Fact]
    public void BuildConfigJson_CarriesProxiesPortsAndLists()
    {
        var settings = new AppSettings
        {
            EgressEnabled = true,
            EgressPort = 43011,
            EgressControlPort = 43012,
            EgressProxies = ["socks5://user:pass@10.0.0.1:1080", "http://10.0.0.2:8080"],
            EgressTorSocks = "127.0.0.1:9050",
            EgressWarpSocks = "127.0.0.1:40000",
            EgressWarpCommand = "warp-cli disconnect && warp-cli connect"
        };

        var json = EgressService.BuildConfigJson(settings, "token123");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(43011, root.GetProperty("listen_port").GetInt32());
        Assert.Equal(43012, root.GetProperty("control_port").GetInt32());
        Assert.Equal("token123", root.GetProperty("control_token").GetString());
        Assert.Equal(2, root.GetProperty("proxies").GetArrayLength());
        Assert.True(root.GetProperty("use_tor").GetBoolean());
        Assert.Equal("127.0.0.1:9050", root.GetProperty("tor_socks").GetString());
        Assert.Equal("127.0.0.1:40000", root.GetProperty("warp_socks").GetString());
        Assert.Equal("warp-cli disconnect && warp-cli connect", root.GetProperty("warp_command").GetString());
        Assert.True(root.GetProperty("proxy_list_urls").GetArrayLength() > 0);
        Assert.True(root.GetProperty("auto_rotate").GetBoolean());
        Assert.True(root.GetProperty("auto_continue").GetBoolean());
        var watch = root.GetProperty("watch_logs");
        Assert.Equal(2, watch.GetArrayLength());
        Assert.Contains("opencode.log", watch[0].GetString());
        Assert.Contains("ownapi.log", watch[1].GetString());
        Assert.True(root.GetProperty("max_continue_attempts").GetInt32() > 0);
    }

    [Fact]
    public void BuildConfigJson_CarriesPhoneExit()
    {
        var settings = new AppSettings
        {
            EgressEnabled = true,
            EgressPhoneEnabled = true,
            EgressPhoneAdbPath = @"C:\Android\Sdk\platform-tools\adb.exe",
            EgressPhoneSerial = "SERIAL123",
            EgressPhoneLocalIp = "192.168.61.95",
            EgressPhoneOfflineSeconds = 6,
            EgressPhoneOnlineTimeoutSeconds = 60,
            EgressPhoneDailyLimitMb = 500
        };

        using var doc = JsonDocument.Parse(EgressService.BuildConfigJson(settings, "t"));
        var phone = doc.RootElement.GetProperty("phone");
        Assert.True(phone.GetProperty("enabled").GetBoolean());
        Assert.Equal(@"C:\Android\Sdk\platform-tools\adb.exe", phone.GetProperty("adb_path").GetString());
        Assert.Equal("SERIAL123", phone.GetProperty("serial").GetString());
        Assert.Equal("192.168.61.95", phone.GetProperty("local_ip").GetString());
        Assert.Equal(6, phone.GetProperty("offline_seconds").GetInt32());
        Assert.Equal(60, phone.GetProperty("online_timeout").GetInt32());
        Assert.Equal(500L * 1024 * 1024, phone.GetProperty("limit_bytes").GetInt64());
        Assert.Equal(80, phone.GetProperty("warn_percent").GetInt32());
        Assert.True(phone.GetProperty("airplane_toggle").GetBoolean());
        var copy = settings.Clone();
        Assert.True(copy.EgressPhoneEnabled);
        Assert.Equal("SERIAL123", copy.EgressPhoneSerial);
        Assert.Equal(60, copy.EgressPhoneOnlineTimeoutSeconds);
        Assert.Equal(500, copy.EgressPhoneDailyLimitMb);
    }

    [Fact]
    public void BuildConfigJson_CarriesExitOrderAndWiredPreference()
    {
        var settings = new AppSettings
        {
            EgressEnabled = true,
            EgressExitOrder = ["warp", "phone"],
            EgressPreferWiredForSystem = true,
            EgressPhoneInterfaceMetric = 700
        };

        using var doc = JsonDocument.Parse(EgressService.BuildConfigJson(settings, "t"));
        var order = doc.RootElement.GetProperty("exit_order")
            .EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(["warp", "phone"], order);
        var copy = settings.Clone();
        Assert.Equal(["warp", "phone"], copy.EgressExitOrder);
        Assert.True(copy.EgressPreferWiredForSystem);
        Assert.Equal(700, copy.EgressPhoneInterfaceMetric);
    }

    [Fact]
    public void NormalizeExitOrder_RejectsUnknownAndKeepsDefaults()
    {
        Assert.Equal("phone, warp, tor, proxies",
            EgressService.NormalizeExitOrderText("phone; bogus proxy, warp, tor, proxies, phone"));
        Assert.Equal("phone, warp, tor, proxies", EgressService.NormalizeExitOrderText("   "));
        Assert.Equal(["warp", "phone"], EgressService.NormalizeExitOrder(["warp", "phone", "nope"]));
    }

    [Fact]
    public void BuildConfigJson_CarriesHealthCheckInterval()
    {
        var settings = new AppSettings { EgressEnabled = true, EgressHealthCheckSeconds = 45 };
        using var doc = JsonDocument.Parse(EgressService.BuildConfigJson(settings, "t"));
        Assert.Equal(45, doc.RootElement.GetProperty("health_check_seconds").GetInt32());
        Assert.Equal(45, settings.Clone().EgressHealthCheckSeconds);

        settings.EgressHealthCheckSeconds = 0;
        using var offDoc = JsonDocument.Parse(EgressService.BuildConfigJson(settings, "t"));
        Assert.Equal(0, offDoc.RootElement.GetProperty("health_check_seconds").GetInt32());
    }

    [Fact]
    public void BuildConfigJson_PhoneLimitZeroMeansUnlimited()
    {
        var settings = new AppSettings { EgressEnabled = true, EgressPhoneEnabled = true };
        using var doc = JsonDocument.Parse(EgressService.BuildConfigJson(settings, "t"));
        Assert.Equal(0, doc.RootElement.GetProperty("phone").GetProperty("limit_bytes").GetInt64());
    }

    [Fact]
    public void BuildConfigJson_RespectsGuardToggles()
    {
        var settings = new AppSettings
        {
            EgressAutoRotate = false,
            EgressAutoContinue = false
        };

        using var doc = JsonDocument.Parse(EgressService.BuildConfigJson(settings, "t"));
        var root = doc.RootElement;

        Assert.False(root.GetProperty("auto_rotate").GetBoolean());
        Assert.False(root.GetProperty("auto_continue").GetBoolean());
    }

    [Fact]
    public void Clone_KeepsEgressSettings()
    {
        var settings = new AppSettings
        {
            EgressEnabled = true,
            EgressPort = 43021,
            EgressControlPort = 43022,
            EgressProxies = ["socks5://10.0.0.1:1080"],
            EgressProxyListUrls = ["https://example.com/list.txt"],
            EgressTorSocks = "127.0.0.1:9050",
            EgressWarpSocks = "127.0.0.1:40000",
            EgressWarpCommand = "warp-cli disconnect",
            EgressAutoRotate = false,
            EgressAutoContinue = false
        };

        var copy = settings.Clone();

        Assert.True(copy.EgressEnabled);
        Assert.Equal(43021, copy.EgressPort);
        Assert.Equal(43022, copy.EgressControlPort);
        Assert.Equal(["socks5://10.0.0.1:1080"], copy.EgressProxies);
        Assert.Equal(["https://example.com/list.txt"], copy.EgressProxyListUrls);
        Assert.Equal("127.0.0.1:9050", copy.EgressTorSocks);
        Assert.Equal("127.0.0.1:40000", copy.EgressWarpSocks);
        Assert.Equal("warp-cli disconnect", copy.EgressWarpCommand);
        Assert.False(copy.EgressAutoRotate);
        Assert.False(copy.EgressAutoContinue);
    }

    [Fact]
    public void EnsureScripts_ExtractsSidecar()
    {
        var script = EgressService.EnsureScripts();

        Assert.True(File.Exists(script));
        var text = File.ReadAllText(script);
        Assert.Contains("class ExitPool", text);
        Assert.Contains("CONNECT", text);
        Assert.Contains("LimitGuard", text);
        Assert.Contains("warp_socks", text);
        Assert.Contains("prepare_entry", text);

        var guard = Path.Combine(Path.GetDirectoryName(script)!, "limit_guard.py");
        Assert.True(File.Exists(guard));
        var guardText = File.ReadAllText(guard);
        Assert.Contains("def detect_limit", guardText);
        Assert.Contains("Free usage limit reached", guardText);
    }

    [Fact]
    public void BuildTorrc_ConfiguresSocksControlPortAndWarpUpstream()
    {
        var settings = new AppSettings
        {
            EgressTorSocks = "127.0.0.1:9050",
            EgressWarpSocks = "127.0.0.1:40000"
        };

        var torrc = EgressService.BuildTorrc(settings, 9050, out var controlPort);

        Assert.Equal(9051, controlPort);
        Assert.Contains("SocksPort 127.0.0.1:9050", torrc);
        Assert.Contains("ControlPort 127.0.0.1:9051", torrc);
        Assert.Contains("CookieAuthentication 0", torrc);
        Assert.Contains("Log notice file tor.log", torrc);
        Assert.Contains("Socks5Proxy 127.0.0.1:40000", torrc);
        Assert.Contains("DataDirectory \"", torrc);
        Assert.Contains("GeoIPFile \"", torrc);
        // Windows path separators must be doubled in torrc quotes.
        Assert.Contains("\\\\", torrc);
    }

    [Fact]
    public void BuildTorrc_MovesControlPortWhenSocksUses9051()
    {
        var settings = new AppSettings { EgressTorSocks = "127.0.0.1:9051" };

        var torrc = EgressService.BuildTorrc(settings, 9051, out var controlPort);

        Assert.Equal(9052, controlPort);
        Assert.Contains("ControlPort 127.0.0.1:9052", torrc);
    }

    [Fact]
    public void BuildConfigJson_CarriesGuardAndTorSettings()
    {
        var settings = new AppSettings
        {
            EgressEnabled = true,
            EgressTorSocks = "127.0.0.1:9050",
            EgressExitOrder = ["warp", "tor", "proxies"]
        };

        using var doc = JsonDocument.Parse(EgressService.BuildConfigJson(settings, "t"));
        var root = doc.RootElement;

        Assert.Equal(9051, root.GetProperty("tor_control_port").GetInt32());
        Assert.Equal(25, root.GetProperty("tor_wait_seconds").GetInt32());
        Assert.Equal(20, root.GetProperty("guard_dedupe_seconds").GetInt32());
        Assert.True(root.TryGetProperty("opencode_model", out _));
    }

    [Fact]
    public void ReadOpenCodeModel_ReadsModelFromConfig()
    {
        var temp = Path.Combine(Path.GetTempPath(), "xngpad-model-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(temp, "{\"model\": \"xai/grok-4.6\", \"provider\": {}}");
            var settings = new AppSettings { OpenCodeConfigPath = temp };
            Assert.Equal("xai/grok-4.6", EgressService.ReadOpenCodeModel(settings));
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }

        var missing = new AppSettings { OpenCodeConfigPath = temp + ".missing" };
        Assert.Equal("", EgressService.ReadOpenCodeModel(missing));
    }

    [Fact]
    public void FindOpenCodeDesktop_NeverReturnsConsoleCli()
    {
        var desktop = InstallService.FindOpenCodeDesktop();
        if (desktop == null)
            return;
        var name = Path.GetFileName(desktop);
        Assert.NotEqual("opencode-cli.exe", name, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(name.ToLowerInvariant(), new[] { "opencode-desktop.exe", "opencode.exe" });
    }

    [Theory]
    [InlineData("Authorization: Bearer abcdefghijklmnop", "abcdefghijklmnop")]
    [InlineData("api_key=sk-1234567890abcdefgh", "sk-1234567890abcdefgh")]
    [InlineData("https://user:supersecret@example.com/path", "supersecret")]
    [InlineData("token: ghp_1234567890abcdef", "ghp_1234567890abcdef")]
    [InlineData("Cookie: session=verysecretvalue", "verysecretvalue")]
    public void LogRedaction_MasksSecrets(string line, string secret)
    {
        var redacted = LogRedaction.Redact(line);
        Assert.DoesNotContain(secret, redacted);
        Assert.Contains("***", redacted);
    }

    [Fact]
    public void LogRedaction_KeepsOrdinaryText()
    {
        const string line = "egress started on 127.0.0.1:18087, exit warp";
        Assert.Equal(line, LogRedaction.Redact(line));
    }


    [Fact]
    public void ResolveContinueModel_PrefersExplicitSetting()
    {
        var explicitModel = new AppSettings { EgressContinueModel = "  openai/gpt-5  " };
        Assert.Equal("openai/gpt-5", EgressService.ResolveContinueModel(explicitModel));
        var fallback = new AppSettings { EgressContinueModel = "" };
        Assert.NotNull(EgressService.ResolveContinueModel(fallback));
    }

    [Theory]
    [InlineData("warp", "warp")]
    [InlineData(" TOR ", "tor")]
    [InlineData("proxies", "proxies")]
    [InlineData("phone", "phone")]
    [InlineData("bogus", "")]
    [InlineData(null, "")]
    public void NormalizePreferredExit_AcceptsKnownExits(string? input, string expected)
    {
        Assert.Equal(expected, EgressService.NormalizePreferredExit(input));
    }

    [Fact]
    public void BuildConfigJson_IncludesGuardAndRotationPolicy()
    {
        var settings = new AppSettings
        {
            EgressEnabled = true,
            EgressContinueModel = "xai/grok-4.6",
            EgressContinueAgent = "build",
            EgressPreferredExit = "tor",
            EgressRotateIntervalMinutes = 15,
            EgressMaxRotationsPerHour = 4
        };
        using var doc = JsonDocument.Parse(EgressService.BuildConfigJson(settings, "tok"));
        var root = doc.RootElement;
        Assert.Equal("xai/grok-4.6", root.GetProperty("opencode_model").GetString());
        Assert.Equal("build", root.GetProperty("opencode_agent").GetString());
        Assert.Equal("tor", root.GetProperty("preferred_exit").GetString());
        Assert.Equal(900, root.GetProperty("rotate_interval_seconds").GetInt32());
        Assert.Equal(4, root.GetProperty("max_rotations_per_hour").GetInt32());
    }
}
