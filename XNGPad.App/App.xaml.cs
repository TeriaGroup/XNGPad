using System.IO;
using System.Net.Http;
using System.Windows;
using XNGPad.App.Services;
using XNGPad.App.ViewModels;
using XNGPad.Core.Models;
using XNGPad.Core.Services;

namespace XNGPad.App;

public partial class App : Application
{
    private void TitleBarMinimize_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow((DependencyObject)sender) is { } window)
            window.WindowState = WindowState.Minimized;
    }

    private void TitleBarMaximize_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow((DependencyObject)sender) is not { } window)
            return;
        if (window.ResizeMode is not (ResizeMode.CanResize or ResizeMode.CanResizeWithGrip))
            return;
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void TitleBarClose_Click(object sender, RoutedEventArgs e)
    {
        Window.GetWindow((DependencyObject)sender)?.Close();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((_, args) =>
            {
                if (args.Source is Window window)
                    DarkCaption.Apply(window);
            }));
        base.OnStartup(e);

        // A portable update downloaded during the previous session is swapped
        // in before any service starts; the new exe is launched and this
        // process exits. Scheduled --task runs never restart the UI.
        var isTaskMode = e.Args.Length >= 2 && e.Args[0].Equals("--task", StringComparison.OrdinalIgnoreCase);
        var processPath = Environment.ProcessPath;
        if (!isTaskMode && !string.IsNullOrEmpty(processPath)
            && Path.GetFileName(processPath) == "XNGPad.exe"
            && UpdateService.TryApplyPending(processPath!))
        {
            Shutdown();
            return;
        }

        var settingsService = new SettingsService();
        var settings = settingsService.Load();
        var loc = new LocalizationService();
        loc.SetLanguage(SettingsService.ResolveLanguage(settings));

        var runner = new ProcessRunner();
        var docker = new DockerService(runner);
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        var searxng = new SearxngService(docker, http);
        var opencode = new OpenCodeService();
        var node = new NodeService();
        var installHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        var install = new InstallService(runner, installHttp);
        var deepseek = new DeepSeekBridgeService(runner, install);
        var egress = new EgressService(install);
        var orchestrator = new DependencyOrchestrator(docker, searxng, deepseek, opencode, install, egress);

        if (e.Args.Length >= 2 && e.Args[0].Equals("--task", StringComparison.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                await RunTaskAsync(e.Args[1], settings, docker, searxng, deepseek, orchestrator, egress);
            }
            catch
            {
                // Hidden logon tasks must never show a dialog or keep a process alive.
            }

            Shutdown();
            return;
        }

        var dialogs = new AppDialogs(loc);
        using var notifier = new TrayNotifier();
        var vm = new MainViewModel(
            docker,
            searxng,
            opencode,
            loc,
            settingsService,
            node,
            install,
            dialogs,
            settings,
            deepseek,
            orchestrator,
            runner,
            egress,
            notifier);
        var window = new MainWindow(vm);
        dialogs.Owner = window;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        window.Closed += async (_, _) =>
        {
            try
            {
                vm.Lifetime.Cancel();
            }
            catch
            {
            }

            try
            {
                // Leave nothing behind: sidecar, WARP proxy mode, OwnApi and
                // SearXNG are stopped before the process exits.
                await vm.StopAllServicesAsync();
            }
            catch
            {
            }

            Shutdown();
        };
        window.Show();
        UpdateService.MarkStarted();
        vm.StartEgressPolling();
    }

    private static async Task RunTaskAsync(
        string task,
        AppSettings settings,
        DockerService docker,
        SearxngService searxng,
        DeepSeekBridgeService deepseek,
        DependencyOrchestrator orchestrator,
        EgressService egress)
    {
        var id = AutoStartService.NormalizeTask(task);
        switch (id)
        {
            case AutoStartService.DeepSeek:
                if (settings.EgressEnabled)
                    await egress.EnsureStartedAsync(settings);
                var opencode = new OpenCodeService();
                var opencodePath = opencode.ResolvePath(settings.OpenCodeConfigPath);
                if (opencode.HasDeepSeekProvider(opencodePath))
                    await deepseek.StartAsync(settings);
                break;

            case AutoStartService.Searxng:
                if (await docker.StartDesktopAsync())
                    await searxng.EnsureContainerAsync(settings, recreate: false, progress: null);
                break;

            case AutoStartService.OpenCode:
                await orchestrator.PrepareForOpenCodeAsync(settings);
                var exe = InstallService.FindOpenCodeDesktop();
                if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                    DependencyOrchestrator.StartOpenCodeProcess(exe!, settings);
                break;
        }
    }
}
