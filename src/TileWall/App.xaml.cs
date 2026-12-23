using Microsoft.UI.Xaml;
using TileWall.ApplicationModel;
using TileWall.Core.Shell;
using TileWall.Shell.Interop;

namespace TileWall;

/// <summary>Single composition point for the 0.2.1 window and its process scope.</summary>
public partial class App : Application
{
    private readonly RuntimeScope _scope;
    private readonly StartupIntent _intent;
    private WallApplicationLifetime? _lifetime;
    private bool _ownsInstance;

    internal App(RuntimeScope scope, StartupIntent intent)
    {
        _scope = scope;
        _intent = intent;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            var state = _lifetime?.DiagnosticStateSummary ?? "lifetime=uninitialized";
            var message = $"state=({state}) {e.Exception?.ToString() ?? e.Message}";
            ReportFatalCrash("UnhandledXaml", message);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var state = _lifetime?.DiagnosticStateSummary ?? "lifetime=uninitialized";
            var detail = e.ExceptionObject is Exception ex ? ex.ToString() : e.ExceptionObject?.ToString() ?? "unknown";
            ReportFatalCrash("UnhandledDomain", $"terminating={e.IsTerminating} state=({state}) {detail}");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            var state = _lifetime?.DiagnosticStateSummary ?? "lifetime=uninitialized";
            ReportFatalCrash("UnobservedTask", $"state=({state}) {e.Exception}");
            e.SetObserved();
        };
    }

    private void ReportFatalCrash(string category, string message)
    {
        if (_ownsInstance)
        {
            AppLog.Error(category, message);
            AppLog.Flush();
        }
        else Shell.AppLogSetup.WriteWindowsEventLogError($"TileWall {category}: {message}");
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        SingleInstanceGate? gate = null;
        var command = _intent.Launch;
        try
        {
            gate = SingleInstanceGate.Acquire(_scope.InstanceMutexName, _scope.ShellWindowName,
                command?.NeedsDelivery != true && !_intent.Background && _intent.Add is null, out var acquired);
            if (acquired != SingleInstanceAcquireResult.Acquired)
            {
                if (command?.NeedsDelivery == true && acquired == SingleInstanceAcquireResult.NotifiedExisting)
                {
                    if (command.Action != LaunchAction.Background) gate.GrantExistingForeground();
                    Environment.ExitCode = LaunchConsole.Report(await LaunchCommandChannel.SendAsync(_scope.ShellWindowName, command));
                }
                else if (_intent.Add is { } add && !gate.PostPaths(add))
                    Shell.AppLogSetup.WriteWindowsEventLogError("TileWall：外部添加请求未送达；请重试。");
                else if (acquired == SingleInstanceAcquireResult.GaveUp)
                {
                    Shell.AppLogSetup.WriteWindowsEventLogError("TileWall：未能取得单实例所有权或找到既有实例。");
                    if (command is not null)
                        Environment.ExitCode = LaunchConsole.Report(new(4, "Could not contact the running TileWall instance."));
                }
                gate.Dispose();
                Exit();
                return;
            }
            if (!gate.TryReserveData(_scope.DataMutexName))
            {
                Shell.AppLogSetup.WriteWindowsEventLogError("TileWall：用户数据正在由另一会话或卸载程序使用。");
                if (command is not null)
                    Environment.ExitCode = LaunchConsole.Report(new(3, "TileWall data is in use by another session or the uninstaller."));
                gate.Dispose();
                Exit();
                return;
            }
            _ownsInstance = true;
            Shell.AppLogSetup.InitializeForCurrentProcess(_scope.LogRoot, isTestRoot: _scope.IsTest);
            _lifetime = new WallApplicationLifetime(_scope, gate, this);
            _ = _lifetime.StartAsync(_intent);
        }
        catch (Exception ex)
        {
            if (command is not null)
                Environment.ExitCode = LaunchConsole.Report(new(1, "TileWall could not start."));
            if (_ownsInstance)
            {
                AppLog.Error("Startup", ex.ToString());
                AppLog.Shutdown();
            }
            else Shell.AppLogSetup.WriteWindowsEventLogError($"TileWall startup: {ex}");
            gate?.Dispose();
            Exit();
        }
    }
}
