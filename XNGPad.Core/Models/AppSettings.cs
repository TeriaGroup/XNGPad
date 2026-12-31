namespace XNGPad.Core.Models;

public sealed class AppSettings
{
    public int Port { get; set; } = Constants.Port;
    public string ContainerName { get; set; } = Constants.ContainerName;
    public string SearxngUrl { get; set; } = Constants.DefaultSearxngUrl;
    public string? OpenCodeConfigPath { get; set; }
    public string Language { get; set; } = "";
    public List<string> HiddenMcpIds { get; set; } = [];
    public List<string> UsedMcpIds { get; set; } = [];
    public string? KompasInstallDir { get; set; }
    public string? MatlabInstallDir { get; set; }

    // Proxy. When enabled, HTTP(S)_PROXY / ALL_PROXY / NO_PROXY are applied to
    // every component XNGPad starts and to every MCP node in OpenCode.
    public bool ProxyEnabled { get; set; }
    public string ProxyUrl { get; set; } = "";
    public string ProxyUsername { get; set; } = "";
    public string ProxyPassword { get; set; } = "";
    public string ProxyBypass { get; set; } = "";

    // OwnApi / DeepSeek bridge.
    public string? OwnApiDir { get; set; }
    public string? OwnApiSourceDir { get; set; }
    public int OwnApiPort { get; set; } = 8000;

    // Egress rotator (local proxy that OpenCode and OwnApi use instead of a
    // single fixed proxy).  Free exits are WARP/Tor/custom proxy lists.
    public bool EgressEnabled { get; set; }
    public int EgressPort { get; set; } = 18087;
    public int EgressControlPort { get; set; } = 18088;
    public List<string> EgressProxies { get; set; } = [];
    public List<string> EgressProxyListUrls { get; set; } = [];
    public string EgressTorSocks { get; set; } = "";
    public string EgressWarpSocks { get; set; } = "127.0.0.1:40000";
    public string EgressWarpCommand { get; set; } = "";
    public bool EgressAutoRotate { get; set; } = true;
    public bool EgressAutoContinue { get; set; } = true;

    // Mobile phone exit: USB tethering adapter + ADB airplane-mode toggle.
    public bool EgressPhoneEnabled { get; set; }
    public string EgressPhoneAdbPath { get; set; } = "";
    public string EgressPhoneSerial { get; set; } = "";
    public string EgressPhoneLocalIp { get; set; } = "";
    public int EgressPhoneOfflineSeconds { get; set; } = 5;
    public int EgressPhoneOnlineTimeoutSeconds { get; set; } = 45;
    // Daily mobile traffic budget through the phone, in megabytes (0 = no limit).
    public int EgressPhoneDailyLimitMb { get; set; } = 0;
    // Order in which exits are tried: phone, warp, tor, proxies.
    public List<string> EgressExitOrder { get; set; } = ["phone", "warp", "tor", "proxies"];
    // Watchdog interval in seconds (0 disables failover on a dead exit).
    public int EgressHealthCheckSeconds { get; set; } = 60;
    // Guard continuation overrides. Empty model = take "model" from opencode.json.
    public string EgressContinueModel { get; set; } = "";
    public string EgressContinueAgent { get; set; } = "";
    // Manual exit preference: empty = follow exit order, otherwise warp/tor/proxies/phone.
    public string EgressPreferredExit { get; set; } = "";
    // Periodic rotation in minutes (0 = off) and hourly rotation cap (0 = unlimited).
    public int EgressRotateIntervalMinutes { get; set; } = 0;
    public int EgressMaxRotationsPerHour { get; set; } = 0;
    // Windows tray notifications about IP changes, limits and failed services.
    public bool EgressNotify { get; set; } = true;
    // Keep system/other-app traffic on the wired adapter when the phone is tethered.
    public bool EgressPreferWiredForSystem { get; set; } = true;
    // Interface metric assigned to the RNDIS adapter to keep wired traffic first.
    public int EgressPhoneInterfaceMetric { get; set; } = 600;

    public int ResolvedEgressPort() => EgressPort is > 0 and <= 65535 ? EgressPort : 18087;

    public int ResolvedEgressControlPort() => EgressControlPort is > 0 and <= 65535 ? EgressControlPort : 18088;

    public string ResolvedUrl()
    {
        var url = string.IsNullOrWhiteSpace(SearxngUrl)
            ? $"http://127.0.0.1:{Port}"
            : SearxngUrl.Trim();
        return url.TrimEnd('/');
    }

    public string ResolvedContainerName()
    {
        var name = string.IsNullOrWhiteSpace(ContainerName) ? Constants.ContainerName : ContainerName.Trim();
        return name;
    }

    public int ResolvedPort()
    {
        return Port is > 0 and <= 65535 ? Port : Constants.Port;
    }

    public int ResolvedOwnApiPort()
    {
        return OwnApiPort is > 0 and <= 65535 ? OwnApiPort : 8000;
    }

    public AppSettings WithEditor(int port, string containerName, string searxngUrl, string? openCodeConfigPath, string language)
    {
        var copy = Clone();
        copy.Port = port;
        copy.ContainerName = containerName;
        copy.SearxngUrl = searxngUrl;
        copy.OpenCodeConfigPath = openCodeConfigPath;
        copy.Language = language;
        return copy;
    }

    public AppSettings WithProxy(bool enabled, string url, string username, string password, string bypass)
    {
        var copy = Clone();
        copy.ProxyEnabled = enabled;
        copy.ProxyUrl = url;
        copy.ProxyUsername = username;
        copy.ProxyPassword = password;
        copy.ProxyBypass = bypass;
        return copy;
    }

    public AppSettings Clone()
    {
        return new AppSettings
        {
            Port = Port,
            ContainerName = ContainerName,
            SearxngUrl = SearxngUrl,
            OpenCodeConfigPath = OpenCodeConfigPath,
            Language = Language,
            HiddenMcpIds = [.. HiddenMcpIds ?? []],
            UsedMcpIds = [.. UsedMcpIds ?? []],
            KompasInstallDir = KompasInstallDir,
            MatlabInstallDir = MatlabInstallDir,
            ProxyEnabled = ProxyEnabled,
            ProxyUrl = ProxyUrl ?? "",
            ProxyUsername = ProxyUsername ?? "",
            ProxyPassword = ProxyPassword ?? "",
            ProxyBypass = ProxyBypass ?? "",
            OwnApiDir = OwnApiDir,
            OwnApiSourceDir = OwnApiSourceDir,
            OwnApiPort = OwnApiPort,
            EgressEnabled = EgressEnabled,
            EgressPort = EgressPort,
            EgressControlPort = EgressControlPort,
            EgressProxies = [.. EgressProxies ?? []],
            EgressProxyListUrls = [.. EgressProxyListUrls ?? []],
            EgressTorSocks = EgressTorSocks ?? "",
            EgressWarpSocks = EgressWarpSocks ?? "",
            EgressWarpCommand = EgressWarpCommand ?? "",
            EgressAutoRotate = EgressAutoRotate,
            EgressAutoContinue = EgressAutoContinue,
            EgressPhoneEnabled = EgressPhoneEnabled,
            EgressPhoneAdbPath = EgressPhoneAdbPath ?? "",
            EgressPhoneSerial = EgressPhoneSerial ?? "",
            EgressPhoneLocalIp = EgressPhoneLocalIp ?? "",
            EgressPhoneOfflineSeconds = EgressPhoneOfflineSeconds,
            EgressPhoneOnlineTimeoutSeconds = EgressPhoneOnlineTimeoutSeconds,
            EgressPhoneDailyLimitMb = EgressPhoneDailyLimitMb,
            EgressExitOrder = [.. (EgressExitOrder ?? [])],
            EgressPreferWiredForSystem = EgressPreferWiredForSystem,
            EgressPhoneInterfaceMetric = EgressPhoneInterfaceMetric,
            EgressHealthCheckSeconds = EgressHealthCheckSeconds,
            EgressContinueModel = EgressContinueModel ?? "",
            EgressContinueAgent = EgressContinueAgent ?? "",
            EgressPreferredExit = EgressPreferredExit ?? "",
            EgressRotateIntervalMinutes = EgressRotateIntervalMinutes,
            EgressMaxRotationsPerHour = EgressMaxRotationsPerHour,
            EgressNotify = EgressNotify
        };
    }
}
