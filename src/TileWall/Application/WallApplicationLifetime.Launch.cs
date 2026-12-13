using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Shell.Interop;
using TileWall.Views;

namespace TileWall.ApplicationModel;

internal sealed partial class WallApplicationLifetime
{
    private Task<LaunchCommandResult> QueueLaunchCommandAsync(LaunchCommand command)
    {
        var completion = new TaskCompletionSource<LaunchCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (_startup is { } startup) await startup;
                completion.TrySetResult(await ExecuteLaunchCommandAsync(command));
            }
            catch (Exception ex)
            {
                AppLog.Warn("LaunchCommand", ex.ToString());
                completion.TrySetResult(new(1, "TileWall could not handle the command."));
            }
        }))
            completion.TrySetResult(new(4, "The TileWall instance is shutting down."));
        return completion.Task;
    }

    private async Task<LaunchCommandResult> ExecuteLaunchCommandAsync(LaunchCommand command)
    {
        if (!_started) return new(1, "TileWall did not finish starting.");
        if (_exitPending || _tearingDown) return BusyLaunch();

        // The mouse and the initial display topology are read at admission in the owning session.
        var monitor = command.Monitor is { } selector ? DisplayTopology.ResolveCommandMonitor(selector) : null;
        LaunchCommandResult MissingMonitor() => new(2,
            $"Display '{command.Monitor}' is unavailable. Run tilewall --lm to list current displays.");
        if (command.Monitor is not null && monitor is null) return MissingMonitor();
        if (monitor is not null && !_window.ModalActive && !_window.CanShowSecondaryWalls) return BusyLaunch();
        if (command.HasSettings)
        {
            if (SettingsCommandBlocked || _settingsBusy) return BusyLaunch();
            var current = _window.Settings;
            if (command.Material == WallBackgroundMode.Custom && command.BackgroundImagePath is null &&
                current.BackgroundMedia is null && string.IsNullOrWhiteSpace(current.BackgroundImagePath))
                return new(2, "Custom background requires --background-image when no image is saved.");

            PreparedMediaAsset? preparedBackground = null;
            if (command.BackgroundImagePath is { } imagePath)
            {
                try { preparedBackground = await _window.PrepareBackgroundMediaAsync(imagePath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                    NotSupportedException or System.Runtime.InteropServices.COMException)
                {
                    AppLog.Warn("LaunchCommand", $"background-image={imagePath} {ex.Message}");
                    return new(2, $"Background image '{imagePath}' could not be read.");
                }
            }

            WallSettings ApplyAppearance(WallSettings settings)
            {
                var material = command.Material ?? settings.BackgroundMode;
                var color = command.BackgroundColor ?? settings.BackgroundColor;
                if (material == WallBackgroundMode.SolidColor && color is null)
                    color = WallSettings.DefaultSolidBackgroundColor;
                return settings with
                {
                    ThemeMode = command.Theme ?? settings.ThemeMode,
                    BackgroundMode = material,
                    BackgroundColor = color,
                    BackgroundTransparency = command.BackgroundOpacity ?? settings.BackgroundTransparency,
                    BackgroundMedia = preparedBackground?.Reference ?? settings.BackgroundMedia,
                    BackgroundImagePath = command.BackgroundImagePath ?? settings.BackgroundImagePath,
                    VisualStyle = command.Style ?? settings.VisualStyle,
                    LanguageMode = command.Language ?? settings.LanguageMode,
                };
            }
            var proposed = ApplyAppearance(current);
            if (proposed != current)
            {
                var validation = default(LaunchCommandResult);
                var state = await ApplySettingsAsync(proposed, restoreDefaults: false, preparedBackground: preparedBackground,
                    applyAppearance: ApplyAppearance,
                    validateCommit: () =>
                    {
                        if (SettingsCommandBlocked) validation = BusyLaunch();
                        else if (monitor is { } selected)
                        {
                            // Retain the screen selected at admission, including through a cursor move.
                            monitor = DisplayTopology.ReadMonitors().FirstOrDefault(display =>
                                display.Id == selected.Id && display.DeviceName == selected.DeviceName);
                            if (monitor is null) validation = MissingMonitor();
                        }
                        return validation.Message;
                    });
                if (validation.Code != 0) return validation;
                var saved = _window.Settings;
                if (ApplyAppearance(saved) != saved)
                    return new(5, state.Error ?? "TileWall could not save the requested settings.");
                if (state.Error is not null) AppLog.Warn("LaunchCommand", state.Error);
            }
        }

        switch (command.Action)
        {
            case LaunchAction.Show:
                Request(WallShowTrigger.Show, commandDisplay: monitor, scope: command.Monitor switch
                {
                    "all" => DisplaySummonScope.All,
                    null => DisplaySummonScope.Preference,
                    _ => DisplaySummonScope.Single,
                });
                return default;
            case LaunchAction.Background:
                return default;
            case LaunchAction.Settings:
            case LaunchAction.Import:
            case LaunchAction.Export:
                return await OpenLaunchPageAsync(command.Action);
            default:
                return new(2, "Invalid TileWall action.");
        }
    }

    private bool SettingsCommandBlocked => !_window.CanProcessExternalImport || _window.PersistenceMutationBlocked ||
        _hotKeyRecording || _exitPending || _tearingDown;

    private static LaunchCommandResult BusyLaunch() => new(3,
        "TileWall is busy. Close the active page or finish the current edit and try again.");

    private async Task<LaunchCommandResult> OpenLaunchPageAsync(LaunchAction action, SecondaryWallWindow? origin = null)
    {
        if (!_started || _exitPending || _tearingDown) return BusyLaunch();
        if (_window.ModalActive) { _window.FocusTopSession(); return default; }
        if (_window.PersistenceBusy) return BusyLaunch();
        CancelDisplaySummon();
        while (_displaySummonWork is { IsCompleted: false } pending)
        {
            await pending;
            CancelDisplaySummon();
        }
        if (_exitPending || _tearingDown) return BusyLaunch();
        if (_window.ModalActive) { _window.FocusTopSession(); return default; }
        if (_window.PersistenceBusy) return BusyLaunch();
        CancelHiddenMemoryCollection();
        if (origin is null)
        {
            _requestedDisplay = DisplayAt(null);
            _displaySummonScope = DisplaySummonScope.Preference;
        }
        if (action != LaunchAction.Settings && !_window.CanProcessExternalImport) return BusyLaunch();
        if (action == LaunchAction.Settings && !_isTest) _systemStartInterception.RefreshAvailability();
        var page = action == LaunchAction.Settings
            ? _window.OpenSettingsAsync(CurrentSettingsState,
                (settings, defaults, background) => ApplySettingsAsync(settings, defaults, background),
                SetHotKeyRecordingAsync, RetryStartReplacementAsync, RequestDataReset, origin)
            : _window.OpenCommandImportAsync(action == LaunchAction.Export ? ImportPageMode.Export : ImportPageMode.Import);
        _ = ObserveLaunchPageAsync(page);
        return _window.ModalActive ? default : BusyLaunch();
    }

    private static async Task ObserveLaunchPageAsync(Task page)
    {
        try { await page; }
        catch (Exception ex) { AppLog.Warn("LaunchCommand", ex.ToString()); }
    }
}
