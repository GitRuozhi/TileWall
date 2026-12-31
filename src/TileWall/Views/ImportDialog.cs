using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.ExceptionServices;
using TileWall.ApplicationModel;
using TileWall.Core.Application;
using TileWall.Core.Entries;
using TileWall.Core.Exchange;
using TileWall.Core.Grid;
using TileWall.Core.Import;
using TileWall.Core.Imaging;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using TileWall.Views.Feedback;

namespace TileWall.Views;

/// <summary>One source selection session; shared Core owns all grouping and source geometry.</summary>
internal sealed class ImportDialog : IWallDialogSession
{
    private static readonly ImportPageSourceKind[] SourceKinds = [ImportPageSourceKind.WindowsStart, ImportPageSourceKind.StartMenu, ImportPageSourceKind.Desktop,
        ImportPageSourceKind.InstalledApplications, ImportPageSourceKind.SystemFeatures, ImportPageSourceKind.WallPackage,
        ImportPageSourceKind.CurrentWall, ImportPageSourceKind.RecycleBin];
    private static readonly string[] SourceLabels = ["Import.Source.WindowsStart", "Import.Source.StartMenu", "Import.SourceDesktop", "Import.Source.InstalledApplications",
        "Import.Source.SystemFeatures", "Import.Source.CustomSettings", "Import.Source.CurrentWall", "Import.Source.RecycleBin"];
    private static readonly string[] StatisticLabels = ["Import.Stats.Acquired", "Import.Stats.Filtered", "Import.Stats.Candidates", "Import.Stats.Selected",
        "Import.Stats.SystemFeature", "Import.Stats.Program", "Import.Stats.File", "Import.Stats.Folder", "Import.Stats.WebLink", "Import.Stats.ProtocolLink",
        "Import.Stats.Component", "Import.Stats.DuplicateTarget", "Import.Stats.MissingTarget", "Import.Stats.NonPrimaryEntry"];
    private readonly Window _owner;
    private readonly ContentDialog _dialog;
    private readonly WallImageService _images;
    private readonly StartMenuImportCoordinator _catalog;
    private readonly WallPackageReader _reader;
    private readonly Func<CancellationToken, Task<ImportPageContext>> _readContext;
    private readonly Func<ImportPageSourceKind, string?, CancellationToken, Task<ImportPageSource>> _readSource;
    private readonly Func<ImportPageContext, ImportPageSource, ImportSourceProjection, CancellationToken, Task<ImportPagePreparation>> _prepare;
    private readonly Func<ImportPageRequest, Task<ImportPageResult>> _save;
    private readonly Func<ImportPageExportRequest, Task<ImportPageResult>> _saveExport;
    private readonly Func<ImportPageContext, bool> _contextCurrent;
    private readonly Func<ImportSourceCandidate, int, int, CancellationToken, Task<PuzzleFrameResult>>? _loadIcon;
    private readonly string? _initialExportDirectory;
    private readonly string _exportFileTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
    private readonly Func<IReadOnlyList<string>, long, CancellationToken, Task<string?>>? _restoreRecycled;
    private readonly WallVisualStyle _style;
    private readonly WallMetrics _metrics = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<Task> _pendingOperations = [], _previewOperations = [];
    private readonly Dictionary<string, PreviewImageWork> _previewImageWork = new(StringComparer.Ordinal);
    private readonly LinkedList<PreviewImageWork> _previewImageQueue = new();
    private readonly Dictionary<string, PreviewImageCompletion> _previewImageCompletions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PreviewTargetInference> _previewTargetInferences = new(StringComparer.Ordinal);
    private readonly HashSet<string> _previewImageDesiredWorkKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _selected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImportProjectedCandidate> _candidateByKey = new(StringComparer.Ordinal);
    private readonly HashSet<CandidateRow> _rows = [];
    private readonly Dictionary<string, PuzzleFrame> _frames = new(StringComparer.Ordinal);
    private const long PreviewFrameLimitBytes = 64L * 1024 * 1024;
    private const int PreviewImageWorkerLimit = 2;
    private readonly LinkedList<string> _frameOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _frameNodes = new(StringComparer.Ordinal);
    private long _frameBytes;
    private readonly Dictionary<string, ImportTargetRecognition> _recognizedTargets = new(StringComparer.Ordinal);
    private ImportSourceProjection? _recognitionProjection;
    private ImportPageContext? _recognitionContext;
    private IReadOnlyDictionary<string, string>? _recognitionFacts;
    private bool _recognitionReady;
    private readonly SemaphoreSlim _packageMediaSlots = new(2, 2);
    private readonly SemaphoreSlim _previewShellSlots = new(2, 2);
    private PackagePreviewSource? _packageSource;
    private IReadOnlyList<ImportSourceCandidate>? _projectedCandidates;
    private ImportPageContext? _projectedContext;
    private readonly ComboBox _source = new();
    private readonly IconSelector _mode = new(ActionIcon.ImportAllMirrored, ActionIcon.Share),
        _position = new(ActionIcon.PreviousItem, ActionIcon.NextItem);
    private readonly CheckBox _selectAll = new() { IsThreeState = true };
    private readonly TextBox _filter = new() { MinWidth = 0, FontSize = 12 };
    private readonly ToggleSwitch _autoFilter = new() { IsOn = true, OnContent = "", OffContent = "" },
        _recognizeGroups = new() { IsOn = true, OnContent = "", OffContent = "" };
    private readonly ToggleSwitch _exportSettings = new() { OnContent = "", OffContent = "" },
        _importSettings = new() { OnContent = "", OffContent = "" },
        _exportGalleries = new() { OnContent = "", OffContent = "" },
        _exportTileLinks = new() { OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _exportTileLinksHint = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Opacity = .75, FontSize = 12 };
    private readonly Grid _exportTileLinksRow = new() { ColumnSpacing = 8 };
    private readonly ToggleButton _small = new(), _medium = new();
    private readonly Button _chooseFile = new() { MinWidth = 32, Width = 32, Padding = new Thickness(0) };
    private readonly Button _primary = new(), _cancel = new();
    private readonly TextBox _path = new() { IsReadOnly = true, MinWidth = 0, FontSize = 12 };
    private readonly TextBlock[] _optionLabels = Enumerable.Range(0, 13).Select(_ => Label()).ToArray();
    private readonly TextBlock[] _numbers = Enumerable.Range(0, 14).Select(_ => new TextBlock { Text = "0", FontSize = 14,
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.NoWrap }).ToArray();
    private readonly TextBlock[] _numberLabels = Enumerable.Range(0, 14).Select(_ => new TextBlock { FontSize = 10,
        TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Center }).ToArray();
    private readonly Border[] _statisticCells = new Border[14];
    private readonly Grid[] _statisticRows = Enumerable.Range(0, 3).Select(_ => new Grid
        { ColumnSpacing = 4, RowSpacing = 4, HorizontalAlignment = HorizontalAlignment.Left }).ToArray();
    private readonly StackPanel _statistics = new() { Spacing = 16, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StatusOverlay _status = new();
    private readonly StatusOverlay _feedback = new();
    private readonly StatusOverlay _galleryFeedback = new();
    private CandidateRow? _shownGalleryWarning;
    private (string Message, FeedbackKind Kind) _statusState;
    private readonly ContentControl _optionsHost;
    private readonly ItemsRepeater _repeater = new() { HorizontalCacheLength = .5, VerticalCacheLength = .5 };
    private readonly ImportPreviewLayout _previewLayout = new();
    private readonly Dictionary<UIElement, (int Epoch, int Index, PreviewItem Item)> _preparedElements = [];
    private readonly ObservableCollection<string> _previewKeys = [];
    private readonly Dictionary<string, PreviewItem> _previewMemberItems = new(StringComparer.Ordinal);
    private readonly ScrollViewer _preview;
    private IReadOnlyList<PreviewItem> _previewItems = [];
    private readonly Action _catalogChanged;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _clockTimer;
    private CancellationTokenSource? _pageRequest, _previewRequest, _catalogRequest, _pickerRequest, _preparationRequest, _operationRequest;
    private Windows.Foundation.IAsyncOperation<Microsoft.Windows.Storage.Pickers.PickFileResult>? _pickerOperation;
    private Task _previewLoad = Task.CompletedTask, _addTask = Task.CompletedTask;
    private WallPackagePreview? _settingsConfirmedFor;
    private bool _galleryExportConfirmed, _restoringPackageOptions, _confirming;
    private ImportPageContext? _context;
    private ImportPageSource? _sourceData;
    private ImportSourceProjection? _projection;
    private ImportSourceProjection? _previewProjection;
    private string _previewFilter = "";
    private bool _previewRecentlyUsedGroup;
    private bool _previewRecentlyAddedGroup;
    private int _previewTileSize;
    private double _previewHeight, _previewScale;
    private XamlRoot? _previewRoot;
    private ImportSourcePlan? _plan;
    private string? _packagePath, _exportPath, _error;
    private string? _statisticLayoutKey;
    private double _rightWidth;
    private readonly Stopwatch _previewPreparationStopwatch = new();
    private bool _shown, _closed, _dismissRequested, _reading, _adding, _picking, _refreshingStrings, _readsSuspended,
        _preparing, _prepared, _synchronizingSelection, _exportPathPicked, _updatingPreviewItems;
    private bool _previewPreparationStarted, _previewPreparationTerminalTraced, _previewOffscreenBindTraced;
    private int _previewImageWorkers, _previewImageCandidateCount, _previewImageExpectedCount, _previewImageCancelledCount,
        _previewImageCurrentTerminalCount;
    private DateTimeOffset _previewProgressLastTraceAt;
    private string? _previewProgressPendingCandidateKey, _previewProgressPendingStage;
    private int _sourceEpoch, _renderEpoch, _preparationEpoch, _tileSize = 1, _catalogRevision, _lastImportSource;
    private readonly bool _showUnavailableControls;
    private ImportPageMode Mode => _mode.SelectedIndex == 1 ? ImportPageMode.Export : ImportPageMode.Import;
    private ImportPageSourceKind SourceKind => SourceKinds[Math.Clamp(_source.SelectedIndex, 0, SourceKinds.Length - 1)];
    private bool IsRecycle => Mode == ImportPageMode.Import && SourceKind == ImportPageSourceKind.RecycleBin;
    private bool Attributed => Mode == ImportPageMode.Export || SourceKind is ImportPageSourceKind.WallPackage or ImportPageSourceKind.RecycleBin;
    private bool CanImportSettings => Mode == ImportPageMode.Import && SourceKind == ImportPageSourceKind.WallPackage &&
        _sourceData?.Package is { HasSettings: true };
    private bool ImportSettingsSelected => CanImportSettings && _importSettings.IsOn &&
        ReferenceEquals(_sourceData!.Package, _settingsConfirmedFor);
    // Incremental reads replace source facts, not the user's current selection.
    // Existing rows remain interactive against their accepted snapshot; projection
    // migration removes changed/unavailable selections, and submission still waits
    // for reading/preparation and revalidates the source at acceptance.
    private bool CanSelectPreview => !_closed && !_dismissRequested && !_readsSuspended && !_adding && !_picking &&
        _context is not null && _sourceData is not null && _projection is not null && _contextCurrent(_context);

    public ImportDialog(Window owner, WallImageService images, StartMenuImportCoordinator catalog, WallPackageReader reader,
        Func<CancellationToken, Task<ImportPageContext>> readContext,
        Func<ImportPageSourceKind, string?, CancellationToken, Task<ImportPageSource>> readSource,
        Func<ImportPageContext, ImportPageSource, ImportSourceProjection, CancellationToken, Task<ImportPagePreparation>> prepare,
        Func<ImportPageRequest, Task<ImportPageResult>> save, Func<ImportPageExportRequest, Task<ImportPageResult>> saveExport,
        Func<ImportPageContext, bool> contextCurrent, WallVisualStyle style, ImportPageMode initialMode,
        Func<ImportSourceCandidate, int, int, CancellationToken, Task<PuzzleFrameResult>>? loadIcon = null,
        string? initialExportDirectory = null,
        Func<IReadOnlyList<string>, long, CancellationToken, Task<string?>>? restoreRecycled = null, bool showUnavailableControls = false)
    {
        _owner = owner; _images = images; _catalog = catalog; _reader = reader;
        _readContext = readContext; _readSource = readSource; _prepare = prepare; _save = save; _saveExport = saveExport;
        _contextCurrent = contextCurrent; _style = style; _loadIcon = loadIcon; _initialExportDirectory = initialExportDirectory;
        _restoreRecycled = restoreRecycled;
        _showUnavailableControls = showUnavailableControls;
        _mode.SelectedIndex = initialMode == ImportPageMode.Export ? 1 : 0;
        _position.SelectedIndex = 1;
        if (!string.IsNullOrWhiteSpace(initialExportDirectory)) _exportPath = Path.Combine(initialExportDirectory, DefaultExportFileName());
        _catalogChanged = () => owner.DispatcherQueue.TryEnqueue(() => SourceChanged(ImportPageSourceKind.StartMenu));
        _clockTimer = owner.DispatcherQueue.CreateTimer(); _clockTimer.Interval = TimeSpan.FromSeconds(1);
        _clockTimer.Tick += (_, _) =>
        {
            var instant = DateTimeOffset.Now;
            var today = CalendarMemberView.LocalDate(instant);
            foreach (var row in _rows)
            {
                row.Tile.RefreshComponents(instant, today);
            }
            TracePreviewPreparationProgress();
        };
        var pathRow = new Grid { ColumnSpacing = 6 };
        pathRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        pathRow.Children.Add(_path); Grid.SetColumn(_chooseFile, 1); pathRow.Children.Add(_chooseFile);
        var sizes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sizes.Children.Add(_small); sizes.Children.Add(_medium);
        _exportTileLinksRow.MinHeight = VisualStyles.ToggleRowMinHeight;
        _exportTileLinksRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _exportTileLinksRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _exportTileLinksRow.Children.Add(_exportTileLinks);
        Grid.SetColumn(_exportTileLinksHint, 1); _exportTileLinksRow.Children.Add(_exportTileLinksHint);
        FrameworkElement[] values = [_mode, _source, pathRow, _autoFilter, _recognizeGroups, sizes, _position, _selectAll,
            _exportSettings, _importSettings, _exportGalleries, _exportTileLinksRow, _filter];
        var options = new StackPanel { Spacing = 6 };
        var selection = new StackPanel { Spacing = 6 };
        var optionCards = new StackPanel { Spacing = 8 };
        optionCards.Children.Add(VisualStyles.Card(options));
        optionCards.Children.Add(VisualStyles.Card(selection));
        _optionsHost = new ContentControl { Content = optionCards, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        foreach (var row in _statisticRows)
        {
            for (var column = 0; column < 4; column++) row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _statistics.Children.Add(row);
        }
        for (var statisticIndex = 0; statisticIndex < StatisticLabels.Length; statisticIndex++)
        {
            var box = new Grid { ColumnSpacing = 4, Margin = new Thickness(2) };
            box.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            box.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            box.Children.Add(_numbers[statisticIndex]); Grid.SetColumn(_numberLabels[statisticIndex], 1); box.Children.Add(_numberLabels[statisticIndex]);
            var cell = VisualStyles.InputFrame(transparent: true); cell.Child = box;
            _statisticCells[statisticIndex] = cell;
            var rowIndex = statisticIndex < 4 ? 0 : statisticIndex < 11 ? 1 : 2;
            var indexInRow = statisticIndex < 4 ? statisticIndex : statisticIndex < 11 ? statisticIndex - 4 : statisticIndex - 11;
            Grid.SetRow(cell, 0); Grid.SetColumn(cell, indexInRow); _statisticRows[rowIndex].Children.Add(cell);
            Id(_numbers[statisticIndex], "stat-" + StatisticLabels[statisticIndex][13..].ToLowerInvariant());
        }
        var rightBody = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        rightBody.Children.Add(_optionsHost);
        rightBody.Children.Add(VisualStyles.Card(_statistics));
        _repeater.Layout = _previewLayout;
        _previewLayout.ElementRealized = EnsureElementPrepared;
        _repeater.ItemTemplate = (DataTemplate)XamlReader.Load("<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Grid /></DataTemplate>");
        _repeater.ItemsSource = _previewKeys;
        _repeater.ElementPrepared += (_, e) => PrepareElement(e.Element, e.Index);
        _repeater.ElementIndexChanged += (_, e) => PrepareElement(e.Element, e.NewIndex);
        _repeater.ElementClearing += (_, e) => ClearElement(e.Element);
        _repeater.Loaded += (_, _) =>
        {
            if (_previewRoot is not null || _repeater.XamlRoot is not { } root) return;
            _previewRoot = root; _previewScale = root.RasterizationScale; root.Changed += OnPreviewRootChanged;
        };
        _preview = new ScrollViewer { Content = _repeater, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Enabled };
        _preview.SizeChanged += (_, _) => RefreshPreview();
        var previewPane = new Grid();
        previewPane.Children.Add(_preview);
        previewPane.Children.Add(new FeedbackHost(_status, _feedback, _galleryFeedback));
        _galleryFeedback.Dismissed += () =>
        {
            if (_shownGalleryWarning is not { } row) return;
            row.GalleryWarningDismissed = true;
            RefreshGalleryWarning();
        };
        var page = VisualStyles.ResizablePreviewPage(previewPane, rightBody, 620, _primary, _cancel, minimumFormWidth: 260);
        _rightWidth = page.ColumnDefinitions[1].Width.Value;
        rightBody.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width <= 0 || Math.Abs(_rightWidth - e.NewSize.Width) < .5) return;
            _rightWidth = e.NewSize.Width;
            UpdateStatisticLayout();
        };
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];
            AddOption(value == _selectAll || value == _filter ? selection : options, index, value);
        }
        _dialog = new ContentDialog { XamlRoot = (owner.Content as FrameworkElement)?.XamlRoot, Content = page, DefaultButton = ContentDialogButton.None };
        OwnedDialogWindow.EnablePageChrome(_dialog, page);
        OwnedDialogWindow.EnableUserResize(_dialog);
        DialogActionFeedback.Attach(page, ShowFeedback, () => InteractionBlockedReason() ?? _error ?? ProductStrings.Get("Import.SourceUnavailable"));
        ConfigureActionFeedback();
        Id(_dialog, "dialog"); Id(_mode, "mode"); Id(_source, "source"); Id(_path, "path"); Id(_chooseFile, "choose-wall-file");
        Id(_autoFilter, "auto-trim"); Id(_recognizeGroups, "recognize-groups"); Id(_small, "small"); Id(_medium, "medium");
        Id(_exportTileLinks, "export-tile-links");
        Id(_exportSettings, "export-user-settings"); Id(_importSettings, "import-user-settings"); Id(_exportGalleries, "export-galleries");
        Id(_position, "position"); Id(_selectAll, "select-all"); Id(_filter, "filter"); Id(_repeater, "candidates"); Id(_status, "status");
        Id(_feedback, "feedback"); Id(_primary, "primary"); Id(_cancel, "cancel");
        _mode.SelectionChanged += (_, _) =>
        {
            if (_refreshingStrings || !_shown || _adding) return;
            _refreshingStrings = true;
            _source.SelectedIndex = Mode == ImportPageMode.Export ? Array.IndexOf(SourceKinds, ImportPageSourceKind.CurrentWall) : _lastImportSource;
            _refreshingStrings = false; ResetSource();
        };
        _source.SelectionChanged += (_, _) =>
        {
            if (_refreshingStrings || !_shown || _adding) return;
            if (Mode == ImportPageMode.Import && SourceKind != ImportPageSourceKind.CurrentWall) _lastImportSource = _source.SelectedIndex;
            ResetSource();
        };
        _autoFilter.Toggled += (_, _) =>
        {
            if (_refreshingStrings) return;
            Reproject();
        };
        _recognizeGroups.Toggled += (_, _) =>
        {
            if (_refreshingStrings) return;
            Reproject();
        };
        _importSettings.Toggled += (_, _) => PackageOptionToggled(_importSettings, "Import.ImportUserSettings", "Import.ImportUserSettingsWarning");
        _exportGalleries.Toggled += (_, _) => PackageOptionToggled(_exportGalleries, "Import.ExportGalleries", "Import.ExportGalleriesWarning");
        _position.SelectionChanged += (_, _) =>
        {
            if (_refreshingStrings) return;
            SelectionChanged();
        };
        _small.Click += (_, _) => SetSize(1); _medium.Click += (_, _) => SetSize(2);
        _filter.TextChanged += (_, _) =>
        {
            if (_refreshingStrings || _adding) return;
            RemoveFilteredSelections();
            _plan = null;
            RefreshPreview();
            SelectionChanged();
        };
        _selectAll.Click += (_, _) =>
        {
            if (!CanSelectPreview) return;
            var addable = FilteredAddableCandidates(); var clear = addable.All(IsSelected);
            foreach (var candidate in addable) Select(candidate, !clear);
            _error = null; _feedback.Clear(); SelectionChanged();
        };
        _chooseFile.Click += (_, _) =>
        {
            if (_picking || _adding) return;
            _picking = true; UpdateAvailability(); Track(PickPathAsync());
        };
        _primary.Click += (_, _) => StartOperation();
        _cancel.Click += (_, _) => RequestDismiss();
        _dialog.Closing += (_, e) =>
        {
            if (_adding || _picking) { e.Cancel = true; RequestDismiss(); }
            else StopRequests();
        };
        RefreshStrings();
    }

    public async Task ShowAsync()
    {
        _shown = true; _catalog.Changed += _catalogChanged; _clockTimer.Start();
        BeginRead(resetSelection: true);
        if (SourceKind == ImportPageSourceKind.StartMenu) Track(ObserveCatalogAsync());
        try { await OwnedDialogWindow.ShowAsync(_dialog); }
        finally
        {
            StopRequests(); await DrainOperationsAsync(includePreview: false); ClosePreviewSource();
            var remainingPreview = _previewOperations.Where(task => !task.IsCompleted).ToArray();
            _pendingOperations.Clear(); _previewOperations.Clear(); _previewLoad = Task.CompletedTask;
            if (remainingPreview.Length == 0)
            {
                _previewShellSlots.Dispose(); _packageMediaSlots.Dispose(); _lifetime.Dispose();
            }
            else
            {
                var shellSlots = _previewShellSlots;
                var packageSlots = _packageMediaSlots;
                var lifetime = _lifetime;
                _ = Task.WhenAll(remainingPreview).ContinueWith(static (completed, state) =>
                {
                    _ = completed.Exception;
                    var (s, p, l) = ((SemaphoreSlim, SemaphoreSlim, CancellationTokenSource))state!;
                    s.Dispose(); p.Dispose(); l.Dispose();
                }, (shellSlots, packageSlots, lifetime), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private void Track(Task task)
    {
        _pendingOperations.RemoveWhere(operation => operation.IsCompletedSuccessfully || operation.IsCanceled);
        _pendingOperations.Add(task);
    }

    private async Task ObserveCatalogAsync()
    {
        _catalogRequest?.Cancel();
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _catalogRequest = request;
        try { await _catalog.RequestRefreshAsync().WaitAsync(request.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed && !_dismissRequested) { _error = ex.Message; UpdateStatus(); } }
        finally { if (ReferenceEquals(_catalogRequest, request)) _catalogRequest = null; request.Dispose(); }
    }

    internal void SourceChanged(ImportPageSourceKind kind)
    {
        if (_closed || _dismissRequested || _readsSuspended || _adding || SourceKind != kind) return;
        _catalogRevision++;
        if (!_reading) BeginRead();
    }

    private void ResetSource()
    {
        ResetSettingsConfirmation();
        var wasRefreshingStrings = _refreshingStrings;
        _refreshingStrings = true;
        try { _filter.Text = ""; }
        finally { _refreshingStrings = wasRefreshingStrings; }
        _recognizedTargets.Clear();
        _previewTargetInferences.Clear(); _previewImageCompletions.Clear();
        _selected.Clear(); _error = null; _feedback.Clear(); _context = null; _sourceData = null; _projection = null; _plan = null;
        _statusState = default; _status.Clear();
        _projectedCandidates = null; _projectedContext = null; _previewProjection = null;
        _recognitionProjection = null; _recognitionContext = null; _recognitionFacts = null;
        _candidateByKey.Clear(); ClearFrameCache();
        ClearPreview(); BeginRead(resetSelection: true);
        if (SourceKind == ImportPageSourceKind.StartMenu) Track(ObserveCatalogAsync());
    }

    private void BeginRead(bool resetSelection = false)
    {
        if (_closed || _dismissRequested || _adding) return;
        _readsSuspended = false; _pageRequest?.Cancel(); _preparationRequest?.Cancel();
        var resetPreview = resetSelection;
        if (resetPreview)
        {
            CancelPreview();
            foreach (var row in _rows)
                if (row.Member.Images.Kind == MemberImageSourceKind.Automatic) row.ImageKey = null;
        }
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _pageRequest = request;
        var epoch = ++_sourceEpoch; var revision = _catalogRevision;
        if (resetSelection) _selected.Clear();
        _reading = true;
        ReconcilePreviewImages();
        if (resetSelection) _prepared = false;
        UpdateAvailability(); UpdateStatus();
        Track(ReadPageAsync(epoch, revision, resetPreview, request));
    }

    private async Task ReadPageAsync(int epoch, int revision, bool resetPreview, CancellationTokenSource request)
    {
        try
        {
            var kind = SourceKind;
            if (kind == ImportPageSourceKind.WallPackage && _packagePath is not null)
                await Task.Yield();
            if (resetPreview) { request.Token.ThrowIfCancellationRequested(); ClosePreviewSource(); }
            request.Token.ThrowIfCancellationRequested();
            if (kind == ImportPageSourceKind.WallPackage && _packagePath is null) return;
            var readTiming = Environment.GetEnvironmentVariable("TILEWALL_PERF") == "1" ? Stopwatch.StartNew() : null;
            var context = _context is { } cached && _contextCurrent(cached) ? cached : await DetachOnCancelAsync(_readContext(request.Token), request.Token);
            var contextMs = readTiming?.Elapsed.TotalMilliseconds ?? 0;
            readTiming?.Restart();
            var source = await DetachOnCancelAsync(_readSource(kind, _packagePath, request.Token), request.Token);
            if (readTiming is not null)
                _images.TraceImageWork(FormattableString.Invariant($"source-read:{kind}:contextMs={contextMs:F3}:sourceMs={readTiming.Elapsed.TotalMilliseconds:F3}"));
            if (!IsCurrent(epoch, request.Token)) return;
            var previousSource = _sourceData;
            var keepPreparation = _prepared && previousSource is not null &&
                ReferenceEquals(previousSource.Candidates, source.Candidates) &&
                _context is { } preparedContext && ReferenceEquals(preparedContext, context) &&
                preparedContext.Document.Generation == context.Document.Generation &&
                preparedContext.Budget == context.Budget &&
                previousSource.AvailabilityFacts.Count == source.AvailabilityFacts.Count &&
                previousSource.AvailabilityFacts.All(pair => source.AvailabilityFacts.GetValueOrDefault(pair.Key) == pair.Value);
            var nativeRefreshCompleted = kind is ImportPageSourceKind.Desktop or ImportPageSourceKind.InstalledApplications or ImportPageSourceKind.SystemFeatures &&
                previousSource?.Refreshing == true && !source.Refreshing;
            if (previousSource?.Package is { } oldPackage && oldPackage.PackageSha256 != source.Package?.PackageSha256)
            { CancelPreview(); ClosePreviewSource(); }
            if (_context is { } previousContext && (context.Document.Generation != previousContext.Document.Generation || context.Budget != previousContext.Budget) ||
                _sourceData?.Package is { } previousPackage && previousPackage.PackageSha256 != source.Package?.PackageSha256)
            { _selected.Clear(); ShowSourceChanged(); }
            if (_sourceData is { } previous)
                foreach (var key in _selected.Keys.ToArray())
                    if (previous.StartMenuSources.TryGetValue(key, out var old) &&
                        (!source.StartMenuSources.TryGetValue(key, out var current) || old.SourceSha256 != current.SourceSha256)) _selected.Remove(key);
            _context = context; _sourceData = source; _error = null;
            if (keepPreparation) _sourceData = source with { AvailabilityPrepared = previousSource!.AvailabilityPrepared };
            _previewRequest ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            Reproject(prepare: !keepPreparation);
            if (nativeRefreshCompleted)
            {
                var refreshedKeys = source.Candidates.Where(candidate => candidate.SourceKind == kind &&
                    candidate.Member.Images.Kind == MemberImageSourceKind.Automatic).Select(candidate => candidate.SourceKey)
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var item in _previewImageWork.Values.Where(work => refreshedKeys.Contains(work.Descriptor.SourceCandidate.SourceKey)).ToArray())
                    CancelPreviewImageWork(item, clearCompletion: true);
                foreach (var key in _previewImageCompletions.Where(pair => refreshedKeys.Contains(pair.Value.SourceKey))
                             .Select(pair => pair.Key).ToArray()) _previewImageCompletions.Remove(key);
                foreach (var key in refreshedKeys)
                    if (_previewTargetInferences.TryGetValue(key, out var inference) && inference.Result is null)
                        _previewTargetInferences.Remove(key);
                foreach (var row in _rows.Where(row => refreshedKeys.Contains(row.Candidate.Source.SourceKey))) row.ImageKey = null;
                ReconcilePreviewImages();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (IsCurrent(epoch, request.Token)) { _error = ex.Message; _plan = null; } }
        finally
        {
            if (_sourceEpoch == epoch)
            {
                _reading = false; if (ReferenceEquals(_pageRequest, request)) _pageRequest = null;
                UpdateAvailability(); UpdateStatus(); ReconcilePreviewImages();
                if (!_closed && !_dismissRequested && !_readsSuspended && revision != _catalogRevision) BeginRead();
            }
            request.Dispose();
        }
    }

    private bool IsCurrent(int epoch, CancellationToken token) => !_closed && !_dismissRequested && !_readsSuspended &&
        !token.IsCancellationRequested && epoch == _sourceEpoch;

    private async Task PickPathAsync()
    {
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _pickerRequest = request;
        var epoch = _sourceEpoch; var mode = Mode;
        try
        {
            if (_closed || _dismissRequested || _readsSuspended) return;
            var owner = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(_owner));
            Windows.Foundation.IAsyncOperation<Microsoft.Windows.Storage.Pickers.PickFileResult> operation;
            if (mode == ImportPageMode.Export)
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(owner)
                {
                    SuggestedFileName = _exportPathPicked && _exportPath is not null ? Path.GetFileName(_exportPath) : DefaultExportFileName(),
                    DefaultFileExtension = ".zip", ShowOverwritePrompt = false,
                };
                picker.FileTypeChoices.Add(ProductStrings.Get("Import.WallFileType"), new List<string> { ".zip" });
                var directory = _exportPath is null ? _initialExportDirectory : Path.GetDirectoryName(_exportPath);
                if (!string.IsNullOrWhiteSpace(directory)) { picker.SuggestedFolder = directory; picker.SuggestedStartFolder = directory; }
                operation = picker.PickSaveFileAsync();
            }
            else
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(owner);
                picker.FileTypeFilter.Add(".zip"); picker.FileTypeFilter.Add(".twpack");
                TargetItemPicker.SetSuggestedFolder(picker, _packagePath ?? _initialExportDirectory);
                operation = picker.PickSingleFileAsync();
            }
            _pickerOperation = operation;
            var file = await operation.AsTask(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!IsCurrent(epoch, request.Token) || mode != Mode || file is null) return;
            if (mode == ImportPageMode.Export) { _exportPath = file.Path; _exportPathPicked = true; }
            else
            {
                _packagePath = file.Path; ResetSource();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (IsCurrent(epoch, request.Token)) _error = ex.Message; }
        finally
        {
            _pickerOperation = null; if (ReferenceEquals(_pickerRequest, request)) _pickerRequest = null;
            request.Dispose(); _picking = false; UpdateAvailability(); UpdateStatus();
            if (_dismissRequested) FinishDismiss();
        }
    }

    private void CancelPicker()
    {
        _pickerRequest?.Cancel();
        if (_pickerOperation is { Status: Windows.Foundation.AsyncStatus.Started } operation) operation.Cancel();
    }

    private void SetSize(int size)
    {
        if (_adding) return;
        if (_tileSize == size)
        {
            _small.IsChecked = size == 1; _medium.IsChecked = size == 2;
            return;
        }
        _tileSize = size; _small.IsChecked = size == 1; _medium.IsChecked = size == 2;
        _error = null; _plan = null; RefreshPreview(); SelectionChanged();
    }

    private void Reproject(bool prepare = true)
    {
        if (_adding || _context is null || _sourceData is null) return;
        var filter = !Attributed && _autoFilter.IsOn; var recognize = !Attributed && _recognizeGroups.IsOn;
        if (_projection is null || _projection.Generation != _context.Document.Generation || _projection.AutoFilter != filter ||
            _projection.RecognizeGroups != recognize || !ReferenceEquals(_projectedCandidates, _sourceData.Candidates) ||
            !ReferenceEquals(_projectedContext, _context))
        {
            _projection = _context.Project(_sourceData.Candidates, recognize, filter);
            _projectedCandidates = _sourceData.Candidates; _projectedContext = _context;
            var migration = ImportSourcePlanner.MigrateSelection(_selected, _projection);
            _selected.Clear(); foreach (var pair in migration.Selected) _selected.Add(pair.Key, pair.Value);
            RemoveFilteredSelections();
            if (migration.RemovedCount > 0)
                _feedback.Show(string.Format(ProductStrings.Get("Import.SelectionRemoved"), migration.RemovedCount),
                    transient: true, renew: true, kind: FeedbackKind.Discovery);
        }
        RefreshPreview(); SelectionChanged();
        if (Mode == ImportPageMode.Export) { _prepared = _contextCurrent(_context); UpdateAvailability(); }
        else if (prepare) BeginPreparation();
    }

    private void BeginPreparation()
    {
        if (_closed || _dismissRequested || _readsSuspended || _adding || _context is null || _sourceData is null || _projection is null) return;
        _preparationRequest?.Cancel();
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _preparationRequest = request;
        var epoch = ++_preparationEpoch; var sourceEpoch = _sourceEpoch;
        _preparing = true; _prepared = false; UpdateAvailability(); UpdateStatus();
        ReconcilePreviewImages();
        Track(PrepareAsync(_context, _sourceData, _projection, sourceEpoch, epoch, request));
    }

    private async Task PrepareAsync(ImportPageContext context, ImportPageSource source, ImportSourceProjection projection,
        int sourceEpoch, int epoch, CancellationTokenSource request)
    {
        try
        {
            await Task.Yield(); request.Token.ThrowIfCancellationRequested();
            var result = await DetachOnCancelAsync(_prepare(context, source, projection, request.Token), request.Token);
            if (!IsCurrent(sourceEpoch, request.Token) || epoch != _preparationEpoch || !ReferenceEquals(source, _sourceData)) return;
            if (!_contextCurrent(result.Context)) { ShowSourceChanged(); return; }
            _context = result.Context; _sourceData = result.Source; Reproject(prepare: false);
            _prepared = result.Source.AvailabilityPrepared && result.Context.Covers(_projection!);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (IsCurrent(sourceEpoch, request.Token) && epoch == _preparationEpoch) _error = ex.Message; }
        finally
        {
            if (epoch == _preparationEpoch)
            {
                _preparing = false; if (ReferenceEquals(_preparationRequest, request)) _preparationRequest = null;
                UpdateAvailability(); UpdateStatus(); ReconcilePreviewImages();
            }
            request.Dispose();
        }
    }

    private string FilterQuery => _filter.Text.Trim();
    private bool MatchesFilter(ImportProjectedCandidate candidate)
    {
        var query = FilterQuery;
        return candidate.Visible && (query.Length == 0 || candidate.Source.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase));
    }
    private ImportProjectedCandidate[] FilteredAddableCandidates() => _projection?.Candidates
        .Where(candidate => CanSelectCandidate(candidate) && MatchesFilter(candidate)).ToArray() ?? [];
    private bool CanSelectCandidate(ImportProjectedCandidate candidate) => candidate.CanAdd &&
        (candidate.Source.Member is not SearchMember || IsSelected(candidate) ||
            _projection?.Candidates.Any(other => other.Source.Member is SearchMember && IsSelected(other)) != true);
    private string[] FilteredSelectedSourceKeys()
    {
        var keys = FilteredAddableCandidates().SelectMany(candidate => candidate.SourceKeys).ToHashSet(StringComparer.Ordinal);
        return _selected.Keys.Where(keys.Contains).ToArray();
    }
    private void RemoveFilteredSelections()
    {
        var keys = FilteredAddableCandidates().SelectMany(candidate => candidate.SourceKeys).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _selected.Keys.Where(key => !keys.Contains(key)).ToArray()) _selected.Remove(key);
    }
    private bool IsSelected(ImportProjectedCandidate candidate) => candidate.CanAdd && MatchesFilter(candidate) && candidate.SourceKeys
        .Any(key => _selected.GetValueOrDefault(key) == candidate.Source.SelectionIdentity);
    private void Select(ImportProjectedCandidate candidate, bool selected)
    {
        if (selected && IsSelected(candidate)) return;
        if (selected && CanSelectCandidate(candidate) && MatchesFilter(candidate)) _selected[candidate.SelectionKey] = candidate.Source.SelectionIdentity;
        else foreach (var key in candidate.SourceKeys) _selected.Remove(key);
    }
    private void SelectionChanged() { _plan = null; UpdateSelectionFeedback(); UpdateAvailability(); UpdateStatus(); }

    private void RefreshRecognitionSelection()
    {
        // A same-source progress read does not invalidate a completed inference.
        // Its new facts are compared when that read/preparation has settled.
        if (_closed || _dismissRequested || _readsSuspended || _reading || _adding || _preparing) return;
        var ready = !Attributed && !_reading && !_adding && _prepared && !_preparing &&
            _sourceData?.Refreshing == false && _context is { } currentContext && _projection is { } currentProjection && currentContext.Covers(currentProjection);
        if (ReferenceEquals(_recognitionProjection, _projection) && ReferenceEquals(_recognitionContext, _context) &&
            ReferenceEquals(_recognitionFacts, _sourceData?.AvailabilityFacts) && _recognitionReady == ready) return;
        var becameReady = !_recognitionReady && ready;
        _recognitionProjection = _projection; _recognitionContext = _context; _recognitionFacts = _sourceData?.AvailabilityFacts;
        _recognitionReady = ready;
        var changed = false;
        if (_sourceData is { Refreshing: false } source)
        {
            foreach (var key in _recognizedTargets.Keys.ToArray())
            {
                var candidate = source.Candidates.FirstOrDefault(candidate => candidate.SourceKey == key);
                if (candidate is null || !_recognizedTargets[key].Matches(source, candidate))
                { _recognizedTargets.Remove(key); changed = true; }
            }
            foreach (var key in _previewTargetInferences.Keys.ToArray())
            {
                var candidate = source.Candidates.FirstOrDefault(candidate => candidate.SourceKey == key);
                var fact = candidate is null ? null : ImportTargetRecognition.FactFor(source, candidate);
                if (candidate is null || _previewTargetInferences[key].SourceFact != fact)
                { _previewTargetInferences.Remove(key); changed = true; }
            }
        }
        if (becameReady && _sourceData is { } readySource)
        {
            foreach (var item in _previewItems)
            {
                if (item.Candidate is not { } projected ||
                    BuildPreviewImageWork(projected, item, readySource) is not { InferTarget: true } descriptor ||
                    _previewTargetInferences.TryGetValue(descriptor.SourceCandidate.SourceKey, out var inference) &&
                    inference.SourceFact == descriptor.SourceFact) continue;
                foreach (var work in _previewImageWork.Values.Where(work => work.Descriptor.WorkKey == descriptor.WorkKey).ToArray())
                    CancelPreviewImageWork(work, clearCompletion: true);
                _previewImageCompletions.Remove(descriptor.WorkKey);
            }
        }
        // Preview inference applies to every image-bearing row in the current
        // projection, independent of viewport realization, selection and capacity.
        // Rebind visible rows when facts change; offscreen work is reconciled below.
        if (changed || becameReady) RefreshRecognizedRows();
        ReconcilePreviewImages();
    }

    private void RefreshRecognizedRows(string? sourceKey = null)
    {
        foreach (var row in _rows.ToArray().Where(row => sourceKey is null || row.Candidate.Source.SourceKey == sourceKey))
        { row.ImageKey = null; }
        foreach (var element in _preparedElements.Keys.ToArray())
            if (sourceKey is null || _preparedElements[element].Item.Candidate?.Source.SourceKey == sourceKey)
                PrepareElement(element, _repeater.GetElementIndex(element));
        foreach (var row in _rows.ToArray().Where(row => sourceKey is null || row.Candidate.Source.SourceKey == sourceKey))
            StartRowImage(row);
    }

    private void RefreshPreview(bool force = false)
    {
        if (_closed || _projection is null || _adding) return;
        var height = _preview.ViewportHeight; var query = FilterQuery;
        var showRecentlyUsedGroup = query.Length == 0 && (_sourceData?.Package?.Content.HasRecentlyUsedGroup == true ||
            Mode == ImportPageMode.Export && _context?.Document.Lanes.Any(lane => lane.Groups.Any(group => group.IsRecentlyUsed)) == true);
        var showRecentlyAddedGroup = query.Length == 0 && (_sourceData?.Package?.Content.HasRecentlyAddedGroup == true ||
            Mode == ImportPageMode.Export && _context?.Document.Lanes.Any(lane => lane.Groups.Any(group => group.Kind == StartGroupKind.RecentlyAdded)) == true);
        if (!force && ReferenceEquals(_previewProjection, _projection) && _previewTileSize == _tileSize &&
            _previewHeight == height && _previewFilter == query && _previewRecentlyUsedGroup == showRecentlyUsedGroup &&
            _previewRecentlyAddedGroup == showRecentlyAddedGroup)
        {
            RefreshRealizedMetadata(); return;
        }
        _previewProjection = _projection; _previewTileSize = _tileSize; _previewHeight = height; _previewFilter = query;
        _previewRecentlyUsedGroup = showRecentlyUsedGroup;
        _previewRecentlyAddedGroup = showRecentlyAddedGroup;
        var previewProjection = CreateFilteredPreviewProjection(_projection);
        var preview = ImportSourcePlanner.BuildSourcePreview(previewProjection, new GridSize(_tileSize, _tileSize), _metrics,
            singleColumn: true);
        if (preview.ErrorCode is { } error) _error = ErrorText(error);
        var lanes = preview.Lanes;
        if (Mode == ImportPageMode.Export && _context?.Document is { } currentWall && (showRecentlyUsedGroup || showRecentlyAddedGroup))
            lanes = WallSurface.InsertAutomaticPreviewGroups(lanes, currentWall, showRecentlyUsedGroup, showRecentlyAddedGroup, singleColumn: true);
        else
        {
            if (showRecentlyUsedGroup) lanes = WallSurface.AppendAutomaticPreviewGroup(lanes, StartGroupKind.RecentlyUsed);
            if (showRecentlyAddedGroup) lanes = WallSurface.AppendAutomaticPreviewGroup(lanes, StartGroupKind.RecentlyAdded);
        }
        var geometry = showRecentlyUsedGroup || showRecentlyAddedGroup ? WallLayoutEngine.MeasureSource(lanes, _metrics) : preview.Geometry;
        var groups = lanes.SelectMany(lane => lane.Groups).ToDictionary(group => group.Id, StringComparer.Ordinal);
        var members = groups.Values.SelectMany(group => group.Members).ToDictionary(member => member.Id, StringComparer.Ordinal);
        var items = new List<PreviewItem>(); _candidateByKey.Clear();
        foreach (var candidate in previewProjection.Candidates) _candidateByKey[candidate.SelectionKey] = candidate;
        foreach (var group in geometry.Groups)
        {
            var model = groups[group.GroupId];
            items.Add(new("group:" + group.GroupId, WallGroupVisualFactory.TitleControlBounds(group.TitleBounds, _metrics.TitleInteractionHeight), model, null, null));
            foreach (var placed in group.Members)
                if (preview.CandidatesByMemberId.TryGetValue(placed.MemberId, out var candidate))
                    items.Add(new("member:" + placed.MemberId, placed.Bounds, null, members[placed.MemberId], candidate));
        }
        if (force) ClearPreview();
        _previewFilter = query;
        _previewItems = items;
        // Catalog progress and availability preparation can change a single row.
        // Keep the source and surviving containers stable through those updates.
        _updatingPreviewItems = true;
        try
        {
            var keys = items.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
            for (var index = _previewKeys.Count - 1; index >= 0; index--)
                if (!keys.Contains(_previewKeys[index])) _previewKeys.RemoveAt(index);
            var existingKeys = _previewKeys.ToHashSet(StringComparer.Ordinal);
            for (var index = 0; index < items.Count; index++)
            {
                var key = items[index].Key;
                if (index < _previewKeys.Count && _previewKeys[index] == key) continue;
                var previous = existingKeys.Contains(key) ? _previewKeys.IndexOf(key) : -1;
                if (previous >= 0) _previewKeys.RemoveAt(previous);
                _previewKeys.Insert(index, key);
            }
        }
        finally { _updatingPreviewItems = false; }
        _previewLayout.SetScene(items.Select(item => item.Bounds).ToArray(), geometry.WallWidth, geometry.WallHeight,
            preserveElements: true);
        _previewMemberItems.Clear();
        foreach (var item in items)
            if (item.Member is not null && item.Candidate is { } candidate)
                _previewMemberItems[candidate.SelectionKey] = item;
        foreach (var element in _preparedElements.Keys.ToArray()) PrepareElement(element, _repeater.GetElementIndex(element));
        RefreshRealizedMetadata();
        ReconcilePreviewImages();
    }

    private ImportSourceProjection CreateFilteredPreviewProjection(ImportSourceProjection projection)
    {
        var compactRecordedPositions = FilterQuery.Length != 0;
        var groups = projection.Groups.Select(group => group with
        {
            Candidates = group.Candidates.Where(MatchesFilter).Select(candidate =>
            {
                if (!compactRecordedPositions || !candidate.Source.HasRecordedPosition) return candidate;
                // Search results form a temporary, compact preview. Preserve recorded size and
                // every source fact; only the preview copy ignores recorded position.
                return candidate with { Source = candidate.Source with { HasRecordedPosition = false } };
            }).ToArray(),
        }).Where(group => group.Candidates.Count != 0).ToArray();
        return projection with { Groups = groups, Candidates = groups.SelectMany(group => group.Candidates).ToArray() };
    }

    private void RefreshRealizedMetadata()
    {
        foreach (var row in _rows)
        {
            row.Candidate = _candidateByKey.GetValueOrDefault(row.Candidate.SelectionKey) ?? row.Candidate;
            UpdateRowTooltip(row);
            var stamp = IconStamp(row.Candidate);
            if (row.IconStamp != stamp)
            {
                row.IconStamp = stamp; row.ImageKey = null;
                StartRowImage(row);
            }
        }
    }

    private void OnPreviewRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_closed || _dismissRequested) return;
        if (_previewScale != sender.RasterizationScale)
        { _previewScale = sender.RasterizationScale; RefreshPreview(force: true); }
        UpdateStatisticLayout();
    }

    private static bool SamePresentation(PreviewItem left, PreviewItem right)
    {
        if (left.Key != right.Key || left.Bounds.Width != right.Bounds.Width || left.Bounds.Height != right.Bounds.Height ||
            left.Group?.Title != right.Group?.Title) return false;
        if (left.Member is not { } member) return right.Member is null;
        if (right.Member is not { } other || member.GetType() != other.GetType() || member.TargetInput != other.TargetInput || member.Visual != other.Visual ||
            member.Images != other.Images || member.ImageDisplay != other.ImageDisplay ||
            member.Carousel?.CurrentImageId != other.Carousel?.CurrentImageId) return false;
        return (member, other) switch
        {
            (PuzzleMember puzzle, PuzzleMember next) => puzzle.Partitions.SequenceEqual(next.Partitions),
            (ClockMember clock, ClockMember next) => clock.DisplayParts == next.DisplayParts,
            (WeatherMember weather, WeatherMember next) => weather.Provider == next.Provider,
            _ => true,
        };
    }

    private void EnsureElementPrepared(UIElement element, int index)
    {
        if (!_preparedElements.TryGetValue(element, out var binding) || binding.Epoch != _renderEpoch || binding.Index != index)
            PrepareElement(element, index);
    }

    private void PrepareElement(UIElement element, int index)
    {
        if (_updatingPreviewItems || element is not Grid host) return;
        if (index < 0 || index >= _previewItems.Count) return;
        var item = _previewItems[index];
        if (item.Candidate is { } sourceCandidate && item.Member is { } sourceMember && _sourceData is { } source &&
            BuildPreviewImageWork(sourceCandidate, item, source) is { } descriptor)
            item = item with { Member = PreviewMemberFor(descriptor, sourceMember) };
        if (item.Group is not null && _preparedElements.TryGetValue(host, out var groupBinding) &&
            groupBinding.Epoch == _renderEpoch && SamePresentation(groupBinding.Item, item))
        {
            _preparedElements[host] = (_renderEpoch, index, item);
            return;
        }
        if (item.Member is { } member && item.Candidate is { } oldCandidate)
        {
            var candidate = _candidateByKey.GetValueOrDefault(oldCandidate.SelectionKey) ?? oldCandidate;
            if (host.Tag is CandidateRow existing && _preparedElements.TryGetValue(host, out var previousBinding))
            {
                var samePresentation = SamePresentation(previousBinding.Item, item);
                existing.Candidate = candidate;
                existing.Member = member;
                existing.Bounds = item.Bounds;
                var stamp = IconStamp(candidate);
                if (existing.IconStamp != stamp || !samePresentation)
                {
                    existing.IconStamp = stamp;
                    existing.ImageKey = null;
                    existing.RequestKey = null;
                    existing.ShellPreviewKey = null;
                    existing.ShowingShellPreview = false;
                    existing.Tile.SetFrame(null);
                }
                _preparedElements[host] = (_renderEpoch, index, item);
                _previewMemberItems[candidate.SelectionKey] = item with { Candidate = candidate, Member = member };
                Id(existing.Toggle, "candidate-" + candidate.SelectionKey);
                UpdateRowTooltip(existing);
                _synchronizingSelection = true;
                try { existing.Toggle.IsChecked = IsSelected(existing.Candidate); }
                finally { _synchronizingSelection = false; }
                existing.Tile.SetSelected(existing.Toggle.IsChecked == true);
                if (!samePresentation) StartRowImage(existing);
                return;
            }
            ClearElement(host);
            host.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var scale = _previewScale > 0 ? _previewScale : PreviewScale;
            var tile = new MemberTile(host, _preview, _metrics, _style, scale, hideWeatherLocation: true);
            var toggle = tile.Toggle!;
            CandidateRow? row = null;
            RoutedEventHandler changed = (_, _) =>
            {
                if (_synchronizingSelection) return;
                if (!CanSelectPreview || row is null || !CanSelectCandidate(row.Candidate) || !MatchesFilter(row.Candidate))
                { UpdateSelectionFeedback(); return; }
                Select(row.Candidate, toggle.IsChecked == true); _error = null; _feedback.Clear(); SelectionChanged();
            };
            row = new CandidateRow(candidate, member, tile, changed)
            { Bounds = item.Bounds, IconStamp = IconStamp(candidate) };
            DialogActionFeedback.Suppress(toggle);
            toggle.Checked += changed; toggle.Unchecked += changed;
            Id(toggle, "candidate-" + candidate.SelectionKey);
            _rows.Add(row); host.Tag = row; host.Children.Add(toggle);
            _preparedElements[host] = (_renderEpoch, index, item);
            _previewMemberItems[candidate.SelectionKey] = item with { Candidate = candidate, Member = member };
            UpdateRowTooltip(row);
            UpdateSelectionFeedback();
            UpdateAvailability();
            StartRowImage(row);
            return;
        }
        ClearElement(host);
        _preparedElements[host] = (_renderEpoch, index, item);
        if (item.Group is { } group)
        {
            if (group.IsAutomatic)
            {
                var label = WallGroupVisualFactory.Label(WallSurface.GroupTitle(group), item.Bounds.Width);
                label.Padding = new Thickness(5, 0, 0, 0);
                AutomationProperties.SetAutomationId(label, group.IsRecentlyUsed ? "import-preview-recently-used-group" : "import-preview-recently-added-group");
                host.Children.Add(label);
                return;
            }
            var feedback = WallGroupVisualFactory.TitleFeedback(_style, host.ActualTheme == ElementTheme.Dark);
            feedback.Visibility = Visibility.Collapsed; host.Children.Add(feedback);
            var content = WallGroupVisualFactory.TitleContent(group.Title, item.Bounds.Width); content.Margin = new Thickness(5, 0, 0, 0);
            host.Children.Add(content);
            host.PointerEntered += OnEnter; host.PointerExited += OnExit;
            host.Tag = (Action)(() => { host.PointerEntered -= OnEnter; host.PointerExited -= OnExit; });
            void OnEnter(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => feedback.Visibility = Visibility.Visible;
            void OnExit(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => feedback.Visibility = Visibility.Collapsed;
            return;
        }
    }

    private void ClearElement(UIElement element)
    {
        _preparedElements.Remove(element);
        if (element is not Grid host) return;
        if (host.Tag is CandidateRow row) ReleaseRow(row); else if (host.Tag is Action reset) reset();
        host.Background = null; host.Tag = null; host.Children.Clear();
    }
    private void ClearPreview()
    {
        // Clear complete host subtrees, including group handlers, before a pool
        // can return them for another source without raising ElementPrepared.
        foreach (var element in _preparedElements.Keys.ToArray()) ClearElement(element);
        _previewLayout.SetScene([], 1, 1);
        _previewKeys.Clear(); _previewItems = []; ++_renderEpoch;
        _previewMemberItems.Clear();
        _previewFilter = "";
        CancelPreviewImageWork(clearCompletions: true);
        _previewPreparationStarted = false; _previewPreparationTerminalTraced = false; _previewOffscreenBindTraced = false;
        _previewPreparationStopwatch.Stop(); _previewPreparationStopwatch.Reset();
        _previewImageCandidateCount = _previewImageExpectedCount = _previewImageCancelledCount = 0;
        _previewImageCurrentTerminalCount = 0;
        _previewProgressLastTraceAt = default;
        _previewProgressPendingCandidateKey = _previewProgressPendingStage = null;
    }
    private void UpdateRowTooltip(CandidateRow row)
    {
        var candidate = row.Candidate;
        var displayName = candidate.Source.DisplayName == candidate.Source.Member.Id
            ? ProductStrings.Get(candidate.Source.Member switch
            {
                ClockMember => "Wall.Clock", CalendarMember => "Wall.Calendar", SearchMember => "Search.Component",
                WeatherMember weather => $"Weather.Add.{weather.Provider}",
                PuzzleMember => "Wall.Puzzle", _ => "Wall.Tile",
            }) : candidate.Source.DisplayName;
        var command = LaunchCommandText.ForFile(candidate.Source.Identity);
        var enabled = CanSelectPreview && CanSelectCandidate(candidate) && MatchesFilter(candidate);
        row.Tile.Apply(row.Member, displayName, command,
            candidate.Source.TargetKind == ImportTargetKind.Folder,
            row.Bounds.Width, row.Bounds.Height, enabled, enabled ? null : PreviewBlockedReason(row));

        if (row.RequestKey is { } requestKey && _previewImageDesiredWorkKeys.Contains(requestKey) &&
            _previewImageCompletions.TryGetValue(requestKey, out var completion) && completion.SourceKey == candidate.Source.SourceKey)
        {
            var missing = completion.MissingGalleryPath;
            var missingGallery = missing is not null &&
                row.Member.Images.Kind == MemberImageSourceKind.Folder &&
                StringComparer.OrdinalIgnoreCase.Equals(missing, row.Member.Images.Path);
            var warning = missingGallery
                ? string.Format(ProductStrings.Get(CanSelectCandidate(candidate) && MatchesFilter(candidate)
                    ? "Import.MissingGalleryCanImport" : "Gallery.SourceMissing"), missing)
                : completion.SourceDiagnostic;
            SetGalleryWarning(row, warning);
        }
        else SetGalleryWarning(row, null);
    }

    private void SetGalleryWarning(CandidateRow row, string? message)
    {
        if (row.GalleryWarning == message) return;
        row.GalleryWarning = message;
        row.GalleryWarningDismissed = false;
        RefreshGalleryWarning();
    }

    private void RefreshGalleryWarning()
    {
        var next = _closed ? null : _rows.FirstOrDefault(row => row.GalleryWarning is not null && !row.GalleryWarningDismissed);
        _shownGalleryWarning = next;
        if (next is null) { _galleryFeedback.Clear(); return; }
        var title = AutomationProperties.GetName(next.Toggle);
        var message = string.IsNullOrWhiteSpace(title) ? next.GalleryWarning! : title + "\n" + next.GalleryWarning;
        if (_galleryFeedback.Text != message) _galleryFeedback.Show(message);
    }

    private void UpdateSelectionFeedback()
    {
        _synchronizingSelection = true;
        try
        {
            foreach (var row in _rows)
            {
                row.Toggle.IsChecked = IsSelected(row.Candidate);
                row.Tile.SetSelected(row.Toggle.IsChecked == true);
            }
        }
        finally { _synchronizingSelection = false; }
    }
    private string IconStamp(ImportProjectedCandidate candidate) =>
        _sourceData?.StartMenuSources.TryGetValue(candidate.SelectionKey, out var source) == true
            ? source.SourceSha256 + "|" + source.IconKey
            : (_sourceData?.Package?.PackageSha256 ?? _sourceData?.AvailabilityFacts.GetValueOrDefault(candidate.SelectionKey) ?? "") + candidate.Source.SelectionIdentity;
    private void ReleaseRow(CandidateRow row)
    {
        if (!_rows.Remove(row)) return;
        if (ReferenceEquals(_shownGalleryWarning, row)) RefreshGalleryWarning();
        row.Toggle.Checked -= row.Changed; row.Toggle.Unchecked -= row.Changed;
        row.Tile.Release();
    }
    private void CancelPreview()
    {
        _previewRequest?.Cancel();
        CancelPreviewImageWork(clearCompletions: false);
    }
    private void ClosePreviewSource()
    {
        _packageSource?.Retire(); _packageSource = null;
        _previewRequest?.Dispose(); _previewRequest = null;
    }


    private static long FrameBytes(PuzzleFrame frame) => 4L *
        ((long)frame.SharpDecodedPixels.Width * (long)frame.SharpDecodedPixels.Height +
         (long)frame.BlurDecodedPixels.Width * (long)frame.BlurDecodedPixels.Height);

    private bool TryGetFrame(string key, out PuzzleFrame frame)
    {
        if (!_frames.TryGetValue(key, out frame!)) return false;
        var node = _frameNodes[key];
        _frameOrder.Remove(node); _frameOrder.AddLast(node);
        return true;
    }

    private void RememberFrame(string key, PuzzleFrame frame)
    {
        var bytes = FrameBytes(frame);
        if (bytes <= 0 || bytes > PreviewFrameLimitBytes) return;
        ForgetFrame(key);
        _frames[key] = frame;
        _frameNodes[key] = _frameOrder.AddLast(key);
        _frameBytes += bytes;
        while (_frameBytes > PreviewFrameLimitBytes && _frameOrder.First is { } oldest)
            ForgetFrame(oldest.Value);
    }

    private void ForgetFrame(string key)
    {
        if (_frames.Remove(key, out var frame)) _frameBytes -= FrameBytes(frame);
        if (_frameNodes.Remove(key, out var node)) _frameOrder.Remove(node);
    }

    private void ClearFrameCache()
    {
        _frames.Clear(); _frameNodes.Clear(); _frameOrder.Clear(); _frameBytes = 0;
    }

    private void StartRowImage(CandidateRow row)
    {
        if (_closed || _dismissRequested || _readsSuspended || _adding || _reading || _sourceData is null ||
            row.Member is ClockMember or CalendarMember or WeatherMember) return;
        if (!_previewMemberItems.TryGetValue(row.Candidate.SelectionKey, out var item) || item.Candidate is not { } projected ||
            BuildPreviewImageWork(projected, item, _sourceData) is not { } descriptor) return;
        if (row.RequestKey != descriptor.WorkKey && row.ShowingShellPreview)
        {
            row.ShowingShellPreview = false;
            row.Tile.SetFrame(null);
        }
        row.RequestKey = descriptor.WorkKey;
        UpdateRowTooltip(row);
        StartPreviewShellFrame(row, descriptor);
        if (descriptor.InferTarget && IsPreviewTargetInferenceDeferred(descriptor)) return;
        var member = PreviewMemberFor(descriptor, item.Member!);
        var frameKey = PreviewFrameKey(projected, descriptor.SourceCandidate, descriptor.Source, member,
            descriptor.Width, descriptor.Height, descriptor.DpiScale);
        if (_previewImageCompletions.TryGetValue(descriptor.WorkKey, out var completion) && completion.FrameKey == frameKey)
        {
            if (completion.Outcome == PreviewImageOutcome.Frame && TryGetFrame(frameKey, out var cached))
            {
                row.ImageKey = frameKey; row.Tile.SetFrame(cached);
                row.ShowingShellPreview = false;
                TraceFirstOffscreenBind(completion);
            }
            else if (completion.Outcome != PreviewImageOutcome.Frame) row.ImageKey = null;
            else if (row.ImageKey != frameKey)
            {
                row.ImageKey = null;
                QueuePreviewImageWork(descriptor);
            }
            return;
        }
        if (_previewImageWork.ContainsKey(descriptor.WorkKey)) return;
        QueuePreviewImageWork(descriptor);
    }

    private void ReconcilePreviewImages()
    {
        if (_closed || _dismissRequested || _readsSuspended || _adding || _sourceData is null)
        {
            CancelPreviewImageWork(clearCompletions: false);
            return;
        }
        _previewRequest ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (_previewRequest.IsCancellationRequested) return;

        var descriptors = new Dictionary<string, PreviewImageDescriptor>(StringComparer.Ordinal);
        foreach (var item in _previewItems)
            if (item.Candidate is { } projected && BuildPreviewImageWork(projected, item, _sourceData) is { } descriptor)
                descriptors[descriptor.WorkKey] = descriptor;
        _previewImageCandidateCount = _previewItems.Count(item => item.Candidate is not null);
        _previewImageExpectedCount = descriptors.Count;
        if (!_previewPreparationStarted)
        {
            _previewPreparationStarted = true;
            _previewPreparationStopwatch.Restart();
            _previewProgressLastTraceAt = DateTimeOffset.UtcNow;
            _images.TraceImageWork($"preview-full-start:{SourceKind}:elapsedMs=0.0:candidates={_previewImageCandidateCount}:images={_previewImageExpectedCount}");
        }
        var previousDesired = _previewImageDesiredWorkKeys.ToHashSet(StringComparer.Ordinal);
        _previewImageDesiredWorkKeys.Clear();
        _previewImageDesiredWorkKeys.UnionWith(descriptors.Keys);
        _previewImageCurrentTerminalCount = _previewImageDesiredWorkKeys.Count(_previewImageCompletions.ContainsKey);
        if (descriptors.Keys.Any(key => !previousDesired.Contains(key))) _previewPreparationTerminalTraced = false;

        foreach (var work in _previewImageWork.Values.Where(work => !descriptors.ContainsKey(work.Descriptor.WorkKey)).ToArray())
            CancelPreviewImageWork(work, clearCompletion: false);
        foreach (var work in _previewImageWork.Values.Where(work =>
                     descriptors.TryGetValue(work.Descriptor.WorkKey, out var descriptor) && descriptor.InferTarget &&
                     IsPreviewTargetInferenceDeferred(descriptor)).ToArray())
            CancelPreviewImageWork(work, clearCompletion: false);
        _previewProgressPendingCandidateKey = _previewProgressPendingStage = null;
        foreach (var descriptor in descriptors.Values)
        {
            if (descriptor.InferTarget && IsPreviewTargetInferenceDeferred(descriptor))
            {
                _previewProgressPendingCandidateKey ??= descriptor.SourceCandidate.SourceKey;
                _previewProgressPendingStage ??= "target-inference-deferred";
                continue;
            }
            if (_previewImageCompletions.TryGetValue(descriptor.WorkKey, out var completion))
            {
                if (completion.Outcome is PreviewImageOutcome.NoImageOrFallback or PreviewImageOutcome.Failed) continue;
                if (completion.Outcome == PreviewImageOutcome.Frame && !completion.FrameRetained) continue;
                if (completion.FrameKey is { } readyKey && TryGetFrame(readyKey, out _)) continue;
            }
            if (_previewImageWork.ContainsKey(descriptor.WorkKey)) continue;
            _previewProgressPendingCandidateKey ??= descriptor.SourceCandidate.SourceKey;
            _previewProgressPendingStage ??= "queueing";
            QueuePreviewImageWork(descriptor, startWorkers: false);
        }
        foreach (var key in _previewImageCompletions.Keys.Where(key => !descriptors.ContainsKey(key)).ToArray())
            if (_sourceData.Candidates.All(candidate => !_previewImageCompletions[key].SourceKey.Equals(candidate.SourceKey, StringComparison.Ordinal)))
                _previewImageCompletions.Remove(key);
        StartPreviewImageWorkers();
        foreach (var row in _rows.ToArray()) StartRowImage(row);
        TracePreviewPreparationTerminalIfReady();
    }

    private PreviewImageDescriptor? BuildPreviewImageWork(ImportProjectedCandidate projected, PreviewItem item, ImportPageSource source)
    {
        if (item.Member is not { } member || member is ClockMember or WeatherMember || member.Images.Kind == MemberImageSourceKind.None) return null;
        var candidate = source.Candidates.FirstOrDefault(item => item.SourceKey == projected.Source.SourceKey);
        if (candidate is null) return null;
        if ((_context ?? _projectedContext)?.Document.Settings is not { } settings) return null;
        var scale = _dialog.XamlRoot?.RasterizationScale ?? 1;
        var width = Math.Clamp((int)Math.Ceiling(_metrics.WidthOf(member.LocalBounds.Width) * scale), 1, 4096);
        var height = Math.Clamp((int)Math.Ceiling(_metrics.HeightOf(member.LocalBounds.Height) * scale), 1, 4096);
        var inferTarget = IsTargetInferenceApplicable(projected, source, candidate);
        var sourceFact = ImportTargetRecognition.FactFor(source, candidate);
        var workKey = System.Text.Json.JsonSerializer.Serialize(new
        {
            Version = 2, CandidateKey = projected.SelectionKey, candidate.SourceKind, candidate.SourceKey,
            candidate.SelectionIdentity, SourceFact = sourceFact, Stamp = IconStamp(projected),
            member.Images, member.ImageDisplay, member.Visual.BackgroundMode,
            InitialBackground = candidate.Policy == ImportSourcePolicy.Attributed ? null : (MemberBackgroundMode?)settings.DefaultTileBackground,
            CurrentImage = member.Carousel?.CurrentImageId, Width = width, Height = height, DpiScale = scale,
            InferTarget = inferTarget,
        });
        return new(workKey, sourceFact, projected, item, candidate, source, settings, width, height, scale, inferTarget);
    }

    private WallMember PreviewMemberFor(PreviewImageDescriptor descriptor, WallMember member)
    {
        if (_recognizedTargets.TryGetValue(descriptor.SourceCandidate.SourceKey, out var recognition) &&
            recognition.Matches(descriptor.Source, descriptor.SourceCandidate))
            member = recognition.Result.ApplyTo(member);
        else if (_previewTargetInferences.TryGetValue(descriptor.SourceCandidate.SourceKey, out var inference) &&
            inference.SourceFact == descriptor.SourceFact && inference.Result is { } inferred)
            member = inferred.ApplyTo(member);
        if (UsesNewAutomaticPreviewDefaults(descriptor, member) &&
            _previewImageCompletions.TryGetValue(descriptor.WorkKey, out var completion) && completion.AutomaticDisplay is { } display)
            member = member with { ImageDisplay = display };
        return WithPreviewInitialBackground(descriptor, member);
    }

    private static WallMember WithPreviewInitialBackground(PreviewImageDescriptor descriptor, WallMember member) =>
        descriptor.SourceCandidate.Policy == ImportSourcePolicy.Attributed ? member :
            MemberPresentationRules.ApplyInitialTileBackground(member, descriptor.Settings);

    private static bool UsesNewAutomaticPreviewDefaults(PreviewImageDescriptor descriptor, WallMember member) =>
        descriptor.SourceCandidate.Policy != ImportSourcePolicy.Attributed &&
        descriptor.SourceCandidate.Member.Images.IconSeries is null && member.Images.Kind == MemberImageSourceKind.Automatic;

    private string PreviewFrameKey(ImportProjectedCandidate projected, ImportSourceCandidate candidate,
        ImportPageSource source, WallMember member, int width, int height, double dpiScale) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            Version = 2, CandidateKey = projected.SelectionKey, candidate.SourceKind, candidate.SourceKey,
            candidate.SelectionIdentity, SourceFact = ImportTargetRecognition.FactFor(source, candidate), Stamp = IconStamp(projected),
            member.Images, member.ImageDisplay, member.Visual.BackgroundMode,
            CurrentImage = member.Carousel?.CurrentImageId, Width = width, Height = height, DpiScale = dpiScale,
        });

    private bool IsTargetInferenceApplicable(ImportProjectedCandidate projected, ImportPageSource source,
        ImportSourceCandidate candidate)
    {
        if (Attributed || !ImportTargetRecognition.AppliesTo(candidate) ||
            projected.Source.SourceKey != candidate.SourceKey || !MatchesFilter(projected)) return false;
        // Adapted shortcut candidates already carry the observed real target separately
        // from their original entry. Recognition only reads that target, never its arguments.
        return candidate.Member.TargetInput is { } target && Path.IsPathFullyQualified(target);
    }

    private bool IsPreviewTargetInferenceDeferred(PreviewImageDescriptor descriptor) =>
        _reading || _preparing || descriptor.Source.Refreshing;

    private bool CanRunPreviewTargetInference(PreviewImageDescriptor descriptor) =>
        descriptor.InferTarget && _recognitionReady && !_closed && !_dismissRequested && !_readsSuspended &&
        !_reading && !_preparing && !_adding && !descriptor.Source.Refreshing &&
        ReferenceEquals(_sourceData, descriptor.Source);

    private void QueuePreviewImageWork(PreviewImageDescriptor descriptor, bool startWorkers = true)
    {
        if (_closed || _dismissRequested || _readsSuspended || _adding || _sourceData is null ||
            descriptor.InferTarget && IsPreviewTargetInferenceDeferred(descriptor)) return;
        _previewRequest ??= CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (_previewRequest.IsCancellationRequested || _previewImageWork.ContainsKey(descriptor.WorkKey)) return;
        if (_previewImageCompletions.TryGetValue(descriptor.WorkKey, out var completion) &&
            completion.Outcome is PreviewImageOutcome.NoImageOrFallback or PreviewImageOutcome.Failed) return;
        var request = CancellationTokenSource.CreateLinkedTokenSource(_previewRequest.Token);
        var work = new PreviewImageWork(descriptor, request);
        if (work.DetailTraceEnabled) work.QueuedAt = Stopwatch.GetTimestamp();
        work.Stage = "queued";
        work.QueueNode = _previewImageQueue.AddLast(work);
        _previewImageWork.Add(descriptor.WorkKey, work);
        _previewImageDesiredWorkKeys.Add(descriptor.WorkKey);
        if (_previewPreparationTerminalTraced) _previewPreparationTerminalTraced = false;
        if (startWorkers) StartPreviewImageWorkers();
    }

    private void CancelPreviewImageWork(bool clearCompletions)
    {
        foreach (var work in _previewImageWork.Values.ToArray()) CancelPreviewImageWork(work, clearCompletion: false);
        _previewImageQueue.Clear(); _previewImageDesiredWorkKeys.Clear();
        if (clearCompletions) _previewImageCompletions.Clear();
    }

    private void CancelPreviewImageWork(PreviewImageWork work, bool clearCompletion)
    {
        if (!work.Request.IsCancellationRequested) _previewImageCancelledCount++;
        work.Request.Cancel();
        if (work.QueueNode?.List is not null) _previewImageQueue.Remove(work.QueueNode);
        work.QueueNode = null;
        if (_previewImageWork.TryGetValue(work.Descriptor.WorkKey, out var current) && ReferenceEquals(current, work))
            _previewImageWork.Remove(work.Descriptor.WorkKey);
        if (clearCompletion) _previewImageCompletions.Remove(work.Descriptor.WorkKey);
        if (!work.IsRunning) work.Request.Dispose();
    }

    private void StartPreviewImageWorkers()
    {
        if (_closed || _dismissRequested || _readsSuspended || _adding || _previewRequest is not { IsCancellationRequested: false }) return;
        while (_previewImageWorkers < PreviewImageWorkerLimit && _previewImageQueue.First is not null)
        {
            _previewImageWorkers++;
            var worker = RunPreviewImageWorkerAsync();
            _previewOperations.RemoveWhere(operation => operation.IsCompleted);
            _previewOperations.Add(worker);
            _previewLoad = Task.WhenAll(_previewOperations);
            Track(worker);
        }
    }

    private async Task RunPreviewImageWorkerAsync()
    {
        await Task.Yield();
        try
        {
            while (_previewRequest is { IsCancellationRequested: false } && _previewImageQueue.First is { } node)
            {
                var work = node.Value;
                _previewImageQueue.RemoveFirst(); work.QueueNode = null;
                if (!_previewImageWork.TryGetValue(work.Descriptor.WorkKey, out var active) || !ReferenceEquals(active, work) ||
                    work.Request.IsCancellationRequested)
                {
                    work.Request.Dispose();
                    continue;
                }
                work.IsRunning = true;
                work.Stage = "worker-start";
                PreviewImageLoadResult? loaded = null;
                Exception? failure = null;
                var retained = false;
                if (work.DetailTraceEnabled)
                {
                    work.StartedAt = Stopwatch.GetTimestamp();
                    TracePreviewImageWork(work, "begin", null, null, false);
                }
                var preparationStartedAt = work.DetailTraceEnabled ? Stopwatch.GetTimestamp() : 0;
                try
                {
                    try { loaded = await LoadPreviewImageAsync(work); }
                    catch (OperationCanceledException ex) { if (work.DetailTraceEnabled) failure = ex; }
                    catch (ObjectDisposedException ex) when (work.Request.IsCancellationRequested) { if (work.DetailTraceEnabled) failure = ex; }
                    catch (Exception ex) { if (work.DetailTraceEnabled) failure = ex; /* One failed preview item must not stop the page queue. */ }
                    finally
                    {
                        if (work.DetailTraceEnabled)
                            work.PreparationElapsedMs = Stopwatch.GetElapsedTime(preparationStartedAt).TotalMilliseconds;
                    }

                    if (IsCurrentPreviewImageWork(work))
                    {
                        retained = loaded?.ReusedCachedFrame == true;
                        if (loaded?.Frame is { } frame && !loaded.ReusedCachedFrame && loaded.ImageResult is { } result)
                        {
                            if (loaded.Member.Images.Kind != MemberImageSourceKind.Automatic && result.CacheAllowed)
                                RememberFrame(loaded.FrameKey, frame);
                            else if (loaded.Member.Images.Kind == MemberImageSourceKind.Automatic &&
                                result.MemoryCacheAllowed && frame.MemoryCacheAllowed &&
                                (loaded.AutomaticCachePath is not null ? frame.AutomaticStamp is not null :
                                    HasStableBoundAutomaticFrameFacts(work.Descriptor)))
                                RememberFrame(loaded.FrameKey, frame);
                            retained = _frames.ContainsKey(loaded.FrameKey);
                        }
                        var offscreen = !_rows.Any(row => row.Candidate.SelectionKey == work.Descriptor.Projected.SelectionKey);
                        var imageStatus = loaded?.ImageResult?.Status;
                        var wasPreparedOffscreen = _previewImageCompletions.TryGetValue(work.Descriptor.WorkKey, out var previousCompletion) &&
                            previousCompletion.PreparedOffscreen;
                        var outcome = loaded?.Frame is not null ? PreviewImageOutcome.Frame :
                            loaded is null || imageStatus is WallImageStatus.Invalid or WallImageStatus.Cancelled
                                ? PreviewImageOutcome.Failed : PreviewImageOutcome.NoImageOrFallback;
                        var completion = new PreviewImageCompletion(work.Descriptor.SourceCandidate.SourceKey, loaded?.FrameKey,
                            outcome, retained, offscreen || wasPreparedOffscreen,
                            loaded?.ImageResult?.Diagnostic == "Gallery.SourceMissing" ? loaded.Member.Images.Path : null,
                            loaded?.SourceDiagnostic,
                            loaded?.Frame is not null && UsesNewAutomaticPreviewDefaults(work.Descriptor, loaded.Member)
                                ? loaded.Member.ImageDisplay : null);
                        var wasMatchingCompletion = _previewImageDesiredWorkKeys.Contains(work.Descriptor.WorkKey) &&
                            _previewImageCompletions.ContainsKey(work.Descriptor.WorkKey);
                        _previewImageCompletions[work.Descriptor.WorkKey] = completion;
                        if (!wasMatchingCompletion && _previewImageDesiredWorkKeys.Contains(work.Descriptor.WorkKey))
                            _previewImageCurrentTerminalCount++;
                        if (loaded?.TargetRecognized == true || completion.AutomaticDisplay is not null)
                            RefreshRecognizedRows(work.Descriptor.SourceCandidate.SourceKey);
                        foreach (var row in _rows.Where(row => row.RequestKey == work.Descriptor.WorkKey).ToArray())
                        {
                            UpdateRowTooltip(row);
                            var rowMember = PreviewMemberFor(work.Descriptor, row.Member);
                            var rowFrameKey = PreviewFrameKey(work.Descriptor.Projected, work.Descriptor.SourceCandidate,
                                work.Descriptor.Source, rowMember, work.Descriptor.Width, work.Descriptor.Height, work.Descriptor.DpiScale);
                            if (loaded?.Frame is { } ready && rowFrameKey == loaded.FrameKey)
                            {
                                row.ShowingShellPreview = false;
                                row.ImageKey = loaded.FrameKey; row.Tile.SetFrame(ready);
                                TraceFirstOffscreenBind(completion);
                            }
                            else if (row.ShowingShellPreview || completion.MissingGalleryPath is not null ||
                                loaded?.Member.Images.Kind == MemberImageSourceKind.Folder && loaded.ImageResult?.Status == WallImageStatus.None)
                            { row.ShowingShellPreview = false; row.ImageKey = null; row.Tile.SetFrame(null); }
                        }
                    }
                }
                finally
                {
                    if (work.DetailTraceEnabled) TracePreviewImageWork(work, "end", loaded, failure, retained);
                    work.IsRunning = false;
                    if (_previewImageWork.TryGetValue(work.Descriptor.WorkKey, out var current) && ReferenceEquals(current, work))
                        _previewImageWork.Remove(work.Descriptor.WorkKey);
                    work.Request.Dispose();
                }
            }
        }
        finally
        {
            _previewImageWorkers--;
            if (_previewImageQueue.Count > 0) StartPreviewImageWorkers();
            TracePreviewPreparationTerminalIfReady();
        }
    }

    private void StartPreviewShellFrame(CandidateRow row, PreviewImageDescriptor descriptor)
    {
        if (Attributed || row.Tile.View is null || row.Member.Images.Kind != MemberImageSourceKind.Automatic ||
            _previewRequest is not { IsCancellationRequested: false } request || row.ShellPreviewKey == descriptor.WorkKey ||
            _previewImageCompletions.ContainsKey(descriptor.WorkKey)) return;
        var input = descriptor.SourceCandidate.Member.SourceShortcutPath ?? descriptor.SourceCandidate.Member.TargetInput;
        if (input is null) return;
        row.ShellPreviewKey = descriptor.WorkKey;
        var task = ShowPreviewShellFrameAsync(row, descriptor, input, request.Token);
        _previewOperations.RemoveWhere(operation => operation.IsCompleted);
        _previewOperations.Add(task);
        Track(task);
    }

    private async Task ShowPreviewShellFrameAsync(CandidateRow row, PreviewImageDescriptor descriptor, string input, CancellationToken token)
    {
        try
        {
            await _previewShellSlots.WaitAsync(token);
            try
            {
                if (!CanShow()) return;
                var result = await DetachOnCancelAsync(_images.LoadImportPreviewShellFrameAsync(row.Member, input, descriptor.Width, descriptor.Height, token), token);
                if (result.Frame is not { } frame || !CanShow()) return;
                row.Tile.SetFrame(frame);
                row.ShowingShellPreview = true;
                _images.TraceImageWork(FormattableString.Invariant(
                    $"preview-shell-frame:{SourceKind}:elapsedMs={_previewPreparationStopwatch.Elapsed.TotalMilliseconds:F1}:candidate={descriptor.SourceCandidate.SourceKey}"));
            }
            finally { _previewShellSlots.Release(); }
        }
        catch (OperationCanceledException) { }

        bool CanShow() => !token.IsCancellationRequested && !_closed && !_dismissRequested && !_readsSuspended && !_adding &&
            _rows.Contains(row) && row.RequestKey == descriptor.WorkKey && row.ImageKey is null &&
            !_previewImageCompletions.ContainsKey(descriptor.WorkKey);
    }

    private void TracePreviewImageWork(PreviewImageWork work, string state, PreviewImageLoadResult? loaded,
        Exception? failure, bool retained)
    {
        if (!work.DetailTraceEnabled) return;
        var candidate = work.Descriptor.SourceCandidate;
        AppLog.Trace("ImportPreviewImagePerf", System.Text.Json.JsonSerializer.Serialize(new
        {
            measurement = "preparation-wall-time", state, request = work.QueuedAt, sourceKind = candidate.SourceKind.ToString(),
            candidate.SourceKey, name = candidate.DisplayName, input = candidate.Member.TargetInput,
            candidate.Member.SourceShortcutPath, work.Descriptor.Width, work.Descriptor.Height,
            queueWaitMs = Stopwatch.GetElapsedTime(work.QueuedAt, work.StartedAt).TotalMilliseconds,
            preparationElapsedMs = state == "end" ? work.PreparationElapsedMs : (double?)null,
            lastStage = work.Stage,
            status = loaded?.ImageResult?.Status.ToString() ?? (loaded?.ReusedCachedFrame == true ? "PageFrameCacheHit"
                : failure is OperationCanceledException ? "Cancelled" : failure is not null ? "Exception" : state == "begin" ? "Pending" : "NoResult"),
            diagnostic = loaded?.ImageResult?.Diagnostic, exception = failure?.GetType().Name,
            exceptionMessage = failure?.Message, hasFrame = loaded?.Frame is not null, retained,
            current = IsCurrentPreviewImageWork(work), cancelled = work.Request.IsCancellationRequested || failure is OperationCanceledException,
            firstIconAttempted = work.FirstIconStartedAt != 0,
            firstIconElapsedMs = work.FirstIconElapsedMs ?? (work.FirstIconStartedAt != 0
                ? Stopwatch.GetElapsedTime(work.FirstIconStartedAt).TotalMilliseconds : (double?)null),
            firstIconStatus = work.FirstIconResult?.Status.ToString(), firstIconDiagnostic = work.FirstIconResult?.Diagnostic,
            secondContentAttempted = work.SecondContentStartedAt != 0, secondContentInput = work.SecondContentInput,
            secondContentElapsedMs = work.SecondContentElapsedMs ?? (work.SecondContentStartedAt != 0
                ? Stopwatch.GetElapsedTime(work.SecondContentStartedAt).TotalMilliseconds : (double?)null),
            secondContentStatus = work.SecondContentResult?.Status.ToString(), secondContentDiagnostic = work.SecondContentResult?.Diagnostic,
        }));
    }

    private async Task<PreviewImageLoadResult> LoadPreviewImageAsync(PreviewImageWork work)
    {
        var descriptor = work.Descriptor;
        var token = work.Request.Token;
        var candidate = descriptor.SourceCandidate;
        var member = PreviewMemberFor(descriptor, descriptor.Item.Member!);
        var targetRecognized = false;
        if (CanRunPreviewTargetInference(descriptor) &&
            (!_previewTargetInferences.TryGetValue(candidate.SourceKey, out var cachedInference) || cachedInference.SourceFact != descriptor.SourceFact))
        {
            work.Stage = "target-inference";
            TargetImageSourceResult? inferred = null;
            try { inferred = await DetachOnCancelAsync(_images.ResolveTargetSourceAsync(candidate.Member.TargetInput!, token), token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException or NotSupportedException)
            {
                // A failed preview-only inference keeps the original icon; confirmed add rechecks independently.
            }
            token.ThrowIfCancellationRequested();
            if (!IsCurrentPreviewImageWork(work) || !CanRunPreviewTargetInference(descriptor))
                throw new OperationCanceledException(token);
            _previewTargetInferences[candidate.SourceKey] = new(descriptor.SourceFact, inferred);
            if (inferred is not null)
            {
                _recognizedTargets[candidate.SourceKey] = new(descriptor.SourceFact, inferred);
                member = inferred.ApplyTo(member); targetRecognized = true;
            }
        }
        else if (_previewTargetInferences.TryGetValue(candidate.SourceKey, out var inference) &&
            inference.SourceFact == descriptor.SourceFact && inference.Result is { } inferred)
        {
            member = inferred.ApplyTo(member); targetRecognized = true;
        }

        member = WithPreviewInitialBackground(descriptor, member);
        var frameKey = PreviewFrameKey(descriptor.Projected, candidate, descriptor.Source, member,
            descriptor.Width, descriptor.Height, descriptor.DpiScale);
        var automaticCachePath = descriptor.Source.Package is null && member.Images.Kind == MemberImageSourceKind.Automatic
            ? AutomaticFrameValidationPath(candidate) : null;
        if (member.Images.Kind == MemberImageSourceKind.Folder && member.Images.ManagedGallery is null &&
            await RunDetachablePreviewCheckAsync(() => WallImageService.IsGalleryDirectoryMissing(member.Images.Path, token), token))
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrentPreviewImageWork(work)) throw new OperationCanceledException(token);
            ForgetFrame(frameKey);
            return new(frameKey, member, null, new(null, WallImageStatus.Missing, "Gallery.SourceMissing")
                { MemoryCacheAllowed = false, CacheAllowed = false }, false, targetRecognized, automaticCachePath);
        }
        string? sourceDiagnostic = null;
        if (member.Images.Kind == MemberImageSourceKind.Folder && member.Images.ManagedGallery is null)
        {
            var gallery = await _images.RefreshGalleryAsync(member.Images, token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrentPreviewImageWork(work)) throw new OperationCanceledException(token);
            sourceDiagnostic = WallImageService.DescribeCandidateDiagnostic(gallery);
            if (gallery.Diagnostic == "Gallery.SourceMissing")
            {
                ForgetFrame(frameKey);
                return new(frameKey, member, null, new(null, WallImageStatus.Missing, "Gallery.SourceMissing")
                    { MemoryCacheAllowed = false, CacheAllowed = false }, false, targetRecognized, automaticCachePath);
            }
            if (gallery.IsComplete && gallery.Paths.Count == 0)
            {
                ForgetFrame(frameKey);
                return new(frameKey, member, null, new(null, WallImageStatus.None), false, targetRecognized, automaticCachePath);
            }
        }
        work.Stage = "page-frame-cache-check";
        if (TryGetFrame(frameKey, out var cached))
        {
            if (member.Images.Kind != MemberImageSourceKind.Automatic || automaticCachePath is null ||
                !cached.MemoryCacheAllowed || cached.AutomaticStamp is null)
                return new(frameKey, member, cached, null, true, targetRecognized, automaticCachePath) { SourceDiagnostic = sourceDiagnostic };
            work.Stage = "automatic-source-validate";
            var current = await DetachOnCancelAsync(_images.IsAutomaticFrameCurrentAsync(cached, automaticCachePath, token), token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrentPreviewImageWork(work)) throw new OperationCanceledException(token);
            if (current) return new(frameKey, member, cached, null, true, targetRecognized, automaticCachePath) { SourceDiagnostic = sourceDiagnostic };
            ForgetFrame(frameKey);
        }

        var width = descriptor.Width; var height = descriptor.Height;
        var packageWidth = width;
        var packageHeight = height;
        PuzzleFrameResult? result = null;
        PackagePreviewSource? packageSource = null;
        if (descriptor.Source.Package is { } package)
        {
            _packageSource ??= new PackagePreviewSource(_reader, package, _previewRequest!.Token);
            packageSource = _packageSource; packageSource.Enter();
        }
        try
        {
            if (packageSource is not null && (member.Images.Media is not null || member.Images.ManagedGallery is not null || member.Images.IconSeries is not null))
            {
                work.Stage = "package-slot-wait";
                await _packageMediaSlots.WaitAsync(token);
                try
                {
                    work.Stage = "package-open";
                    var batch = await DetachPackageReadAsync(packageSource, () => packageSource.OpenAsync(), token);
                    work.Stage = "package-media-read";
                    await packageSource.ReadGate.WaitAsync(token);
                    var gateOwned = true;
                    TileWall.Core.Storage.PreparedMediaAsset asset;
                    PixelSize? referenceSize = null;
                    MemberImageDisplay? packageDisplay = member.ImageDisplay;
                    try
                    {
                        if (member.Images.IconSeries is { } series)
                        {
                            var request = ImageDecodeSizing.ForSeries(series, width, height, member.ImageDisplay);
                            var mediaRef = series.Frames[request.FrameIndex].Media;
                            gateOwned = false;
                            asset = (await DetachPackageReadAsync(packageSource,
                                () => batch.PrepareMediaAsync([mediaRef], token: token),
                                token, releaseGate: packageSource.ReadGate)).Single();
                            packageWidth = request.Width; packageHeight = request.Height;
                            var reference = series.Frames[series.SelectedFrame];
                            referenceSize = new(reference.Width, reference.Height);
                            packageDisplay = null;
                        }
                        else if (member.Images.ManagedGallery is { } gallery)
                        {
                            gateOwned = false;
                            asset = await DetachPackageReadAsync(packageSource,
                                () => batch.ReadGalleryImageAsync(gallery.ContentId, token),
                                token, releaseGate: packageSource.ReadGate);
                        }
                        else
                        {
                            var mediaRef = member.Images.Media!;
                            gateOwned = false;
                            asset = (await DetachPackageReadAsync(packageSource,
                                () => batch.PrepareMediaAsync([mediaRef], token: token),
                                token, releaseGate: packageSource.ReadGate)).Single();
                        }
                    }
                    finally { if (gateOwned) packageSource.ReadGate.Release(); }
                    result = await _images.LoadPackageFrameAsync(asset, packageWidth, packageHeight,
                        member.Visual.BackgroundMode == MemberBackgroundMode.Blur, token, packageDisplay, referenceSize);
                }
                finally { _packageMediaSlots.Release(); }
            }
            else if (packageSource is null && member.Images.Kind == MemberImageSourceKind.Automatic && _loadIcon is not null)
            {
                // The image service applies CustomScale once and returns the Q1 display plane.
                work.Stage = "automatic-icon-load";
                if (work.DetailTraceEnabled) work.FirstIconStartedAt = Stopwatch.GetTimestamp();
                result = await DetachOnCancelAsync(_loadIcon(candidate with { Member = member }, width, height, token), token);
                if (work.DetailTraceEnabled)
                {
                    work.FirstIconElapsedMs = Stopwatch.GetElapsedTime(work.FirstIconStartedAt).TotalMilliseconds;
                    work.FirstIconResult = result;
                }
            }
            if (result?.Frame is null && (descriptor.Source.Package is null ||
                member.Images.Kind == MemberImageSourceKind.Folder && member.Images.ManagedGallery is null))
            {
                var path = descriptor.Source.StartMenuSources.TryGetValue(descriptor.Projected.SelectionKey, out var startMenu)
                    ? startMenu.Candidate.FullPath : member.SourceShortcutPath ?? candidate.Identity?.Target ?? member.TargetInput;
                work.Stage = "member-content-load";
                if (work.DetailTraceEnabled)
                {
                    work.SecondContentInput = path;
                    work.SecondContentStartedAt = Stopwatch.GetTimestamp();
                }
                result = await DetachOnCancelAsync(_images.LoadMemberFrameAsync(member, path, width, height,
                    ct: token, purpose: MemberImagePurpose.Content), token);
                if (work.DetailTraceEnabled)
                {
                    work.SecondContentElapsedMs = Stopwatch.GetElapsedTime(work.SecondContentStartedAt).TotalMilliseconds;
                    work.SecondContentResult = result;
                }
            }
            token.ThrowIfCancellationRequested();
            if (!IsCurrentPreviewImageWork(work)) throw new OperationCanceledException(token);
            if (result?.Frame is { } automatic && UsesNewAutomaticPreviewDefaults(descriptor, member))
            {
                // The immediate loader and the saved-series helper both use SelectNativeFrame:
                // this is the smallest sufficient native plane, or the largest when none fits.
                // Its source dimensions survive display downsampling, so no second collection is needed.
                member = member with { ImageDisplay = new MemberImageDisplay
                {
                    Mode = automatic.SourcePixels.Width >= width && automatic.SourcePixels.Height >= height
                        ? ImageDisplayMode.Fill : ImageDisplayMode.Original,
                    CustomScale = 1,
                } };
                frameKey = PreviewFrameKey(descriptor.Projected, candidate, descriptor.Source, member,
                    descriptor.Width, descriptor.Height, descriptor.DpiScale);
            }
            work.Stage = "frame-ready";
            return new(frameKey, member, result?.Frame, result, false, targetRecognized, automaticCachePath) { SourceDiagnostic = sourceDiagnostic };
        }
        finally { packageSource?.Release(); }
    }

    private bool IsCurrentPreviewImageWork(PreviewImageWork work) => !_closed && !_dismissRequested && !_readsSuspended && !_adding &&
        !work.Request.IsCancellationRequested && _previewImageDesiredWorkKeys.Contains(work.Descriptor.WorkKey) &&
        _previewImageWork.TryGetValue(work.Descriptor.WorkKey, out var current) && ReferenceEquals(current, work);

    private void TraceFirstOffscreenBind(PreviewImageCompletion completion)
    {
        if (!_previewPreparationTerminalTraced || !completion.PreparedOffscreen || _previewOffscreenBindTraced) return;
        _previewOffscreenBindTraced = true; _images.TraceImageWork("preview-first-offscreen-bind");
    }

    private void TracePreviewPreparationProgress()
    {
        if (!_previewPreparationStarted || _previewPreparationTerminalTraced || _closed || _dismissRequested ||
            Environment.GetEnvironmentVariable("TILEWALL_PERF") != "1") return;
        var now = DateTimeOffset.UtcNow;
        if (_previewProgressLastTraceAt != default && now - _previewProgressLastTraceAt < TimeSpan.FromSeconds(1)) return;
        var matched = _previewImageCurrentTerminalCount;

        var active = _previewImageWork.Values.Where(work => work.IsRunning).Take(PreviewImageWorkerLimit)
            .Select(work => $"{TracePreviewKey(work.Descriptor.SourceCandidate.SourceKey)}@{work.Stage}").ToArray();
        var focus = active.Length > 0 ? string.Join("|", active) :
            _previewImageQueue.First is { } queued
                ? $"{TracePreviewKey(queued.Value.Descriptor.SourceCandidate.SourceKey)}@queued"
                : _previewProgressPendingCandidateKey is { } pending
                    ? $"{TracePreviewKey(pending)}@{_previewProgressPendingStage ?? "pending"}"
                    : "none@idle";
        var blockers = new List<string>();
        if (_reading) blockers.Add("reading");
        if (_preparing) blockers.Add("preparing");
        if (_sourceData?.Refreshing == true) blockers.Add("source-refreshing");
        if (_previewImageDesiredWorkKeys.Count != _previewImageExpectedCount) blockers.Add("desired-count-mismatch");
        if (_previewImageQueue.Count != 0) blockers.Add("queued");
        if (_previewImageWork.Count != 0) blockers.Add("work-present");
        if (_previewImageWorkers != 0) blockers.Add("workers-running");
        if (matched != _previewImageExpectedCount) blockers.Add("missing-completions");
        if (_previewRequest?.IsCancellationRequested == true) blockers.Add("preview-cancelled");
        var gate = blockers.Count == 0 ? "ready" : string.Join("+", blockers);
        _images.TraceImageWork($"preview-progress:{SourceKind}:sourceRefreshing={_sourceData?.Refreshing == true}:reading={_reading}:preparing={_preparing}:recognitionReady={_recognitionReady}:desired={_previewImageDesiredWorkKeys.Count}:expected={_previewImageExpectedCount}:work={_previewImageWork.Count}:queue={_previewImageQueue.Count}:workers={_previewImageWorkers}:completionsMatched={matched}/{_previewImageExpectedCount}:completionsStale={Math.Max(0, _previewImageCompletions.Count - matched)}:terminalGate={gate}:candidate={focus}");
        _previewProgressLastTraceAt = now;
    }

    private static string TracePreviewKey(string sourceKey) => sourceKey.Length <= 72 ? sourceKey : sourceKey[..72];

    private void TracePreviewPreparationTerminalIfReady()
    {
        if (!_previewPreparationStarted || _previewPreparationTerminalTraced || _closed || _dismissRequested || _reading || _preparing ||
            _sourceData is null || _sourceData.Refreshing || _previewImageQueue.Count != 0 || _previewImageWork.Count != 0 || _previewImageWorkers != 0 ||
            _previewImageDesiredWorkKeys.Count != _previewImageExpectedCount ||
            _previewImageDesiredWorkKeys.Any(key => !_previewImageCompletions.ContainsKey(key))) return;
        _previewPreparationTerminalTraced = true;
        var elapsedMs = _previewPreparationStopwatch.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);
        var current = _previewImageDesiredWorkKeys.Select(key => _previewImageCompletions[key]).ToArray();
        var frames = current.Count(item => item.Outcome == PreviewImageOutcome.Frame);
        var retained = current.Count(item => item.Outcome == PreviewImageOutcome.Frame &&
            item.FrameKey is { } key && _frames.ContainsKey(key));
        var unretained = frames - retained;
        var fallbacks = current.Count(item => item.Outcome == PreviewImageOutcome.NoImageOrFallback);
        var failures = current.Count(item => item.Outcome == PreviewImageOutcome.Failed);
        _images.TraceImageWork($"preview-full-terminal:{SourceKind}:elapsedMs={elapsedMs}:candidates={_previewImageCandidateCount}:images={_previewImageExpectedCount}:frames={frames}:framesRetained={retained}:framesUnretained={unretained}:noImageOrFallback={fallbacks}:failures={failures}:cancelled={_previewImageCancelledCount}");
    }

    private static string? AutomaticFrameValidationPath(ImportSourceCandidate candidate) =>
        candidate.SourceKind is ImportPageSourceKind.CurrentWall or ImportPageSourceKind.RecycleBin or ImportPageSourceKind.WallPackage
            ? null : candidate.Member.SourceShortcutPath ?? candidate.Member.TargetInput ?? candidate.Identity?.Target;

    private static bool HasStableBoundAutomaticFrameFacts(PreviewImageDescriptor descriptor) =>
        descriptor.Source.Package is not null ||
        descriptor.SourceCandidate.SourceKind is ImportPageSourceKind.CurrentWall or ImportPageSourceKind.RecycleBin;

    private void StartOperation(WallPackageExportDestination? destination = null)
    {
        if (_closed || _dismissRequested || _adding || _reading || _picking || _context is null || _projection is null ||
            _sourceData is null || _sourceData.Refreshing || !_prepared || _preparing ||
            !_projection.Candidates.Any(IsSelected) && !ImportSettingsSelected) return;
        var importing = Mode == ImportPageMode.Import && !IsRecycle;
        var diagnostic = importing ? new ImportOperation(SourceKind) : null;
        var selectedSourceKeys = importing ? FilteredSelectedSourceKeys() : [];
        if (diagnostic is not null)
        {
            var stats = _projection.Statistics;
            diagnostic.ObserveSource(stats.AcquiredCount, stats.CandidateCount, stats.FilteredCount, selectedSourceKeys.Length,
                stats.PrimaryFilterCounts.GetValueOrDefault(ImportFilterReason.DuplicateTarget),
                stats.PrimaryFilterCounts.GetValueOrDefault(ImportFilterReason.MissingTarget),
                stats.PrimaryFilterCounts.GetValueOrDefault(ImportFilterReason.NonPrimaryEntry), _sourceData.ReadErrors);
        }
        if (!_contextCurrent(_context))
        {
            diagnostic?.Finish(ImportOutcome.Rejected, "ContextChanged");
            ShowSourceChanged(); BeginRead(resetSelection: true); return;
        }
        var epoch = _sourceEpoch; var source = _sourceData; var projection = _projection;
        var scale = PreviewScale;
        var operationRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        Func<Task<ImportPageResult>> operation;
        try
        {
            if (IsRecycle)
            {
                if (_restoreRecycled is null) { operationRequest.Dispose(); return; }
                var ids = projection.Candidates.Where(IsSelected).Select(candidate => candidate.Source.Member.Id).ToArray();
                var generation = _context.Document.Generation;
                operation = async () => new ImportPageResult(await _restoreRecycled(ids, generation, CancellationToken.None));
            }
            else if (Mode == ImportPageMode.Export)
            {
                if (string.IsNullOrWhiteSpace(_exportPath)) { operationRequest.Dispose(); return; }
                if (destination is null)
                {
                    operationRequest.Dispose();
                    _picking = _confirming = true;
                    UpdateAvailability(); Track(ConfirmExportAsync(_exportPath, epoch)); return;
                }
                var selected = projection.Candidates.Where(IsSelected).Select(candidate => candidate.Source.Member.Id).ToArray();
                var request = new ImportPageExportRequest(_context, source, selected, destination, _exportSettings.IsOn, _galleryExportConfirmed,
                    _exportTileLinks.IsOn, scale, () => epoch == _sourceEpoch && scale == PreviewScale &&
                        ReferenceEquals(_sourceData, source) && ReferenceEquals(_projection, projection));
                operation = () => _saveExport(request);
            }
            else
            {
                var importSettings = ImportSettingsSelected;
                var defaultSize = new GridSize(_tileSize, _tileSize);
                var position = _position.SelectedIndex == 1 ? ImportInsertionPosition.Tail : ImportInsertionPosition.Head;
                try
                {
                    _plan = ImportSourcePlanner.TryPlan(_context.Document, _context.Document.Generation, projection,
                        selectedSourceKeys, defaultSize, position, _metrics, _context.Budget);
                }
                catch (Exception ex)
                {
                    operationRequest.Dispose();
                    diagnostic!.Finish(ImportOutcome.Failed, "PlanningException");
                    _error = string.Format(ProductStrings.Get("Import.Failed"), ex.Message);
                    UpdateStatus(); return;
                }
                var plan = _plan;
                diagnostic!.Plan(_context.Document, plan.Proposal, plan.AddedCount, plan.Status.ToString());
                if (plan.Status != ImportPlanStatus.Ready && !importSettings)
                {
                    operationRequest.Dispose();
                    diagnostic.Finish(plan.Status == ImportPlanStatus.NoChange ? ImportOutcome.NoChange : ImportOutcome.Rejected,
                        plan.Status == ImportPlanStatus.NoChange ? "NoAddableItems" : plan.Rejection.ToString());
                    UpdateStatus(); return;
                }
                var request = new ImportPageRequest(_context, source, projection, plan, scale,
                    () => epoch == _sourceEpoch && (source.Package is not null || scale == PreviewScale) &&
                        ReferenceEquals(_plan, plan) && ReferenceEquals(_sourceData, source), diagnostic)
                {
                    ImportSettings = importSettings, SelectedSourceKeys = selectedSourceKeys,
                    DefaultSize = defaultSize, InsertionPosition = position,
                    RecognizedTargets = new Dictionary<string, ImportTargetRecognition>(_recognizedTargets, StringComparer.Ordinal),
                    CancellationToken = operationRequest.Token,
                };
                operation = () => _save(request);
            }
        }
        catch
        {
            operationRequest.Dispose();
            throw;
        }
        _operationRequest = operationRequest;
        _adding = true; _error = null; CancelPreview(); UpdateAvailability(); UpdateStatus();
        // Registration precedes preview drain, snapshot/commit or export publication.
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _addTask = completed.Task; Track(_addTask); _ = ExecuteOperationAsync(operation, completed, diagnostic, operationRequest);
    }

    private double PreviewScale => _dialog.XamlRoot?.RasterizationScale ?? 1;

    private async Task ConfirmExportAsync(string path, int epoch)
    {
        WallPackageExportDestination? confirmed = null;
        try
        {
            var destination = await WallPackageWriter.InspectDestinationAsync(path, _lifetime.Token, reader: _reader);
            if (!IsCurrent(epoch, _lifetime.Token) || Mode != ImportPageMode.Export) return;
            if (!destination.RequiresOverwriteConfirmation || await ConfirmAsync("Import.ExportOverwrite",
                    string.Format(ProductStrings.Get("Import.ExportOverwriteWarning"), destination.ZipPath, destination.JpegPath)))
                confirmed = destination;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _error = string.Format(ProductStrings.Get("Import.ExportFailed"), ex.Message); }
        finally
        {
            _picking = _confirming = false;
            UpdateAvailability(); UpdateStatus();
            if (_dismissRequested) FinishDismiss();
            else if (confirmed is null && IsCurrent(epoch, _lifetime.Token))
                OwnedDialogWindow.RestorePageFocus(_dialog, _primary);
        }
        if (confirmed is not null && IsCurrent(epoch, _lifetime.Token)) StartOperation(confirmed);
    }

    private void ResetSettingsConfirmation()
    {
        _settingsConfirmedFor = null;
        SetPackageOption(_importSettings, false);
    }

    private void SetPackageOption(ToggleSwitch option, bool value)
    {
        _restoringPackageOptions = true;
        try { option.IsOn = value; }
        finally { _restoringPackageOptions = false; }
    }

    private void PackageOptionToggled(ToggleSwitch option, string key, string warning)
    {
        if (_restoringPackageOptions) return;
        var settings = option == _importSettings;
        if (!option.IsOn)
        {
            if (settings) _settingsConfirmedFor = null; else _galleryExportConfirmed = false;
            UpdateAvailability();
            return;
        }
        SetPackageOption(option, false);
        if (_picking || _adding || _closed || _dismissRequested || _readsSuspended ||
            (settings ? !CanImportSettings : Mode != ImportPageMode.Export)) return;
        _picking = _confirming = true;
        UpdateAvailability();
        Track(ConfirmPackageOptionAsync());

        async Task ConfirmPackageOptionAsync()
        {
            var package = _sourceData?.Package;
            var epoch = _sourceEpoch;
            try
            {
                if (!await ConfirmAsync(key, ProductStrings.Get(warning)) || !IsCurrent(epoch, _lifetime.Token) ||
                    settings && !ReferenceEquals(package, _sourceData?.Package)) return;
                if (settings) _settingsConfirmedFor = package; else _galleryExportConfirmed = true;
                SetPackageOption(option, true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (IsCurrent(epoch, _lifetime.Token))
                    _error = string.Format(ProductStrings.Get("Import.Failed"), ex.Message);
            }
            finally
            {
                _picking = _confirming = false;
                UpdateAvailability(); UpdateStatus();
                if (_dismissRequested) FinishDismiss();
                else if (IsCurrent(epoch, _lifetime.Token))
                    OwnedDialogWindow.RestorePageFocus(_dialog, option);
            }
        }
    }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var confirmation = new ContentDialog
        {
            Title = ProductStrings.Get(title),
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 },
            PrimaryButtonText = ProductStrings.Get("Recycle.Continue"),
            CloseButtonText = ProductStrings.Get("Common.Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        ActionIcon.DecorateDialog(confirmation);
        return await ConfirmationPrompt.ShowAsync(_dialog, confirmation) == ContentDialogResult.Primary;
    }

    private async Task ExecuteOperationAsync(Func<Task<ImportPageResult>> operation, TaskCompletionSource completed,
        ImportOperation? diagnostic, CancellationTokenSource operationRequest)
    {
        try
        {
            await _previewLoad; ClosePreviewSource();
            if (operationRequest.IsCancellationRequested)
            {
                diagnostic?.Finish(ImportOutcome.Canceled, "OperationCanceled");
                return;
            }
            var result = await operation();
            if (result.Error is null) _dismissRequested = true;
            else
            {
                _error = result.Error;
                if (result.RefreshRequired && !_dismissRequested) { _selected.Clear(); _context = null; ShowSourceChanged(); }
            }
            _adding = false;
            if (!_dismissRequested && !_readsSuspended && result.RefreshRequired) BeginRead(resetSelection: true);
            UpdateAvailability(); UpdateStatus();
        }
        catch (Exception ex)
        {
            diagnostic?.Finish(ex is OperationCanceledException ? ImportOutcome.Canceled : ImportOutcome.Failed,
                ex is OperationCanceledException ? "OperationCanceled" : "PageOperationFailed");
            _error = ex.Message; _adding = false; UpdateAvailability(); UpdateStatus();
        }
        finally
        {
            if (ReferenceEquals(_operationRequest, operationRequest)) _operationRequest = null;
            operationRequest.Dispose();
            _adding = false; if (_dismissRequested) FinishDismiss(); completed.TrySetResult();
        }
    }

    private void UpdateAvailability()
    {
        var idle = !_closed && !_dismissRequested && !_adding && !_picking;
        var export = Mode == ImportPageMode.Export;
        if (_settingsConfirmedFor is not null && !ReferenceEquals(_sourceData?.Package, _settingsConfirmedFor))
            ResetSettingsConfirmation();
        _optionsHost.IsEnabled = idle;
        if (!_showUnavailableControls) _optionsHost.Visibility = idle || _confirming ? Visibility.Visible : Visibility.Collapsed;
        for (var index = 0; index < _source.Items.Count; index++)
            if (_source.Items[index] is ComboBoxItem item)
                item.IsEnabled = export == (SourceKinds[index] == ImportPageSourceKind.CurrentWall);
        _source.IsEnabled = idle && !export;
        var pathEnabled = export || SourceKind == ImportPageSourceKind.WallPackage;
        _path.IsEnabled = pathEnabled; _chooseFile.IsEnabled = idle && pathEnabled;
        var path = export ? _exportPath : _packagePath;
        _path.Text = pathEnabled ? path is null ? ProductStrings.Get(export ? "Import.Path.ExportEmpty" : "Import.Path.Empty") : export ? path : Path.GetFileName(path)
            : ProductStrings.Get("Import.Path.System");
        var pathTip = !pathEnabled
            ? ProductStrings.Get("Import.Path.SystemHint")
            : export
                ? ProductStrings.Get("Import.Path.ExportHint")
                : path is not null
                    ? $"{ProductStrings.Get("Import.Path.PackageHint")}\n{path}"
                    : ProductStrings.Get("Import.Path.PackageHint");
        ActionIcon.SetTip(_path, pathTip);
        AutomationProperties.SetHelpText(_path, pathTip);
        _autoFilter.IsEnabled = !Attributed;
        _recognizeGroups.IsEnabled = !Attributed && SourceKind != ImportPageSourceKind.SystemFeatures;
        _small.IsEnabled = _medium.IsEnabled = !Attributed && (_sourceData?.Candidates.Any(candidate => !candidate.HasRecordedSize) ?? true);
        var positionEnabled = !export && !IsRecycle;
        _position.SetEnabled(positionEnabled);
        SetPackageOptionVisibility(_exportTileLinksRow, export);
        SetPackageOptionVisibility(_exportSettings, export);
        SetPackageOptionVisibility(_exportGalleries, export);
        SetPackageOptionVisibility(_importSettings, !export && SourceKind == ImportPageSourceKind.WallPackage);
        _importSettings.IsEnabled = !_reading && !_preparing && CanImportSettings;
        var reason = ProductStrings.Get(export ? "Import.Option.ImportOnly" : "Import.Option.RecordedAttributes");
        AutomationProperties.SetHelpText(_autoFilter, _autoFilter.IsEnabled ? "" : reason);
        AutomationProperties.SetHelpText(_recognizeGroups, _recognizeGroups.IsEnabled ? "" :
            !Attributed && SourceKind == ImportPageSourceKind.SystemFeatures ? ProductStrings.Get("Import.Option.SystemGroups") : reason);
        AutomationProperties.SetHelpText(_small, _small.IsEnabled ? "" : reason);
        AutomationProperties.SetHelpText(_medium, _medium.IsEnabled ? "" : reason);
        AutomationProperties.SetHelpText(_position, positionEnabled ? "" : reason);
        foreach (var button in _position.Children.OfType<ToggleButton>())
            AutomationProperties.SetHelpText(button, positionEnabled ? "" : reason);
        var addable = FilteredAddableCandidates();
        var count = addable.Count(IsSelected);
        var canSelectPreview = CanSelectPreview;
        _selectAll.IsEnabled = canSelectPreview && addable.Length > 0;
        _selectAll.IsChecked = count == 0 ? false : count == addable.Length ? true : null;
        _primary.IsEnabled = idle && !_reading && !_preparing && _sourceData?.Refreshing == false && _prepared && (count > 0 || ImportSettingsSelected) &&
            (!export || !string.IsNullOrWhiteSpace(_exportPath)) && (!IsRecycle || _restoreRecycled is not null) && _context is not null && _contextCurrent(_context);
        _cancel.IsEnabled = !_closed && !_dismissRequested;
        foreach (var row in _rows)
        {
            var enabled = canSelectPreview && CanSelectCandidate(row.Candidate) && MatchesFilter(row.Candidate);
            row.Tile.SetAvailability(enabled, enabled ? null : PreviewBlockedReason(row));
        }
        var primaryText = ProductStrings.Get(export ? "Import.ExportConfirm" : IsRecycle ? "Recycle.Restore" : "Import.Confirm");
        if (AutomationProperties.GetName(_primary) != primaryText)
            ActionIcon.Set(_primary, primaryText, export ? ActionIcon.Save : IsRecycle ? ActionIcon.Undo : ActionIcon.Import);
        if (!_adding) RefreshRecognitionSelection();
    }

    private static void SetPackageOptionVisibility(FrameworkElement option, bool visible)
    {
        if (option.Parent is FrameworkElement row) row.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ConfigureActionFeedback()
    {
        DialogActionFeedback.SetReason(_optionsHost, InteractionBlockedReason);
        DialogActionFeedback.SetReason(_source, () => InteractionBlockedReason() ?? ProductStrings.Get("Import.Source.ImportOnly"));
        foreach (var control in new FrameworkElement[] { _path, _chooseFile })
            DialogActionFeedback.SetReason(control, () => InteractionBlockedReason() ?? ProductStrings.Get("Import.Path.System"));
        DialogActionFeedback.SetReason(_autoFilter, () => InteractionBlockedReason() ?? OptionBlockedReason());
        DialogActionFeedback.SetReason(_recognizeGroups, () => InteractionBlockedReason() ??
            ProductStrings.Get(!Attributed && SourceKind == ImportPageSourceKind.SystemFeatures
                ? "Import.Option.SystemGroups" : Mode == ImportPageMode.Export ? "Import.Option.ImportOnly" : "Import.Option.RecordedAttributes"));
        foreach (var control in new FrameworkElement[] { _small, _medium })
            DialogActionFeedback.SetReason(control, () => InteractionBlockedReason() ?? OptionBlockedReason());
        DialogActionFeedback.SetReason(_filter, InteractionBlockedReason);
        DialogActionFeedback.SetReason(_selectAll, () => InteractionBlockedReason() ??
            (!CanSelectPreview ? PreviewContextBlockedReason() : ProductStrings.Get(IsRecycle && _sourceData?.Candidates.Count == 0
                ? "Recycle.Empty" : "Import.NoSelectableItems")));
        DialogActionFeedback.SetReason(_primary, PrimaryBlockedReason);
        DialogActionFeedback.SetReason(_cancel, InteractionBlockedReason);
    }

    private string? InteractionBlockedReason() => _adding
        ? ProductStrings.Get(IsRecycle ? "Editor.PendingOperation" : Mode == ImportPageMode.Export ? "Import.Exporting" : "Import.Adding")
        : _closed || _dismissRequested || _readsSuspended || _picking ? ProductStrings.Get("Editor.PendingOperation") : null;

    private string OptionBlockedReason() => ProductStrings.Get(Mode == ImportPageMode.Export
        ? "Import.Option.ImportOnly" : "Import.Option.RecordedAttributes");

    private string PreviewContextBlockedReason()
    {
        if (_context is not null && !_contextCurrent(_context)) return ProductStrings.Get("Import.SourceChanged");
        if (_error is { Length: > 0 }) return _error;
        if (SourceKind == ImportPageSourceKind.WallPackage && string.IsNullOrWhiteSpace(_packagePath))
            return ProductStrings.Get("Import.Path.Empty");
        if (_reading || _preparing || _sourceData?.Refreshing == true) return ProductStrings.Get("Import.Updating");
        return _sourceData?.ErrorCode is { } error ? ErrorText(error) : ProductStrings.Get("Import.SourceUnavailable");
    }

    private string PreviewBlockedReason(CandidateRow row)
    {
        if (InteractionBlockedReason() is { } busy) return busy;
        if (!CanSelectPreview) return PreviewContextBlockedReason();
        if (_sourceData?.StartMenuSources.TryGetValue(row.Candidate.SelectionKey, out var source) == true && source.Stale)
            return ProductStrings.Get("Import.Stale");
        if (row.Candidate.ErrorCode is { } error) return ErrorText(error);
        if (row.Candidate.Source.Member is SearchMember && !CanSelectCandidate(row.Candidate))
            return ProductStrings.Get("Search.Duplicate");
        if (row.Candidate.FilterReason != ImportFilterReason.None) return FilterText(row.Candidate.FilterReason);
        return ProductStrings.Get("Import.NoSelectableItems");
    }

    private string PrimaryBlockedReason()
    {
        if (InteractionBlockedReason() is { } busy) return busy;
        if (!CanSelectPreview) return PreviewContextBlockedReason();
        if (_reading || _preparing || _sourceData?.Refreshing == true || !_prepared)
            return _error ?? ProductStrings.Get("Import.Updating");
        if (Mode == ImportPageMode.Export && string.IsNullOrWhiteSpace(_exportPath))
            return ProductStrings.Get("Import.Path.ExportEmpty");
        if (IsRecycle && _restoreRecycled is null) return ProductStrings.Get("Import.SourceUnavailable");
        return ProductStrings.Get("Import.SelectionEmpty");
    }

    private void ShowFeedback(string message) => _feedback.Show(message, transient: true, renew: true, kind: FeedbackKind.Failure);

    private void ShowSourceChanged()
    {
        var message = ProductStrings.Get("Import.SourceChanged");
        if (_error == message) _error = null;
        ShowFeedback(message);
    }

    private void UpdateStatus()
    {
        var stats = _projection?.Statistics;
        var counts = new int[14];
        counts[0] = stats?.AcquiredCount ?? _sourceData?.Scanned ?? 0;
        counts[1] = stats?.FilteredCount ?? 0; counts[2] = stats?.CandidateCount ?? 0;
        counts[3] = _projection?.Candidates.Count(IsSelected) ?? 0;
        ImportTargetKind[] kinds = [ImportTargetKind.SystemFeature, ImportTargetKind.Program, ImportTargetKind.File, ImportTargetKind.Folder,
            ImportTargetKind.WebLink, ImportTargetKind.ProtocolLink, ImportTargetKind.Component];
        for (var index = 0; index < kinds.Length; index++) counts[index + 4] = stats?.ContentCounts.GetValueOrDefault(kinds[index]) ?? 0;
        ImportFilterReason[] reasons = [ImportFilterReason.DuplicateTarget, ImportFilterReason.MissingTarget, ImportFilterReason.NonPrimaryEntry];
        for (var index = 0; index < reasons.Length; index++) counts[index + 11] = stats?.PrimaryFilterCounts.GetValueOrDefault(reasons[index]) ?? 0;
        for (var index = 0; index < counts.Length; index++)
        {
            _numbers[index].Text = counts[index].ToString(System.Globalization.CultureInfo.CurrentCulture);
            AutomationProperties.SetName(_numbers[index], ProductStrings.Get(StatisticLabels[index]) + ": " + _numbers[index].Text);
        }
        UpdateStatisticLayout();
        var waiting = _adding
            ? ProductStrings.Get(IsRecycle ? "Settings.Saving" : Mode == ImportPageMode.Export ? "Import.Exporting" : "Import.Adding")
            : _reading || _preparing || _sourceData?.Refreshing == true ? ProductStrings.Get("Import.Updating")
            : _sourceData?.IconPreparing == true ? ProductStrings.Get("Import.PreparingImages") : null;
        if (waiting is not null)
        {
            SetStatus(waiting, FeedbackKind.Waiting);
            return;
        }
        var messages = new List<string>();
        if (_error is not null) messages.Add(_error);
        if (_sourceData is { } source && (source.ReadErrors != 0 || source.Skipped != 0)) messages.Add(string.Format(ProductStrings.Get("Import.ReadErrors"), source.ReadErrors, source.Skipped));
        if (_sourceData?.ErrorCode is { } error) messages.Add(ErrorText(error));
        if (IsRecycle && !_reading && !_preparing && _sourceData?.Candidates.Count == 0) messages.Add(ProductStrings.Get("Recycle.Empty"));
        if (_plan is { Status: ImportPlanStatus.Rejected } rejected)
            messages.Add(ProductStrings.Get(rejected.Detail switch
            {
                "PACKAGE_HEIGHT_LIMIT" => "Import.LayoutHeight",
                "PACKAGE_WIDTH_LIMIT" => "Import.LayoutWidth",
                "SEARCH_DUPLICATE" => "Search.Duplicate",
                "LAYOUT_LOCKED" or "LAYOUT_LOCKED_NO_SPACE" => "Wall.LayoutLocked",
                _ => "Import.LayoutRejected",
            }));
        var message = string.Join("\n", messages);
        SetStatus(message, _error is not null || _sourceData?.ErrorCode is not null ||
            _plan is { Status: ImportPlanStatus.Rejected } ? FeedbackKind.Failure : FeedbackKind.Information);
    }

    private void SetStatus(string message, FeedbackKind kind)
    {
        if (_statusState == (message, kind)) return;
        _statusState = (message, kind);
        _status.Show(message, kind: kind);
    }

    public bool HasUnsavedDraft => false;
    public string? TrySaveNow() => ProductStrings.Get("Import.Confirm");
    public void DiscardDraft() { _selected.Clear(); UpdateSelectionFeedback(); }
    public Task<ExitDecision> ConfirmExitAsync() => Task.FromResult(ExitDecision.DiscardAndExit);
    public async Task WaitForPendingAsync()
    {
        _readsSuspended = true;
        OwnedDialogWindow.CancelConfirmation(_dialog);
        CancelPicker(); _catalogRequest?.Cancel(); _pageRequest?.Cancel(); _preparationRequest?.Cancel(); _operationRequest?.Cancel(); CancelPreview();
        await _addTask; await DrainOperationsAsync(includePreview: false);
    }
    private async Task DrainOperationsAsync(bool includePreview = true)
    {
        while (true)
        {
            var pending = _pendingOperations
                .Where(task => !task.IsCompleted && (includePreview || !_previewOperations.Contains(task)))
                .ToArray();
            if (pending.Length == 0) return;
            try { await Task.WhenAll(pending); } catch (OperationCanceledException) { }
        }
    }

    private static async Task<T> DetachOnCancelAsync<T>(Task<T> task, CancellationToken token)
    {
        try
        {
            return await task.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = task.ContinueWith(static completed => _ = completed.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<bool> RunDetachablePreviewCheckAsync(Func<bool> check, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var work = Task.Run(() =>
        {
            try { return (Value: check(), Exception: (ExceptionDispatchInfo?)null); }
            catch (Exception ex) { return (Value: false, Exception: ExceptionDispatchInfo.Capture(ex)); }
        });
        var outcome = await work.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        outcome.Exception?.Throw();
        return outcome.Value;
    }

    private static async Task<T> DetachPackageReadAsync<T>(PackagePreviewSource packageSource, Func<Task<T>> start,
        CancellationToken token, SemaphoreSlim? releaseGate = null)
    {
        packageSource.Enter();
        Task<T> task;
        try
        {
            task = start();
        }
        catch
        {
            releaseGate?.Release();
            packageSource.Release();
            throw;
        }
        try
        {
            var result = await task.WaitAsync(token);
            releaseGate?.Release();
            packageSource.Release();
            return result;
        }
        catch
        {
            _ = task.ContinueWith(static (completed, state) =>
            {
                _ = completed.Exception;
                var (source, gate) = ((PackagePreviewSource, SemaphoreSlim?))state!;
                gate?.Release();
                source.Release();
            }, (packageSource, releaseGate), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }
    public void Close() => RequestDismiss();
    public void RequestDismiss()
    {
        if (_closed) return;
        _dismissRequested = true;
        OwnedDialogWindow.CancelConfirmation(_dialog);
        CancelPicker(); _pageRequest?.Cancel(); _preparationRequest?.Cancel(); _operationRequest?.Cancel(); CancelPreview(); UpdateAvailability();
        if (!_adding && !_picking) FinishDismiss();
    }
    private void FinishDismiss() { StopRequests(); _dialog.Hide(); }
    private void StopRequests()
    {
        if (_closed) return;
        _closed = true; _clockTimer.Stop(); CancelPicker(); _lifetime.Cancel(); _pageRequest?.Cancel(); _preparationRequest?.Cancel(); _operationRequest?.Cancel(); CancelPreview();
        _status.Clear(); _feedback.Clear(); _galleryFeedback.Clear();
        if (_previewRoot is not null) _previewRoot.Changed -= OnPreviewRootChanged;
        _catalog.Changed -= _catalogChanged; ClearPreview(); ClearFrameCache();
        _sourceData = null; _projection = _previewProjection = null; _projectedCandidates = null;
        _context = null; _plan = null; _projectedContext = null;
        _candidateByKey.Clear(); _selected.Clear(); _recognizedTargets.Clear();
        _recognitionProjection = null; _recognitionContext = null; _recognitionFacts = null;
    }

    public void RefreshStrings()
    {
        if (!_exportPathPicked && !string.IsNullOrWhiteSpace(_initialExportDirectory))
            _exportPath = Path.Combine(_initialExportDirectory, DefaultExportFileName());
        _refreshingStrings = true;
        try
        {
            var source = _source.SelectedIndex; var position = _position.SelectedIndex;
            _mode.SetItems([ProductStrings.Get("Import.Mode.Import"), ProductStrings.Get("Import.Mode.Export")],
                showLabels: true, notifyOnReselect: false);
            Id(_mode.Children[0], "mode-import"); Id(_mode.Children[1], "mode-export");
            _source.Items.Clear();
            for (var index = 0; index < SourceLabels.Length; index++)
            {
                var kind = SourceKinds[index];
                var item = new ComboBoxItem { Content = ProductStrings.Get(SourceLabels[index]) };
                DialogActionFeedback.SetReason(item, () => InteractionBlockedReason() ?? ProductStrings.Get(
                    kind == ImportPageSourceKind.CurrentWall ? "Import.Source.ExportOnly" : "Import.Source.ImportOnly"));
                _source.Items.Add(item);
            }
            _source.SelectedIndex = Mode == ImportPageMode.Export ? Array.IndexOf(SourceKinds, ImportPageSourceKind.CurrentWall) :
                source >= 0 && source < SourceKinds.Length ? source : _lastImportSource;
            _position.SetItems([ProductStrings.Get("Import.Position.Head"), ProductStrings.Get("Import.Position.Tail")],
                showLabels: true, notifyOnReselect: false);
            Id(_position.Children[0], "position-head"); Id(_position.Children[1], "position-tail");
            _position.SelectedIndex = position == 0 ? 0 : 1;
            foreach (var button in _mode.Children.OfType<ToggleButton>())
                DialogActionFeedback.SetReason(button, InteractionBlockedReason);
            foreach (var button in _position.Children.OfType<ToggleButton>())
                DialogActionFeedback.SetReason(button, () => InteractionBlockedReason() ?? OptionBlockedReason());
        }
        finally { _refreshingStrings = false; }
        string[] labels = ["Import.Mode", "Import.Source", "Import.Path", "Import.AutoFilter", "Import.RecognizeGroups", "Import.DefaultTileSize", "Import.Position", "Import.SelectAll",
            "Import.ExportUserSettings", "Import.ImportUserSettings", "Import.ExportGalleries", "Import.ExportTileLinks", "Import.Filter"];
        for (var index = 0; index < labels.Length; index++) _optionLabels[index].Text = ProductStrings.Get(labels[index]);
        _exportTileLinksHint.Text = ProductStrings.Get("Import.ExportTileLinksHint");
        AutomationProperties.SetName(_exportTileLinks, ProductStrings.Get("Import.ExportTileLinks"));
        AutomationProperties.SetHelpText(_exportTileLinks, _exportTileLinksHint.Text);
        AutomationProperties.SetName(_exportSettings, ProductStrings.Get("Import.ExportUserSettings"));
        AutomationProperties.SetName(_importSettings, ProductStrings.Get("Import.ImportUserSettings"));
        AutomationProperties.SetName(_exportGalleries, ProductStrings.Get("Import.ExportGalleries"));
        for (var index = 0; index < StatisticLabels.Length; index++) _numberLabels[index].Text = ProductStrings.Get(StatisticLabels[index]);
        _filter.PlaceholderText = ProductStrings.Get("Import.Filter.Placeholder");
        _selectAll.Content = "";
        OwnedDialogWindow.SetPageName(_dialog, ProductStrings.Get("Import.Title"));
        ActionIcon.Set(_cancel, ProductStrings.Get("Common.Cancel"), ActionIcon.Cancel);
        ActionIcon.SetIcon(_chooseFile, ProductStrings.Get("Import.ChoosePath"), ActionIcon.OpenFolderHorizontal);
        ActionIcon.SetIcon(_small, ProductStrings.Get("Import.Small"), ActionIcon.PresetSmall);
        ActionIcon.SetIcon(_medium, ProductStrings.Get("Import.Medium"), ActionIcon.PresetMedium);
        _small.IsChecked = _tileSize == 1; _medium.IsChecked = _tileSize == 2;
        if (_shown && !_adding) RefreshPreview(force: true);
        UpdateAvailability(); UpdateStatus();
    }

    private string DefaultExportFileName() => string.Format(CultureInfo.InvariantCulture,
        ProductStrings.Get("Import.ExportFileNameFormat"), _exportFileTimestamp) + ".zip";

    private static string FilterText(ImportFilterReason reason) => ProductStrings.Get("Import.FilterReason." + reason);
    private static string ErrorText(string code) => ProductStrings.Get(code switch
    {
        "InvalidTarget" => "Import.InvalidTarget", "UnsupportedProtocol" => "Import.UnsupportedProtocol",
        "SourceNotApplicable" => "Import.SourceNotApplicable",
        "SEARCH_DUPLICATE" => "Search.Duplicate",
        "SourceChanged" => "Import.SourceChanged", "SourceTooLarge" => "Import.SourceTooLarge", "UnsafeSource" => "Import.UnsafeSource",
        "INVALID_SOURCE_GEOMETRY" or "MEMBER_SIZE_LIMIT" or "SOURCE_LAYOUT_LIMIT" => "Import.LayoutRejected",
        "CacheInvalid" or "CacheWriteFailed" => "Import.CacheUnavailable", "RefreshFailed" => "Import.RefreshFailed", _ => "Import.SourceUnavailable",
    });
    private void AddOption(StackPanel cardRows, int index, FrameworkElement value)
    {
        var row = VisualStyles.FormRow(_optionLabels[index], value, labelWidth: 92, gap: 8, stackBelow: 286);
        cardRows.Children.Add(row);
        if (!_showUnavailableControls && value != _exportTileLinksRow && value != _exportSettings && value != _importSettings && value != _exportGalleries)
            UnavailableControls.WatchRow(row, value);
    }
    private static TextBlock Label() => new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private void UpdateStatisticLayout()
    {
        const double numberFontSize = 14, cardGap = 4, cardBorderAndMargin = 6;
        var numberSample = _numbers[0];
        var numberText = numberSample.Text;
        numberSample.Text = "000";
        numberSample.FontSize = numberFontSize;
        numberSample.Width = double.NaN;
        numberSample.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var numberWidth = Math.Ceiling(numberSample.DesiredSize.Width);
        var numberHeight = Math.Ceiling(numberSample.DesiredSize.Height);
        numberSample.Text = numberText;

        var labelSample = _numberLabels[0];
        var labelText = labelSample.Text;
        // Ten half-width characters are approximately five Chinese characters.
        labelSample.Text = "中中中中中";
        labelSample.Width = double.NaN;
        labelSample.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var labelWidth = Math.Ceiling(labelSample.DesiredSize.Width);
        labelSample.Text = labelText;
        var labelHeight = 0d;
        foreach (var label in _numberLabels)
        {
            label.Width = labelWidth;
            label.Measure(new Windows.Foundation.Size(labelWidth, double.PositiveInfinity));
            labelHeight = Math.Max(labelHeight, Math.Ceiling(label.DesiredSize.Height));
        }

        var cardWidth = numberWidth + labelWidth + 4 + 4 + 2;
        var cardHeight = Math.Ceiling(Math.Max(numberHeight, labelHeight) + cardBorderAndMargin);
        foreach (var number in _numbers)
        {
            number.Width = double.NaN;
            number.FontSize = numberFontSize;
            number.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            if (number.Text.Length > 3 && number.DesiredSize.Width > 0)
            {
                var size = Math.Max(6, numberFontSize * Math.Min(3d / number.Text.Length, numberWidth / number.DesiredSize.Width));
                number.FontSize = size;
                number.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                while (number.DesiredSize.Width > numberWidth && number.FontSize > 6)
                {
                    number.FontSize = Math.Max(6, number.FontSize - .5);
                    number.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                }
            }
            number.Width = numberWidth;
        }
        foreach (var label in _numberLabels) label.Width = labelWidth;

        // The requested default viewport shows exactly four whole cards.
        // On a narrower work area, use only whole columns and wrap within each of the three groups.
        var desiredContentWidth = cardWidth * 4 + cardGap * 3;
        var contentWidth = Math.Clamp(_rightWidth - 24, cardWidth, desiredContentWidth);
        var key = string.Join("\n", _numberLabels.Select(label => label.Text)) +
            $"\n{numberWidth}:{numberHeight}:{labelWidth}:{labelHeight}:{contentWidth}:{cardHeight}";
        if (_statisticLayoutKey == key) return;
        _statisticLayoutKey = key;
        foreach (var cell in _statisticCells) { cell.Width = cardWidth; cell.Height = cardHeight; }
        _statistics.Width = contentWidth;
        var columns = Math.Clamp((int)Math.Floor((contentWidth + cardGap) / (cardWidth + cardGap)), 1, 4);
        int[] groupCounts = [4, 7, 3];
        int[] starts = [0, 4, 11];
        for (var groupIndex = 0; groupIndex < _statisticRows.Length; groupIndex++)
        {
            var rowCount = (groupCounts[groupIndex] + columns - 1) / columns;
            _statisticRows[groupIndex].RowDefinitions.Clear();
            for (var row = 0; row < rowCount; row++)
                _statisticRows[groupIndex].RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var index = 0; index < groupCounts[groupIndex]; index++)
            {
                Grid.SetRow(_statisticCells[starts[groupIndex] + index], index / columns);
                Grid.SetColumn(_statisticCells[starts[groupIndex] + index], index % columns);
            }
        }
    }

    private sealed class PackagePreviewSource(WallPackageReader reader, WallPackagePreview preview, CancellationToken parent)
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(parent);
        private Task<WallPackageImport>? _import;
        private int _users;
        private bool _retired, _disposed;
        internal SemaphoreSlim ReadGate { get; } = new(1, 1);
        internal void Enter() { lock (_gate) _users++; }
        internal Task<WallPackageImport> OpenAsync()
        {
            lock (_gate)
            {
                if (_import is { IsFaulted: true } or { IsCanceled: true }) _import = null;
                return _import ??= reader.OpenImportAsync(preview, _lifetime.Token);
            }
        }
        internal void Release()
        {
            WallPackageImport? toDispose = null;
            var disposeHandles = false;
            lock (_gate)
            {
                _users--;
                TryPrepareDisposeLocked(out toDispose, out disposeHandles);
            }
            FinishDispose(toDispose, disposeHandles);
        }
        internal void Retire()
        {
            WallPackageImport? toDispose = null;
            var disposeHandles = false;
            lock (_gate)
            {
                _retired = true;
                _lifetime.Cancel();
                TryPrepareDisposeLocked(out toDispose, out disposeHandles);
            }
            FinishDispose(toDispose, disposeHandles);
        }
        private void TryPrepareDisposeLocked(out WallPackageImport? toDispose, out bool disposeHandles)
        {
            toDispose = null;
            disposeHandles = false;
            if (!_retired || _users != 0 || _disposed) return;
            _disposed = true;
            if (_import?.IsCompletedSuccessfully == true) toDispose = _import.Result;
            disposeHandles = true;
        }
        private void FinishDispose(WallPackageImport? toDispose, bool disposeHandles)
        {
            toDispose?.Dispose();
            if (!disposeHandles) return;
            ReadGate.Dispose();
            _lifetime.Dispose();
        }
    }
    private static void Id(DependencyObject element, string id) => AutomationProperties.SetAutomationId(element, "import-" + id);
    private sealed record PreviewItem(string Key, DipRect Bounds, StartGroup? Group, WallMember? Member, ImportProjectedCandidate? Candidate);
    private sealed record PreviewImageDescriptor(string WorkKey, string SourceFact, ImportProjectedCandidate Projected,
        PreviewItem Item, ImportSourceCandidate SourceCandidate, ImportPageSource Source, WallSettings Settings,
        int Width, int Height, double DpiScale, bool InferTarget);
    private sealed class PreviewImageWork(PreviewImageDescriptor descriptor, CancellationTokenSource request)
    {
        public PreviewImageDescriptor Descriptor { get; } = descriptor;
        public CancellationTokenSource Request { get; } = request;
        public LinkedListNode<PreviewImageWork>? QueueNode { get; set; }
        public bool IsRunning { get; set; }
        public string Stage { get; set; } = "queued";
        public bool DetailTraceEnabled { get; } = Environment.GetEnvironmentVariable("TILEWALL_PERF_DETAIL") == "1";
        public long QueuedAt { get; set; }
        public long StartedAt { get; set; }
        public double PreparationElapsedMs { get; set; }
        public long FirstIconStartedAt { get; set; }
        public double? FirstIconElapsedMs { get; set; }
        public PuzzleFrameResult? FirstIconResult { get; set; }
        public long SecondContentStartedAt { get; set; }
        public string? SecondContentInput { get; set; }
        public double? SecondContentElapsedMs { get; set; }
        public PuzzleFrameResult? SecondContentResult { get; set; }
    }
    private sealed record PreviewImageLoadResult(string FrameKey, WallMember Member, PuzzleFrame? Frame,
        PuzzleFrameResult? ImageResult, bool ReusedCachedFrame, bool TargetRecognized, string? AutomaticCachePath)
    {
        internal string? SourceDiagnostic { get; init; }
    }
    private sealed record PreviewImageCompletion(string SourceKey, string? FrameKey, PreviewImageOutcome Outcome,
        bool FrameRetained, bool PreparedOffscreen, string? MissingGalleryPath = null, string? SourceDiagnostic = null,
        MemberImageDisplay? AutomaticDisplay = null);
    private sealed record PreviewTargetInference(string SourceFact, TargetImageSourceResult? Result);
    private enum PreviewImageOutcome { Frame, NoImageOrFallback, Failed }
    private sealed class CandidateRow(ImportProjectedCandidate candidate, WallMember member, MemberTile tile,
        RoutedEventHandler changed)
    {
        public ImportProjectedCandidate Candidate { get; set; } = candidate;
        public WallMember Member { get; set; } = member;
        public MemberTile Tile { get; } = tile;
        public ToggleButton Toggle => Tile.Toggle!;
        public RoutedEventHandler Changed { get; } = changed;
        public DipRect Bounds { get; set; }
        public string? ImageKey { get; set; }
        public string? RequestKey { get; set; }
        public string? ShellPreviewKey { get; set; }
        public bool ShowingShellPreview { get; set; }
        public string IconStamp { get; set; } = "";
        public string? GalleryWarning { get; set; }
        public bool GalleryWarningDismissed { get; set; }
    }
}
