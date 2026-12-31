using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XNGPad.App.Services;
using XNGPad.Core;
using XNGPad.Core.Models;
using XNGPad.Core.Services;

namespace XNGPad.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly DockerService _docker;
    private readonly SearxngService _searxng;
    private readonly OpenCodeService _opencode;
    private readonly SettingsService _settingsService;
    private readonly NodeService _node;
    private readonly InstallService _install;
    private readonly IAppDialogs _dialogs;
    private readonly DeepSeekBridgeService _deepseek;
    private readonly DependencyOrchestrator _orchestrator;
    private readonly EgressService _egress;
    private readonly INotifier? _notifier;
    private string _notifiedIp = "";
    private string _notifiedEvent = "";
    private readonly IProcessRunner _runner;
    private AppSettings _settings;
    private DockerKind _dockerKind = DockerKind.Missing;
    private SearxngKind _searxngKind = SearxngKind.Off;
    private OpenCodeKind _openCodeKind = OpenCodeKind.ConfigMissing;
    private bool _containerExists;
    private bool _wslHint;
    private bool _cliMissing;
    private bool _desktopRunning;
    private bool _registryLoaded;
    private Dictionary<string, string> _hintRu = new(StringComparer.Ordinal);
    private int _hintRuBusy;

    public MainViewModel(
        DockerService docker,
        SearxngService searxng,
        OpenCodeService opencode,
        LocalizationService loc,
        SettingsService settingsService,
        NodeService node,
        InstallService install,
        IAppDialogs dialogs,
        AppSettings settings,
        DeepSeekBridgeService deepseek,
        DependencyOrchestrator orchestrator,
        IProcessRunner runner,
        EgressService? egress = null,
        INotifier? notifier = null)
    {
        _docker = docker;
        _searxng = searxng;
        _opencode = opencode;
        Loc = loc;
        _settingsService = settingsService;
        _node = node;
        _install = install;
        _dialogs = dialogs;
        _settings = settings;
        _deepseek = deepseek;
        _orchestrator = orchestrator;
        _runner = runner;
        _egress = egress ?? new EgressService(install);
        _notifier = notifier;
        IsRu = loc.Language == "ru";
        IsEn = loc.Language == "en";
        foreach (var def in McpCatalog.All.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase))
            McpRows.Add(new McpRow(def, ToggleMcpAsync, OpenMcpGuide, SetMcpTokenAsync, MuteMcp));
        _hintRu = McpRegistry.ReadHintCache(HintCachePath);
        ApplyStatusTexts();
        RefreshInstallStatus();
    }

    public LocalizationService Loc { get; }

    public CancellationTokenSource Lifetime { get; } = new();

    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string busyText = "";
    [ObservableProperty] private string banner = "";
    [ObservableProperty] private string bannerLevel = "info";
    [ObservableProperty] private bool showDownloadNode;
    [ObservableProperty] private string dockerStatusText = "";
    [ObservableProperty] private string searxngStatusText = "";
    [ObservableProperty] private string openCodeStatusText = "";
    [ObservableProperty] private string dockerLevel = "mute";
    [ObservableProperty] private string searxngLevel = "mute";
    [ObservableProperty] private string openCodeLevel = "mute";
    [ObservableProperty] private bool showDownloadDocker;
    [ObservableProperty] private bool showStartDocker;
    [ObservableProperty] private bool showEnableSearxng;
    [ObservableProperty] private bool showDisableSearxng;
    [ObservableProperty] private bool showConnect;
    [ObservableProperty] private bool showDisconnect;
    [ObservableProperty] private bool showOpenSearxng;
    [ObservableProperty] private bool showLog;
    [ObservableProperty] private bool showDockerHint;
    [ObservableProperty] private bool isRu;
    [ObservableProperty] private bool isEn;
    [ObservableProperty] private bool isSettingsOpen;
    [ObservableProperty] private string editPort = "";
    [ObservableProperty] private string editContainerName = "";
    [ObservableProperty] private string editSearxngUrl = "";
    [ObservableProperty] private string editOpenCodePath = "";
    [ObservableProperty] private int editLanguageIndex;
    [ObservableProperty] private bool editProxyEnabled;
    [ObservableProperty] private string editProxyUrl = "";
    [ObservableProperty] private string editProxyUsername = "";
    [ObservableProperty] private string editProxyPassword = "";
    [ObservableProperty] private string editProxyBypass = "";
    [ObservableProperty] private string editOwnApiPort = "8000";
    [ObservableProperty] private bool editEgressEnabled;
    [ObservableProperty] private string editEgressPort = "18087";
    [ObservableProperty] private string editEgressProxies = "";
    [ObservableProperty] private string editEgressProxyListUrls = "";
    [ObservableProperty] private string editEgressTorSocks = "";
    [ObservableProperty] private string editEgressWarpSocks = "127.0.0.1:40000";
    [ObservableProperty] private string editEgressWarpCommand = "";
    [ObservableProperty] private bool editEgressAutoRotate = true;
    [ObservableProperty] private bool editEgressAutoContinue = true;
    [ObservableProperty] private bool editEgressPhoneEnabled;
    [ObservableProperty] private string editEgressPhoneAdbPath = "";
    [ObservableProperty] private string editEgressPhoneSerial = "";
    [ObservableProperty] private string editEgressPhoneLocalIp = "";
    [ObservableProperty] private string editEgressPhoneOfflineSeconds = "5";
    [ObservableProperty] private string editEgressPhoneOnlineTimeoutSeconds = "45";
    [ObservableProperty] private string editEgressPhoneDailyLimitMb = "0";
    [ObservableProperty] private string editEgressExitOrder = "phone, warp, tor, proxies";
    [ObservableProperty] private bool editEgressPreferWiredForSystem = true;
    [ObservableProperty] private string editEgressPhoneInterfaceMetric = "600";
    [ObservableProperty] private string editEgressHealthCheckSeconds = "60";
    [ObservableProperty] private string editEgressContinueModel = "";
    [ObservableProperty] private string editEgressContinueAgent = "";
    [ObservableProperty] private string editEgressPreferredExit = "";
    [ObservableProperty] private string editEgressRotateIntervalMinutes = "0";
    [ObservableProperty] private string editEgressMaxRotationsPerHour = "0";
    [ObservableProperty] private bool editEgressNotify = true;
    [ObservableProperty] private string egressStatusText = "";
    [ObservableProperty] private string egressLevel = "mute";
    [ObservableProperty] private string egressEventsText = "";
    [ObservableProperty] private string egressPhoneTrafficText = "";
    [ObservableProperty] private bool showEgressPhoneTraffic;
    [ObservableProperty] private bool showRotateEgress;
    [ObservableProperty] private string egressGuardText = "";
    [ObservableProperty] private string egressRotateLogText = "";
    [ObservableProperty] private string egressTorText = "";
    [ObservableProperty] private bool egressPanelVisible;
    [ObservableProperty] private bool runeAutoStartAvailable;
    [ObservableProperty] private bool runeAutoStartDisabled;
    private DispatcherTimer? _egressTimer;
    private int _egressPollBusy;
    private int _egressTicks;
    private bool _deepSeekWanted;
    private int _deepSeekRestartBusy;
    private DateTime _deepSeekLastAttempt = DateTime.MinValue;
    [ObservableProperty] private string deepSeekStatusText = "";
    [ObservableProperty] private string deepSeekLevel = "mute";
    [ObservableProperty] private string pythonInstallStatus = "";
    [ObservableProperty] private string pythonInstallLevel = "mute";
    [ObservableProperty] private string deepSeekInstallStatus = "";
    [ObservableProperty] private string deepSeekInstallLevel = "mute";
    private string _installingComponent = "";
    [ObservableProperty] private bool showInstallDeepSeek = true;
    [ObservableProperty] private bool showStartDeepSeek;
    [ObservableProperty] private bool showStopDeepSeek;
    [ObservableProperty] private bool showLoginDeepSeek;
    [ObservableProperty] private bool autoStartDeepSeek;
    [ObservableProperty] private bool autoStartSearxng;
    [ObservableProperty] private bool autoStartOpenCode;
    [ObservableProperty] private bool isInstallOpen;
    [ObservableProperty] private string nodeInstallStatus = "";
    [ObservableProperty] private string nodeInstallLevel = "mute";
    [ObservableProperty] private string dockerInstallStatus = "";
    [ObservableProperty] private string dockerInstallLevel = "mute";
    [ObservableProperty] private string openCodeInstallStatus = "";
    [ObservableProperty] private string openCodeInstallLevel = "mute";
    [ObservableProperty] private bool showInstallNode;
    [ObservableProperty] private bool showInstallDocker;
    [ObservableProperty] private bool showInstallOpenCode;
    [ObservableProperty] private bool showInstallMatlabMcp;
    [ObservableProperty] private bool showInstallMathcadMcp;
    [ObservableProperty] private string matlabInstallStatus = "";
    [ObservableProperty] private string matlabInstallLevel = "mute";
    [ObservableProperty] private string matlabMcpInstallStatus = "";
    [ObservableProperty] private string matlabMcpInstallLevel = "mute";
    [ObservableProperty] private string mathcadMcpInstallStatus = "";
    [ObservableProperty] private string mathcadMcpInstallLevel = "mute";
    [ObservableProperty] private bool showAdvancedSettings;

    public bool IsHome => !IsSettingsOpen;

    public string DeepSeekPowerText => Loc.Get(ShowStopDeepSeek ? "DeepSeekStop" : "DeepSeekStart");
    public string AutoStartDeepSeekText => Loc.Get("AutoStartTaskDeepSeek") + ": " + Loc.Get(AutoStartDeepSeek ? "AutoStartOnShort" : "AutoStartOffShort");
    public string AutoStartSearxngText => Loc.Get("AutoStartTaskSearxng") + ": " + Loc.Get(AutoStartSearxng ? "AutoStartOnShort" : "AutoStartOffShort");
    public string AutoStartOpenCodeText => Loc.Get("AutoStartTaskOpenCode") + ": " + Loc.Get(AutoStartOpenCode ? "AutoStartOnShort" : "AutoStartOffShort");
    public string AutoStartRuneText => Loc.Get("AutoStartTaskRune") + ": " + Loc.Get(RuneAutoStartDisabled ? "AutoStartDisabledByApp" : "AutoStartOnShort");

    partial void OnShowStopDeepSeekChanged(bool value) => OnPropertyChanged(nameof(DeepSeekPowerText));
    partial void OnAutoStartDeepSeekChanged(bool value) => OnPropertyChanged(nameof(AutoStartDeepSeekText));
    partial void OnAutoStartSearxngChanged(bool value) => OnPropertyChanged(nameof(AutoStartSearxngText));
    partial void OnRuneAutoStartDisabledChanged(bool value) => OnPropertyChanged(nameof(AutoStartRuneText));
    partial void OnAutoStartOpenCodeChanged(bool value) => OnPropertyChanged(nameof(AutoStartOpenCodeText));

    public ObservableCollection<McpRow> McpRows { get; } = [];
    public ObservableCollection<McpRow> FilteredMcpRows { get; } = [];
    public ObservableCollection<DownloadJob> DownloadJobs { get; } = [];
    public ObservableCollection<McpRow> UsedMcpRows { get; } = [];
    public ObservableCollection<McpRow> FilteredUsedRows { get; } = [];

    [ObservableProperty] private bool showUsedHint;
    [ObservableProperty] private bool showFilterEmpty;

    private readonly Dictionary<string, McpRow> _extraUsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _remoteConfigIds = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty] private bool showDownloadQueue;
    [ObservableProperty] private bool queueBusy;

    public bool ShowInstallProgress => IsBusy || QueueBusy;

    private readonly Queue<(McpRow Row, string? Secret, string? Secret2, DownloadJob Job)> _mcpQueue = new();
    private int _mcpPump;

    [ObservableProperty] private string mcpSearch = "";
    [ObservableProperty] private int mcpFilterIndex;
    [ObservableProperty] private bool showCatalogMore;
    [ObservableProperty] private bool hasMissingComponents;

    private static readonly string[] FilterIds = ["all", "installed", "nokey", "hidden"];

    public string McpFilter => FilterIds[Math.Clamp(McpFilterIndex, 0, FilterIds.Length - 1)];
    public bool IsMcpTabAll => McpFilter == "all";
    public bool IsMcpTabInstalled => McpFilter == "installed";
    public bool IsMcpTabNoKey => McpFilter == "nokey";
    public bool IsMcpTabHidden => McpFilter == "hidden";

    partial void OnMcpSearchChanged(string value) => ApplyMcpFilter();

    partial void OnMcpFilterIndexChanged(int value)
    {
        OnPropertyChanged(nameof(McpFilter));
        OnPropertyChanged(nameof(IsMcpTabAll));
        OnPropertyChanged(nameof(IsMcpTabInstalled));
        OnPropertyChanged(nameof(IsMcpTabNoKey));
        OnPropertyChanged(nameof(IsMcpTabHidden));
        ApplyMcpFilter();
    }

    [RelayCommand]
    private void SetMcpTab(string? tab)
    {
        var index = Array.IndexOf(FilterIds, tab ?? "all");
        if (index >= 0)
            McpFilterIndex = index;
    }

    public string DefaultOpenCodePath => OpenCodeService.DefaultConfigPath;

    partial void OnIsSettingsOpenChanged(bool value)
    {
        if (value)
            IsInstallOpen = false;
        OnPropertyChanged(nameof(IsHome));
    }

    partial void OnIsInstallOpenChanged(bool value)
    {
        if (value)
            IsSettingsOpen = false;
        OnPropertyChanged(nameof(IsHome));
        if (value)
            RefreshInstallStatus();
    }

    private bool CanRun() => !IsBusy;

    private bool CanInstall() => !IsBusy && !QueueBusy;

    partial void OnQueueBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInstallProgress));
        InstallMatlabMcpCommand.NotifyCanExecuteChanged();
        InstallMathcadMcpCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInstallProgress));
        RefreshCommand.NotifyCanExecuteChanged();
        DownloadDockerCommand.NotifyCanExecuteChanged();
        StartDockerCommand.NotifyCanExecuteChanged();
        EnableSearxngCommand.NotifyCanExecuteChanged();
        DisableSearxngCommand.NotifyCanExecuteChanged();
        ConnectOpenCodeCommand.NotifyCanExecuteChanged();
        DisconnectOpenCodeCommand.NotifyCanExecuteChanged();
        OpenSearxngCommand.NotifyCanExecuteChanged();
        ShowLogCommand.NotifyCanExecuteChanged();
        DownloadNodeCommand.NotifyCanExecuteChanged();
        InstallNodeCommand.NotifyCanExecuteChanged();
        InstallDockerCommand.NotifyCanExecuteChanged();
        InstallOpenCodeCommand.NotifyCanExecuteChanged();
        InstallMatlabMcpCommand.NotifyCanExecuteChanged();
        InstallMathcadMcpCommand.NotifyCanExecuteChanged();
        InstallDeepSeekCommand.NotifyCanExecuteChanged();
        LoginDeepSeekCommand.NotifyCanExecuteChanged();
        ToggleDeepSeekCommand.NotifyCanExecuteChanged();
        SaveSettingsCommand.NotifyCanExecuteChanged();
        RotateEgressCommand.NotifyCanExecuteChanged();
        RefreshEgressCommand.NotifyCanExecuteChanged();
        StopAllCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Stops everything XNGPad can start: egress sidecar, WARP proxy mode,
    /// DeepSeek/OwnApi bridge and the SearXNG container. Does not touch the
    /// user's OpenCode, Docker Desktop or system network settings.
    /// </summary>
    public async Task StopAllServicesAsync(CancellationToken ct = default)
    {
        try
        {
            await _egress.StopAsync(_settings, ct);
        }
        catch
        {
        }

        try
        {
            await _deepseek.StopAsync(ct, _settings);
        }
        catch
        {
        }

        try
        {
            if (_docker.IsInstalled())
                await _searxng.StopAsync(_settings.ResolvedContainerName(), ct);
        }
        catch
        {
        }
    }

    public async Task InitializeAsync()
    {
        await RefreshAsync();
        _ = EnsureConfiguredMermaidAsync();
        _ = IdleRefreshLoop();
        _ = CheckUpdatesAsync();
        _ = AutoStartEgressAsync();
    }

    private async Task AutoStartEgressAsync()
    {
        if (!_settings.EgressEnabled || Lifetime.IsCancellationRequested)
            return;
        try
        {
            var ok = await _egress.EnsureStartedAsync(_settings, null, Lifetime.Token);
            if (!ok || Lifetime.IsCancellationRequested)
                return;
            var status = await _egress.GetStatusAsync(_settings, Lifetime.Token);
            if (!Lifetime.IsCancellationRequested)
            {
                ApplyEgressStatus(status);
                Banner = Loc.Get("EgressAutoStarted",
                    status.Current,
                    string.IsNullOrEmpty(status.CurrentIp) ? ":" : status.CurrentIp);
                BannerLevel = "ok";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write("egress autostart failed: " + ex.Message);
        }
    }

    private async Task CheckUpdatesAsync()
    {
        try
        {
            var ct = Lifetime.Token;
            await Task.Delay(15000, ct);
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !Path.GetFileName(exe).Equals("XNGPad.exe", StringComparison.OrdinalIgnoreCase))
                return;
            if (File.Exists(UpdateService.UpdateFilePath(exe)))
                return;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var info = await UpdateService.CheckAsync(http, UpdateService.CurrentVersion, ct);
            if (info == null)
                return;
            var target = UpdateService.UpdateFilePath(exe);
            using var download = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            if (await UpdateService.DownloadAsync(download, info, target, null, ct) && !ct.IsCancellationRequested)
            {
                AppLog.Write("update downloaded: " + info.Version);
                Notify(Loc.Get("UpdateDownloaded", info.Version));
                Banner = Loc.Get("UpdateDownloaded", info.Version);
                BannerLevel = "info";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write("update check failed: " + ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task CheckUpdatesManualAsync()
    {
        await RunBusyAsync("BusyUpdateCheck", async ct =>
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !Path.GetFileName(exe).Equals("XNGPad.exe", StringComparison.OrdinalIgnoreCase))
            {
                Banner = Loc.Get("UpdateCheckFailed");
                BannerLevel = "warn";
                return;
            }
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var info = await UpdateService.CheckAsync(http, UpdateService.CurrentVersion, ct);
            if (info == null)
            {
                Banner = Loc.Get("UpdateLatest", UpdateService.CurrentVersion);
                BannerLevel = "ok";
                return;
            }
            var target = UpdateService.UpdateFilePath(exe);
            var progress = new Progress<double>(p =>
                BusyText = Loc.Get("BusyUpdateDownload", (int)Math.Round(p * 100)));
            using var download = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            var ok = await UpdateService.DownloadAsync(download, info, target, progress, ct);
            if (ok)
            {
                AppLog.Write("update downloaded manually: " + info.Version);
                Banner = Loc.Get("UpdateDownloaded", info.Version);
                BannerLevel = "ok";
            }
            else
            {
                Banner = Loc.Get("UpdateCheckFailed");
                BannerLevel = "err";
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunDiagnosticsAsync()
    {
        await RunBusyAsync("BusyDiagnostics", async ct =>
        {
            var report = await DiagnosticsService.BuildReportAsync(
                _settings, _egress, _deepseek, _docker, _opencode, _install, ct);
            var dir = Path.Combine(DeepSeekBridgeService.AppDataDir(), "logs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "diagnostics.txt");
            await File.WriteAllTextAsync(path, report, ct);
            AppLog.Write("diagnostics saved: " + path);
            Banner = Loc.Get("DiagnosticsSaved", path);
            BannerLevel = "ok";
            _dialogs.ShowLog(Loc.Get("DiagnosticsTitle"), report);
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task SetPreferredExit(string? exit)
    {
        if (!_settings.EgressEnabled)
            return;
        var value = EgressService.NormalizePreferredExit(exit);
        var ok = await _egress.SetPreferredExitAsync(_settings, value, Lifetime.Token);
        _settings.EgressPreferredExit = value;
        EditEgressPreferredExit = value;
        _settingsService.Save(_settings);
        var status = await _egress.GetStatusAsync(_settings, Lifetime.Token);
        ApplyEgressStatus(status);
        var label = value.Length == 0 ? Loc.Get("EgressExitAuto") : value;
        Banner = Loc.Get(ok ? "EgressPreferredSet" : "EgressPreferredFailed", label);
        BannerLevel = ok ? "ok" : "warn";
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ClearGuardEventsAsync()
    {
        await RunBusyAsync("BusyClearEvents", async ct =>
        {
            if (!_settings.EgressEnabled || !(await _egress.IsRunningAsync(_settings, ct)))
            {
                Banner = Loc.Get("EgressNotRunning");
                BannerLevel = "warn";
                return;
            }
            var ok = await _egress.ClearGuardEventsAsync(_settings, ct);
            var status = await _egress.GetStatusAsync(_settings, ct);
            ApplyEgressStatus(status);
            Banner = Loc.Get(ok ? "GuardCleared" : "GuardClearFailed");
            BannerLevel = ok ? "ok" : "warn";
        });
    }

    private async Task IdleRefreshLoop()
    {
        var ct = Lifetime.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(8000, ct);
                if (!IsBusy && !IsSettingsOpen && !IsInstallOpen)
                    await LoadStatusAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RefreshAsync()
    {
        Banner = "";
        ShowDownloadNode = false;
        try
        {
            await LoadStatusAsync(Lifetime.Token);
            if (_dockerKind == DockerKind.Missing)
            {
                Banner = Loc.Get(_cliMissing ? "DockerNotInPath" : "ErrorDockerNotInstalled");
                BannerLevel = "err";
            }
            else if (_dockerKind == DockerKind.InstalledNotRunning)
            {
                Banner = Loc.Get(_desktopRunning ? "ErrorDockerStarting" : (_wslHint ? "ErrorWsl" : "ErrorDaemon"));
                BannerLevel = "warn";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    [RelayCommand]
    private void SetLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang))
            return;
        _settings.Language = lang;
        _settingsService.Save(_settings);
        ApplyLanguage(lang);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void DownloadDocker()
    {
        ShellOpen.Url(Constants.DockerInstallerUrl);
        Banner = Loc.Get("DownloadDockerHint");
        BannerLevel = "info";
        if (_cliMissing)
            Banner = Loc.Get("RestartPcAfterDocker");
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void DownloadNode()
    {
        ShellOpen.Url(Constants.NodeJsUrl);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task StartDockerAsync()
    {
        await RunBusyAsync("BusyStartingDocker", async ct =>
        {
            var ok = await _docker.StartDesktopAsync(ct);
            await LoadStatusAsync(ct);
            if (ok)
            {
                Banner = Loc.Get("DockerStarted");
                BannerLevel = "ok";
            }
            else
            {
                Banner = Loc.Get(_docker.IsDesktopProcessRunning() ? "ErrorDockerStarting" : "DockerStartFailed");
                BannerLevel = "err";
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task EnableSearxngAsync()
    {
        await RunBusyAsync("BusyStartingSearxng", async ct =>
        {
            _searxngKind = SearxngKind.Pulling;
            ApplyStatusTexts();
            var progress = new Progress<string>(key => BusyText = Loc.Get(key));
            try
            {
                await _searxng.EnsureContainerAsync(_settings, recreate: false, progress, ct);
            }
            catch (ContainerImageConflictException ex)
            {
                var msg = Loc.Get(ex.Key, ex.Args);
                if (!_dialogs.Confirm(msg))
                    return;
                BusyText = Loc.Get("BusyStartingSearxng");
                await _searxng.EnsureContainerAsync(_settings, recreate: true, progress, ct);
            }

            BusyText = Loc.Get("BusyRefreshing");
            var health = await _searxng.WaitHealthyAsync(_settings.ResolvedUrl(), TimeSpan.FromSeconds(30), ct);
            if (health.Kind == HealthKind.JsonForbidden)
            {
                BusyText = Loc.Get("BusyEnablingJson");
                await _searxng.EnableJsonFormatAsync(_settings.ResolvedContainerName(), ct);
                health = await _searxng.WaitHealthyAsync(_settings.ResolvedUrl(), TimeSpan.FromSeconds(25), ct);
            }

            await LoadStatusAsync(ct);
            if (health.Kind == HealthKind.Ok)
            {
                Banner = Loc.Get("SearxngReady", _settings.ResolvedUrl());
                BannerLevel = "ok";
            }
            else if (health.Kind == HealthKind.JsonForbidden)
            {
                Banner = Loc.Get("ErrorJson403");
                BannerLevel = "warn";
            }
            else
            {
                Banner = Loc.Get("ErrorHealth");
                BannerLevel = "warn";
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task DisableSearxngAsync()
    {
        await RunBusyAsync("BusyStopping", async ct =>
        {
            await _searxng.StopAsync(_settings.ResolvedContainerName(), ct);
            await LoadStatusAsync(ct);
            Banner = Loc.Get("SearxngStopped");
            BannerLevel = "info";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ConnectOpenCodeAsync()
    {
        await RunBusyAsync("BusyConnecting", async ct =>
        {
            ShowDownloadNode = false;
            if (!_node.IsNpxAvailable())
            {
                ShowDownloadNode = true;
                Banner = Loc.Get("ErrorNodeMissing");
                BannerLevel = "err";
                return;
            }

            if (_dockerKind != DockerKind.Ok)
            {
                Banner = Loc.Get(_dockerKind == DockerKind.Missing ? "ErrorDockerNotInstalled" : "ErrorDaemon");
                BannerLevel = "err";
                return;
            }

            var info = await _docker.InspectAsync(_settings.ResolvedContainerName(), ct);
            if (!info.Exists || !info.Running)
            {
                Banner = Loc.Get("EnableSearxngFirst");
                BannerLevel = "warn";
                return;
            }

            var health = await _searxng.HealthCheckAsync(_settings.ResolvedUrl(), ct);
            if (health.Kind == HealthKind.JsonForbidden)
            {
                BusyText = Loc.Get("BusyEnablingJson");
                await _searxng.EnableJsonFormatAsync(_settings.ResolvedContainerName(), ct);
                health = await _searxng.WaitHealthyAsync(_settings.ResolvedUrl(), TimeSpan.FromSeconds(25), ct);
            }

            if (health.Kind == HealthKind.Unreachable)
            {
                Banner = Loc.Get("ErrorHealth");
                BannerLevel = "err";
                return;
            }

            if (health.Kind == HealthKind.JsonForbidden)
            {
                Banner = Loc.Get("ErrorJson403");
                BannerLevel = "err";
                return;
            }

            var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
            _opencode.Connect(path, _settings.ResolvedUrl());
            await LoadStatusAsync(ct);
            Banner = Loc.Get("ConnectedOk");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task DisconnectOpenCodeAsync()
    {
        await RunBusyAsync("BusyConnecting", async ct =>
        {
            var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
            _opencode.Disconnect(path);
            await LoadStatusAsync(ct);
            Banner = Loc.Get("DisconnectedOk");
            BannerLevel = "info";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private void OpenSearxng()
    {
        ShellOpen.Url(_settings.ResolvedUrl());
    }

    [ObservableProperty] private bool openCodeRunning;

    public string OpenCodePowerText => Loc.Get(OpenCodeRunning ? "OcQuit" : "OcStart");

    partial void OnOpenCodeRunningChanged(bool value) => OnPropertyChanged(nameof(OpenCodePowerText));

    private int _launching;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RepairMcpAsync()
    {
        await RunBusyAsync("BusyRepairMcp", async ct =>
        {
            var cfg = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
            var released = 0;
            await Task.Run(() =>
            {
                _opencode.RepairMcp(cfg);
                _opencode.ApplyProxyEnvironment(cfg, _settings);
                released = _opencode.DisableUnresponsive(cfg).Count;
            }, ct);
            Banner = Loc.Get("McpRepaired", released);
            BannerLevel = released > 0 ? "warn" : "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ExportSettingsAsync()
    {
        var path = _dialogs.AskSaveFile(Loc.Get("ExportSettingsTitle"), "XNGPad settings (*.xngpad)|*.xngpad");
        if (string.IsNullOrWhiteSpace(path))
            return;
        await RunBusyAsync("BusySettingsTransfer", async _ =>
        {
            await Task.Run(() => SettingsTransferService.Export(_settings, path));
            Banner = Loc.Get("SettingsExported", path);
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ImportSettingsAsync()
    {
        var path = _dialogs.AskOpenFile(Loc.Get("ImportSettingsTitle"), "XNGPad settings (*.xngpad)|*.xngpad");
        if (string.IsNullOrWhiteSpace(path))
            return;
        await RunBusyAsync("BusySettingsTransfer", async _ =>
        {
            AppSettings imported;
            try
            {
                imported = await Task.Run(() => SettingsTransferService.Import(path));
            }
            catch (Exception ex)
            {
                AppLog.Write("import settings failed: " + ex.Message);
                Banner = Loc.Get("SettingsImportFailed");
                BannerLevel = "err";
                return;
            }
            _settings = imported;
            _settingsService.Save(_settings);
            OpenSettings();
            await SaveSettingsAsync();
            Banner = Loc.Get("SettingsImported");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task SaveProfileAsync()
    {
        var name = _dialogs.AskSecret(Loc.Get("SaveProfileTitle"), Loc.Get("SaveProfileHint"), null);
        if (string.IsNullOrWhiteSpace(name))
            return;
        await RunBusyAsync("BusySettingsTransfer", async _ =>
        {
            var path = await Task.Run(() => SettingsTransferService.SaveProfile(name, _settings));
            Banner = Loc.Get("ProfileSaved", SettingsTransferService.SanitizeName(name));
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task LoadProfileAsync()
    {
        var profiles = SettingsTransferService.ListProfiles();
        var hint = profiles.Count == 0
            ? Loc.Get("LoadProfileEmpty")
            : Loc.Get("LoadProfileHint", string.Join(", ", profiles));
        var name = _dialogs.AskSecret(Loc.Get("LoadProfileTitle"), hint, null);
        if (string.IsNullOrWhiteSpace(name))
            return;
        var loaded = SettingsTransferService.LoadProfile(name);
        if (loaded == null)
        {
            Banner = Loc.Get("ProfileNotFound", SettingsTransferService.SanitizeName(name));
            BannerLevel = "warn";
            return;
        }
        await RunBusyAsync("BusySettingsTransfer", async _ =>
        {
            _settings = loaded;
            _settingsService.Save(_settings);
            OpenSettings();
            await SaveSettingsAsync();
            Banner = Loc.Get("ProfileLoaded", SettingsTransferService.SanitizeName(name));
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task CheckMcpHealthAsync()
    {
        await RunBusyAsync("BusyMcpHealth", async ct =>
        {
            var cfg = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
            var items = await Task.Run(() => _opencode.CheckMcpHealth(cfg), ct);
            var ok = items.Count(i => i.State == "ok");
            var slow = items.Count(i => i.State == "slow");
            var dead = items.Count(i => i.State == "dead");
            var lines = new List<string> { Loc.Get("McpHealthSummary", ok, slow, dead) };
            foreach (var item in items)
            {
                var stateKey = item.State switch
                {
                    "ok" => "McpHealthOk",
                    "slow" => "McpHealthSlow",
                    "dead" => "McpHealthDead",
                    "disabled" => "McpHealthDisabled",
                    _ => "McpHealthSkipped"
                };
                lines.Add($"{item.Id}: {Loc.Get(stateKey)}{(item.Detail.Length > 0 ? " (" + item.Detail + ")" : "")}");
            }
            Banner = Loc.Get("McpHealthSummary", ok, slow, dead);
            BannerLevel = dead > 0 ? "warn" : "ok";
            _dialogs.ShowLog(Loc.Get("McpHealthTitle"), string.Join(Environment.NewLine, lines));
        });
    }

    [RelayCommand]
    private async Task ToggleOpenCode()
    {
        if (Interlocked.Exchange(ref _launching, 1) == 1)
            return;
        try
        {
            if (IsOpenCodeProcessRunning())
            {
                QuitOpenCode();
                OpenCodeRunning = false;
                return;
            }

            await LaunchPreparedAsync(restart: false);
        }
        finally
        {
            Interlocked.Exchange(ref _launching, 0);
        }
    }

    [RelayCommand]
    private async Task LaunchOpenCode()
    {
        if (Interlocked.Exchange(ref _launching, 1) == 1)
            return;
        try
        {
            await LaunchPreparedAsync(restart: false);
        }
        finally
        {
            Interlocked.Exchange(ref _launching, 0);
        }
    }

    [RelayCommand]
    private async Task RestartOpenCodeAsync()
    {
        if (Interlocked.Exchange(ref _launching, 1) == 1)
            return;
        try
        {
            StopOpenCode();
            await Task.Delay(700);
            await LaunchPreparedAsync(restart: true);
        }
        finally
        {
            Interlocked.Exchange(ref _launching, 0);
        }
    }

    private async Task LaunchPreparedAsync(bool restart)
    {
        if (!restart && IsOpenCodeProcessRunning())
        {
            OpenCodeRunning = true;
            Banner = Loc.Get("OpenCodeAlreadyRunning");
            BannerLevel = "warn";
            return;
        }

        var exe = InstallService.FindOpenCodeDesktop();
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            Banner = Loc.Get("OpenCodeMissingLaunch");
            BannerLevel = "warn";
            return;
        }

        var cfg = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
        IReadOnlyList<string> disabled = [];
        var warnings = new List<string>();
        IsBusy = true;
        BusyText = Loc.Get("BusyPreparingOpenCode");
        try
        {
            await EnsureConfiguredMermaidAsync();
            _opencode.RepairMcp(cfg);
            _opencode.ApplyProxyEnvironment(cfg, _settings);
            var report = await _orchestrator.PrepareForOpenCodeAsync(_settings);
            warnings.AddRange(report.Warnings);
            disabled = await Task.Run(() => _opencode.DisableUnresponsive(cfg));
            foreach (var id in disabled)
                AppLog.Write(id + ": no handshake, disabled so OpenCode can start");
        }
        catch (Exception ex)
        {
            warnings.Add(Describe(ex));
        }
        finally
        {
            IsBusy = false;
            BusyText = "";
        }

        DependencyOrchestrator.StartOpenCodeProcess(exe, _settings);
        OpenCodeRunning = true;
        if (disabled.Count > 0)
        {
            Banner = Loc.Get("OpenCodeMcpsDisabled") + " " + string.Join(", ", disabled);
            BannerLevel = "warn";
            return;
        }

        if (warnings.Count > 0)
        {
            Banner = Loc.Get(restart ? "OpenCodeRestarted" : "OpenCodeStarted") + Environment.NewLine
                + string.Join(Environment.NewLine, warnings);
            BannerLevel = "warn";
            return;
        }

        Banner = Loc.Get(restart ? "OpenCodeRestarted" : "OpenCodeStarted");
        BannerLevel = "ok";
    }

    [RelayCommand]
    private void QuitOpenCode()
    {
        if (!StopOpenCode())
        {
            Banner = Loc.Get("OpenCodeNotRunning");
            BannerLevel = "info";
            return;
        }

        Banner = Loc.Get("OpenCodeStopped");
        BannerLevel = "ok";
        OpenCodeRunning = false;
    }

    private static bool StopOpenCode()
    {
        var stopped = false;
        // Only the desktop app, never the Rune background service or a stray CLI.
        foreach (var name in new[] { "opencode-desktop", "OpenCode" })
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    stopped = true;
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        return stopped;
    }

    private static bool IsOpenCodeProcessRunning()
    {
        foreach (var name in new[] { "opencode-desktop", "OpenCode" })
        {
            var procs = Process.GetProcessesByName(name);
            var any = procs.Length > 0;
            foreach (var proc in procs)
                proc.Dispose();
            if (any)
                return true;
        }

        return false;
    }

    [RelayCommand]
    private void OpenOpenCodeFolder()
    {
        var file = _opencode.ResolvePath(IsSettingsOpen ? (string.IsNullOrWhiteSpace(EditOpenCodePath) ? null : EditOpenCodePath) : _settings.OpenCodeConfigPath);
        ShellOpen.Folder(file);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ShowLogAsync()
    {
        var journal = AppLog.Text();
        if (string.IsNullOrWhiteSpace(journal))
            journal = Loc.Get("LogEmpty");
        var text = Loc.Get("LogAppTitle") + Environment.NewLine + journal;
        if (_dockerKind == DockerKind.Ok && _containerExists)
        {
            try
            {
                var name = _settings.ResolvedContainerName();
                var docker = await _docker.LogsAsync(name, 200, CancellationToken.None);
                text += Environment.NewLine + Environment.NewLine + Loc.Get("LogDockerTitle") + " " + name + Environment.NewLine;
                text += string.IsNullOrWhiteSpace(docker) ? Loc.Get("LogEmpty") : docker;
            }
            catch (Exception ex)
            {
                text += Environment.NewLine + Describe(ex);
            }
        }

        _dialogs.ShowLog(Loc.Get("LogTitle"), text);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        EditPort = _settings.ResolvedPort().ToString();
        EditContainerName = _settings.ResolvedContainerName();
        EditSearxngUrl = _settings.ResolvedUrl();
        EditOpenCodePath = _settings.OpenCodeConfigPath ?? "";
        EditProxyEnabled = _settings.ProxyEnabled;
        EditProxyUrl = _settings.ProxyUrl ?? "";
        EditProxyUsername = _settings.ProxyUsername ?? "";
        EditProxyPassword = _settings.ProxyPassword ?? "";
        EditProxyBypass = _settings.ProxyBypass ?? "";
        EditOwnApiPort = _settings.ResolvedOwnApiPort().ToString();
        EditEgressEnabled = _settings.EgressEnabled;
        EditEgressPort = _settings.ResolvedEgressPort().ToString();
        EditEgressProxies = string.Join(Environment.NewLine, _settings.EgressProxies ?? []);
        EditEgressProxyListUrls = string.Join(Environment.NewLine, _settings.EgressProxyListUrls ?? []);
        EditEgressTorSocks = _settings.EgressTorSocks ?? "";
        EditEgressWarpSocks = _settings.EgressWarpSocks ?? "";
        EditEgressWarpCommand = _settings.EgressWarpCommand ?? "";
        EditEgressAutoRotate = _settings.EgressAutoRotate;
        EditEgressAutoContinue = _settings.EgressAutoContinue;
        EditEgressPhoneEnabled = _settings.EgressPhoneEnabled;
        EditEgressPhoneAdbPath = _settings.EgressPhoneAdbPath ?? "";
        EditEgressPhoneSerial = _settings.EgressPhoneSerial ?? "";
        EditEgressPhoneLocalIp = _settings.EgressPhoneLocalIp ?? "";
        EditEgressPhoneOfflineSeconds = (_settings.EgressPhoneOfflineSeconds > 0 ? _settings.EgressPhoneOfflineSeconds : 5).ToString();
        EditEgressPhoneOnlineTimeoutSeconds = (_settings.EgressPhoneOnlineTimeoutSeconds > 0 ? _settings.EgressPhoneOnlineTimeoutSeconds : 45).ToString();
        EditEgressPhoneDailyLimitMb = Math.Max(0, _settings.EgressPhoneDailyLimitMb).ToString();
        EditEgressExitOrder = string.Join(", ", EgressService.NormalizeExitOrder(_settings.EgressExitOrder));
        EditEgressPreferWiredForSystem = _settings.EgressPreferWiredForSystem;
        EditEgressPhoneInterfaceMetric = Math.Clamp(_settings.EgressPhoneInterfaceMetric > 0 ? _settings.EgressPhoneInterfaceMetric : 600, 1, 9999).ToString();
        EditEgressHealthCheckSeconds = Math.Clamp(_settings.EgressHealthCheckSeconds, 0, 3600).ToString();
        EditEgressContinueModel = _settings.EgressContinueModel ?? "";
        EditEgressContinueAgent = _settings.EgressContinueAgent ?? "";
        EditEgressPreferredExit = EgressService.NormalizePreferredExit(_settings.EgressPreferredExit);
        EditEgressRotateIntervalMinutes = Math.Clamp(_settings.EgressRotateIntervalMinutes, 0, 1440).ToString();
        EditEgressMaxRotationsPerHour = Math.Clamp(_settings.EgressMaxRotationsPerHour, 0, 1000).ToString();
        EditEgressNotify = _settings.EgressNotify;
        var lang = _settings.Language ?? "";
        EditLanguageIndex = lang.StartsWith("ru", StringComparison.OrdinalIgnoreCase) ? 1
            : lang.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 2
            : 0;
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings()
    {
        IsSettingsOpen = false;
    }

    [RelayCommand]
    private async Task OpenInstallAsync()
    {
        if (!_registryLoaded)
        {
            await RunBusyAsync("BusyLoadingMcps", async ct =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    await EnsureRegistryAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                }

                RefreshInstallStatus();
            });
        }
        else
            RefreshInstallStatus();

        _ = FillRuHintsAsync(Lifetime.Token, TimeSpan.FromSeconds(25));
        Banner = "";
        BannerLevel = "info";
        IsInstallOpen = true;
        _dialogs.ShowInstall();
        IsInstallOpen = false;
    }

    [RelayCommand]
    private void ClosePanels()
    {
        IsSettingsOpen = false;
        IsInstallOpen = false;
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task InstallNodeAsync()
    {
        await RunInstallAsync("node", "BusyInstallingNode", async ct =>
        {
            await _install.InstallNodeAsync(ct);
            Banner = Loc.Get("InstallNodeOk");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task InstallDockerAsync()
    {
        await RunInstallAsync("docker", "BusyInstallingDocker", async ct =>
        {
            await _install.InstallDockerAsync(ct);
            Banner = Loc.Get("InstallDockerOk");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallMatlabMcpAsync()
    {
        if (_install.IsMatlabMcpInstalled())
        {
            Banner = Loc.Get("InstallMatlabMcpAlready");
            BannerLevel = "ok";
            RefreshInstallStatus();
            return;
        }

        if (McpCatalog.ResolveMatlabRoot(_settings.MatlabInstallDir) == null)
        {
            Banner = Loc.Get("NeedMatlabFirst");
            BannerLevel = "warn";
            return;
        }

        await RunInstallAsync("matlabmcp", "BusyInstallingMatlabMcp", async ct =>
        {
            await _install.InstallMatlabMcpAsync(_settings.MatlabInstallDir, ct);
            Banner = Loc.Get("InstallMatlabMcpOk");
            BannerLevel = "ok";
        });
    }

    private Task? _mermaidEnsure;

    private Task EnsureConfiguredMermaidAsync()
    {
        if (_mermaidEnsure is { IsCompleted: false })
            return _mermaidEnsure;
        return _mermaidEnsure = EnsureConfiguredMermaidCoreAsync();
    }

    private async Task EnsureConfiguredMermaidCoreAsync()
    {
        var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
        if (!_opencode.HasMcp(path, "mermaid"))
            return;
        if (_install.IsMermaidInstalled())
        {
            try
            {
                _opencode.RepairMcp(path);
            }
            catch
            {
            }

            return;
        }

        await RunBusyAsync("BusyInstallingMermaid", async ct =>
        {
            await _install.EnsureMermaidMcpAsync(ct);
            _opencode.RepairMcp(path);
            Banner = Loc.Get("InstallMermaidOk");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallMathcadMcpAsync()
    {
        if (_install.IsMathcadMcpInstalled())
        {
            Banner = Loc.Get("InstallMathcadMcpAlready");
            BannerLevel = "ok";
            RefreshInstallStatus();
            return;
        }

        await RunInstallAsync("mathcadmcp", "BusyInstallingMathcadMcp", async ct =>
        {
            await _install.EnsureMathcadMcpAsync(ct);
            Banner = Loc.Get("InstallMathcadMcpOk");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task InstallOpenCodeAsync()
    {
        await RunInstallAsync("opencode", "BusyInstallingOpenCode", async ct =>
        {
            await _install.InstallOpenCodeAsync(ct);
            Banner = Loc.Get("InstallOpenCodeOk");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallDeepSeekAsync()
    {
        await RunInstallAsync("deepseek", "BusyInstallingDeepSeek", async ct =>
        {
            var progress = new Progress<string>(key => BusyText = Loc.Get(key));
            await _deepseek.EnsureDeployedAsync(_settings, progress, ct);
            var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
            _opencode.RepairMcp(path);
            _opencode.ApplyProxyEnvironment(path, _settings);
            _deepseek.ConnectProvider(_settings, _opencode, path);
            try
            {
                await _deepseek.StartAsync(_settings, progress, ct);
            }
            catch (XNGPadException)
            {
                BusyText = Loc.Get("BusyOwnApiLogin");
                await LoginDeepSeekCoreAsync(ct);
                await _deepseek.StartAsync(_settings, progress, ct);
            }

            RefreshInstallStatus();
            await LoadExtraStatusAsync(ct);
            Banner = Loc.Get("InstallDeepSeekOk");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task LoginDeepSeekAsync()
    {
        await RunBusyAsync("BusyOwnApiLogin", async ct =>
        {
            var progress = new Progress<string>(key => BusyText = Loc.Get(key));
            XNGPadException? lastError = null;
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    await LoginDeepSeekCoreAsync(ct);
                    lastError = null;
                    break;
                }
                catch (XNGPadException ex) when (attempt < 2 && !ct.IsCancellationRequested)
                {
                    lastError = ex;
                    await Task.Delay(2000, ct);
                }
            }
            if (lastError != null)
                throw lastError;
            await _deepseek.StartAsync(_settings, progress, ct);
            _deepSeekWanted = true;
            var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
            _deepseek.ConnectProvider(_settings, _opencode, path);
            RefreshInstallStatus();
            await LoadExtraStatusAsync(ct);
            Banner = Loc.Get("InstallDeepSeekOk");
            BannerLevel = "ok";
        });
    }

    /// <summary>
    /// Opens the DeepSeek sign-in browser and waits for the user to log in.
    /// The bridge is stopped by LoginAsync, so the profile is free; a failed
    /// or cancelled sign-in is reported instead of silently ignored.
    /// </summary>
    private async Task LoginDeepSeekCoreAsync(CancellationToken ct)
    {
        var result = await _deepseek.LoginAsync(_settings, ct);
        if (!result.Success)
            throw new XNGPadException("ErrorOwnApiLogin") { Detail = DockerError.ShortMessage(result.Combined) };
    }

    /// <summary>
    /// Runs a component installation with a visible "installing" status on the
    /// component chip; the real status is restored when the command finishes
    /// (successfully or not).
    /// </summary>
    private async Task RunInstallAsync(string component, string busyKey, Func<CancellationToken, Task> action)
    {
        _installingComponent = component;
        if (component == "deepseek")
        {
            SetInstallState("python", Loc.Get("StatusInstalling"), "busy");
            SetInstallState("deepseek", Loc.Get("StatusInstalling"), "busy");
        }
        else if (component == "opencode")
        {
            SetInstallState("opencode", Loc.Get("StatusInstalling"), "busy");
            SetInstallState("node", Loc.Get("StatusInstalling"), "busy");
        }
        else
        {
            SetInstallState(component, Loc.Get("StatusInstalling"), "busy");
        }

        try
        {
            await RunBusyAsync(busyKey, action);
        }
        finally
        {
            _installingComponent = "";
            try
            {
                RefreshInstallStatus();
            }
            catch
            {
            }
        }
    }

    private void SetInstallState(string component, string status, string level)
    {
        switch (component)
        {
            case "node":
                NodeInstallStatus = status;
                NodeInstallLevel = level;
                break;
            case "docker":
                DockerInstallStatus = status;
                DockerInstallLevel = level;
                break;
            case "opencode":
                OpenCodeInstallStatus = status;
                OpenCodeInstallLevel = level;
                break;
            case "python":
                PythonInstallStatus = status;
                PythonInstallLevel = level;
                break;
            case "deepseek":
                DeepSeekInstallStatus = status;
                DeepSeekInstallLevel = level;
                break;
            case "matlab":
                MatlabInstallStatus = status;
                MatlabInstallLevel = level;
                break;
            case "matlabmcp":
                MatlabMcpInstallStatus = status;
                MatlabMcpInstallLevel = level;
                break;
            case "mathcadmcp":
                MathcadMcpInstallStatus = status;
                MathcadMcpInstallLevel = level;
                break;
        }
    }

    [RelayCommand]
    private void CheckAgain()
    {
        RefreshInstallStatus();
        Banner = Loc.Get("StatusesUpdated");
        BannerLevel = "ok";
    }

    [RelayCommand]
    private void OpenGuide()
    {
        _dialogs.ShowGuide(Loc.Get("GuideTitle"), Loc.Get("GuideBody"), null);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ToggleDeepSeekAsync()
    {
        await RunBusyAsync("BusyStartingDeepSeek", async ct =>
        {
            var status = await _deepseek.GetStatusAsync(_settings, ct);
            if (status.Running)
            {
                _deepSeekWanted = false;
                await _deepseek.StopAsync(ct, _settings);
                Banner = Loc.Get("DeepSeekStopped");
                BannerLevel = "info";
            }
            else
            {
                var progress = new Progress<string>(key => BusyText = Loc.Get(key));
                await _deepseek.StartAsync(_settings, progress, ct);
                _deepSeekWanted = true;
                var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
                _deepseek.ConnectProvider(_settings, _opencode, path);
                Banner = Loc.Get("DeepSeekStarted");
                BannerLevel = "ok";
            }

            await LoadExtraStatusAsync(ct);
        });
    }

    [RelayCommand]
    private async Task ToggleAutoStartAsync(string? task)
    {
        var id = AutoStartService.NormalizeTask(task);
        if (id == null)
            return;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return;
        try
        {
            var enabled = await AutoStartService.IsEnabledAsync(_runner, id, Lifetime.Token);
            await AutoStartService.SetEnabledAsync(_runner, id, exe, !enabled, Lifetime.Token);
            await LoadAutoStartAsync(Lifetime.Token);
            Banner = Loc.Get(!enabled ? "AutoStartOn" : "AutoStartOff");
            BannerLevel = "ok";
        }
        catch (XNGPadException ex)
        {
            Banner = Loc.Get(ex.Key);
            if (!string.IsNullOrWhiteSpace(ex.Detail))
                Banner += " — " + ex.Detail;
            BannerLevel = "err";
        }
    }

    [RelayCommand]
    private async Task ToggleRuneAutoStartAsync()
    {
        await Task.Yield();
        int count;
        if (RuneAutoStartDisabled)
        {
            count = RuneAutoStartService.Restore();
            Banner = count > 0 ? Loc.Get("RuneAutoStartRestored", count) : Loc.Get("RuneAutoStartNone");
            BannerLevel = count > 0 ? "ok" : "info";
        }
        else
        {
            count = RuneAutoStartService.Disable();
            Banner = count > 0 ? Loc.Get("RuneAutoStartRemoved", count) : Loc.Get("RuneAutoStartNone");
            BannerLevel = count > 0 ? "ok" : "info";
        }
        RuneAutoStartAvailable = RuneAutoStartService.IsPresent();
        RuneAutoStartDisabled = RuneAutoStartService.IsDisabledByUs();
    }

    private async Task ToggleMcpAsync(McpRow row)
    {
        var remoteOnly = row.Def.Extra != McpExtra.Ufp
            && string.IsNullOrEmpty(row.Def.Package)
            && !string.IsNullOrEmpty(row.Def.RemoteUrl);
        var needsNode = McpCatalog.NeedsNpx(row.Def) || row.Def.Extra == McpExtra.Ufp;
        if (!remoteOnly && needsNode && !_install.IsNodeInstalled() && !_node.IsNpxAvailable())
        {
            Banner = Loc.Get("NeedNodeFirst");
            BannerLevel = "warn";
            return;
        }

        var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
        string? secret = null;
        string? secret2 = null;
        if (!_opencode.HasMcp(path, row.Id) && row.Def.TokenEnvKey2 != null)
        {
            if (row.Def.Extra == McpExtra.Telegram)
                _dialogs.ShowGuide(row.Id, Loc.Get("GuideTelegram"), row.TokenUrl);
            var es = row.Def.TokenEnvKey == "ES_URL";
            var pair = _dialogs.AskTwoSecrets(
                row.Id,
                Loc.Get(es ? "TokenHintEsUrl" : "TokenHintTelegramId"),
                Loc.Get(es ? "TokenHintEsKey" : "TokenHintTelegramHash"),
                row.TokenUrl);
            if (pair == null)
                return;
            secret = pair.Value.First;
            secret2 = pair.Value.Second;
            if (row.Def.Extra == McpExtra.Telegram && secret == "17349")
            {
                Banner = Loc.Get("TelegramPublicKeyRejected");
                BannerLevel = "warn";
                return;
            }
        }
        else if (!_opencode.HasMcp(path, row.Id) && row.Def.Extra == McpExtra.Matlab)
        {
            var folder = McpCatalog.ResolveMatlabRoot(_settings.MatlabInstallDir) ?? McpCatalog.ResolveMatlabRoot(null);
            if (folder == null)
            {
                folder = _dialogs.AskFolder(Loc.Get("MatlabFolderTitle"), null);
                if (folder == null)
                    return;
            }

            if (McpCatalog.ResolveMatlabRoot(folder) == null)
            {
                Banner = Loc.Get("MatlabFolderInvalid");
                BannerLevel = "warn";
                return;
            }

            _settings.MatlabInstallDir = McpCatalog.ResolveMatlabRoot(folder);
            _settingsService.Save(_settings);
        }
        else if (!_opencode.HasMcp(path, row.Id) && row.Def.Extra == McpExtra.Kompas)
        {
            if (!KompasConfig.Exists)
            {
                secret = _dialogs.AskSecret(row.Id, Loc.Get("TokenHintKompas"), row.TokenUrl);
                if (secret == null)
                    return;
            }

            var folder = SuggestKompasFolder();
            if (folder == null)
            {
                folder = _dialogs.AskFolder(Loc.Get("KompasFolderTitle"), null);
                if (folder == null)
                    return;
            }

            if (McpCatalog.ResolveStudyExe(folder) == null)
            {
                Banner = Loc.Get("KompasFolderInvalid");
                BannerLevel = "warn";
                return;
            }

            _settings.KompasInstallDir = folder;
            _settingsService.Save(_settings);
        }
        else if (!_opencode.HasMcp(path, row.Id) && row.TokenEnvKey != null)
        {
            secret = _dialogs.AskSecret(row.Id, Loc.Get("TokenHint"), row.TokenUrl);
            if (secret == null)
                return;
        }

        if (_opencode.HasMcp(path, row.Id))
        {
            _opencode.RemoveMcp(path, row.Id);
            RefreshInstallStatus();
            Banner = Loc.Get("RestartOpenCodeRemoved", row.Title);
            BannerLevel = "ok";
            return;
        }

        EnqueueMcp(row, secret, secret2);
    }

    private string? SuggestKompasFolder()
    {
        if (McpCatalog.ResolveStudyExe(_settings.KompasInstallDir) != null)
            return _settings.KompasInstallDir;
        foreach (var candidate in new[] { @"C:\APPs\ascon\kompas", @"C:\APPs\kompas" })
        {
            if (McpCatalog.ResolveStudyExe(candidate) != null)
                return candidate;
        }

        return null;
    }

    private void EnqueueMcp(McpRow row, string? secret, string? secret2)
    {
        lock (_mcpQueue)
        {
            if (_mcpQueue.Any(x => x.Row.Id == row.Id))
                return;
        }

        if (DownloadJobs.Any(j => j.Id == row.Id && j.IsActive))
            return;
        var job = new DownloadJob(row.Id, row.Title, Loc.Get("QueueQueued"));
        DownloadJobs.Add(job);
        ShowDownloadQueue = true;
        lock (_mcpQueue)
            _mcpQueue.Enqueue((row, secret, secret2, job));
        _ = PumpMcpQueueAsync();
    }

    private async Task PumpMcpQueueAsync()
    {
        if (Interlocked.Exchange(ref _mcpPump, 1) == 1)
            return;
        QueueBusy = true;
        try
        {
            while (true)
            {
                (McpRow Row, string? Secret, string? Secret2, DownloadJob Job) item;
                lock (_mcpQueue)
                {
                    if (_mcpQueue.Count == 0)
                        break;
                    item = _mcpQueue.Dequeue();
                }

                item.Job.StatusText = Loc.Get("QueueRunning");
                try
                {
                    var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
                    if (McpCatalog.NeedsKompasBin(item.Row.Def))
                        await _install.EnsureKompasMcpAsync(Lifetime.Token, item.Secret);
                    if (McpCatalog.NeedsMatlabBin(item.Row.Def))
                        await _install.InstallMatlabMcpAsync(_settings.MatlabInstallDir, Lifetime.Token);
                    if (McpCatalog.NeedsPython(item.Row.Def))
                        await _install.EnsureOfficeMcpAsync(Lifetime.Token);
                    if (McpCatalog.NeedsMathcadMcp(item.Row.Def))
                        await _install.EnsureMathcadMcpAsync(Lifetime.Token);
                    if (McpCatalog.NeedsMermaid(item.Row.Def))
                        await _install.EnsureMermaidMcpAsync(Lifetime.Token);
                    UnhideMcpId(item.Row.Id);
                    var node = McpCatalog.CreateNode(item.Row.Def, _settings, item.Secret, item.Secret2);
                    _opencode.UpsertMcp(path, item.Row.Id, node);
                    RememberUsed(item.Row.Id);
                    AppLog.Write(item.Row.Title + ": " + DescribeNode(node));
                    item.Job.StatusText = Loc.Get("QueueDone");
                    item.Job.IsActive = false;
                    Banner = Loc.Get(item.Secret != null ? "TokenSaved" : "RestartOpenCodeHint", item.Row.Title);
                    BannerLevel = "ok";
                }
                catch (Exception ex)
                {
                    var reason = Describe(ex);
                    AppLog.Write(item.Row.Title + ": " + reason);
                    item.Job.StatusText = reason.Length > 80 ? reason[..77] + "…" : reason;
                    item.Job.IsActive = false;
                    ShowError(ex);
                }

                RefreshInstallStatus();
                TrimDownloadJobs();
            }
        }
        finally
        {
            QueueBusy = false;
            Interlocked.Exchange(ref _mcpPump, 0);
            var more = false;
            lock (_mcpQueue)
                more = _mcpQueue.Count > 0;
            if (more)
                _ = PumpMcpQueueAsync();
        }
    }

    private void TrimDownloadJobs()
    {
        while (DownloadJobs.Count > 6)
        {
            var first = DownloadJobs[0];
            if (first.IsActive)
                break;
            DownloadJobs.RemoveAt(0);
        }

        ShowDownloadQueue = DownloadJobs.Count > 0;
    }

    private async Task SetMcpTokenAsync(McpRow row)
    {
        string? secret;
        string? secret2 = null;
        if (row.Def.Extra == McpExtra.Kompas)
        {
            secret = _dialogs.AskSecret(row.Id, Loc.Get("TokenHintKompas"), row.TokenUrl);
            if (secret == null)
                return;
            var folder = _dialogs.AskFolder(Loc.Get("KompasFolderTitle"), SuggestKompasFolder());
            if (folder == null)
                return;
            if (McpCatalog.ResolveStudyExe(folder) == null)
            {
                Banner = Loc.Get("KompasFolderInvalid");
                BannerLevel = "warn";
                return;
            }

            _settings.KompasInstallDir = folder;
            _settingsService.Save(_settings);
            await RunBusyAsync("BusyInstallingMcp", async ct =>
            {
                await _install.SaveKompasConfigAsync(secret, ct);
                var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
                _opencode.UpsertMcp(path, row.Id, McpCatalog.CreateNode(row.Def, _settings));
                RefreshInstallStatus();
                Banner = Loc.Get("TokenSaved");
                BannerLevel = "ok";
            });
            return;
        }

        if (row.Def.TokenEnvKey2 != null)
        {
            var es = row.Def.TokenEnvKey == "ES_URL";
            var pair = _dialogs.AskTwoSecrets(
                row.Id,
                Loc.Get(es ? "TokenHintEsUrl" : "TokenHintTelegramId"),
                Loc.Get(es ? "TokenHintEsKey" : "TokenHintTelegramHash"),
                row.TokenUrl);
            if (pair == null)
                return;
            secret = pair.Value.First;
            secret2 = pair.Value.Second;
        }
        else
        {
            secret = _dialogs.AskSecret(row.Id, Loc.Get("TokenHint"), row.TokenUrl);
            if (secret == null)
                return;
        }

        await RunBusyAsync("BusyInstallingMcp", async _ =>
        {
            var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
            _opencode.UpsertMcp(path, row.Id, McpCatalog.CreateNode(row.Def, _settings, secret, secret2));
            RefreshInstallStatus();
            Banner = Loc.Get("TokenSaved");
            BannerLevel = "ok";
        });
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (!int.TryParse(EditPort.Trim(), out var port) || port is < 1 or > 65535)
            return;
        var name = EditContainerName.Trim();
        if (name.Length == 0)
            return;
        var url = EditSearxngUrl.Trim();
        if (url.Length == 0)
            url = $"http://127.0.0.1:{port}";
        var lang = EditLanguageIndex switch
        {
            1 => "ru",
            2 => "en",
            _ => ""
        };
        if (!int.TryParse(EditOwnApiPort.Trim(), out var ownApiPort) || ownApiPort is < 1 or > 65535)
        {
            Banner = Loc.Get("ErrorOwnApiPort");
            BannerLevel = "err";
            return;
        }

        if (EditProxyEnabled)
        {
            if (!ProxyConfig.TryNormalize(EditProxyUrl, out _))
            {
                Banner = Loc.Get("ErrorProxyUrl");
                BannerLevel = "err";
                return;
            }
        }

        if (!int.TryParse(EditEgressPort.Trim(), out var egressPort) || egressPort is < 1 or > 65535)
        {
            Banner = Loc.Get("ErrorEgressPort");
            BannerLevel = "err";
            return;
        }

        var wasEgress = _settings.EgressEnabled;
        _settings = _settings.WithEditor(
            port,
            name,
            url.TrimEnd('/'),
            string.IsNullOrWhiteSpace(EditOpenCodePath) ? null : EditOpenCodePath.Trim(),
            lang);
        _settings = _settings.WithProxy(
            EditProxyEnabled,
            EditProxyUrl.Trim(),
            EditProxyUsername.Trim(),
            EditProxyPassword,
            EditProxyBypass.Trim());
        _settings.OwnApiPort = ownApiPort;
        _settings.EgressEnabled = EditEgressEnabled;
        _settings.EgressPort = egressPort;
        if (_settings.EgressControlPort == egressPort)
            _settings.EgressControlPort = egressPort == 18088 ? 18089 : 18088;
        _settings.EgressProxies = SplitLines(EditEgressProxies);
        _settings.EgressProxyListUrls = SplitLines(EditEgressProxyListUrls);
        _settings.EgressTorSocks = EditEgressTorSocks.Trim();
        _settings.EgressWarpSocks = EditEgressWarpSocks.Trim();
        _settings.EgressWarpCommand = EditEgressWarpCommand.Trim();
        _settings.EgressAutoRotate = EditEgressAutoRotate;
        _settings.EgressAutoContinue = EditEgressAutoContinue;
        _settings.EgressPhoneEnabled = EditEgressPhoneEnabled;
        _settings.EgressPhoneAdbPath = EditEgressPhoneAdbPath.Trim();
        _settings.EgressPhoneSerial = EditEgressPhoneSerial.Trim();
        _settings.EgressPhoneLocalIp = EditEgressPhoneLocalIp.Trim();
        _settings.EgressPhoneOfflineSeconds = int.TryParse(EditEgressPhoneOfflineSeconds.Trim(), out var phoneOff) ? Math.Clamp(phoneOff, 2, 30) : 5;
        _settings.EgressPhoneOnlineTimeoutSeconds = int.TryParse(EditEgressPhoneOnlineTimeoutSeconds.Trim(), out var phoneTimeout) ? Math.Clamp(phoneTimeout, 10, 180) : 45;
        _settings.EgressPhoneDailyLimitMb = int.TryParse(EditEgressPhoneDailyLimitMb.Trim(), out var phoneLimit) ? Math.Clamp(phoneLimit, 0, 1000000) : 0;
        _settings.EgressExitOrder = EgressService.NormalizeExitOrder(
            EditEgressExitOrder.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        _settings.EgressPreferWiredForSystem = EditEgressPreferWiredForSystem;
        _settings.EgressPhoneInterfaceMetric = int.TryParse(EditEgressPhoneInterfaceMetric.Trim(), out var phoneMetric) ? Math.Clamp(phoneMetric, 1, 9999) : 600;
        _settings.EgressHealthCheckSeconds = int.TryParse(EditEgressHealthCheckSeconds.Trim(), out var healthCheck) ? Math.Clamp(healthCheck, 0, 3600) : 60;
        _settings.EgressContinueModel = EditEgressContinueModel.Trim();
        _settings.EgressContinueAgent = EditEgressContinueAgent.Trim();
        _settings.EgressPreferredExit = EgressService.NormalizePreferredExit(EditEgressPreferredExit);
        _settings.EgressRotateIntervalMinutes = int.TryParse(EditEgressRotateIntervalMinutes.Trim(), out var rotateInterval) ? Math.Clamp(rotateInterval, 0, 1440) : 0;
        _settings.EgressMaxRotationsPerHour = int.TryParse(EditEgressMaxRotationsPerHour.Trim(), out var maxHourly) ? Math.Clamp(maxHourly, 0, 1000) : 0;
        _settings.EgressNotify = EditEgressNotify;
        EditEgressPreferredExit = _settings.EgressPreferredExit;
        EditEgressExitOrder = string.Join(", ", _settings.EgressExitOrder);
        EditEgressPhoneInterfaceMetric = _settings.EgressPhoneInterfaceMetric.ToString();
        EditEgressHealthCheckSeconds = _settings.EgressHealthCheckSeconds.ToString();
        _settingsService.Save(_settings);
        EgressPanelVisible = _settings.EgressEnabled;
        ApplyLanguage(SettingsService.ResolveLanguage(_settings));
        try
        {
            var cfg = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
            _opencode.RepairMcp(cfg);
            _opencode.ApplyProxyEnvironment(cfg, _settings);
            if (_opencode.HasDeepSeekProvider(cfg))
                _deepseek.ConnectProvider(_settings, _opencode, cfg);
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }

        try
        {
            if (_settings.EgressEnabled)
            {
                await _egress.StopAsync(_settings);
                await _egress.EnsureStartedAsync(_settings);
            }
            else if (wasEgress)
            {
                await _egress.StopAsync(_settings);
            }
        }
        catch (Exception ex)
        {
            Banner = Describe(ex);
            BannerLevel = "warn";
        }

        IsSettingsOpen = false;
        Banner = Loc.Get("SettingsSaved");
        BannerLevel = "ok";
        await RefreshAsync();
    }

    private static List<string> SplitLines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Length > 0 && !x.StartsWith('#'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RotateEgressAsync()
    {
        await RunBusyAsync("BusyEgressRotate", async ct =>
        {
            if (!_settings.EgressEnabled)
            {
                Banner = Loc.Get("EgressDisabled");
                BannerLevel = "warn";
                return;
            }

            await _egress.EnsureStartedAsync(_settings, null, ct);
            var status = await _egress.RotateAsync(_settings, ct);
            ApplyEgressStatus(status);
            Banner = status.Message.Length > 0 ? status.Message : Loc.Get("SettingsSaved");
            BannerLevel = status.Message.StartsWith("switched", StringComparison.OrdinalIgnoreCase) ? "ok" : "warn";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task TestEgressAsync()
    {
        await RunBusyAsync("BusyEgressTest", async ct =>
        {
            if (!_settings.EgressEnabled)
            {
                Banner = Loc.Get("EgressDisabled");
                BannerLevel = "warn";
                return;
            }
            await _egress.EnsureStartedAsync(_settings, null, ct);
            var ip = await EgressService.TestProxyAsync(_settings, ct);
            var status = await _egress.GetStatusAsync(_settings, ct);
            ApplyEgressStatus(status);
            if (ip.Length > 0)
            {
                var current = status.CurrentIp;
                Banner = Loc.Get("EgressTestOk", _settings.ResolvedEgressPort(), ip)
                    + (current.Length > 0 && current != ip ? " (" + current + ")" : "");
                BannerLevel = "ok";
            }
            else
            {
                Banner = Loc.Get("EgressTestFailed");
                BannerLevel = "warn";
            }
        });
    }

    [RelayCommand]
    private void ApplyEgressPreset(string? preset)
    {
        EditEgressEnabled = true;
        EditEgressWarpSocks = "127.0.0.1:40000";
        switch ((preset ?? "").Trim().ToLowerInvariant())
        {
            case "warp":
                EditEgressPhoneEnabled = false;
                EditEgressTorSocks = "";
                EditEgressExitOrder = "warp, proxies";
                break;
            case "warp_tor":
                EditEgressPhoneEnabled = false;
                EditEgressTorSocks = "127.0.0.1:9050";
                EditEgressExitOrder = "warp, tor, proxies";
                break;
            case "phone_warp":
                EditEgressPhoneEnabled = true;
                EditEgressTorSocks = "127.0.0.1:9050";
                EditEgressExitOrder = "phone, warp, tor, proxies";
                break;
            default:
                return;
        }
        Banner = Loc.Get("EgressPresetApplied");
        BannerLevel = "ok";
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RefreshEgressAsync()
    {
        await RunBusyAsync("BusyEgressStart", async ct =>
        {
            if (!_settings.EgressEnabled)
            {
                Banner = Loc.Get("EgressDisabled");
                BannerLevel = "warn";
                return;
            }

            await _egress.EnsureStartedAsync(_settings, null, ct);
            var status = await _egress.RefreshAsync(_settings, ct);
            ApplyEgressStatus(status);
            Banner = Loc.Get("EgressRefreshed");
            BannerLevel = "ok";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task StopAllAsync()
    {
        await RunBusyAsync("BusyStopAll", async ct =>
        {
            await StopAllServicesAsync(ct);
            await LoadStatusAsync(ct);
            Banner = Loc.Get("AllStopped");
            BannerLevel = "ok";
        });
    }

    private void ApplyLanguage(string lang)
    {
        Loc.SetLanguage(lang);
        IsRu = Loc.Language == "ru";
        IsEn = Loc.Language == "en";
        OnPropertyChanged(nameof(Loc));
        OnPropertyChanged(nameof(DeepSeekPowerText));
        OnPropertyChanged(nameof(AutoStartDeepSeekText));
        OnPropertyChanged(nameof(AutoStartSearxngText));
        OnPropertyChanged(nameof(AutoStartOpenCodeText));
        OnPropertyChanged(nameof(AutoStartRuneText));
        ApplyStatusTexts();
        RefreshInstallStatus();
        if (Loc.Language == "ru")
            _ = FillRuHintsAsync(Lifetime.Token, null);
    }

    private void RefreshInstallStatus()
    {
        var nodeOk = _node.IsNpxAvailable() || _install.IsNodeInstalled();
        var dockerOk = _docker.IsInstalled();
        var ocOk = _install.IsOpenCodeInstalled();
        var pythonOk = InstallService.FindPython312() != null;
        var deepSeekOk = DeepSeekBridgeService.IsDeployed(DeepSeekBridgeService.ResolveDir(_settings));
        var dsPath = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
        var deepSeekConnected = _opencode.HasDeepSeekProvider(dsPath);
        PythonInstallStatus = Loc.Get(pythonOk ? "StatusInstalled" : "StatusMissing");
        PythonInstallLevel = pythonOk ? "ok" : "mute";
        DeepSeekInstallStatus = Loc.Get(deepSeekOk ? "StatusInstalled" : "StatusMissing");
        DeepSeekInstallLevel = deepSeekOk ? "ok" : "mute";
        ShowInstallDeepSeek = !deepSeekOk || !deepSeekConnected;
        var matlabOk = _install.IsMatlabInstalled(_settings.MatlabInstallDir);
        var matlabMcpOk = _install.IsMatlabMcpInstalled();
        var mathcadMcpOk = _install.IsMathcadMcpInstalled();
        NodeInstallStatus = Loc.Get(nodeOk ? "StatusInstalled" : "StatusMissing");
        NodeInstallLevel = nodeOk ? "ok" : "mute";
        DockerInstallStatus = Loc.Get(dockerOk ? "StatusInstalled" : "StatusMissing");
        DockerInstallLevel = dockerOk ? "ok" : "mute";
        OpenCodeInstallStatus = Loc.Get(ocOk ? "StatusInstalled" : "StatusMissing");
        OpenCodeInstallLevel = ocOk ? "ok" : "mute";
        MatlabInstallStatus = Loc.Get(matlabOk ? "StatusInstalled" : "StatusMissing");
        MatlabInstallLevel = matlabOk ? "ok" : "mute";
        MatlabMcpInstallStatus = Loc.Get(matlabMcpOk ? "StatusInstalled" : "StatusMissing");
        MatlabMcpInstallLevel = matlabMcpOk ? "ok" : "mute";
        MathcadMcpInstallStatus = Loc.Get(mathcadMcpOk ? "StatusInstalled" : "StatusMissing");
        MathcadMcpInstallLevel = mathcadMcpOk ? "ok" : "mute";
        if (!string.IsNullOrEmpty(_installingComponent))
            SetInstallState(_installingComponent, Loc.Get("StatusInstalling"), "busy");
        ShowInstallNode = !nodeOk;
        ShowInstallDocker = !dockerOk;
        ShowInstallOpenCode = !ocOk;
        ShowInstallMatlabMcp = !matlabMcpOk;
        ShowInstallMathcadMcp = !mathcadMcpOk;
        var path = dsPath;
        try
        {
            _opencode.RepairMcp(path);
            _opencode.ApplyProxyEnvironment(path, _settings);
        }
        catch
        {
        }

        foreach (var row in McpRows)
        {
            row.Hint = McpRegistry.FormatHint(row.Def, Loc, _hintRu);
            row.DetailsText = row.ShowGuide ? Loc.Get("McpDetails") : "";
            row.TokenText = row.ShowToken ? Loc.Get("McpToken") : "";
            var on = _opencode.HasMcp(path, row.Id);
            row.IsOn = on;
            row.StatusText = Loc.Get(on ? "McpConnected" : "StatusMissing");
            row.ActionText = Loc.Get(on ? "RemoveMcp" : "AddMcp");
        }

        RebuildUsed(path);
        RefreshRemoteIds(path);
        ApplyMcpFilter();
        HasMissingComponents = ShowInstallNode || ShowInstallDocker || ShowInstallOpenCode || ShowInstallDeepSeek;
    }

    private void RememberUsed(string id)
    {
        _settings.UsedMcpIds ??= [];
        if (_settings.UsedMcpIds.Contains(id))
            return;
        _settings.UsedMcpIds.Add(id);
        _settingsService.Save(_settings);
    }

    private void RebuildUsed(string path)
    {
        _settings.UsedMcpIds ??= [];
        var changed = false;
        foreach (var id in _opencode.ListMcpIds(path))
        {
            if (_settings.UsedMcpIds.Contains(id))
                continue;
            _settings.UsedMcpIds.Add(id);
            changed = true;
        }

        if (changed)
            _settingsService.Save(_settings);

        UsedMcpRows.Clear();
        foreach (var id in _settings.UsedMcpIds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var row = McpRows.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (row == null)
            {
                if (!_extraUsed.TryGetValue(id, out row))
                {
                    row = new McpRow(new McpDef(id, id, "", "", ""), ToggleMcpAsync, OpenMcpGuide, SetMcpTokenAsync, MuteMcp);
                    _extraUsed[id] = row;
                }

                var on = _opencode.HasMcp(path, id);
                row.IsOn = on;
                row.Hint = id;
                row.StatusText = Loc.Get(on ? "McpConnected" : "StatusMissing");
                row.ActionText = Loc.Get("RemoveMcp");
            }

            UsedMcpRows.Add(row);
        }
    }

    [RelayCommand]
    private void ForgetMcp(McpRow? row)
    {
        if (row == null)
            return;
        var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
        try
        {
            if (_opencode.HasMcp(path, row.Id))
                _opencode.RemoveMcp(path, row.Id);
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return;
        }

        _settings.UsedMcpIds?.Remove(row.Id);
        _settingsService.Save(_settings);
        RefreshInstallStatus();
    }

    [RelayCommand]
    private void OpenKeys()
    {
        var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
        var rows = _opencode.ListSecrets(path).Select(s => new KeyRow(
            s.Id,
            TitleFor(s.Id),
            s.Key,
            s.Place,
            s.Value,
            UrlFor(s.Id))).ToList();
        _dialogs.ShowKeys(rows, (row, value) =>
        {
            _opencode.SetSecret(path, row.Id, row.KeyName, row.Place, value);
            Banner = Loc.Get("KeysSaved");
            BannerLevel = "ok";
        });
    }

    private string TitleFor(string id)
    {
        if (id.Equals(OpenCodeService.DeepSeekProviderId, StringComparison.OrdinalIgnoreCase))
            return "DeepSeek Free (OwnApi)";
        return McpCatalog.All.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? id;
    }

    private static string? UrlFor(string id)
    {
        var def = McpCatalog.All.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(def?.TokenUrl))
            return def.TokenUrl;
        return id.ToLowerInvariant() switch
        {
            "exa" => "https://dashboard.exa.ai/api-keys",
            "context7" => "https://context7.com/dashboard",
            "huggingface" => "https://huggingface.co/settings/tokens",
            "github" => "https://github.com/settings/tokens",
            _ => null
        };
    }

    private void MuteMcp(McpRow row)
    {
        _settings.HiddenMcpIds ??= [];
        if (_settings.HiddenMcpIds.Contains(row.Id))
            _settings.HiddenMcpIds.Remove(row.Id);
        else
            _settings.HiddenMcpIds.Add(row.Id);
        _settingsService.Save(_settings);
        ApplyMcpFilter();
    }

    private void UnhideMcpId(string id)
    {
        if (_settings.HiddenMcpIds.Remove(id))
            _settingsService.Save(_settings);
    }

    private bool IsHidden(string id) => _settings.HiddenMcpIds.Contains(id);

    private async Task EnsureRegistryAsync(CancellationToken ct)
    {
        if (_registryLoaded)
            return;
        var dir = Path.GetDirectoryName(_settingsService.FilePath) ?? "";
        var cache = Path.Combine(dir, "mcp-registry.json");
        IReadOnlyList<McpDef> extra;
        try
        {
            extra = await _install.LoadRegistryAsync(cache, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            extra = [];
        }

        var have = new HashSet<string>(McpRows.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        var npmAdded = 0;
        var remoteAdded = 0;
        foreach (var def in extra)
        {
            if (!have.Add(def.Id))
                continue;
            if (def.Package.Length > 0 && McpRows.Any(r => r.Def.Package.Equals(def.Package, StringComparison.OrdinalIgnoreCase)))
                continue;
            var remoteOnly = def.Package.Length == 0 && !string.IsNullOrEmpty(def.RemoteUrl);
            if (remoteOnly)
            {
                if (remoteAdded >= 400)
                    continue;
                remoteAdded++;
            }
            else if (npmAdded >= 200)
            {
                continue;
            }
            else
            {
                npmAdded++;
            }

            McpRows.Add(new McpRow(def, ToggleMcpAsync, OpenMcpGuide, SetMcpTokenAsync, MuteMcp));
        }

        _registryLoaded = true;
    }

    private string HintCachePath =>
        Path.Combine(Path.GetDirectoryName(_settingsService.FilePath) ?? "", "mcp-hints-ru.json");

    private async Task FillRuHintsAsync(CancellationToken ct, TimeSpan? budget)
    {
        if (Loc.Language != "ru")
            return;
        if (Interlocked.Exchange(ref _hintRuBusy, 1) == 1)
            return;
        CancellationTokenSource? budgetCts = null;
        try
        {
            var token = ct;
            if (budget is { } span)
            {
                budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budgetCts.CancelAfter(span);
                token = budgetCts.Token;
            }

            var texts = McpRows
                .Where(r => string.IsNullOrEmpty(r.HintKey) && !string.IsNullOrWhiteSpace(r.Def.Hint))
                .Select(r => r.Def.Hint!)
                .Take(40)
                .ToList();
            var map = await _install.TranslateHintsToRuAsync(texts, HintCachePath, token);
            ApplyHintMap(map);
        }
        catch (OperationCanceledException)
        {
            ApplyHintMap(McpRegistry.ReadHintCache(HintCachePath));
        }
        catch
        {
        }
        finally
        {
            budgetCts?.Dispose();
            Interlocked.Exchange(ref _hintRuBusy, 0);
        }
    }

    private void ApplyHintMap(Dictionary<string, string> map)
    {
        _hintRu = map;
        foreach (var row in McpRows)
            row.Hint = McpRegistry.FormatHint(row.Def, Loc, _hintRu);
    }

    private void ApplyMcpFilter()
    {
        FilteredMcpRows.Clear();
        FilteredUsedRows.Clear();
        var q = (McpSearch ?? "").Trim();
        var tab = McpFilter;

        // Rows that were configured manually or came from another source live
        // only in UsedMcpRows; show them alongside the catalogue too.
        var candidates = new List<McpRow>(McpRows.Count + UsedMcpRows.Count);
        candidates.AddRange(McpRows);
        var known = new HashSet<string>(McpRows.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var extra in UsedMcpRows)
        {
            // Only show manually configured servers that are actually in the
            // OpenCode config; without a catalogue definition we cannot add
            // them back.
            if (extra.IsOn && known.Add(extra.Id))
                candidates.Add(extra);
        }

        var installed = new List<McpRow>();
        var rest = new List<McpRow>();
        foreach (var row in candidates)
        {
            if (q.Length > 0 && !RowMatches(row, q))
                continue;
            var hidden = IsHidden(row.Id);
            var on = row.IsOn;
            bool keep = tab switch
            {
                "installed" => on,
                "hidden" => hidden && !on,
                "nokey" => !hidden && row.TokenEnvKey == null,
                _ => !hidden || on
            };
            if (!keep)
                continue;
            if (on)
            {
                row.ShowMute = false;
                row.MuteText = "";
                installed.Add(row);
            }
            else if (hidden)
            {
                row.ShowMute = true;
                row.MuteText = Loc.Get("McpRestore");
                rest.Add(row);
            }
            else
            {
                row.ShowMute = true;
                row.MuteText = Loc.Get("McpHide");
                rest.Add(row);
            }
        }

        installed.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));
        rest.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));

        foreach (var row in installed)
            FilteredMcpRows.Add(row);
        var room = tab is "installed" or "hidden" ? int.MaxValue : (q.Length == 0 ? 60 : 250);
        var taken = 0;
        foreach (var row in rest)
        {
            if (taken >= room)
                break;
            FilteredMcpRows.Add(row);
            taken++;
        }

        ShowCatalogMore = taken < rest.Count;
        ShowFilterEmpty = FilteredMcpRows.Count == 0;
        OnPropertyChanged(nameof(HasInstalledMcps));
    }

    public bool HasInstalledMcps => UsedMcpRows.Any(r => r.IsOn) || McpRows.Any(r => r.IsOn);

    private static bool RowMatches(McpRow row, string q)
    {
        if (q.Length == 0)
            return true;
        return row.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || row.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
            || row.Hint.Contains(q, StringComparison.OrdinalIgnoreCase)
            || McpRegistry.Matches(row.Def with { Hint = row.Hint }, q);
    }

    private bool PassesKind(McpRow row) => McpFilter switch
    {
        "key" => row.TokenEnvKey != null,
        "nokey" => row.TokenEnvKey == null,
        "npm" => !string.IsNullOrEmpty(row.Def.Package),
        "remote" => IsRemoteRow(row),
        _ => true
    };

    private void RefreshRemoteIds(string path)
    {
        _remoteConfigIds.Clear();
        foreach (var id in _opencode.ListRemoteIds(path))
            _remoteConfigIds.Add(id);
    }

    private bool IsRemoteRow(McpRow row) =>
        _remoteConfigIds.Contains(row.Id)
        || (string.IsNullOrEmpty(row.Def.Package) && !string.IsNullOrEmpty(row.Def.RemoteUrl));

    private static bool IsCurated(McpRow row) => !string.IsNullOrEmpty(row.Def.HintKey);

    private static bool UsedMatches(McpRow row, string q)
    {
        if (q.Length == 0)
            return true;
        return row.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || row.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
            || row.Hint.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void OpenMcpGuide(McpRow row)
    {
        if (row.GuideKey == null)
            return;
        _dialogs.ShowGuide(row.Id, Loc.Get(row.GuideKey), row.TokenUrl);
    }

    private async Task LoadExtraStatusAsync(CancellationToken ct)
    {
        var egress = await _egress.GetStatusAsync(_settings, ct);
        ApplyEgressStatus(egress);
        var status = await _deepseek.GetStatusAsync(_settings, ct);
        if (status.Running)
            _deepSeekWanted = true;
        DeepSeekStatusText = status switch
        {
            { Running: true } => Loc.Get("DeepSeekRunning", status.Port),
            { Deployed: true } => Loc.Get("DeepSeekStoppedStatus"),
            _ => Loc.Get("DeepSeekNotInstalled")
        };
        DeepSeekLevel = status.Running ? "ok" : status.Deployed ? "warn" : "mute";
        ShowStartDeepSeek = status.Deployed && !status.Running;
        ShowStopDeepSeek = status.Running;
        ShowLoginDeepSeek = status.Deployed;
    }

    private void ApplyEgressStatus(EgressStatus status)
    {
        EgressPanelVisible = _settings.EgressEnabled;
        if (!_settings.EgressEnabled)
        {
            EgressStatusText = Loc.Get("EgressDisabled");
            EgressLevel = "mute";
            ShowRotateEgress = false;
            ShowEgressPhoneTraffic = false;
            EgressPhoneTrafficText = "";
            EgressGuardText = "";
            EgressRotateLogText = "";
            EgressTorText = "";
        }
        else if (status.Running)
        {
            EgressStatusText = Loc.Get(
                "EgressRunning",
                status.Current,
                string.IsNullOrEmpty(status.CurrentIp) ? ":" : status.CurrentIp,
                status.Entries,
                status.RotateCount);
            EgressLevel = "ok";
            ShowRotateEgress = true;
            ApplyPhoneTraffic(status.PhoneTraffic);
            EgressGuardText = Loc.Get(
                "EgressGuardSummary",
                Loc.Get(status.GuardAutoRotate ? "CommonOn" : "CommonOff"),
                Loc.Get(status.GuardAutoContinue ? "CommonOn" : "CommonOff"))
                + Environment.NewLine
                + (string.IsNullOrWhiteSpace(status.GuardLastEvent)
                    ? Loc.Get("EgressNoEventYet")
                    : Loc.Get("EgressLastEvent", status.GuardLastEvent))
                + Environment.NewLine
                + Loc.Get("EgressGuardDetails",
                    string.IsNullOrWhiteSpace(status.GuardModel) ? "default" : status.GuardModel,
                    string.IsNullOrWhiteSpace(status.PreferredExit) ? Loc.Get("EgressExitAuto") : status.PreferredExit,
                    status.HourlyRotations,
                    status.MaxRotationsPerHour > 0 ? status.MaxRotationsPerHour.ToString() : "∞");
            EgressTorText = status.TorBootstrap >= 0
                ? Loc.Get("EgressTorBootstrap", status.TorBootstrap)
                : Loc.Get("EgressTorNoControl");
            if (_settings.EgressNotify)
            {
                if (status.CurrentIp.Length > 0 && _notifiedIp.Length == 0)
                    _notifiedIp = status.CurrentIp;
                else if (status.CurrentIp.Length > 0 && _notifiedIp != status.CurrentIp)
                {
                    _notifiedIp = status.CurrentIp;
                    Notify(Loc.Get("NotifyIpChanged", status.Current, status.CurrentIp));
                }
                if (status.GuardLastEvent.Length > 0 && status.GuardLastEvent != _notifiedEvent)
                {
                    _notifiedEvent = status.GuardLastEvent;
                    Notify(status.GuardLastEvent);
                }
            }
            var rotations = status.RotateLog ?? [];
            EgressRotateLogText = (rotations.Count == 0
                ? Loc.Get("EgressRotateLogEmpty")
                : string.Join(Environment.NewLine, rotations))
                + (string.IsNullOrWhiteSpace(status.ExitStats) ? "" : Environment.NewLine + Loc.Get("EgressExitStats", status.ExitStats));
        }
        else
        {
            EgressStatusText = Loc.Get("EgressNotRunning");
            EgressLevel = "warn";
            ShowRotateEgress = false;
            ShowEgressPhoneTraffic = false;
            EgressPhoneTrafficText = "";
            EgressGuardText = "";
            EgressRotateLogText = "";
            EgressTorText = "";
        }

        var events = status.Events ?? [];
        EgressEventsText = events.Count == 0
            ? Loc.Get("EgressNoEvents")
            : string.Join(Environment.NewLine, events);
    }

    private void Notify(string message)
    {
        if (!_settings.EgressNotify || string.IsNullOrWhiteSpace(message))
            return;
        try
        {
            _notifier?.Notify("XNGPad", message);
            AppLog.Write("notify: " + message);
        }
        catch
        {
        }
    }

        private void ApplyPhoneTraffic(PhoneTrafficStatus? traffic)
    {
        if (traffic == null || (traffic.Total <= 0 && traffic.LimitBytes <= 0))
        {
            ShowEgressPhoneTraffic = false;
            EgressPhoneTrafficText = "";
            return;
        }

        var limit = traffic.LimitBytes > 0
            ? $" / {FormatBytes(traffic.LimitBytes)} ({traffic.Percent}%)"
            : "";
        var text = Loc.Get(
            "EgressPhoneTraffic",
            traffic.Day,
            FormatBytes(traffic.Rx),
            FormatBytes(traffic.Tx),
            FormatBytes(traffic.Total),
            limit);
        if (traffic.Exceeded)
            text += Environment.NewLine + Loc.Get("EgressPhoneTrafficExceeded");
        else if (traffic.Warn)
            text += Environment.NewLine + Loc.Get("EgressPhoneTrafficWarn");
        EgressPhoneTrafficText = text;
        ShowEgressPhoneTraffic = true;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / (1024.0 * 1024):0.0} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes} B";
    }

    /// <summary>
    /// Refreshes the egress card (including the phone traffic counter) while
    /// the window is open. The timer stops when Lifetime is cancelled.
    /// </summary>
    public void StartEgressPolling()
    {
        if (_egressTimer != null)
            return;
        _egressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _egressTimer.Tick += async (_, _) =>
        {
            if (_egressPollBusy != 0 || IsBusy || Lifetime.IsCancellationRequested)
                return;
            if (!_settings.EgressEnabled && !_deepSeekWanted)
                return;
            _egressPollBusy = 1;
            try
            {
                _egressTicks++;
                if (_settings.EgressEnabled)
                {
                    var status = await _egress.GetStatusAsync(_settings, Lifetime.Token);
                    if (!Lifetime.IsCancellationRequested)
                        ApplyEgressStatus(status);
                }
                if (_deepSeekWanted && _egressTicks % 6 == 0)
                    await MaintainDeepSeekAsync(Lifetime.Token);
            }
            catch
            {
                // keep the previous status; the next tick retries
            }
            finally
            {
                _egressPollBusy = 0;
            }
        };
        Lifetime.Token.Register(() =>
        {
            var timer = _egressTimer;
            if (timer == null)
                return;
            if (timer.Dispatcher.CheckAccess())
                timer.Stop();
            else
                timer.Dispatcher.BeginInvoke(timer.Stop);
        });
        _egressTimer.Start();
    }

    private async Task MaintainDeepSeekAsync(CancellationToken ct)
    {
        if (_deepSeekRestartBusy != 0 || !_deepSeekWanted || ct.IsCancellationRequested)
            return;
        if ((DateTime.UtcNow - _deepSeekLastAttempt).TotalSeconds < 30)
            return;
        _deepSeekRestartBusy = 1;
        try
        {
            var status = await _deepseek.GetStatusAsync(_settings, ct);
            if (!status.Running && status.Deployed)
            {
                _deepSeekLastAttempt = DateTime.UtcNow;
                await _deepseek.StartAsync(_settings, null, ct);
                if (!ct.IsCancellationRequested)
                    AppLog.Write("OwnApi: auto-restarted");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _deepSeekLastAttempt = DateTime.UtcNow;
            AppLog.Write("OwnApi auto-restart failed: " + ex.Message);
        }
        finally
        {
            _deepSeekRestartBusy = 0;
        }
    }

    private async Task LoadAutoStartAsync(CancellationToken ct)
    {
        AutoStartDeepSeek = await AutoStartService.IsEnabledAsync(_runner, AutoStartService.DeepSeek, ct);
        AutoStartSearxng = await AutoStartService.IsEnabledAsync(_runner, AutoStartService.Searxng, ct);
        AutoStartOpenCode = await AutoStartService.IsEnabledAsync(_runner, AutoStartService.OpenCode, ct);
        RuneAutoStartAvailable = RuneAutoStartService.IsPresent();
        RuneAutoStartDisabled = RuneAutoStartService.IsDisabledByUs();
    }

    private async Task LoadStatusAsync(CancellationToken ct)
    {
        try
        {
            await LoadExtraStatusAsync(ct);
            await LoadAutoStartAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        _cliMissing = _docker.DesktopPresentButCliMissing();
        _desktopRunning = _docker.IsDesktopProcessRunning();
        if (!_docker.IsInstalled())
        {
            _dockerKind = DockerKind.Missing;
            _searxngKind = SearxngKind.Off;
            _containerExists = false;
            _wslHint = false;
            ReadOpenCode();
            ApplyStatusTexts();
            return;
        }

        var daemon = await _docker.GetDaemonInfoAsync(ct);
        _wslHint = daemon.LooksLikeWslOrEngine;
        if (!daemon.Running)
        {
            _dockerKind = DockerKind.InstalledNotRunning;
            _searxngKind = SearxngKind.Off;
            _containerExists = false;
            ReadOpenCode();
            ApplyStatusTexts();
            return;
        }

        _dockerKind = DockerKind.Ok;
        var info = await _docker.InspectAsync(_settings.ResolvedContainerName(), ct);
        _containerExists = info.Exists;
        if (info.Exists && info.Running)
            _searxngKind = SearxngKind.Running;
        else
            _searxngKind = SearxngKind.Off;
        ReadOpenCode();
        ApplyStatusTexts();
    }

    private void ReadOpenCode()
    {
        var path = _opencode.ResolvePath(_settings.OpenCodeConfigPath);
        _openCodeKind = _opencode.ReadStatus(path);
    }

    private void ApplyStatusTexts()
    {
        DockerStatusText = _dockerKind switch
        {
            DockerKind.Ok => Loc.Get("DockerOk"),
            DockerKind.InstalledNotRunning => Loc.Get("DockerInstalledNotRunning"),
            _ => Loc.Get("DockerMissing")
        };
        DockerLevel = _dockerKind switch
        {
            DockerKind.Ok => "ok",
            DockerKind.InstalledNotRunning => "warn",
            _ => "err"
        };

        SearxngStatusText = _searxngKind switch
        {
            SearxngKind.Running => Loc.Get("SearxngRunning", _settings.ResolvedUrl()),
            SearxngKind.Pulling => Loc.Get("SearxngPulling"),
            SearxngKind.Starting => Loc.Get("SearxngStarting"),
            _ => Loc.Get("SearxngOff")
        };
        SearxngLevel = _searxngKind switch
        {
            SearxngKind.Running => "ok",
            SearxngKind.Pulling or SearxngKind.Starting => "busy",
            _ => "mute"
        };

        OpenCodeStatusText = _openCodeKind switch
        {
            OpenCodeKind.Connected => Loc.Get("OpenCodeConnected"),
            OpenCodeKind.McpMissing => Loc.Get("OpenCodeMcpMissing"),
            OpenCodeKind.InvalidJson => Loc.Get("OpenCodeInvalidJson"),
            _ => Loc.Get("OpenCodeConfigMissing")
        };
        OpenCodeLevel = _openCodeKind switch
        {
            OpenCodeKind.Connected => "ok",
            OpenCodeKind.InvalidJson => "err",
            OpenCodeKind.McpMissing => "warn",
            _ => "mute"
        };

        OpenCodeRunning = IsOpenCodeProcessRunning();
        OnPropertyChanged(nameof(OpenCodePowerText));
        ShowDownloadDocker = _dockerKind == DockerKind.Missing || _cliMissing;
        ShowStartDocker = _dockerKind == DockerKind.InstalledNotRunning;
        ShowEnableSearxng = _dockerKind == DockerKind.Ok && _searxngKind != SearxngKind.Running && _searxngKind != SearxngKind.Pulling;
        ShowDisableSearxng = _searxngKind == SearxngKind.Running;
        ShowConnect = _dockerKind == DockerKind.Ok && _openCodeKind != OpenCodeKind.Connected;
        ShowDisconnect = _openCodeKind == OpenCodeKind.Connected;
        ShowOpenSearxng = _searxngKind == SearxngKind.Running;
        ShowLog = _dockerKind == DockerKind.Ok && _containerExists;
        ShowDockerHint = _dockerKind == DockerKind.Missing || _cliMissing;
    }

    private async Task RunBusyAsync(string busyKey, Func<CancellationToken, Task> action)
    {
        if (IsBusy)
            return;
        IsBusy = true;
        BusyText = Loc.Get(busyKey);
        try
        {
            await action(Lifetime.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowError(ex);
            try
            {
                await LoadStatusAsync(Lifetime.Token);
            }
            catch
            {
            }
        }
        finally
        {
            IsBusy = false;
            BusyText = "";
        }
    }

    private string Describe(Exception ex)
    {
        if (ex is XNGPadException sd)
        {
            var msg = Loc.Get(sd.Key, sd.Args);
            if (!string.IsNullOrWhiteSpace(sd.Detail))
                msg += " — " + sd.Detail;
            return msg;
        }

        return ex.Message;
    }

    private static string DescribeNode(JsonObject node)
    {
        if (node["url"] is JsonValue url)
            return "remote " + url.GetValue<string>();
        if (node["command"] is JsonArray cmd)
            return string.Join(' ', cmd.Select(x => x?.ToString()?.Trim('"') ?? ""));
        return node["type"]?.ToString() ?? "mcp";
    }

    private void ShowError(Exception ex)
    {
        ShowDownloadNode = false;
        BannerLevel = "err";
        if (ex is BrokenOpenCodeJsonException broken)
            Banner = Loc.Get(broken.Key, broken.Args);
        else if (ex is XNGPadException sd)
        {
            Banner = Loc.Get(sd.Key, sd.Args);
            if (!string.IsNullOrWhiteSpace(sd.Detail))
                Banner += Environment.NewLine + sd.Detail;
        }
        else
            Banner = Loc.Get("ErrorGeneric");
    }
}
