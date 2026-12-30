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
}
