using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel.LiveTiles;
using TileWall.Core.Application;
using TileWall.Core.Settings;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using TileWall.Shell.Interop;
using MenuAction = TileWall.Core.Settings.WallContextMenuActions;

namespace TileWall.Views;

internal sealed record SettingsDialogState(WallSettings Settings, string? RegisteredHotKey,
    bool? LoginStartupEnabled, string? Error = null, bool StartReplacementActive = false,
    bool StartReplacementSuspended = false, string? StartReplacementError = null,
    string? RegisteredSecondaryHotKey = null, string? HotKeyError = null,
    string? SecondaryHotKeyError = null, bool TaskbarStartReplacementActive = false,
    bool TaskbarStartReplacementSuspended = false, string? TaskbarStartReplacementError = null,
    string? TaskbarActivationError = null, bool TaskbarStartReplacementRecovering = false,
    bool SystemStartMenuInterceptionActive = false, string? SystemStartMenuInterceptionUnavailableReason = null,
    string? SystemStartMenuInterceptionError = null);

/// <summary>Immediate settings edits. The host owns persistence and operating-system rollback.</summary>
internal sealed class SettingsDialog : IWallDialogSession
{
    private const string CommunityGroupUrl =
        "https://qm.qq.com/cgi-bin/qm/qr?k=iw0LxnFaHE8JdUr5z937pFuagFxOtFOo&jump_from=webapi&authKey=JvkcK/IIaFg5e1ymzhP41yxcAiTVURjvhrNtDziZZSGj3ZD2byZhqX2lj48L9jkT";
    private readonly Window _owner;
    private readonly WallImageService _images;
    private readonly ExplorerContextMenuController _contextMenuController;
    private readonly Func<SettingsDialogState> _readState;
    private readonly Func<WallSettings, bool, PreparedMediaAsset?, Task<SettingsDialogState>> _apply;
    private readonly Func<CancellationToken, Task<RecycleBinSnapshot>> _readRecycleBin;
    private readonly Func<RecycleBinSnapshot, CancellationToken, Task<string?>> _clearRecycleBin;
    private readonly Func<int, bool, Task>? _hotKeyRecordingChanged;
    private readonly Func<bool, Task<SettingsDialogState>>? _retryStartReplacement;
    private readonly Func<CancellationToken, Task<string?>> _initializeWall;
    private readonly Action _resetData;
    private readonly Func<CancellationToken, Task<WindowsStartImportResult>> _importWindowsStart;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _startReplacementWatch;
    private readonly ContentDialog _dialog;
    private readonly Grid _settingsBody;
    private readonly StackPanel _form = new() { Spacing = 12 };
    private readonly ListView _groupNavigation = new()
    {
        SelectionMode = ListViewSelectionMode.Single,
        IsItemClickEnabled = true,
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        BorderThickness = new Thickness(0),
        Padding = new Thickness(0),
        VerticalAlignment = VerticalAlignment.Top,
    };
    private readonly List<(Border Card, ListViewItem Item, string LabelKey)> _groups = [];
    private readonly Border _groupHighlight = (Border)XamlReader.Load("""
        <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Background="{ThemeResource LayerFillColorDefaultBrush}"
                BorderBrush="{ThemeResource ControlStrokeColorDefaultBrush}" BorderThickness="1"
                VerticalAlignment="Top" IsHitTestVisible="False" Visibility="Collapsed" />
        """);
    private readonly TranslateTransform _groupHighlightOffset = new();
    private readonly Button _close = new() { HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 8, 0), AllowFocusOnInteraction = false };
    private readonly Dictionary<string, TextBlock> _labels = [];
    private readonly ScrollViewer _formHost = new();
    private readonly StackPanel _anchor = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly ToggleButton[] _anchorButtons = Enumerable.Range(0, 4).Select(_ => new ToggleButton { Width = 32, Height = 32 }).ToArray();
    private readonly ToggleSwitch _fullScreen = new();
    private readonly ToggleSwitch _expandColumns = new(), _menuStart = new();
    private static readonly WallLanguageMode[] LanguageModes = [WallLanguageMode.System, .. WallLanguages.Supported];
    private readonly ComboBox _language = new(), _visualStyle = new(), _theme = new(), _background = new();
    private readonly Grid _menuActionTables = new() { ColumnSpacing = 8, RowSpacing = 8 };
    private enum MenuSection { Wall, Member, Group, Special }
    private readonly List<(CheckBox Check, TextBlock Label, MenuSection Section, MenuAction Action, string ResourceKey)> _menuActions = [];
    private readonly List<(ToggleButton Button, TileSizePreset Preset, string Glyph)> _initialSizeButtons = [];
    private readonly ToggleSwitch _showUnavailableControls = new();
    private readonly ToggleSwitch _topmost = new(), _stayVisible = new(), _layoutLocked = new(), _activateTaskbar = new(), _runAtLogin = new(), _showGrid = new();
    private readonly ToggleSwitch _liveTiles = new();
    private readonly ToggleSwitch _systemNotifications = new(), _notificationBadges = new(), _notificationSummaries = new();
    private readonly HotKeyRecorder _hotKey = new(), _secondaryHotKey = new();
    private readonly Button _resetHotKey = new(), _resetSecondaryHotKey = new();
    private readonly ToggleSwitch _replaceStartMenu = new();
    private readonly Button _retryStart = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ToggleSwitch _redirectTaskbarStartButton = new();
    private readonly ToggleSwitch _interceptSystemStartMenu = new();
    private readonly ToggleSwitch _multiDisplaySummon = new();
    private readonly ToggleSwitch _autoCheckForUpdates = new();
    private readonly Button _retryTaskbarStart = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _keyboardExperimental = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Opacity = .75 };
    private readonly TextBlock _taskbarExperimental = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Opacity = .75 };
    private readonly TextBlock _systemStartMenuExperimental = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Opacity = .75 };
    private readonly TextBlock _systemStartMenuUnavailable = new() { TextWrapping = TextWrapping.Wrap, Opacity = .75, Visibility = Visibility.Collapsed };
    private readonly TextBlock _keyBehaviorKeyHeader = new(), _keyBehaviorActionHeader = new();
    private readonly TextBlock[] _keyBehaviorKeys = Enumerable.Range(0, 5).Select(_ => new TextBlock { TextWrapping = TextWrapping.Wrap }).ToArray();
    private readonly TextBlock[] _keyBehaviorActions = Enumerable.Range(0, 5).Select(_ => new TextBlock { TextWrapping = TextWrapping.Wrap }).ToArray();
    private readonly Slider _transparency = new() { Minimum = 0, Maximum = 100, StepFrequency = 1, Width = 180, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly NumberBox _transparencyInput = new() { Minimum = 0, Maximum = 100, SmallChange = 1, Width = 56, MinWidth = 0, Padding = new Thickness(8, 5, 8, 5), SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
    private readonly TextBlock _backgroundPath = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly HueTriangleColorPicker _backgroundColorPicker = new();
    private readonly ToggleButton _backgroundColorButton = new() { IsChecked = true, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
    private readonly Flyout _backgroundColorFlyout;
    private readonly Button _reset = new();
    private readonly Button _initialize = new();
    private readonly Button _importStart = new();
    private readonly Button _clearRecycle = new();
    private readonly Button _openLogs = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _openData = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _resetDataButton = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _privacyPolicy = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ToggleSwitch _contextMenu = new();
    private readonly List<(Button Button, string LabelKey)> _linkButtons = [];
    private readonly TextBlock _version = new();
    private readonly StatusOverlay _status = new();
    private readonly StatusOverlay _groupStatus = new();
    private SettingsDialogState _state;
    private Task _pending = Task.CompletedTask;
    private Task _contextPending = Task.CompletedTask;
    private CancellationTokenSource? _backgroundProbe;
    private CancellationTokenSource? _confirmedAction;
    private string? _confirmedActionProgressKey;
    private CancellationTokenSource? _startImport;
    private bool _confirmingAction;
    private bool _refreshing, _busy, _closeRequested, _forceClose, _showFailureBeforeClose;
    private bool _contextPageOpen;
    private bool _syncingGroupSelection;
    private bool _contextRefreshing, _contextRefreshRequested;
    private (string Message, FeedbackKind Kind)? _persistentStatus, _groupDiagnostic;
    private bool _restoreStatusAfterTransient, _restoreGroupStatusAfterTransient;
    private string? _primaryHotKeyApplyFailure, _secondaryHotKeyApplyFailure;
    private string? _activeGroup;
    private long _contextMutationRevision;
    private long _closeAttemptRevision;
    private string? _contextOutcomeKey, _contextOutcomeArgument, _progressKey;
    private ExplorerContextMenuState? _contextState;
    private readonly bool _traceInput = Environment.GetEnvironmentVariable("TILEWALL_TRACE_SETTINGS") == "1" ||
        Environment.GetEnvironmentVariable("TILEWALL_TRACE_INPUT") == "1";
    private readonly HashSet<Thumb> _tracedThumbs = [];
    private int _inputSequence;

    public SettingsDialog(Window owner, WallImageService images, ExplorerContextMenuController contextMenuController, Func<SettingsDialogState> readState,
        Func<WallSettings, bool, PreparedMediaAsset?, Task<SettingsDialogState>> applyAsync,
        Func<CancellationToken, Task<RecycleBinSnapshot>> readRecycleBin,
        Func<RecycleBinSnapshot, CancellationToken, Task<string?>> clearRecycleBin,
        Func<int, bool, Task>? hotKeyRecordingChanged = null,
        Func<bool, Task<SettingsDialogState>>? retryStartReplacement = null,
        Func<CancellationToken, Task<string?>>? initializeWall = null,
        Func<CancellationToken, Task<WindowsStartImportResult>>? importWindowsStart = null,
        Action? openLogs = null, Action? openData = null, Action? resetData = null)
    {
        _backgroundColorFlyout = new Flyout { Content = _backgroundColorPicker };
        _contextMenuController = contextMenuController;
        _owner = owner; _images = images; _readState = readState; _apply = applyAsync; _state = readState();
        _readRecycleBin = readRecycleBin;
        _clearRecycleBin = clearRecycleBin;
        _hotKeyRecordingChanged = hotKeyRecordingChanged;
        _retryStartReplacement = retryStartReplacement;
        _initializeWall = initializeWall ?? (_ => Task.FromResult<string?>(ProductStrings.Get("Wall.SettingsBlocked")));
        _resetData = resetData ?? (() => throw new InvalidOperationException(ProductStrings.Get("Wall.SettingsBlocked")));
        _importWindowsStart = importWindowsStart ?? (_ => Task.FromResult(
            new WindowsStartImportResult(ProductStrings.Get("Wall.SettingsBlocked"), Failed: true)));
        _startReplacementWatch = _form.DispatcherQueue.CreateTimer();
        _startReplacementWatch.Interval = TimeSpan.FromMilliseconds(500);
        _startReplacementWatch.IsRepeating = true;
        _startReplacementWatch.Tick += (_, _) => RefreshStartReplacementState();
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var key in new[] { "ListViewItemBackgroundSelected", "ListViewItemBackgroundSelectedPointerOver",
            "ListViewItemBackgroundSelectedPressed", "ListViewItemBackgroundSelectedDisabled" })
            _groupNavigation.Resources[key] = transparent;
        _groupNavigation.Resources["ListViewItemSelectionIndicatorVisualEnabled"] = false;
        _groupNavigation.SelectionChanged += (_, _) =>
        {
            if (!_syncingGroupSelection) NavigateToGroup(_groupNavigation.SelectedIndex);
        };
        _groupNavigation.ItemClick += (_, args) => NavigateToGroup(args.ClickedItem is ListViewItem item
            ? _groupNavigation.Items.IndexOf(item) : _groupNavigation.SelectedIndex);
        _groupHighlight.RenderTransform = _groupHighlightOffset;
        const double navigationWidth = 148, columnGap = 16;
        foreach (var box in new[] { _theme, _visualStyle, _language, _background })
        {
            box.Width = 180; box.HorizontalAlignment = HorizontalAlignment.Left;
        }
        for (var index = 0; index < _anchorButtons.Length; index++)
        {
            var anchor = (AnchorCorner)index;
            _anchor.Children.Add(_anchorButtons[index]);
            _anchorButtons[index].Click += (_, _) => BeginApply(s => s with { AnchorCorner = anchor });
        }
        _hotKey.RecordingChanged += recording => ChangeHotKeyRecordingAsync(1, _hotKey, _secondaryHotKey, recording);
        _secondaryHotKey.RecordingChanged += recording => ChangeHotKeyRecordingAsync(2, _secondaryHotKey, _hotKey, recording);
        _hotKey.GestureRecorded += gesture => BeginApply(s => s with { HotKey = gesture.ToConfigString() });
        _secondaryHotKey.GestureRecorded += gesture => BeginApply(s => s with { SecondaryHotKey = gesture.ToConfigString() });
        _hotKey.RecordingFailed += ShowHotKeyRecordingFailure;
        _secondaryHotKey.RecordingFailed += ShowHotKeyRecordingFailure;
        var appearance = AddGroup("Settings.Appearance", "appearance");
        AddRow(appearance, "Settings.Language", _language);
        AddRow(appearance, "Settings.Theme", _theme);
        AddRow(appearance, "Settings.VisualStyle", _visualStyle);
        var backgroundRow = new Grid { ColumnSpacing = 12 };
        backgroundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        backgroundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        backgroundRow.Children.Add(_background);
        Grid.SetColumn(_backgroundPath, 1); backgroundRow.Children.Add(_backgroundPath);
        Grid.SetColumn(_backgroundColorButton, 1); backgroundRow.Children.Add(_backgroundColorButton);
        Id(_backgroundColorButton, "background-color");
        _backgroundColorButton.Click += (_, _) =>
        {
            _backgroundColorButton.IsChecked = true;
            ShowBackgroundColorPicker();
        };
        _backgroundColorFlyout.Closing += (_, _) =>
        {
            if (_state.Settings.BackgroundMode == WallBackgroundMode.SolidColor)
                BeginApply(s => s with { BackgroundColor = MemberBackgroundPicker.ColorText(_backgroundColorPicker.Color) });
        };
        // The inner TextBox otherwise retains its theme's 64 DIP minimum.
        _transparencyInput.Resources["TextControlThemeMinWidth"] = 0d;
        _transparencyInput.Resources["NumberBoxMinWidth"] = 0d;
        var transparencyRow = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        transparencyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        transparencyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        transparencyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        transparencyRow.Children.Add(_transparencyInput);
        var percent = new TextBlock { Text = "%", VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(percent, 1); transparencyRow.Children.Add(percent);
        Grid.SetColumn(_transparency, 2); transparencyRow.Children.Add(_transparency);
        var invocation = AddGroup("Settings.Invocation", "invocation");
        Id(_multiDisplaySummon, "multi-display-summon");
        AddRow(invocation, "Settings.MultiDisplaySummon", _multiDisplaySummon);
        var taskbarStartReplacementRow = new StackPanel { Spacing = 8 };
        taskbarStartReplacementRow.Children.Add(ToggleRow(_redirectTaskbarStartButton, _taskbarExperimental));
        taskbarStartReplacementRow.Children.Add(_retryTaskbarStart);
        AddRow(invocation, "Settings.RedirectTaskbarStartButton", taskbarStartReplacementRow);
        var startReplacementRow = new StackPanel { Spacing = 8 };
        startReplacementRow.Children.Add(ToggleRow(_replaceStartMenu, _keyboardExperimental));
        startReplacementRow.Children.Add(_retryStart);
        AddRow(invocation, "Settings.ReplaceStartMenu", startReplacementRow);
        var systemStartMenuRow = new StackPanel { Spacing = 8 };
        systemStartMenuRow.Children.Add(ToggleRow(_interceptSystemStartMenu, _systemStartMenuExperimental));
        systemStartMenuRow.Children.Add(_systemStartMenuUnavailable);
        AddRow(invocation, "Settings.InterceptSystemStartMenu", systemStartMenuRow);
        AddRow(invocation, "Settings.HotKey", HotKeyRow(_resetHotKey, _hotKey));
        AutomationProperties.SetLabeledBy(_hotKey, _labels["Settings.HotKey"]);
        Id(_resetHotKey, "reset-hot-key");
        AddRow(invocation, "Settings.SecondaryHotKey", HotKeyRow(_resetSecondaryHotKey, _secondaryHotKey));
        AutomationProperties.SetLabeledBy(_secondaryHotKey, _labels["Settings.SecondaryHotKey"]);
        Id(_resetSecondaryHotKey, "reset-secondary-hot-key");
        _resetHotKey.Click += (_, _) =>
        {
            if (_refreshing || _busy) return;
            CancelHotKeyRecordings();
            BeginApply(s => s with { HotKey = new WallSettings().HotKey });
        };
        _resetSecondaryHotKey.Click += (_, _) =>
        {
            if (_refreshing || _busy) return;
            CancelHotKeyRecordings();
            BeginApply(s => s with { SecondaryHotKey = new WallSettings().SecondaryHotKey });
        };
        AddRow(invocation, "Settings.KeyBehavior", KeyBehaviorTable());
        var integration = AddGroup("Settings.System", "system");
        AddRow(integration, "Settings.RunAtLogin", _runAtLogin);
        AddRow(integration, "Settings.Topmost", _topmost);
        AddRow(integration, "Settings.StayVisible", _stayVisible);
        AddRow(integration, "Settings.ActivateTaskbar", _activateTaskbar);
        AddRow(integration, "Settings.ExplorerMenu", _contextMenu);
        AddRow(integration, "Settings.ShowUnavailableControls", _showUnavailableControls);
        var general = AddGroup("Settings.Wall", "wall");
        AddRow(general, "Settings.LayoutLocked", _layoutLocked);
        AddRow(general, "Settings.Anchor", _anchor);
        AddRow(general, "Settings.MenuStart", _menuStart);
        AddRow(general, "Settings.FullScreen", _fullScreen);
        AddRow(general, "Settings.ExpandColumns", _expandColumns);
        var tiles = AddGroup("Settings.Tiles", "tiles");
        AddRow(tiles, "Settings.InitialTileSize", InitialTileSizeRow());
        Id(_liveTiles, "live-tiles-enabled");
        AddRow(tiles, "Settings.LiveTiles", _liveTiles);
        Id(_systemNotifications, "system-notifications-enabled");
        AddRow(tiles, "Settings.SystemNotifications", _systemNotifications);
        Id(_notificationBadges, "notification-badges");
        AddRow(tiles, "Settings.NotificationBadges", _notificationBadges);
        Id(_notificationSummaries, "notification-summaries");
        AddRow(tiles, "Settings.NotificationSummaries", _notificationSummaries);
        var personalization = AddGroup("Settings.Personalization", "personalization");
        AddRow(personalization, "Settings.Background", backgroundRow);
        AddRow(personalization, "Settings.Transparency", transparencyRow);
        AddRow(personalization, "Settings.ShowGrid", _showGrid);
        Id(_showUnavailableControls, "show-unavailable-controls");
        AddRow(personalization, "Settings.MenuVisibility", MenuActionTables());
        _labels["Settings.MenuVisibility"].VerticalAlignment = VerticalAlignment.Top;
        var data = AddGroup("Settings.Data", "data");
        AddRow(data, "WindowsStartImport.SettingsLabel", _importStart);
        var directoryActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        directoryActions.Children.Add(_openLogs);
        directoryActions.Children.Add(_openData);
        AddRow(data, "Settings.DataDirectories", directoryActions);
        AddRow(data, "Recycle.Title", _clearRecycle);
        var initializationActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        initializationActions.Children.Add(_reset); initializationActions.Children.Add(_initialize);
        AddRow(data, "Settings.Initialization", initializationActions);
        var resetDataActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        resetDataActions.Children.Add(_resetDataButton);
        AddRow(data, "Settings.ResetSection", resetDataActions);
        Id(_openLogs, "open-log-directory");
        Id(_openData, "open-user-data");
        Id(_resetDataButton, "reset-user-data");
        _openLogs.Click += (_, _) => OpenDataDirectory(openLogs, "Settings.OpenLogDirectoryFailed");
        _openData.Click += (_, _) => OpenDataDirectory(openData, "Settings.OpenUserDataFailed");
        _resetDataButton.Click += (_, _) => BeginConfirmedAction(ConfirmedAction.ResetData);

        var about = AddGroup("Settings.About", "about");
        AddRow(about, "Settings.Product", new TextBlock { Text = "TileWall", VerticalAlignment = VerticalAlignment.Center });
        AddRow(about, "Settings.VersionLabel", _version);
        Id(_autoCheckForUpdates, "auto-check-for-updates");
        AddRow(about, "Settings.AutoCheckForUpdates", _autoCheckForUpdates);
        var visitLinks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var storeLink = Link("Settings.MicrosoftStore", "https://apps.microsoft.com/detail/9NZZN35FDB0C");
        var sourceLink = Link("Settings.OpenSource", WelcomeWallBuilder.ProjectUrl);
        var developerLink = Link("Settings.Developer", "https://github.com/GitRuozhi");
        Id(storeLink, "visit-store"); Id(sourceLink, "visit-source"); Id(developerLink, "visit-developer");
        visitLinks.Children.Add(storeLink); visitLinks.Children.Add(sourceLink); visitLinks.Children.Add(developerLink);
        AddRow(about, "Settings.Visit", visitLinks);
        var feedbackLinks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var discussionLink = Link("Settings.Discussion", WelcomeWallBuilder.DiscussionsUrl);
        var communityLink = Link("Settings.QQGroup", CommunityGroupUrl,
            "Settings.CommunityOpenFailed");
        Id(discussionLink, "feedback-discussion"); Id(communityLink, "community");
        feedbackLinks.Children.Add(discussionLink); feedbackLinks.Children.Add(communityLink);
        AddRow(about, "Settings.Feedback", feedbackLinks);
        var privacyActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Id(_privacyPolicy, "privacy-policy");
        privacyActions.Children.Add(_privacyPolicy);
        AddRow(about, "Settings.Privacy", privacyActions);
        _privacyPolicy.Click += (_, _) => _ = ShowPrivacyNoticeAsync();
        var aboutCard = _groups[^1].Card;
        // Add the scroll extent below the card, where it leaves the material visible.
        _formHost.SizeChanged += (_, args) =>
        {
            var orientation = args.NewSize.Width < 550 ? Orientation.Vertical : Orientation.Horizontal;
            visitLinks.Orientation = feedbackLinks.Orientation = privacyActions.Orientation = initializationActions.Orientation = directoryActions.Orientation = resetDataActions.Orientation = orientation;
            UpdateEndPadding();
        };
        aboutCard.SizeChanged += (_, _) => UpdateEndPadding();
        _form.Loaded += (_, _) => UpdateGroupHighlight();
        _groupNavigation.Loaded += (_, _) => UpdateGroupHighlight();
        _form.SizeChanged += (_, _) => UpdateGroupHighlight();
        _formHost.ViewChanged += (_, _) => UpdateGroupHighlight();

        void UpdateEndPadding()
        {
            var padding = Math.Max(0, _formHost.ActualHeight - aboutCard.ActualHeight);
            if (_form.Padding.Bottom != padding) _form.Padding = new Thickness(0, 0, 0, padding);
            UpdateGroupHighlight();
        }

        var root = (owner.Content as FrameworkElement)?.XamlRoot;
        var body = new Grid { Width = 740, Height = 590, ColumnSpacing = columnGap };
        var navigationColumn = new ColumnDefinition { Width = new GridLength(navigationWidth) };
        body.ColumnDefinitions.Add(navigationColumn);
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.SizeChanged += (_, args) =>
        {
            var width = new GridLength(Math.Min(navigationWidth, args.NewSize.Width * .28));
            if (!navigationColumn.Width.Equals(width)) navigationColumn.Width = width;
        };
        var navigationPane = new Grid();
        navigationPane.Children.Add(_groupHighlight);
        navigationPane.Children.Add(_groupNavigation);
        var navigationCard = VisualStyles.Card(navigationPane);
        navigationCard.VerticalAlignment = VerticalAlignment.Top;
        body.Children.Add(navigationCard);
        var formPane = VisualStyles.WithVisibleVerticalScrollBar(_formHost, _form, minimumContentWidth: 290);
        formPane.Children.Add(new FeedbackHost(_status, _groupStatus));
        formPane.Children.Add(_close);
        Grid.SetColumn(formPane, 1); body.Children.Add(formPane);
        _dialog = new ContentDialog { XamlRoot = root, Content = body, DefaultButton = ContentDialogButton.None };
        _settingsBody = body;
        ConfigureActionFeedback(body);
        _status.TransientExpired += RestorePersistentStatus;
        _groupStatus.TransientExpired += RestoreGroupDiagnostic;
        OwnedDialogWindow.EnablePageChrome(_dialog, body);
        _close.Click += (_, _) => RequestDismiss();
        Id(_close, "close");
        Id(_dialog, "dialog"); Id(_anchor, "anchor"); Id(_topmost, "topmost"); Id(_stayVisible, "stay-visible"); Id(_layoutLocked, "layout-locked");
        Id(_activateTaskbar, "activate-taskbar"); Id(_groupStatus, "group-feedback");
        Id(_language, "language"); Id(_visualStyle, "visual-style"); Id(_theme, "theme"); Id(_background, "background");
        Id(_hotKey, "hotkey"); Id(_secondaryHotKey, "secondary-hotkey");
        Id(_transparency, "transparency"); Id(_transparencyInput, "transparency-input");
        Id(_backgroundPath, "background-path"); Id(_showGrid, "show-grid"); Id(_runAtLogin, "run-at-login"); Id(_reset, "reset"); Id(_status, "status");
        Id(_contextMenu, "context-menu");
        Id(_groupNavigation, "group-navigation");
        Id(_initialize, "initialize-wall");
        _initialize.Click += (_, _) => BeginConfirmedAction(ConfirmedAction.InitializeWall);
        Id(_importStart, "import-windows-start");
        _importStart.Click += (_, _) => BeginWindowsStartImport();
        Id(_clearRecycle, "clear-recycle-bin");
        _clearRecycle.Click += (_, _) => BeginConfirmedAction(ConfirmedAction.ClearRecycleBin);
        Id(_replaceStartMenu, "replace-start-menu");
        Id(_retryStart, "start-replacement-retry");
        Id(_redirectTaskbarStartButton, "redirect-taskbar-start-button");
        Id(_retryTaskbarStart, "taskbar-start-replacement-retry");
        Id(_interceptSystemStartMenu, "intercept-system-start-menu");
        Id(_systemStartMenuUnavailable, "intercept-system-start-menu-status");
        // A switch has no separate double-tap action. Treat two quick clicks as
        // two taps rather than letting the second click disappear into DoubleTapped.
        var toggles = new[] { _showGrid, _runAtLogin, _topmost, _stayVisible, _layoutLocked, _activateTaskbar, _menuStart,
            _fullScreen, _expandColumns, _replaceStartMenu, _redirectTaskbarStartButton, _interceptSystemStartMenu,
            _contextMenu, _autoCheckForUpdates };
        foreach (var toggle in toggles)
        {
            toggle.IsDoubleTapEnabled = false;
            // Hit testing lands on template children, which own their gesture
            // flags independently of the ToggleSwitch itself.
            toggle.Loaded += (_, _) => DisableDoubleTap(toggle);
        }
        if (_traceInput)
        {
            body.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
                TraceSettings("BodyPressed", PointerDetail(body, e) +
                    $" enabled={_formHost.IsEnabled} scroll={_formHost.VerticalOffset:F2}")), true);
            body.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, e) =>
                TraceSettings("DoubleTapped", $"source={e.OriginalSource?.GetType().Name}")), true);
            body.SizeChanged += (_, _) => TraceSettings("BodySize", $"size={body.ActualWidth:F2},{body.ActualHeight:F2}");
            foreach (var toggle in toggles)
            {
                toggle.Toggled += (_, _) => TraceSettings("Toggled",
                    $"{AutomationProperties.GetAutomationId(toggle)} isOn={toggle.IsOn}");
                toggle.Loaded += (_, _) => TraceThumbs(toggle, toggle);
                toggle.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
                {
                    _inputSequence++;
                    TraceSettings("PointerPressed", PointerDetail(toggle, e));
                }), true);
                toggle.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
                    TraceSettings("PointerReleased", PointerDetail(toggle, e))), true);
                toggle.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, e) =>
                    TraceSettings("PointerCanceled", PointerDetail(toggle, e))), true);
                toggle.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) =>
                    TraceSettings("PointerCaptureLost", PointerDetail(toggle, e))), true);
                toggle.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, _) =>
                    TraceSettings("Tapped", AutomationProperties.GetAutomationId(toggle))), true);
            }
        }
        RefreshStrings(); RestoreState();
        _theme.SelectionChanged += (_, _) => BeginChoiceApply(_theme, s => s with { ThemeMode = (WallThemeMode)_theme.SelectedIndex });
        _language.SelectionChanged += (_, _) => BeginChoiceApply(_language, s => s with { LanguageMode = LanguageModes[_language.SelectedIndex] });
        _visualStyle.SelectionChanged += (_, _) =>
        {
            if (_visualStyle.SelectedIndex >= 0)
                BeginChoiceApply(_visualStyle, settings => SelectVisualStyle(settings, (WallVisualStyle)_visualStyle.SelectedIndex));
        };
        _background.SelectionChanged += (_, _) =>
        {
            if (_refreshing || _busy || _background.SelectedIndex < 0) return;
            var mode = (WallBackgroundMode)_background.SelectedIndex;
            BeginChoiceApply(_background, s => s with
            {
                BackgroundMode = mode,
                BackgroundColor = mode == WallBackgroundMode.SolidColor
                    ? s.BackgroundColor ?? WallSettings.DefaultSolidBackgroundColor : s.BackgroundColor,
            }, pickImage: mode == WallBackgroundMode.Custom, showColorPicker: mode == WallBackgroundMode.SolidColor);
        };
        ((ComboBoxItem)_background.Items[(int)WallBackgroundMode.Custom]).AddHandler(UIElement.TappedEvent,
            new Microsoft.UI.Xaml.Input.TappedEventHandler((_, _) =>
            {
                if (_state.Settings.BackgroundMode == WallBackgroundMode.Custom &&
                    _background.SelectedIndex == (int)WallBackgroundMode.Custom)
                    BeginChoiceApply(_background, s => s, pickImage: true);
            }), true);
        _transparency.ValueChanged += (_, e) => SetTransparency(e.NewValue, apply: false);
        _transparency.PointerCaptureLost += (_, _) => ApplyTransparency();
        _transparency.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => ApplyTransparency()), true);
        _transparency.KeyUp += (_, _) => ApplyTransparency();
        _transparency.LostFocus += (_, _) => ApplyTransparency();
        _transparencyInput.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) SetTransparency(e.NewValue, apply: true); };
        _fullScreen.Toggled += (_, _) => BeginApply(s => s with { FullScreen = _fullScreen.IsOn });
        _expandColumns.Toggled += (_, _) => BeginApply(s => s with { ExpandColumns = _expandColumns.IsOn });
        _menuStart.Toggled += (_, _) => BeginApply(s => s with { MenuStart = _menuStart.IsOn });
        _topmost.Toggled += (_, _) => BeginApply(s => s with { AlwaysOnTop = _topmost.IsOn });
        _stayVisible.Toggled += (_, _) => BeginApply(s => s with { StayVisibleOnFocusLoss = _stayVisible.IsOn });
        _multiDisplaySummon.Toggled += (_, _) => BeginApply(s => s with { MultiDisplaySummon = _multiDisplaySummon.IsOn });
        _autoCheckForUpdates.Toggled += (_, _) => BeginApply(s => s with { AutoCheckForUpdates = _autoCheckForUpdates.IsOn });
        _layoutLocked.Toggled += (_, _) => BeginApply(s => s with { LayoutLocked = _layoutLocked.IsOn });
        _activateTaskbar.Toggled += (_, _) => BeginApply(s => s with { ActivateTaskbar = _activateTaskbar.IsOn });
        _showGrid.Toggled += (_, _) => BeginApply(s => s with { ShowGrid = _showGrid.IsOn });
        _liveTiles.Toggled += (_, _) => BeginApply(s => s with { LiveTilesEnabled = _liveTiles.IsOn });
        _systemNotifications.Toggled += (_, _) => BeginApply(s => s with
        {
            SystemNotificationsEnabled = _systemNotifications.IsOn,
            SystemNotificationPromptDismissed = s.SystemNotificationPromptDismissed || _systemNotifications.IsOn,
        });
        _notificationBadges.Toggled += (_, _) => BeginApply(s => s with { ShowNotificationBadges = _notificationBadges.IsOn });
        _notificationSummaries.Toggled += (_, _) => BeginApply(s => s with { ShowNotificationSummaries = _notificationSummaries.IsOn });
        _showUnavailableControls.Toggled += (_, _) => BeginApply(s => s with { ShowUnavailableControls = _showUnavailableControls.IsOn });
        _runAtLogin.Toggled += (_, _) => BeginApply(s => s with { RunAtLogin = _runAtLogin.IsOn });
        _replaceStartMenu.Toggled += (_, _) => BeginApply(s => s with { ReplaceStartMenu = _replaceStartMenu.IsOn });
        _redirectTaskbarStartButton.Toggled += (_, _) => BeginApply(s => s with { RedirectTaskbarStartButton = _redirectTaskbarStartButton.IsOn });
        _interceptSystemStartMenu.Toggled += (_, _) =>
            BeginApply(s => s with { InterceptSystemStartMenu = _interceptSystemStartMenu.IsOn });
        _retryStart.Click += (_, _) =>
        {
            if (!_busy && _retryStartReplacement is not null) _pending = RetryStartReplacementAsync(taskbar: false);
        };
        _retryTaskbarStart.Click += (_, _) =>
        {
            if (!_busy && _retryStartReplacement is not null) _pending = RetryStartReplacementAsync(taskbar: true);
        };
        _reset.Click += (_, _) =>
        {
            if (_refreshing || _busy) return;
            CancelHotKeyRecordings();
            _pending = ApplyAsync(new WallSettings
            {
                RecentlyAddedGroupInitialized = _state.Settings.RecentlyAddedGroupInitialized,
                SystemNotificationPromptDismissed = _state.Settings.SystemNotificationPromptDismissed,
            }, restoreDefaults: true);
        };
        _contextMenu.Toggled += (_, _) =>
        {
            if (_refreshing || _busy || !_contextPageOpen) return;
            BeginContextMenuChange(_contextMenu.IsOn);
        };
        _dialog.Closing += (_, e) =>
        {
            _closeAttemptRevision++;
            _backgroundProbe?.Cancel();
            if (_confirmingAction)
            {
                e.Cancel = true;
                CancelConfirmedAction();
                return;
            }
            CancelPagePreparation();
            // Explicitly settle NumberBox's inner text before moving focus, so
            // its apply enters _pending before deciding whether this page closes.
            OwnedDialogWindow.ReleaseTextFocus(_dialog);
            CancelHotKeyRecordings();
            if (_forceClose && !_busy && !HasPendingHotKeyTransition) return;
            if (_showFailureBeforeClose) { _showFailureBeforeClose = false; e.Cancel = true; return; }
            if (_busy || HasPendingHotKeyTransition)
            {
                e.Cancel = true; _closeRequested = true;
                if (!_busy) _pending = FinishRecordingForCloseAsync();
            }
        };
    }

    public async Task ShowAsync()
    {
        _contextPageOpen = true;
        RefreshGroupDiagnostic();
        _startReplacementWatch.Start();
        _owner.Activated += OnOwnerActivated;
        BeginContextMenuRefresh();
        try { await OwnedDialogWindow.ShowAsync(_dialog); }
        finally
        {
            _contextPageOpen = false;
            _startReplacementWatch.Stop();
            _owner.Activated -= OnOwnerActivated;
            _backgroundProbe?.Cancel();
            try { await WaitForPendingAsync(); }
            finally { _status.Clear(); _groupStatus.Clear(); }
        }
    }
    public bool HasUnsavedDraft => false;
    public async Task WaitForPendingAsync()
    {
        _backgroundProbe?.Cancel();
        CancelPagePreparation();
        if (!_confirmingAction) OwnedDialogWindow.ReleaseTextFocus(_dialog);
        await CancelAndWaitForHotKeysAsync();
        await AwaitPendingAsync();
        await WaitForHotKeysAsync();
    }
    public Task<ExitDecision> ConfirmExitAsync() => Task.FromResult(ExitDecision.DiscardAndExit);
    public string? TrySaveNow() => _busy ? ProductStrings.Get("Settings.Saving") : null;
    public void DiscardDraft() { }
    public void RequestDismiss()
    {
        if (_confirmingAction) CancelConfirmedAction();
        else _dialog.Hide();
    }
    public void Close()
    {
        _backgroundProbe?.Cancel();
        CancelPagePreparation();
        if (_busy) { _closeRequested = true; _closeAttemptRevision++; }
        else { _forceClose = true; _dialog.Hide(); }
    }

    public void RefreshStrings()
    {
        if (_confirmingAction) return;
        if (!_busy)
        {
            var current = _readState();
            _state = _state with { Settings = current.Settings, TaskbarActivationError = current.TaskbarActivationError };
        }
        _refreshing = true;
        OwnedDialogWindow.SetPageName(_dialog, ProductStrings.Get("Settings.Title"));
        ActionIcon.SetIcon(_close, ProductStrings.Get("Common.Close"), ActionIcon.Cancel);
        foreach (var (_, item, labelKey) in _groups)
        {
            var label = (TextBlock)item.Content;
            label.Text = ProductStrings.Get(labelKey);
            AutomationProperties.SetName(item, label.Text);
        }
        string[] anchorKeys = ["Settings.BottomLeft", "Settings.BottomRight", "Settings.TopLeft", "Settings.TopRight"];
        for (var index = 0; index < anchorKeys.Length; index++)
        {
            var label = ProductStrings.Get(anchorKeys[index]);
            ActionIcon.SetIcon(_anchorButtons[index], label, ActionIcon.PresetMedium);
            _anchorButtons[index].Content = AnchorIcon(index);
            Id(_anchorButtons[index], "anchor-" + index);
        }
        Id(_fullScreen, "full-screen");
        SetChoices(_theme, "Settings.Theme", ["Settings.SystemLanguage", "Settings.Light", "Settings.Dark"]);
        SetChoices(_language, "Settings.Language", LanguageModes.Select(mode => mode == WallLanguageMode.System
            ? ProductStrings.Get("Settings.SystemLanguage") : WallLanguages.NativeName(mode)).ToArray(), localized: false);
        SetChoices(_visualStyle, "Settings.VisualStyle", ["Settings.Win10Style", "Settings.Win11Style"]);
        SetChoices(_background, "Settings.Background", ["Settings.Acrylic", "Settings.Mica", "Settings.Custom", "Settings.SolidColor"]);
        _backgroundColorPicker.RefreshStrings();
        ActionIcon.SetIcon(_backgroundColorButton, ProductStrings.Get("Settings.BackgroundColor"), ActionIcon.Color);
        ActionIcon.Set(_openLogs, ProductStrings.Get("Settings.Logs"), ActionIcon.OpenFolderHorizontal);
        ActionIcon.Set(_openData, ProductStrings.Get("Settings.UserData"), ActionIcon.OpenFolderHorizontal);
        ActionIcon.Set(_resetDataButton, ProductStrings.Get("Settings.ResetData"), ActionIcon.Reset);
        ActionIcon.Set(_privacyPolicy, ProductStrings.Get("Settings.PrivacyPolicy"), ActionIcon.Document);
        ActionIcon.SetTip(_openLogs, ProductStrings.Get("Settings.OpenLogDirectory"));
        ActionIcon.SetTip(_openData, ProductStrings.Get("Settings.OpenUserDataDirectory"));
        ActionIcon.SetTip(_backgroundPath, ProductStrings.Get("Settings.BackgroundPathHint"));
        ActionIcon.SetTip(_transparencyInput, ProductStrings.Get("Settings.TransparencyHint"));
        foreach (var (key, label) in _labels) label.Text = ProductStrings.Get(key);
        RefreshMenuActionStrings();
        foreach (var (button, preset, glyph) in _initialSizeButtons)
            ActionIcon.SetIcon(button, ProductStrings.Get($"Editor.Preset{preset}"), glyph);
        foreach (var (button, key) in _linkButtons) ActionIcon.Set(button, ProductStrings.Get(key), ActionIcon.Link);
        foreach (var (toggle, key) in new[] { (_topmost, "Settings.Topmost"), (_stayVisible, "Settings.StayVisible"), (_layoutLocked, "Settings.LayoutLocked"),
            (_activateTaskbar, "Settings.ActivateTaskbar"),
            (_showGrid, "Settings.ShowGrid"), (_liveTiles, "Settings.LiveTiles"),
            (_systemNotifications, "Settings.SystemNotifications"),
            (_notificationBadges, "Settings.NotificationBadges"),
            (_notificationSummaries, "Settings.NotificationSummaries"),
            (_showUnavailableControls, "Settings.ShowUnavailableControls"), (_runAtLogin, "Settings.RunAtLogin"), (_fullScreen, "Settings.FullScreen"),
            (_expandColumns, "Settings.ExpandColumns"), (_menuStart, "Settings.MenuStart"),
            (_multiDisplaySummon, "Settings.MultiDisplaySummon"),
            (_replaceStartMenu, "Settings.ReplaceStartMenu"),
            (_redirectTaskbarStartButton, "Settings.RedirectTaskbarStartButton"),
            (_interceptSystemStartMenu, "Settings.InterceptSystemStartMenu"),
            (_contextMenu, "Settings.ContextMenuToggle"),
            (_autoCheckForUpdates, "Settings.AutoCheckForUpdates"),
        })
        {
            toggle.OnContent = string.Empty; toggle.OffContent = string.Empty;
            var name = ProductStrings.Get(key);
            AutomationProperties.SetName(toggle, name);
        }
        ActionIcon.Set(_reset, ProductStrings.Get("Settings.Reset"), ActionIcon.Reset);
        ActionIcon.Set(_initialize, ProductStrings.Get("Settings.InitializeWall"), ActionIcon.Reset);
        ActionIcon.Set(_importStart, ProductStrings.Get("WindowsStartImport.SettingsAction"), ActionIcon.Import);
        ActionIcon.Set(_clearRecycle, ProductStrings.Get("Recycle.Clear"), ActionIcon.Delete);
        ActionIcon.SetIcon(_resetHotKey, ProductStrings.Get("Settings.ResetHotKey"), ActionIcon.Reset);
        ActionIcon.SetIcon(_resetSecondaryHotKey, ProductStrings.Get("Settings.ResetSecondaryHotKey"), ActionIcon.Reset);
        foreach (var (key, control, helpKey) in new (string, FrameworkElement, string)[]
        {
            ("Settings.ReplaceStartMenu", _replaceStartMenu, "Settings.StartReplacementHelp"),
            ("Settings.RedirectTaskbarStartButton", _redirectTaskbarStartButton, "Settings.TaskbarStartReplacementHelp"),
            ("Settings.RunAtLogin", _runAtLogin, "Settings.RunAtLoginHelp"),
            ("Settings.Topmost", _topmost, "Settings.TopmostHelp"),
            ("Settings.StayVisible", _stayVisible, "Settings.StayVisibleHelp"),
            ("Settings.LayoutLocked", _layoutLocked, "Settings.LayoutLockedHelp"),
            ("Settings.ActivateTaskbar", _activateTaskbar, "Settings.ActivateTaskbarHelp"),
            ("Settings.ShowGrid", _showGrid, "Settings.ShowGridHint"),
            ("Settings.LiveTiles", _liveTiles, "Settings.LiveTilesHelp"),
            ("Settings.SystemNotifications", _systemNotifications, "Settings.SystemNotificationsHelp"),
            ("Settings.NotificationBadges", _notificationBadges, "Settings.NotificationBadgesHelp"),
            ("Settings.NotificationSummaries", _notificationSummaries, "Settings.NotificationSummariesHelp"),
            ("Settings.Language", _language, "Settings.LanguageFallback"),
            ("Settings.MenuStart", _menuStart, "Settings.MenuStartHelp"),
            ("Settings.FullScreen", _fullScreen, "Settings.FullScreenHelp"),
            ("Settings.ExpandColumns", _expandColumns, "Settings.ExpandColumnsHelp"),
            ("Settings.Initialization", _reset, "Settings.ResetHelp"),
            ("Settings.ExplorerMenu", _contextMenu, _contextMenuController.HelpKey),
        }) SetHelp(key, control, ProductStrings.Get(helpKey));
        var initializeHelp = ProductStrings.Get("Settings.InitializeWallHelp") + "\n" + ProductStrings.Get("Settings.RecycleRecoveryHint");
        ActionIcon.SetTip(_initialize, initializeHelp);
        AutomationProperties.SetHelpText(_initialize, initializeHelp);
        _retryStart.Content = ProductStrings.Get("Settings.StartReplacementRetry");
        _retryTaskbarStart.Content = ProductStrings.Get("Settings.StartReplacementRetry");
        _keyboardExperimental.Text = _taskbarExperimental.Text = ProductStrings.Get("Settings.ExperimentalFeature");
        _systemStartMenuExperimental.Text = ProductStrings.Get("Settings.SystemStartMenuExperimentalFeature");
        _keyBehaviorKeyHeader.Text = ProductStrings.Get("Settings.KeyBehaviorKey");
        _keyBehaviorActionHeader.Text = ProductStrings.Get("Settings.KeyBehaviorAction");
        AutomationProperties.SetName(_transparency, ProductStrings.Get("Settings.Transparency"));
        AutomationProperties.SetName(_transparencyInput, ProductStrings.Get("Settings.Transparency"));
        _version.Text = ProductVersion.Display;
        _refreshing = false;
        // The host can refresh strings before _apply has returned its committed state.
        if (!_busy) RestoreState();
    }

    private void RestoreState()
    {
        TraceSettings("RestoreBefore");
        _refreshing = true;
        string[] anchorKeys = ["Settings.BottomLeft", "Settings.BottomRight", "Settings.TopLeft", "Settings.TopRight"];
        for (var index = 0; index < _anchorButtons.Length; index++)
        {
            _anchorButtons[index].IsChecked = index == (int)_state.Settings.AnchorCorner;
            _anchorButtons[index].IsEnabled = !_state.Settings.LayoutLocked;
            ActionIcon.SetTip(_anchorButtons[index], ProductStrings.Get(anchorKeys[index]));
        }
        _fullScreen.IsOn = _state.Settings.FullScreen;
        _expandColumns.IsOn = _state.Settings.ExpandColumns;
        _expandColumns.IsEnabled = !_state.Settings.LayoutLocked;
        _fullScreen.IsEnabled = _menuStart.IsEnabled = !_state.Settings.LayoutLocked;
        _menuStart.IsOn = _state.Settings.MenuStart;
        Id(_expandColumns, "expand-columns"); Id(_menuStart, "menu-start");
        _language.SelectedIndex = Array.IndexOf(LanguageModes, _state.Settings.LanguageMode);
        _theme.SelectedIndex = (int)_state.Settings.ThemeMode; _visualStyle.SelectedIndex = (int)_state.Settings.VisualStyle;
        _background.SelectedIndex = (int)_state.Settings.BackgroundMode;
        _backgroundPath.Text = _state.Settings.BackgroundMode == WallBackgroundMode.Custom ? _state.Settings.BackgroundImagePath ?? string.Empty : string.Empty;
        _backgroundPath.Visibility = _state.Settings.BackgroundMode == WallBackgroundMode.Custom ? Visibility.Visible : Visibility.Collapsed;
        _backgroundColorPicker.Color = MemberBackgroundPicker.ParseColor(
            _state.Settings.BackgroundColor ?? WallSettings.DefaultSolidBackgroundColor);
        _backgroundColorButton.Visibility = _state.Settings.BackgroundMode == WallBackgroundMode.SolidColor
            ? Visibility.Visible : Visibility.Collapsed;
        _transparency.Value = _state.Settings.BackgroundTransparency; _transparencyInput.Value = _state.Settings.BackgroundTransparency;
        _topmost.IsOn = _state.Settings.AlwaysOnTop; _stayVisible.IsOn = _state.Settings.StayVisibleOnFocusLoss;
        _multiDisplaySummon.IsOn = _state.Settings.MultiDisplaySummon;
        _autoCheckForUpdates.IsOn = _state.Settings.AutoCheckForUpdates;
        _layoutLocked.IsOn = _state.Settings.LayoutLocked;
        _activateTaskbar.IsOn = _state.Settings.ActivateTaskbar;
        _showGrid.IsOn = _state.Settings.ShowGrid; _runAtLogin.IsOn = _state.Settings.RunAtLogin;
        _liveTiles.IsOn = _state.Settings.LiveTilesEnabled;
        _systemNotifications.IsOn = _state.Settings.SystemNotificationsEnabled;
        _notificationBadges.IsOn = _state.Settings.ShowNotificationBadges;
        _notificationSummaries.IsOn = _state.Settings.ShowNotificationSummaries;
        _showUnavailableControls.IsOn = _state.Settings.ShowUnavailableControls;
        foreach (var (check, _, section, action, _) in _menuActions)
        {
            var hidden = ReadMenuActions(_state.Settings, section);
            check.IsChecked = TileWall.Core.Settings.WallContextMenuMask.IsVisible(hidden, action);
        }
        SelectInitialSize(_state.Settings.DefaultTileSize);
        _hotKey.SetConfigured(_state.Settings.HotKey);
        _secondaryHotKey.SetConfigured(_state.Settings.SecondaryHotKey);
        RefreshContextMenuPresentation();
        RefreshStartReplacementPresentation();
        _refreshing = false;
        TraceSettings("RestoreAfter");
    }

    private void RefreshStartReplacementState()
    {
        if (!_contextPageOpen || _busy) return;
        var current = _readState();
        _state = _state with { Settings = current.Settings, RegisteredHotKey = current.RegisteredHotKey,
            RegisteredSecondaryHotKey = current.RegisteredSecondaryHotKey,
            HotKeyError = current.HotKeyError, SecondaryHotKeyError = current.SecondaryHotKeyError,
            StartReplacementActive = current.StartReplacementActive,
            StartReplacementSuspended = current.StartReplacementSuspended,
            StartReplacementError = current.StartReplacementError,
            TaskbarStartReplacementActive = current.TaskbarStartReplacementActive,
            TaskbarStartReplacementSuspended = current.TaskbarStartReplacementSuspended,
            TaskbarStartReplacementError = current.TaskbarStartReplacementError,
            TaskbarStartReplacementRecovering = current.TaskbarStartReplacementRecovering,
            SystemStartMenuInterceptionActive = current.SystemStartMenuInterceptionActive,
            SystemStartMenuInterceptionUnavailableReason = current.SystemStartMenuInterceptionUnavailableReason,
            SystemStartMenuInterceptionError = current.SystemStartMenuInterceptionError,
            TaskbarActivationError = current.TaskbarActivationError };
        RefreshStartReplacementPresentation();
    }

    private void RefreshStartReplacementPresentation()
    {
        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            _replaceStartMenu.IsOn = _state.Settings.ReplaceStartMenu;
            _retryStart.Visibility = _state.Settings.ReplaceStartMenu && !_state.StartReplacementActive &&
                !_state.StartReplacementSuspended && _retryStartReplacement is not null ? Visibility.Visible : Visibility.Collapsed;
            _retryStart.IsEnabled = !_busy && !HasPendingHotKeyTransition;
            _redirectTaskbarStartButton.IsOn = _state.Settings.RedirectTaskbarStartButton;
            _retryTaskbarStart.Visibility = _state.Settings.RedirectTaskbarStartButton && !_state.TaskbarStartReplacementActive &&
                !_state.TaskbarStartReplacementSuspended && !_state.TaskbarStartReplacementRecovering &&
                _retryStartReplacement is not null ? Visibility.Visible : Visibility.Collapsed;
            _retryTaskbarStart.IsEnabled = !_busy && !HasPendingHotKeyTransition;
            var unavailable = _state.SystemStartMenuInterceptionUnavailableReason;
            _interceptSystemStartMenu.IsOn = _state.Settings.InterceptSystemStartMenu;
            _interceptSystemStartMenu.IsEnabled = !_busy && (unavailable is null || _state.Settings.InterceptSystemStartMenu);
            _systemStartMenuUnavailable.Text = unavailable ?? string.Empty;
            _systemStartMenuUnavailable.Visibility = unavailable is null ? Visibility.Collapsed : Visibility.Visible;
            var help = ProductStrings.Get("Settings.SystemStartMenuInterceptionHelp");
            SetHelp("Settings.InterceptSystemStartMenu", _interceptSystemStartMenu,
                unavailable is null ? help : help + "\n" + unavailable);
            RefreshHotKeyRegistrationPresentation();
            RefreshKeyBehaviorTable();
            RefreshGroupDiagnostic();
        }
        finally { _refreshing = wasRefreshing; }
    }

    private void RefreshGroupDiagnostic()
    {
        if (!_contextPageOpen) return;
        var messages = new List<string>();
        var kind = FeedbackKind.Information;
        if (_activeGroup == "Settings.Invocation")
        {
            AddFailure("Settings.HotKey", _primaryHotKeyApplyFailure ?? _state.HotKeyError);
            AddFailure("Settings.SecondaryHotKey", _secondaryHotKeyApplyFailure ?? _state.SecondaryHotKeyError);
            AddStartReplacement("Settings.ReplaceStartMenu", _state.Settings.ReplaceStartMenu, _state.StartReplacementActive,
                _state.StartReplacementSuspended, _state.StartReplacementError);
            AddStartReplacement("Settings.RedirectTaskbarStartButton", _state.Settings.RedirectTaskbarStartButton,
                _state.TaskbarStartReplacementActive, _state.TaskbarStartReplacementSuspended, _state.TaskbarStartReplacementError);
            if (_state.SystemStartMenuInterceptionUnavailableReason is null)
                AddStartReplacement("Settings.InterceptSystemStartMenu", _state.Settings.InterceptSystemStartMenu,
                    _state.SystemStartMenuInterceptionActive, suspended: false, error: _state.SystemStartMenuInterceptionError);
        }
        else if (_activeGroup == "Settings.System" && _state.Settings.ActivateTaskbar)
            AddFailure("Settings.ActivateTaskbar", _state.TaskbarActivationError);

        (string Message, FeedbackKind Kind)? next = messages.Count == 0 ? null : (string.Join("\n", messages), kind);
        if (_groupDiagnostic == next) return;
        _groupDiagnostic = next;
        _restoreGroupStatusAfterTransient = false;
        if (next is { } diagnostic) _groupStatus.Show(diagnostic.Message, kind: diagnostic.Kind);
        else _groupStatus.Clear();

        void AddFailure(string setting, string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            messages.Add(ProductStrings.Get(setting) + "\n" + message);
            kind = FeedbackKind.Failure;
        }

        void AddStartReplacement(string setting, bool enabled, bool active, bool suspended, string? error)
        {
            if (!enabled) return;
            if (error is not null) AddFailure(setting, error);
            else if (suspended) messages.Add(ProductStrings.Get(setting) + "\n" + ProductStrings.Get("Settings.StartReplacementSuspended"));
            else if (!active) AddFailure(setting, ProductStrings.Get("Settings.StartReplacementInactive"));
        }
    }

    private bool HasPendingHotKeyTransition =>
        _hotKey.HasPendingTransition || _secondaryHotKey.HasPendingTransition;

    private void CancelHotKeyRecordings()
    {
        _hotKey.CancelRecording();
        _secondaryHotKey.CancelRecording();
    }

    private async Task CancelAndWaitForHotKeysAsync()
    {
        await Task.WhenAll(_hotKey.CancelRecordingAsync(), _secondaryHotKey.CancelRecordingAsync());
        await WaitForHotKeysAsync();
    }

    private Task WaitForHotKeysAsync() => Task.WhenAll(
        _hotKey.WaitForIdleAsync(), _secondaryHotKey.WaitForIdleAsync());

    private void ShowHotKeyRecordingFailure(string error)
    {
        if (!_contextPageOpen || _activeGroup != "Settings.Invocation") return;
        _restoreGroupStatusAfterTransient |= _groupDiagnostic is { } current && _groupStatus.Text == current.Message;
        _groupStatus.Show(error, transient: true, renew: true, kind: FeedbackKind.Failure);
    }

    private void RestoreGroupDiagnostic()
    {
        if (_contextPageOpen && _restoreGroupStatusAfterTransient && _groupDiagnostic is { } current)
            _groupStatus.Show(current.Message, kind: current.Kind);
        _restoreGroupStatusAfterTransient = false;
    }

    private async Task ChangeHotKeyRecordingAsync(int slot, HotKeyRecorder recorder,
        HotKeyRecorder other, bool recording)
    {
        var hostChange = _hotKeyRecordingChanged;
        if (!recording)
        {
            if (hostChange is not null) await hostChange(slot, false);
            return;
        }

        try
        {
            if (hostChange is not null) await hostChange(slot, true);
        }
        catch
        {
            // A host may fail after partially accepting admission. Slot release is
            // idempotent, and the recorder's paired cleanup will also report false.
            if (hostChange is not null)
            {
                try { await hostChange(slot, false); }
                catch { }
            }
            throw;
        }

        try
        {
            // Focus can move again while host admission is in flight. Let the
            // newer recorder own the switch instead of cancelling its request.
            if (!recorder.IsRecordingRequested || !recorder.CanReceiveRecording) return;
            if (other.IsRecordingRequested && other.CanReceiveRecording) return;

            // Await this cancellation's fixed teardown boundary only: it owns
            // paired key-up, unhook and slot release. Waiting for the other's
            // moving idle tail can include a newer focus request that is itself
            // waiting for this admission, creating a cross-recorder wait cycle.
            await other.CancelRecordingAsync();
            if (!recorder.IsRecordingRequested || !recorder.CanReceiveRecording) return;
        }
        catch
        {
            if (hostChange is not null)
            {
                try { await hostChange(slot, false); }
                catch { }
            }
            throw;
        }
    }

    private void RefreshHotKeyRegistrationPresentation()
    {
        RefreshHotKeyRegistrationPresentation(_hotKey, "Settings.HotKey",
            _state.RegisteredHotKey, _state.HotKeyError);
        RefreshHotKeyRegistrationPresentation(_secondaryHotKey,
            "Settings.SecondaryHotKey", _state.RegisteredSecondaryHotKey, _state.SecondaryHotKeyError);
    }

    private void RefreshHotKeyRegistrationPresentation(HotKeyRecorder recorder,
        string rowKey, string? registered, string? error)
    {
        var registration = registered is null
            ? ProductStrings.Get("Settings.NotRegistered")
            : string.Format(ProductStrings.Get("Settings.RegisteredHotKey"), DisplayHotKey(registered));
        var actualState = error is null ? registration : registration + "\n" + error;
        var help = ProductStrings.Get(_state.StartReplacementActive
            ? "Settings.HotKeyOpensSystemStart" : "Settings.HotKeyOpensTileWall") + "\n" +
            ProductStrings.Get("Settings.HotKeyHint") + "\n" + actualState;
        SetHelp(rowKey, recorder, help);
    }

    private static string DisplayHotKey(string? configured) =>
        HotKeyGesture.TryParse(configured, out var gesture) ? gesture!.ToDisplayString() : configured ?? string.Empty;

    private void RefreshKeyBehaviorTable()
    {
        _keyBehaviorKeys[0].Text = ProductStrings.Get("Settings.TaskbarWinKey");
        _keyBehaviorKeys[1].Text = ProductStrings.Get("Settings.KeyboardWinKey");
        _keyBehaviorKeys[2].Text = DisplayHotKey(_state.Settings.HotKey);
        _keyBehaviorKeys[3].Text = DisplayHotKey(_state.Settings.SecondaryHotKey);
        _keyBehaviorKeys[4].Text = "Ctrl+Esc";
        var systemStart = ProductStrings.Get("Settings.NativeStartMenu");
        var systemIntercepted = _state.SystemStartMenuInterceptionActive;
        _keyBehaviorActions[0].Text = systemIntercepted || _state.TaskbarStartReplacementActive ? "TileWall" : systemStart;
        _keyBehaviorActions[1].Text = systemIntercepted || _state.StartReplacementActive ? "TileWall" : systemStart;
        _keyBehaviorActions[2].Text = _keyBehaviorActions[3].Text = _state.StartReplacementActive ? systemStart : "TileWall";
        _keyBehaviorActions[4].Text = systemIntercepted ? "TileWall" : systemStart;
        var systemInterceptionHelp = systemIntercepted ? ProductStrings.Get("Settings.SystemStartMenuInterceptionHelp") : null;
        for (var row = 0; row < _keyBehaviorKeys.Length; row++)
        {
            var registered = row == 2 ? _state.RegisteredHotKey : _state.RegisteredSecondaryHotKey;
            var error = row == 2 ? _state.HotKeyError : _state.SecondaryHotKeyError;
            var available = row is < 2 or 4 || registered is not null;
            _keyBehaviorKeys[row].Opacity = _keyBehaviorActions[row].Opacity = available ? 1 : .5;
            var help = row == 4 ? systemInterceptionHelp ?? systemStart
                : row < 2 ? systemInterceptionHelp ?? ProductStrings.Get(row == 0 ? "Settings.TaskbarStartReplacementHelp" : "Settings.StartReplacementHelp")
                : (registered is null ? ProductStrings.Get("Settings.NotRegistered")
                    : string.Format(ProductStrings.Get("Settings.RegisteredHotKey"), DisplayHotKey(registered)))
                    + (error is null ? string.Empty : "\n" + error);
            foreach (var cell in new[] { _keyBehaviorKeys[row], _keyBehaviorActions[row] })
            {
                ActionIcon.SetTip(cell, help);
                AutomationProperties.SetHelpText(cell, help);
            }
        }
    }

    private async Task RetryStartReplacementAsync(bool taskbar)
    {
        _busy = true; SetFormEnabled(false);
        try
        {
            await CancelAndWaitForHotKeysAsync();
            _state = await _retryStartReplacement!(taskbar);
        }
        catch (Exception ex)
        {
            var error = string.Format(ProductStrings.Get("Settings.StartReplacementFailed"), ex.Message);
            _state = taskbar ? _readState() with { TaskbarStartReplacementError = error }
                : _readState() with { StartReplacementError = error };
        }
        finally
        {
            _busy = false; SetFormEnabled(true); RestoreState(); FinishPending();
        }
    }

    private async Task FinishRecordingForCloseAsync()
    {
        _busy = true; SetFormEnabled(false);
        try { await CancelAndWaitForHotKeysAsync(); }
        catch (Exception ex) { _state = _readState() with { Error = ex.Message }; RestoreState(); }
        finally { _busy = false; SetFormEnabled(true); FinishPending(); }
    }

    private void SetTransparency(double value, bool apply)
    {
        if (_refreshing || _busy || _confirmedAction is not null) return;
        var percent = (int)Math.Clamp(Math.Round(value), 0, 100);
        _refreshing = true; _transparency.Value = percent; _transparencyInput.Value = percent; _refreshing = false;
        if (apply) ApplyTransparency();
    }

    private void ApplyTransparency() => BeginApply(s => s with { BackgroundTransparency = (int)_transparency.Value });

    private async Task AwaitPendingAsync()
    {
        // Only wait for write operations (_pending). Read-only context menu refreshes
        // (_contextPending) check _contextPageOpen when they complete and must not block closing.
        Task observed;
        do
        {
            observed = _pending;
            await observed;
        }
        while (!ReferenceEquals(observed, _pending));
    }

    private void OnOwnerActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_contextPageOpen && args.WindowActivationState != WindowActivationState.Deactivated)
            BeginContextMenuRefresh();
    }

    private void BeginContextMenuRefresh()
    {
        if (!_contextPageOpen) return;
        if (_busy || _contextRefreshing) { _contextRefreshRequested = true; return; }
        _contextRefreshRequested = false;
        _contextPending = RefreshContextMenuAsync();
    }

    private async Task RefreshContextMenuAsync()
    {
        // Activation precedes the click that brought this window forward. A
        // read-only refresh must not disable the form and cancel that click.
        _contextRefreshing = true;
        RefreshContextMenuPresentation();
        var observedRevision = _contextMutationRevision;
        try
        {
            var snapshot = await _contextMenuController.ReadAsync();
            if (!_contextPageOpen) return;
            // A menu write may have started and finished while this read was running.
            if (_busy || observedRevision != _contextMutationRevision)
            {
                _contextRefreshRequested = true;
                return;
            }
            _contextState = snapshot;
            if (!snapshot.ReadSucceeded)
            {
                _contextOutcomeKey = "Settings.ContextMenuReadFailed";
                _contextOutcomeArgument = snapshot.Error;
            }
            else if (_contextOutcomeKey == "Settings.ContextMenuReadFailed")
            {
                _contextOutcomeKey = null; _contextOutcomeArgument = null;
            }
        }
        catch (Exception ex)
        {
            if (_contextPageOpen)
                AppLog.Warn("ExplorerMenu", $"operation=read error={ex.GetType().Name}");
        }
        finally
        {
            _contextRefreshing = false;
            if (_contextPageOpen)
            {
                RefreshContextMenuPresentation();
                QueueContextMenuRefresh();
            }
        }
    }

    private void BeginContextMenuChange(bool enable)
    {
        if (_refreshing || _busy || !_contextPageOpen) return;
        _contextMutationRevision++;
        CancelHotKeyRecordings();
        _contextOutcomeKey = null; _contextOutcomeArgument = null;
        _pending = ChangeContextMenuAsync(enable);
    }

    private async Task ChangeContextMenuAsync(bool enable)
    {
        _busy = true; SetFormEnabled(false);
        var failed = false;
        try
        {
            await CancelAndWaitForHotKeysAsync();
            RefreshContextMenuPresentation();
            var result = await _contextMenuController.ApplyAsync(enable, ProductStrings.Language);
            _contextState = result.State;
            _contextRefreshRequested = false;
            _contextOutcomeKey = result.OutcomeKey;
            _contextOutcomeArgument = result.Detail;
            failed = result.Failed;
        }
        catch (Exception ex)
        {
            failed = true;
            _contextOutcomeKey = "Settings.ContextMenuOperationFailed";
            _contextOutcomeArgument = ex.Message;
            _contextState = await _contextMenuController.ReadAsync();
        }
        finally
        {
            _busy = false;
            if (_contextPageOpen)
            {
                SetFormEnabled(true);
                RefreshContextMenuPresentation();
                if (failed && _contextOutcomeKey is not null)
                    AppLog.Warn("ExplorerMenu", $"operation={(enable ? "enable" : "disable")} outcome={_contextOutcomeKey} detail={_contextOutcomeArgument}");
                FinishPending(failed);
            }
        }
    }

    private void RefreshContextMenuPresentation()
    {
        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            _contextMenu.IsOn = _contextState?.Enabled == true;
            _contextMenu.IsEnabled = !_busy && _contextState?.ReadSucceeded == true;
            RefreshStatus();
        }
        finally { _refreshing = wasRefreshing; }
    }

    private static WallSettings SelectVisualStyle(WallSettings settings, WallVisualStyle style)
    {
        if (style == settings.VisualStyle) return settings;
        var background = (style, settings.BackgroundMode) switch
        {
            (WallVisualStyle.Win11, WallBackgroundMode.Acrylic) => WallBackgroundMode.Mica,
            (WallVisualStyle.Win10, WallBackgroundMode.Mica) => WallBackgroundMode.Acrylic,
            _ => settings.BackgroundMode,
        };
        return settings with { VisualStyle = style, BackgroundMode = background };
    }

    private void BeginChoiceApply(ComboBox box, Func<WallSettings, WallSettings> change, bool pickImage = false,
        bool showColorPicker = false)
    {
        if (_refreshing || _busy || _confirmedAction is not null) return;
        var candidate = change(_state.Settings);
        if (!pickImage && candidate == _state.Settings) return;
        // Publish cancellation ownership before the queued popup unwind. Exit
        // may start waiting before the picker/decoder has actually begun.
        var probe = pickImage ? _backgroundProbe = new CancellationTokenSource() : null;
        _pending = ApplyChoiceAsync(box, candidate, probe, showColorPicker);
    }

    private async Task ApplyChoiceAsync(ComboBox box, WallSettings candidate, CancellationTokenSource? probe,
        bool showColorPicker)
    {
        var closeRevision = _closeAttemptRevision;
        _busy = true;
        try
        {
            // Theme changes and localized item updates must run after the ComboBox has
            // finished its popup/selection event. Do not disable the open control first.
            if (box.IsDropDownOpen)
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnClosed(object? sender, object args) => closed.TrySetResult();
                box.DropDownClosed += OnClosed;
                try { box.IsDropDownOpen = false; await closed.Task; }
                finally { box.DropDownClosed -= OnClosed; }
            }
            var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!box.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => dispatched.TrySetResult()))
                throw new InvalidOperationException(ProductStrings.Get("Wall.SettingsBlocked"));
            await dispatched.Task;
            if (probe is not null) await PickBackgroundAsync(probe.Token);
            else
            {
                await ApplyAsync(candidate);
                if (showColorPicker && _closeAttemptRevision == closeRevision && _contextPageOpen &&
                    _state.Error is null && _state.Settings.BackgroundMode == WallBackgroundMode.SolidColor)
                    ShowBackgroundColorPicker();
            }
        }
        catch (Exception ex)
        {
            _state = _readState() with { Error = string.Format(ProductStrings.Get("Common.SaveFailed"), ex.Message) };
            _busy = false; SetFormEnabled(true); RestoreState(); FinishPending();
        }
        finally
        {
            if (ReferenceEquals(_backgroundProbe, probe)) _backgroundProbe = null;
            probe?.Dispose();
        }
    }

    private void ShowBackgroundColorPicker()
    {
        if (_refreshing || _busy || !_contextPageOpen || _state.Settings.BackgroundMode != WallBackgroundMode.SolidColor) return;
        _backgroundColorFlyout.ShowAt(_backgroundColorButton);
    }

    private async Task PickBackgroundAsync(CancellationToken token)
    {
        _busy = true; SetFormEnabled(false);
        string? path = null;
        PreparedMediaAsset? asset = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var owner = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(_owner));
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(owner);
            TargetItemPicker.SetSuggestedFolder(picker, _state.Settings.BackgroundImagePath);
            foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".bmp" }) picker.FileTypeFilter.Add(extension);
            var file = await picker.PickSingleFileAsync();
            // The system picker itself keeps its native lifetime. A close/exit
            // request only cancels this uncommitted candidate probe.
            token.ThrowIfCancellationRequested();
            if (file is not null)
            {
                var prepared = await _images.PrepareMediaAsync(file.Path, token);
                token.ThrowIfCancellationRequested();
                asset = prepared;
                path = file.Path;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { _state = _readState() with { Error = ProductStrings.Get("Settings.BackgroundFailed") }; }
        finally { _busy = false; SetFormEnabled(true); RestoreState(); }
        if (path is not null && asset is not null && !token.IsCancellationRequested)
            await ApplyAsync(_state.Settings with { BackgroundMode = WallBackgroundMode.Custom, BackgroundImagePath = path,
                BackgroundMedia = asset.Reference }, preparedBackground: asset, candidateToken: token);
        else FinishPending();
    }

    private void OpenDataDirectory(Action? open, string errorKey)
    {
        try { open?.Invoke(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or
            System.Security.SecurityException or InvalidOperationException)
        {
            ShowLinkOpenFailure(errorKey, ex.Message);
        }
    }

    private enum ConfirmedAction { InitializeWall, ResetData, ClearRecycleBin }

    private void BeginConfirmedAction(ConfirmedAction action)
    {
        if (_refreshing || _busy || !_contextPageOpen) return;
        // A NumberBox may start an ordinary settings apply when its text settles.
        // Let that operation finish before offering a destructive confirmation.
        OwnedDialogWindow.ReleaseTextFocus(_dialog);
        if (_busy || !_pending.IsCompleted) return;
        var cancellation = new CancellationTokenSource();
        _confirmedAction = cancellation;
        _confirmedActionProgressKey = action == ConfirmedAction.ClearRecycleBin ? "Settings.Saving" : "Settings.InitializingWall";
        _busy = true; SetFormEnabled(false);
        _pending = RunConfirmedActionAsync(cancellation, action);
    }

    private void CancelPagePreparation()
    {
        CancelConfirmedAction();
        _startImport?.Cancel();
    }

    private void CancelConfirmedAction()
    {
        _confirmedAction?.Cancel();
        if (_confirmingAction) OwnedDialogWindow.CancelConfirmation(_dialog);
    }

    private void BeginWindowsStartImport()
    {
        if (_refreshing || _busy || !_contextPageOpen || _closeRequested) return;
        OwnedDialogWindow.ReleaseTextFocus(_dialog);
        if (_busy || !_pending.IsCompleted || _closeRequested) return;
        var cancellation = new CancellationTokenSource();
        _startImport = cancellation;
        _busy = true;
        SetFormEnabled(false);
        _pending = RunWindowsStartImportAsync(cancellation);
    }

    private async Task RunWindowsStartImportAsync(CancellationTokenSource cancellation)
    {
        WindowsStartImportResult? result = null;
        try
        {
            await CancelAndWaitForHotKeysAsync();
            await _contextPending.WaitAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _progressKey = "WindowsStartImport.Progress";
            RefreshStatus();
            result = await _importWindowsStart(cancellation.Token);
            _state = _readState() with { Error = result.Failed ? result.Message : null };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Warn("WindowsStartImport", ex.Message);
            _state = _readState() with { Error = ProductStrings.Get("WindowsStartImport.Failed") };
        }
        finally
        {
            try
            {
                _progressKey = null;
                RestoreState();
                SetFormEnabled(true);
            }
            finally
            {
                _busy = false;
                _startImport = null;
                cancellation.Dispose();
            }
            if (result is { Failed: false }) ShowFeedback(result.Message);
            FinishPending();
        }
    }

    private async Task RunConfirmedActionAsync(CancellationTokenSource cancellation, ConfirmedAction action)
    {
        var token = cancellation.Token;
        string? feedback = null;
        var feedbackKind = FeedbackKind.Success;
        var returnFocus = false;
        var (titleKey, warningKey, focusAfter) = action switch
        {
            ConfirmedAction.ResetData => ("Settings.ResetData", "Settings.ResetDataWarning", _resetDataButton),
            ConfirmedAction.ClearRecycleBin => ("Recycle.Clear", "Recycle.ClearConfirm", _clearRecycle),
            _ => ("Settings.InitializeWall", "Settings.InitializeWallWarning", _initialize),
        };
        try
        {
            await CancelAndWaitForHotKeysAsync();
            await _contextPending.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (!_contextPageOpen || _closeRequested) return;
            var recycle = action == ConfirmedAction.ClearRecycleBin ? await _readRecycleBin(token) : null;
            token.ThrowIfCancellationRequested();
            if (!_contextPageOpen || _closeRequested) return;
            if (recycle?.Members.Count == 0)
            {
                feedback = ProductStrings.Get("Recycle.Empty");
                feedbackKind = FeedbackKind.Information;
                returnFocus = true;
                return;
            }
            var title = ProductStrings.Get(titleKey);
            var warning = ProductStrings.Get(warningKey);
            var confirmation = new ContentDialog
            {
                Title = title,
                Content = new TextBlock
                {
                    Text = recycle is null ? warning : string.Format(warning, recycle.Members.Count),
                    TextWrapping = TextWrapping.Wrap,
                    Width = Math.Min(460, _settingsBody.Width),
                },
                PrimaryButtonText = title,
                CloseButtonText = ProductStrings.Get("Common.Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            ActionIcon.DecorateDialog(confirmation, recycle is null ? ActionIcon.Reset : ActionIcon.Delete,
                ActionIcon.Delete, ActionIcon.Cancel);
            confirmation.Opened += (_, _) => FocusConfirmationCancel(confirmation);
            _confirmingAction = true;
            try
            {
                var result = await ConfirmationPrompt.ShowAsync(_dialog, confirmation);
                returnFocus = true;
                if (result != ContentDialogResult.Primary) return;
            }
            finally { _confirmingAction = false; }
            token.ThrowIfCancellationRequested();
            if (!_contextPageOpen || _closeRequested) return;
            if (action == ConfirmedAction.ResetData)
            {
                _resetData();
                returnFocus = false;
                return;
            }
            _progressKey = _confirmedActionProgressKey;
            RefreshStatus();
            var error = recycle is null ? await _initializeWall(token) : await _clearRecycleBin(recycle, token);
            _state = _readState() with { Error = error };
            if (error is null)
                feedback = recycle is null ? ProductStrings.Get("Settings.InitializedWall")
                    : string.Format(ProductStrings.Get("Recycle.ClearedCount"), recycle.Members.Count);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var errorKey = action switch
            {
                ConfirmedAction.ResetData => "Settings.ResetDataFailed",
                ConfirmedAction.ClearRecycleBin => "Common.SaveFailed",
                _ => "Welcome.Failed",
            };
            _state = _readState() with { Error = string.Format(ProductStrings.Get(errorKey), ex.Message) };
        }
        finally
        {
            // Restore committed values before releasing the input gate.
            try
            {
                _progressKey = null;
                RestoreState();
                SetFormEnabled(true);
            }
            finally
            {
                _busy = false;
                _confirmedAction = null;
                _confirmedActionProgressKey = null;
                cancellation.Dispose();
            }
            if (feedback is not null) ShowFeedback(feedback, feedbackKind);
            if (returnFocus && !token.IsCancellationRequested && _contextPageOpen && !_closeRequested)
                OwnedDialogWindow.RestorePageFocus(_dialog, focusAfter);
            FinishPending();
        }
    }

    private static bool FocusConfirmationCancel(DependencyObject parent)
    {
        if (parent is Button { Name: "CloseButton" } cancel) return cancel.Focus(FocusState.Programmatic);
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (FocusConfirmationCancel(VisualTreeHelper.GetChild(parent, index))) return true;
        return false;
    }

    private void BeginApply(Func<WallSettings, WallSettings> change, Control? source = null)
    {
        TraceSettings("BeginApply");
        if (_refreshing || _busy || _confirmedAction is not null) { TraceSettings("IgnoredBusyOrRefresh"); return; }
        var candidate = change(_state.Settings);
        if (candidate == _state.Settings) { TraceSettings("IgnoredUnchanged"); return; }
        TraceSettings("Candidate", SettingsFlags(candidate));
        _pending = ApplyAsync(candidate, focusAfterSave: source?.FocusState == FocusState.Keyboard ? source : null);
    }

    private async Task ApplyAsync(WallSettings candidate, bool restoreDefaults = false,
        PreparedMediaAsset? preparedBackground = null, CancellationToken candidateToken = default, Control? focusAfterSave = null)
    {
        TraceSettings("ApplyStart", SettingsFlags(candidate));
        var primaryHotKeyChanged = candidate.HotKey != _state.Settings.HotKey;
        var secondaryHotKeyChanged = candidate.SecondaryHotKey != _state.Settings.SecondaryHotKey;
        var completed = false;
        var restoreAnchorFocus = _anchor.FocusState != FocusState.Unfocused;
        _busy = true; SetFormEnabled(false);
        _progressKey = "Settings.Saving";
        RefreshStatus();
        try
        {
            await CancelAndWaitForHotKeysAsync();
            if (candidateToken.IsCancellationRequested)
            {
                _state = _readState();
                return;
            }
            // Cancellation owns only the uncommitted candidate. Once accepted by
            // the host, settings and their frozen original drain as one save.
            _state = await _apply(candidate, restoreDefaults, preparedBackground);
            completed = _state.Error is null;
            if (primaryHotKeyChanged && !secondaryHotKeyChanged) _primaryHotKeyApplyFailure = _state.Error;
            if (secondaryHotKeyChanged && !primaryHotKeyChanged) _secondaryHotKeyApplyFailure = _state.Error;
            if (restoreDefaults && completed) _primaryHotKeyApplyFailure = _secondaryHotKeyApplyFailure = null;
            TraceSettings("ApplyReturned", _state.Error ?? "success");
        }
        catch (Exception ex)
        {
            _state = _readState() with { Error = string.Format(ProductStrings.Get("Common.SaveFailed"), ex.Message) };
            TraceSettings("ApplyFailed", _state.Error);
        }
        finally
        {
            _progressKey = null;
            _busy = false;
            SetFormEnabled(true);
            RestoreState();
            if (restoreAnchorFocus) _anchor.Focus(FocusState.Programmatic);
            if (!_closeRequested) focusAfterSave?.Focus(FocusState.Keyboard);
            FinishPending();
            if (completed && restoreDefaults) ShowFeedback(ProductStrings.Get("Settings.DefaultsRestored"));
        }
    }

    private static string SettingsFlags(WallSettings settings) =>
        $"grid={settings.ShowGrid} login={settings.RunAtLogin} topmost={settings.AlwaysOnTop}";

    private void TraceSettings(string phase, string? detail = null)
    {
        if (!_traceInput && !AppLog.IsTraceEnabled("SettingsInput")) return;
        AppLog.Trace("SettingsInput", $"sequence={_inputSequence} phase={phase} busy={_busy} refreshing={_refreshing} " +
            $"ui=({_showGrid.IsOn},{_runAtLogin.IsOn},{_topmost.IsOn}) model=({SettingsFlags(_state.Settings)}) {detail}");
    }

    private static string PointerDetail(FrameworkElement toggle, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(toggle);
        return $"{AutomationProperties.GetAutomationId(toggle)} point={point.Position.X:F2},{point.Position.Y:F2} " +
            $"left={point.Properties.IsLeftButtonPressed} handled={args.Handled} source={args.OriginalSource?.GetType().Name}";
    }

    private static void DisableDoubleTap(DependencyObject node)
    {
        if (node is UIElement element) element.IsDoubleTapEnabled = false;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            DisableDoubleTap(VisualTreeHelper.GetChild(node, index));
    }

    private void TraceThumbs(DependencyObject node, ToggleSwitch toggle)
    {
        if (node is Thumb thumb && _tracedThumbs.Add(thumb))
        {
            var name = AutomationProperties.GetAutomationId(toggle);
            thumb.DragStarted += (_, _) => TraceSettings("DragStarted", name);
            thumb.DragDelta += (_, e) => TraceSettings("DragDelta", $"{name} delta={e.HorizontalChange:F2},{e.VerticalChange:F2}");
            thumb.DragCompleted += (_, e) => TraceSettings("DragCompleted", $"{name} canceled={e.Canceled} delta={e.HorizontalChange:F2},{e.VerticalChange:F2}");
        }
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            TraceThumbs(VisualTreeHelper.GetChild(node, index), toggle);
    }

    private void FinishPending(bool contextOperationFailed = false)
    {
        _showFailureBeforeClose = _state.Error is not null || contextOperationFailed;
        var closeAfterSuccess = _closeRequested && _state.Error is null && !contextOperationFailed;
        _closeRequested = false;
        if (closeAfterSuccess) _dialog.Hide();
        else QueueContextMenuRefresh();
    }

    private void QueueContextMenuRefresh()
    {
        if (_contextRefreshRequested && _contextPageOpen && !_busy && !_contextRefreshing)
        {
            // Apply may complete synchronously before its caller assigns _pending. Start the
            // follow-up on the next UI turn so that assignment cannot hide this new operation.
            _dialog.DispatcherQueue.TryEnqueue(() =>
            {
                if (_contextRefreshRequested && _contextPageOpen && !_busy && !_contextRefreshing) BeginContextMenuRefresh();
            });
        }
    }

    private StackPanel AddGroup(string labelKey, string id)
    {
        var group = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Top };
        var label = (TextBlock)XamlReader.Load("""
            <TextBlock xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                       Foreground="{ThemeResource TextFillColorPrimaryBrush}"
                       TextWrapping="Wrap" VerticalAlignment="Center" />
            """);
        var item = new ListViewItem { Content = label };
        Id(item, "group-" + id);
        item.SizeChanged += (_, _) => UpdateGroupHighlight();
        var card = VisualStyles.Card(group);
        _groups.Add((card, item, labelKey));
        _form.Children.Add(card);
        _groupNavigation.Items.Add(item);
        return group;
    }

    private void NavigateToGroup(int index)
    {
        if (!_groupNavigation.IsLoaded || _busy || !_formHost.IsEnabled || index < 0 || index >= _groups.Count) return;
        _formHost.ChangeView(null, GroupTop(index), null, disableAnimation: false);
    }

    private double GroupTop(int index) => _groups[index].Card.TransformToVisual(_form).TransformPoint(default).Y;

    private void UpdateGroupHighlight()
    {
        if (!_form.IsLoaded || !_groupNavigation.IsLoaded || _groups.Count == 0) return;
        var offset = _formHost.VerticalOffset;
        var first = 0;
        var last = _groups.Count - 1;
        while (first < last && GroupTop(first + 1) <= offset + .5) first++;
        var second = Math.Min(first + 1, last);
        var firstItem = _groups[first].Item;
        var secondItem = _groups[second].Item;
        if (firstItem.ActualHeight <= 0 || secondItem.ActualHeight <= 0) return;

        var firstOffset = GroupTop(first);
        var distance = GroupTop(second) - firstOffset;
        var progress = distance > 0 ? Math.Clamp((offset - firstOffset) / distance, 0, 1) : 0;
        var firstY = firstItem.TransformToVisual(_groupNavigation).TransformPoint(default).Y;
        var secondY = secondItem.TransformToVisual(_groupNavigation).TransformPoint(default).Y;
        _groupHighlightOffset.Y = firstY + (secondY - firstY) * progress;
        _groupHighlight.Height = firstItem.ActualHeight + (secondItem.ActualHeight - firstItem.ActualHeight) * progress;
        _groupHighlight.Visibility = Visibility.Visible;

        var index = progress < .5 ? first : second;
        var activeGroup = _groups[index].LabelKey;
        if (_activeGroup != activeGroup)
        {
            _groupStatus.Clear();
            _activeGroup = activeGroup;
            _groupDiagnostic = null;
            _restoreGroupStatusAfterTransient = false;
            RefreshGroupDiagnostic();
        }
        if (_groupNavigation.SelectedIndex == index) return;
        _syncingGroupSelection = true;
        try { _groupNavigation.SelectedIndex = index; }
        finally { _syncingGroupSelection = false; }
    }

    private void AddRow(StackPanel group, string key, FrameworkElement value)
    {
        var label = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        _labels.Add(key, label);
        group.Children.Add(VisualStyles.FormRow(label, value, labelWidth: 148, gap: 16, stackBelow: 522));
    }

    private static StackPanel HotKeyRow(Button reset, HotKeyRecorder recorder)
    {
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        controls.Children.Add(reset);
        controls.Children.Add(recorder);
        return controls;
    }

    private static Grid ToggleRow(ToggleSwitch toggle, TextBlock? explanation = null)
    {
        var row = new Grid { MinHeight = VisualStyles.ToggleRowMinHeight };
        row.Children.Add(toggle);
        if (explanation is null) return row;

        row.ColumnSpacing = 12;
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toggle.MinWidth = 0;
        toggle.Width = 52;
        toggle.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(explanation, 1); row.Children.Add(explanation);
        return row;
    }

    private Grid MenuActionTables()
    {
        var wall = MenuActionTable(WallContextMenu.WallActions, MenuSection.Wall);
        var memberActions = WallContextMenu.SettingsMemberActions;
        if (WallContextMenu.ShowWeatherEntries)
            memberActions = [.. memberActions, .. WallContextMenu.WeatherActions.Where(action =>
                action.Id is MenuAction.WeatherLocation or MenuAction.WeatherTemperatureUnit)];
        var member = MenuActionTable(memberActions, MenuSection.Member);
        var group = MenuActionTable(WallContextMenu.GroupActions, MenuSection.Group);
        var special = MenuActionTable(WallContextMenu.SettingsSpecialActions, MenuSection.Special);
        void SetStacked(bool stacked)
        {
            _menuActionTables.ColumnDefinitions.Clear();
            _menuActionTables.RowDefinitions.Clear();
            _menuActionTables.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _menuActionTables.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (stacked)
            {
                _menuActionTables.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _menuActionTables.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            else
            {
                _menuActionTables.ColumnDefinitions.Add(new ColumnDefinition());
                _menuActionTables.ColumnDefinitions.Add(new ColumnDefinition());
            }
            Grid.SetColumn(group, 0);
            Grid.SetRow(group, 0);
            Grid.SetColumn(member, stacked ? 0 : 1);
            Grid.SetRow(member, stacked ? 1 : 0);
            Grid.SetColumn(wall, 0);
            Grid.SetRow(wall, stacked ? 2 : 1);
            Grid.SetColumn(special, stacked ? 0 : 1);
            Grid.SetRow(special, stacked ? 3 : 1);
        }
        SetStacked(false);
        _menuActionTables.SizeChanged += (_, args) =>
        {
            var stacked = args.NewSize.Width < 350;
            if (stacked != (Grid.GetRow(member) == 1)) SetStacked(stacked);
        };
        _menuActionTables.Children.Add(wall);
        _menuActionTables.Children.Add(member);
        _menuActionTables.Children.Add(group);
        _menuActionTables.Children.Add(special);
        return _menuActionTables;
    }

    private static string MenuTitleKey(MenuSection section) => section switch
    {
        MenuSection.Wall => "Settings.WallMenuTitle",
        MenuSection.Member => "Settings.MemberMenuTitle",
        MenuSection.Special => "Settings.SpecialMenuTitle",
        _ => "Settings.GroupMenuTitle",
    };

    private static MenuAction MenuHeaderAction(MenuSection section) =>
        section == MenuSection.Special ? MenuAction.SpecialActions : MenuAction.MenuHidden;

    private static MenuAction ReadMenuActions(WallSettings settings, MenuSection section) => section switch
    {
        MenuSection.Wall => settings.HiddenWallMenuActions,
        MenuSection.Member or MenuSection.Special => settings.HiddenMemberMenuActions,
        _ => settings.HiddenGroupMenuActions,
    };

    private Border MenuActionTable(IReadOnlyList<WallMenuItemDefinition> items, MenuSection section)
    {
        var table = new StackPanel();
        var id = section.ToString().ToLowerInvariant() + "-menu-";
        var headerAction = MenuHeaderAction(section);
        var heading = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Background="{ThemeResource LayerFillColorDefaultBrush}" Padding="0,4" />
            """);
        var title = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = new Windows.UI.Text.FontWeight { Weight = 600 } };
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        heading.Child = Check(title, MenuTitleKey(section), headerAction, "enabled");
        table.Children.Add(heading);
        foreach (var item in items)
        {
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            table.Children.Add(Check(label, item.ResourceKey, item.Id, item.Id.ToString()));
        }
        var frame = VisualStyles.InputFrame(transparent: true);
        frame.VerticalAlignment = VerticalAlignment.Top;
        frame.Child = table;
        AutomationProperties.SetLabeledBy(frame, title);
        Id(frame, id + "table");
        return frame;

        CheckBox Check(TextBlock label, string resourceKey, MenuAction action, string suffix)
        {
            var check = new CheckBox
            {
                Content = label, MinWidth = 0, MinHeight = 32,
                Margin = new Thickness(action == headerAction ? 12 : 26, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            Id(check, id + suffix);
            _menuActions.Add((check, label, section, action, resourceKey));
            RoutedEventHandler changed = (_, _) => BeginApply(settings =>
            {
                var hidden = ReadMenuActions(settings, section);
                hidden = TileWall.Core.Settings.WallContextMenuMask.SetVisible(hidden, action, check.IsChecked == true);
                return section switch
                {
                    MenuSection.Wall => settings with { HiddenWallMenuActions = hidden },
                    MenuSection.Member or MenuSection.Special => settings with { HiddenMemberMenuActions = hidden },
                    _ => settings with { HiddenGroupMenuActions = hidden },
                };
            }, check);
            check.Checked += changed;
            check.Unchecked += changed;
            return check;
        }
    }

    private void RefreshMenuActionStrings()
    {
        var nameFormat = ProductStrings.Get("Settings.MenuActionName");
        var help = ProductStrings.Get("Settings.MenuVisibilityHelp");
        SetHelp("Settings.MenuVisibility", _menuActionTables, help);
        foreach (var (check, label, section, action, resourceKey) in _menuActions)
        {
            label.Text = ProductStrings.Get(resourceKey);
            AutomationProperties.SetName(check, action == MenuHeaderAction(section) ? label.Text :
                string.Format(nameFormat, ProductStrings.Get(MenuTitleKey(section)), label.Text));
            AutomationProperties.SetHelpText(check, help);
        }
    }

    private StackPanel InitialTileSizeRow()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Id(row, "initial-tile-size");
        foreach (var (preset, glyph) in new[] { (TileSizePreset.Small, ActionIcon.PresetSmall),
            (TileSizePreset.Medium, ActionIcon.PresetMedium), (TileSizePreset.Wide, ActionIcon.PresetWide),
            (TileSizePreset.Large, ActionIcon.PresetLarge) })
        {
            var button = new ToggleButton();
            Id(button, $"initial-tile-size-{preset}");
            _initialSizeButtons.Add((button, preset, glyph));
            row.Children.Add(button);
            button.Checked += (_, _) =>
            {
                if (_refreshing || _busy) return;
                SelectInitialSize(preset);
                BeginApply(settings => settings with { DefaultTileSize = preset }, button);
            };
            button.Unchecked += (_, _) =>
            {
                if (!_refreshing && !_busy) SelectInitialSize(_state.Settings.DefaultTileSize);
            };
        }
        return row;
    }

    private void SelectInitialSize(TileSizePreset selected)
    {
        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            foreach (var (button, preset, _) in _initialSizeButtons) button.IsChecked = preset == selected;
        }
        finally { _refreshing = wasRefreshing; }
    }

    private Border KeyBehaviorTable()
    {
        var grid = new Grid();
        Id(grid, "key-behavior-table");
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        for (var row = 0; row <= _keyBehaviorKeys.Length; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (row == 0)
            {
                var header = (Border)XamlReader.Load("""
                    <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                        Background="{ThemeResource LayerFillColorDefaultBrush}" CornerRadius="6" />
                    """);
                Grid.SetColumnSpan(header, 2); grid.Children.Add(header);
            }
            else if (row < _keyBehaviorKeys.Length)
            {
                var divider = VisualStyles.InputFrame(transparent: true);
                divider.BorderThickness = new Thickness(0, 0, 0, 1);
                divider.Opacity = .25;
                divider.IsHitTestVisible = false;
                Grid.SetRow(divider, row); Grid.SetColumnSpan(divider, 2); grid.Children.Add(divider);
            }
            for (var column = 0; column < 2; column++)
            {
                var text = row == 0 ? (column == 0 ? _keyBehaviorKeyHeader : _keyBehaviorActionHeader)
                    : (column == 0 ? _keyBehaviorKeys[row - 1] : _keyBehaviorActions[row - 1]);
                text.VerticalAlignment = VerticalAlignment.Center;
                if (row == 0)
                {
                    text.FontWeight = new Windows.UI.Text.FontWeight { Weight = 600 };
                    text.FontSize = 12;
                    text.Opacity = .75;
                }
                Id(text, row == 0 ? "key-behavior-header-" + column : "key-behavior-" + (row - 1) + "-" + column);
                var cell = new Border { Padding = new Thickness(12, row == 0 ? 8 : 10, 12, row == 0 ? 8 : 10) };
                if (row > 0 && column == 1)
                {
                    var action = (Border)XamlReader.Load("""
                        <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            Background="{ThemeResource LayerFillColorDefaultBrush}" CornerRadius="4"
                            Padding="8,3" HorizontalAlignment="Left" VerticalAlignment="Center" />
                        """);
                    action.Child = text;
                    cell.Child = action;
                }
                else cell.Child = text;
                Grid.SetRow(cell, row); Grid.SetColumn(cell, column); grid.Children.Add(cell);
            }
        }
        return new Border { Child = grid };
    }

    private void SetFormEnabled(bool enabled)
    {
        _formHost.IsEnabled = enabled;
        _groupNavigation.IsEnabled = enabled;
    }

    private void ConfigureActionFeedback(FrameworkElement root)
    {
        DialogActionFeedback.Attach(root, message => ShowFeedback(message, FeedbackKind.Information), SettingsBlockReason);
        DialogActionFeedback.SetReason(_formHost, SettingsBlockReason);
        DialogActionFeedback.SetReason(_groupNavigation, SettingsBlockReason);
        foreach (var control in _anchorButtons.Cast<FrameworkElement>().Concat([_expandColumns, _fullScreen, _menuStart]))
            DialogActionFeedback.SetReason(control, () => SettingsBlockReason() ??
                (_state.Settings.LayoutLocked ? ProductStrings.Get("Settings.LayoutLockReason") : null));
        foreach (var control in new FrameworkElement[] { _reset, _initialize, _importStart, _clearRecycle, _resetHotKey, _resetSecondaryHotKey })
            DialogActionFeedback.SetReason(control, SettingsBlockReason);
        foreach (var control in new FrameworkElement[] { _retryStart, _retryTaskbarStart })
            DialogActionFeedback.SetReason(control, () => SettingsBlockReason() ??
                (_retryStartReplacement is null ? ProductStrings.Get("Settings.StartReplacementUnavailable") : null));
        DialogActionFeedback.SetReason(_interceptSystemStartMenu, () => SettingsBlockReason() ??
            _state.SystemStartMenuInterceptionUnavailableReason);
        DialogActionFeedback.SetReason(_contextMenu, () => SettingsBlockReason() ??
            (_contextState?.ReadSucceeded != true ? ProductStrings.Get("Settings.ContextMenuReadFailed") : null));
    }

    private string? SettingsBlockReason()
    {
        if (_confirmedActionProgressKey is { } progressKey) return ProductStrings.Get(progressKey);
        if (_startImport is not null) return ProductStrings.Get("WindowsStartImport.Progress");
        if (_busy || !_pending.IsCompleted) return ProductStrings.Get("Settings.ControlsBusy");
        if (HasPendingHotKeyTransition) return ProductStrings.Get("Settings.RecordingInProgress");
        return null;
    }

    private void RefreshStatus()
    {
        if (!_contextPageOpen) return;
        var menuFailure = _contextState?.HandoffFailure;
        var menuOutcome = _contextOutcomeKey ?? (menuFailure is null ? null : "Settings.ContextMenuOperationFailed");
        var unverified = _contextState?.UnverifiedEntries;
        var applyError = _state.Error;
        var hasSeparateDiagnostic = applyError is not null &&
            (applyError == _primaryHotKeyApplyFailure || applyError == _secondaryHotKeyApplyFailure ||
             applyError == _state.HotKeyError || applyError == _state.SecondaryHotKeyError ||
             applyError == _state.StartReplacementError || applyError == _state.TaskbarStartReplacementError ||
             applyError == _state.TaskbarActivationError);
        var message = _progressKey is { } progress ? ProductStrings.Get(progress) : string.Join("\n", new[]
        {
            applyError is not null && !hasSeparateDiagnostic ? string.Format(ProductStrings.Get("Settings.ApplyFailed"), applyError) : null,
            menuOutcome is not null ? ProductStrings.Get(menuOutcome) : null,
            _contextOutcomeArgument ?? menuFailure,
            unverified is { Length: > 0 }
                ? ProductStrings.Get("Settings.ContextMenuUnverified") + "\n" + string.Join("\n", unverified)
                : null,
        }.Where(value => !string.IsNullOrEmpty(value)));
        var kind = _progressKey is not null ? FeedbackKind.Waiting :
            applyError is not null || menuOutcome is not null || unverified is { Length: > 0 }
                ? FeedbackKind.Failure : FeedbackKind.Information;
        (string Message, FeedbackKind Kind)? next = message.Length == 0 ? null : (message, kind);
        if (_persistentStatus == next) return;
        var hadStatus = _persistentStatus is not null;
        _persistentStatus = next;
        _restoreStatusAfterTransient = false;
        if (next is { } current) _status.Show(current.Message, kind: current.Kind);
        else if (hadStatus) _status.Clear();
    }

    private void RestorePersistentStatus()
    {
        if (_contextPageOpen && _restoreStatusAfterTransient && _persistentStatus is { } current)
            _status.Show(current.Message, kind: current.Kind);
        _restoreStatusAfterTransient = false;
    }

    private void ShowFeedback(string message, FeedbackKind kind = FeedbackKind.Success)
    {
        if (!_contextPageOpen) return;
        _restoreStatusAfterTransient |= _persistentStatus is { } current && _status.Text == current.Message;
        _status.Show(message, transient: true, renew: true, kind: kind);
    }

    private void SetHelp(string rowKey, FrameworkElement control, string text)
    {
        ActionIcon.SetTip(_labels[rowKey], text);
        AutomationProperties.SetHelpText(control, text);
        ActionIcon.SetTip(control, text);
    }

    private async Task ShowPrivacyNoticeAsync()
    {
        if (_confirmingAction || _busy) return;
        CancelHotKeyRecordings();
        _confirmingAction = true;
        try
        {
            await PrivacyNoticeDialog.ShowAsync(_dialog, ProductStrings.Language);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Settings", $"Privacy notice dialog failed: {ex.Message}");
        }
        finally
        {
            _confirmingAction = false;
            OwnedDialogWindow.RestorePageFocus(_dialog, _privacyPolicy);
        }
    }

    private Button Link(string labelKey, string url, string failureMessageKey = "Settings.OpenLinkFailed")
    {
        var button = new Button { HorizontalAlignment = HorizontalAlignment.Left };
        _linkButtons.Add((button, labelKey));
        ActionIcon.Set(button, ProductStrings.Get(labelKey), ActionIcon.Link);
        button.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or
                UnauthorizedAccessException or System.Runtime.InteropServices.COMException or
                ArgumentException or InvalidOperationException or System.Security.SecurityException)
            {
                ShowLinkOpenFailure(failureMessageKey, ex.Message);
            }
        };
        return button;
    }

    private void ShowLinkOpenFailure(string messageKey, string detail)
    {
        ShowFeedback(string.Format(ProductStrings.Get(messageKey), detail), FeedbackKind.Failure);
    }
    private static void SetChoices(ComboBox box, string header, string[] keys, bool localized = true)
    {
        box.Header = null; AutomationProperties.SetName(box, ProductStrings.Get(header));
        var selected = box.SelectedIndex;
        var refreshSelection = false;
        for (var index = 0; index < keys.Length; index++)
        {
            var text = localized ? ProductStrings.Get(keys[index]) : keys[index];
            if (index == box.Items.Count) box.Items.Add(new ComboBoxItem { Content = text });
            else if (box.Items[index] is ComboBoxItem item && !Equals(item.Content, text))
            {
                item.Content = text;
                refreshSelection |= index == selected;
            }
        }
        // ComboBox caches the selected presentation separately from its item Content.
        // RefreshStrings suppresses apply events while refreshing this existing container.
        if (refreshSelection) { box.SelectedIndex = -1; box.SelectedIndex = selected; }
    }
    private static UIElement AnchorIcon(int index)
    {
        return new FontIcon
        {
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets"),
            Glyph = ActionIcon.PresetMedium, FontSize = 16, RenderTransformOrigin = new Windows.Foundation.Point(.5, .5),
            RenderTransform = new Microsoft.UI.Xaml.Media.RotateTransform { Angle = index switch { 0 => 0, 1 => 270, 2 => 90, _ => 180 } },
        };
    }
    private static void Id(DependencyObject item, string id) => AutomationProperties.SetAutomationId(item, "settings-" + id);
}

