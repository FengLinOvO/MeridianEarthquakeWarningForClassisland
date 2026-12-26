using System.IO;
using Avalonia.Threading;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Meridian.EarthquakeWarning.Services;
using Meridian.EarthquakeWarning.Settings;

namespace Meridian.EarthquakeWarning;

[PluginEntrance]
public sealed class Plugin : PluginBase
{
    public static Plugin? Current { get; private set; }
    public static SettingsStore? SettingsStoreInstance { get; private set; }
    public static GeoLocationService? GeoLocationServiceInstance { get; private set; }
    public static EewService? EewServiceInstance { get; private set; }
    public static AudioService? AudioServiceInstance { get; private set; }
    public static WarningEngine? WarningEngineInstance { get; private set; }
    public static WarningWindowService? WarningWindowServiceInstance { get; private set; }

    public PluginSettings Settings { get; private set; } = null!;
    public string ConfigDirectory { get; private set; } = null!;

    private CancellationTokenSource? _runtimeCts;

    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        Current = this;
        ConfigDirectory = Path.Combine(PluginConfigFolder, "Meridian.EarthquakeWarning");
        Directory.CreateDirectory(ConfigDirectory);
        Settings = PluginSettings.Load(Path.Combine(ConfigDirectory, "settings.json"));

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) ErrorReporter.ReportCrash(ex, "AppDomain.UnhandledException");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ErrorReporter.Report(e.Exception, "TaskScheduler.UnobservedTaskException");
            e.SetObserved();
        };

        // 立即构造插件核心服务，不再依赖宿主在 Host.StartAsync 中解析托管服务。
        // 若其他插件在托管服务构造阶段抛出异常或卡住，宿主将无法解析到本插件注册在后面的服务，
        // 提前构造可以保证本插件自身始终拥有可用的实例。
        var settingsStore = new SettingsStore();
        SettingsStoreInstance = settingsStore;
        services.AddSingleton(settingsStore);

        var audioService = new AudioService();
        AudioServiceInstance = audioService;
        services.AddSingleton(audioService);

        var geoLocationService = new GeoLocationService();
        GeoLocationServiceInstance = geoLocationService;
        services.AddSingleton(geoLocationService);

        var windowService = new WarningWindowService();
        WarningWindowServiceInstance = windowService;
        services.AddSingleton(windowService);

        var warningEngine = new WarningEngine(audioService, windowService, settingsStore);
        WarningEngineInstance = warningEngine;
        services.AddSingleton(warningEngine);

        var eewService = new EewService(warningEngine);
        EewServiceInstance = eewService;
        services.AddSingleton(eewService);

        services.AddNotificationProvider<EewNotificationProvider, GeneralSettingsPage>();

        // 地震预警轮询不交给 ClassIsland 的 Host.StartAsync 托管：
        // 改用插件自身的后台任务启动，避免受其他插件的托管服务阻塞或异常影响。
        StartEewService(eewService);

        HookAppLifecycle();
    }

    private void StartEewService(EewService eewService)
    {
        if (_runtimeCts is not null) return;

        var cts = new CancellationTokenSource();
        _runtimeCts = cts;
        var token = cts.Token;

        // 直接在线程池上启动，避免占用 UI 线程，并确保异步续体不依赖 Avalonia 的 UI 同步上下文。
        _ = Task.Run(async () =>
        {
            try
            {
                await eewService.StartAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                ErrorReporter.Report(ex, "Plugin.StartEewService", true);
            }
        });
    }

    private void HookAppLifecycle()
    {
        var app = AppBase.Current;

        if (app is null)
        {
            DispatcherTimer.RunOnce(HookAppLifecycle, TimeSpan.FromSeconds(1));
            return;
        }

        app.AppStarted += OnAppStarted;
        app.AppStopping += OnAppStopping;
    }

    private void OnAppStarted(object? sender, EventArgs e)
    {
        // 正常情况下提醒提供方会由宿主在解析 IHostedService 时构造并注册。
        // 若前面的插件导致宿主解析失败，提醒提供方不会被构造，这里在应用启动完成后兜底创建。
        if (EewNotificationProvider.Instance is not null) return;

        try
        {
            _ = new EewNotificationProvider();
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "Plugin.EnsureNotificationProvider", true);
        }
    }

    private void OnAppStopping(object? sender, EventArgs e)
    {
        try { _runtimeCts?.Cancel(); }
        catch { }

        try
        {
            if (EewServiceInstance is not null)
                _ = EewServiceInstance.StopAsync(CancellationToken.None);
        }
        catch { }
    }
}