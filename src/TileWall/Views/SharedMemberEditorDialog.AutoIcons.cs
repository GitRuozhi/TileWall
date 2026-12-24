using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using TileWall.Core.Imaging;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Shell.Interop;

namespace TileWall.Views;

internal sealed partial class SharedMemberEditorDialog
{
    private const string SlotDark = "dark";
    private const string SlotLight = AppearanceVariantKeys.Light;
    private const string SlotRecycleEmpty = "recycle-empty";
    private const string SlotRecycleFull = "recycle-full";

    private static readonly ResponsiveAppearanceMode[] ResponsiveModes =
    [
        ResponsiveAppearanceMode.Auto,
        ResponsiveAppearanceMode.None,
        ResponsiveAppearanceMode.LightAndDark,
    ];

    private static readonly IconSourcePreference[] IconSources =
    [
        IconSourcePreference.Auto,
        IconSourcePreference.None,
        IconSourcePreference.Shortcut,
        IconSourcePreference.Package,
        IconSourcePreference.Executable,
        IconSourcePreference.Shell,
        IconSourcePreference.Bundled,
    ];

    private readonly ToggleSwitch _autoAppearanceSwitch = new()
    {
        OnContent = string.Empty,
        OffContent = string.Empty,
        MinWidth = 0,
        Padding = new Thickness(0),
        Margin = new Thickness(0),
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Left,
        IsDoubleTapEnabled = false,
    };
    private readonly ComboBox _responsiveModeBox = new() { Width = FourIconGroupWidth, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _iconSourceBox = new() { Width = FourIconGroupWidth, HorizontalAlignment = HorizontalAlignment.Left };

    private Border _appearanceCard = null!;
    private FrameworkElement _autoAppearanceRow = null!;
    private FrameworkElement _responsiveModeRow = null!;
    private FrameworkElement _iconSourceRow = null!;
    private Grid _appearanceLockedHost = null!;
    private StackPanel _appearanceLockedContent = null!;
    private Border _appearanceGuardOverlay = null!;
    private Popup? _transparencyPopup;
    private TextBlock? _transparencyPopupLabel;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _transparencyPopupHideTimer;
    private bool _overTransparencyInput, _overTransparencyPopup, _draggingTransparencySlider;

    private bool _autoExitArmed;
    private string? _selectedAppearanceSlot;
    private PuzzleFrame? _lightFrame;
    private PuzzleFrame? _recycleEmptyFrame;
    private PuzzleFrame? _recycleFullFrame;
    private PreparedAutomaticIconSeries? _recycleEmptySeries;
    private PreparedAutomaticIconSeries? _recycleFullSeries;
    private PreparedAutomaticIconSeries? _probedAutomaticSeries;
    private CancellationTokenSource? _secondaryPreviewRequest;
    private CancellationTokenSource? _iconSourceProbeRequest;
    private CancellationTokenSource? _autoSeriesProbeRequest;
    private IReadOnlySet<IconSourcePreference>? _availableIconSources;
    private string? _availableIconSourcesKey;
    private string? _autoSeriesProbeKey;
    private bool _probingIconSources;

    private bool EffectiveDialogThemeDark => (EmbeddedContent?.ActualTheme ?? _dialog.ActualTheme) != ElementTheme.Light;

    private bool IsAutoAppearanceActive => _draft is TileMember && MemberPresentationRules.IsAutoAppearance(_draft);

    private bool IsAutoAppearanceLocked => IsAutoAppearanceActive && !_embedded;

    private bool IsRecycleBinResponsiveTarget =>
        _draft is TileMember &&
        _draft.Images.Kind == MemberImageSourceKind.Automatic &&
        _draft.Images.ResponsiveMode == ResponsiveAppearanceMode.Auto &&
        _draft.Images.IconSource is IconSourcePreference.Auto or IconSourcePreference.Shell &&
        SystemRecycleBin.IsIdentity(_draft.TargetInput);

    private bool CanUseProbedAutomaticSeries =>
        _probedAutomaticSeries is not null &&
        _preparedAutomaticSeries is null &&
        _draft is TileMember &&
        _draft.ResourceOrigin == MemberResourceOrigin.Local &&
        _draft.Images.Kind == MemberImageSourceKind.Automatic &&
        _draft.Images.ResponsiveMode == ResponsiveAppearanceMode.Auto &&
        _draft.Images.IconSource == IconSourcePreference.Auto;

    private AutomaticIconSeries? EffectiveAutomaticSeries() =>
        CanUseProbedAutomaticSeries
            ? _probedAutomaticSeries!.Series
            : _draft.Images.IconSeries ?? _preparedAutomaticSeries?.Series;

    private FollowedIconSource? EffectiveAutomaticFollowedIcon() =>
        CanUseProbedAutomaticSeries
            ? _probedAutomaticSeries!.FollowedIcon ?? _draft.Images.FollowedIcon
            : _draft.Images.FollowedIcon ?? _preparedAutomaticSeries?.FollowedIcon;

    private bool HasAutomaticLightThemeVariant
    {
        get
        {
            if (_draft is not TileMember || _draft.Images.Kind != MemberImageSourceKind.Automatic) return false;
            var series = EffectiveAutomaticSeries();
            if (series is null) return false;
            return series.LightFrames is { Count: > 0 } ||
                   _draft.ResourceOrigin == MemberResourceOrigin.Local && _images.HasBundledLightVariant(series.Identity);
        }
    }

    private bool HasManualLightVariant =>
        _draft is TileMember &&
        _draft.Images.GetVariant(SlotLight) is { } variant &&
        (!string.IsNullOrWhiteSpace(variant.BackgroundColor) ||
         !string.IsNullOrWhiteSpace(variant.Path) ||
         variant.Media is not null);

    private bool IsDualThemePreviewActive =>
        _draft is TileMember &&
        (_draft.Images.ResponsiveMode == ResponsiveAppearanceMode.LightAndDark ||
         _draft.Images.ResponsiveMode == ResponsiveAppearanceMode.Auto &&
         (HasAutomaticLightThemeVariant || HasManualLightVariant));

    private bool CanSelectAppearanceSlot =>
        !IsAutoAppearanceLocked && IsDualThemePreviewActive;

    private bool IsEditingLightSlot =>
        ActiveAppearanceSlotKey() == SlotLight;

    private bool IsEditingDarkSlotOnly =>
        ActiveAppearanceSlotKey() == SlotDark;

    private bool CurrentPreviewDarkTheme =>
        IsDualThemePreviewActive
            ? ActiveAppearanceSlotKey() != SlotLight
            : EffectiveDialogThemeDark;

    private bool EffectivePreviewDarkTheme => !_draft.Images.IsResponsiveEnabled || CurrentPreviewDarkTheme;

    private string? ActiveAppearanceSlotKey() =>
        CanSelectAppearanceSlot && _selectedAppearanceSlot is SlotDark or SlotLight
            ? _selectedAppearanceSlot
            : null;

    private Border BuildAppearanceCard(FrameworkElement imageFitControl, FrameworkElement foregroundControl,
        FrameworkElement backgroundControl, bool includeMaterialRows)
    {
        var topForm = Form();
        AddRow(topForm, "Editor.AutoAppearance", _autoAppearanceSwitch, watchAvailability: false);
        _autoAppearanceRow = topForm;

        _appearanceLockedContent = Form();
        if (includeMaterialRows)
        {
            AddRow(_appearanceLockedContent, "Editor.ImageFit", imageFitControl, watchAvailability: false);
            AddRow(_appearanceLockedContent, "Editor.Foreground", foregroundControl, watchAvailability: false);
            AddRow(_appearanceLockedContent, "Tile.Background", backgroundControl, watchAvailability: false);
            _responsiveModeRow = AddRow(_appearanceLockedContent, "Editor.ResponsiveMode", _responsiveModeBox, watchAvailability: false);
            _iconSourceRow = AddRow(_appearanceLockedContent, "Editor.IconSource", _iconSourceBox, watchAvailability: false);
        }
        else
        {
            _responsiveModeRow = AddRow(_appearanceLockedContent, "Editor.ResponsiveMode", _responsiveModeBox, watchAvailability: false);
            _iconSourceRow = AddRow(_appearanceLockedContent, "Editor.IconSource", _iconSourceBox, watchAvailability: false);
        }

        _appearanceGuardOverlay = CreateAutoGuardOverlay("auto-guard-appearance");
        _appearanceLockedHost = new Grid();
        _appearanceLockedHost.Children.Add(_appearanceLockedContent);
        _appearanceLockedHost.Children.Add(_appearanceGuardOverlay);

        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(topForm);
        body.Children.Add(_appearanceLockedHost);

        Id(_autoAppearanceSwitch, "auto-appearance");
        Id(_responsiveModeBox, "responsive-mode");
        Id(_iconSourceBox, "icon-source");

        _autoAppearanceSwitch.Toggled += (_, _) =>
        {
            if (_refreshing || _saving || _pickerBusy) return;
            _autoExitArmed = false;
            if (_autoAppearanceSwitch.IsOn) RunFieldInput(EnterAutoAppearanceAsync());
            else ExitAutoAppearance();
        };

        _responsiveModeBox.SelectionChanged += (_, _) =>
        {
            if (_refreshing || _saving || _pickerBusy || _responsiveModeBox.SelectedIndex < 0) return;
            if (!EnsureManualAppearanceOrPrompt()) { RefreshAppearanceCard(); return; }
            var mode = ResponsiveModes[_responsiveModeBox.SelectedIndex];
            ApplyResponsiveMode(mode);
        };

        _iconSourceBox.SelectionChanged += (_, _) =>
        {
            if (_refreshing || _saving || _pickerBusy || _iconSourceBox.SelectedIndex < 0) return;
            if (!EnsureManualAppearanceOrPrompt()) { RefreshAppearanceCard(); return; }
            var source = IconSources[_iconSourceBox.SelectedIndex];
            RunFieldInput(ApplyIconSourceAsync(source));
        };

        var card = VisualStyles.Card(body);
        Id(card, "appearance-card");
        _appearanceCard = card;
        return card;
    }

    private FrameworkElement BuildHoverTransparencyControl()
    {
        _transparency.Width = 152;
        _transparency.MaxWidth = 152;
        _transparency.HorizontalAlignment = HorizontalAlignment.Stretch;

        var label = _transparencyPopupLabel = (TextBlock)XamlReader.Load("""
            <TextBlock xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                FontSize="12" Foreground="{ThemeResource TileWallSecondaryTextBrush}" />
            """);
        label.Text = T("Editor.Opacity");
        var popupBody = new StackPanel { Spacing = 2 };
        popupBody.Children.Add(label);
        popupBody.Children.Add(_transparency);

        var popupCard = (Border)XamlReader.Load("""
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                Padding="10,6" BorderThickness="1"
                Background="{ThemeResource TileWallSurfaceBrush}"
                BorderBrush="{ThemeResource TileWallFloatingStrokeBrush}" />
            """);
        popupCard.Child = popupBody;
        VisualStyles.TrackChrome(popupCard, rounded => popupCard.CornerRadius = new CornerRadius(rounded ? 6 : 0));

        // Transparent bottom padding bridges the small gap between the slider card
        // and the NumberBox so moving upward onto the slider does not trigger close.
        var popupOuter = new Border
        {
            Padding = new Thickness(0, 0, 0, 6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = popupCard,
        };
        var popup = _transparencyPopup = new Popup
        {
            Child = popupOuter,
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true,
            DesiredPlacement = PopupPlacementMode.Top,
        };

        var inputHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        inputHost.Children.Add(_transparencyInput);
        inputHost.Children.Add(new TextBlock { Text = "%", VerticalAlignment = VerticalAlignment.Center });

        void OpenPopup()
        {
            if (_closed || _previewClosing || IsAutoAppearanceLocked || !_transparencyInput.IsEnabled ||
                _transparencyInput.XamlRoot is not { } root)
                return;
            _transparencyPopupHideTimer?.Stop();
            Views.Feedback.HoverTip.Dismiss(_transparencyInput);
            popupCard.RequestedTheme = _transparencyInput.ActualTheme;
            if (popup.XamlRoot is null) popup.XamlRoot = root;
            popup.PlacementTarget = _transparencyInput;
            if (!popup.IsOpen) popup.IsOpen = true;
        }

        void ScheduleClose()
        {
            if (_overTransparencyInput || _overTransparencyPopup || _draggingTransparencySlider) return;
            if (!popup.IsOpen) return;
            if (_transparencyPopupHideTimer is null && inputHost.DispatcherQueue is { } queue)
            {
                _transparencyPopupHideTimer = queue.CreateTimer();
                _transparencyPopupHideTimer.Interval = TimeSpan.FromMilliseconds(220);
                _transparencyPopupHideTimer.IsRepeating = false;
                _transparencyPopupHideTimer.Tick += (_, _) =>
                {
                    if (!_overTransparencyInput && !_overTransparencyPopup && !_draggingTransparencySlider)
                        popup.IsOpen = false;
                };
            }
            if (_transparencyPopupHideTimer is { } timer) timer.Start();
            else popup.IsOpen = false;
        }

        inputHost.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) =>
        {
            _overTransparencyInput = true;
            OpenPopup();
        }), true);
        inputHost.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, _) =>
        {
            _overTransparencyInput = true;
            if (!popup.IsOpen) OpenPopup();
        }), true);
        inputHost.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            _overTransparencyInput = false;
            ScheduleClose();
        }), true);
        inputHost.Unloaded += (_, _) => CloseTransparencyPopup();

        popupOuter.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) =>
        {
            _overTransparencyPopup = true;
            _transparencyPopupHideTimer?.Stop();
        }), true);
        popupOuter.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, _) =>
        {
            _overTransparencyPopup = true;
            _transparencyPopupHideTimer?.Stop();
        }), true);
        popupOuter.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            _overTransparencyPopup = false;
            ScheduleClose();
        }), true);

        _transparency.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            _draggingTransparencySlider = true;
            _transparencyPopupHideTimer?.Stop();
        }), true);
        _transparency.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            _draggingTransparencySlider = false;
            ScheduleClose();
        }), true);
        _transparency.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            _draggingTransparencySlider = false;
            ScheduleClose();
        }), true);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(_resetTransparency);
        row.Children.Add(inputHost);
        return row;
    }

    private void CloseTransparencyPopup()
    {
        _transparencyPopupHideTimer?.Stop();
        _overTransparencyInput = false;
        _overTransparencyPopup = false;
        _draggingTransparencySlider = false;
        if (_transparencyPopup is { IsOpen: true } popup)
            popup.IsOpen = false;
    }

    private Border CreateAutoGuardOverlay(string id)
    {
        var overlay = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Visibility = Visibility.Collapsed,
        };
        Id(overlay, id);
        overlay.PointerPressed += (_, e) =>
        {
            if (!IsAutoAppearanceLocked) return;
            e.Handled = true;
            HandleLockedEditAttempt();
        };
        return overlay;
    }

    private bool HandleLockedEditAttempt()
    {
        if (!IsAutoAppearanceLocked) return true;
        if (!_autoExitArmed)
        {
            _autoExitArmed = true;
            ShowOperationReminder(T("Editor.AutoAppearanceExitPrompt"), FeedbackKind.Information);
            return false;
        }
        _autoExitArmed = false;
        _operationStatus.Clear();
        ExitAutoAppearance();
        return false;
    }

    private bool EnsureManualAppearanceOrPrompt()
    {
        if (!IsAutoAppearanceLocked) return true;
        return HandleLockedEditAttempt();
    }

    private void ExitAutoAppearance()
    {
        if (_closed || _previewClosing || _draft is not TileMember) return;
        _autoExitArmed = false;
        _backgroundExplicit = true;
        _appearanceRevision++;
        PromoteProbedAutomaticSeries();
        var visual = _draft.Visual;
        var images = _draft.Images with { AutoAppearance = false };
        if (visual.BackgroundMode == MemberBackgroundMode.Default)
        {
            visual = visual with
            {
                BackgroundMode = MemberBackgroundMode.Color,
                BackgroundColor = MemberBackgroundRules.DefaultDarkColor,
            };
            if (IsDualThemePreviewActive || images.ResponsiveMode == ResponsiveAppearanceMode.LightAndDark)
            {
                var light = images.GetVariant(SlotLight) ?? new AppearanceVariant();
                if (string.IsNullOrWhiteSpace(light.BackgroundColor))
                    images = images.WithVariant(SlotLight, light with { BackgroundColor = MemberBackgroundRules.DefaultLightColor });
            }
        }
        _draft = _draft with { Visual = visual, Images = images };
        Changed();
        RefreshFields();
        EnsureIconSourceAvailabilityProbed();
    }

    private async Task EnterAutoAppearanceAsync()
    {
        if (_closed || _previewClosing || _draft is not TileMember) return;
        _autoExitArmed = false;
        _backgroundExplicit = false;
        _displayExplicit = false;
        _automaticFitRequested = true;
        _explicitImageSource = false;
        _sourceDirty = false;
        _previewPath = null;
        _frame = null;
        _lightFrame = null;
        _recycleEmptyFrame = null;
        _recycleFullFrame = null;
        _preparedSourceAsset = null;
        _preparedLightSourceAsset = null;
        _preparedAutomaticSeries = null;
        ResetProbedAutomaticSeries();
        _selectedAppearanceSlot = null;
        CancelRequest();
        CancelSecondaryPreviewRequests();
        CancelThumbnailRequests();
        _sourceRevision = ++_inputRevision;
        _appearanceRevision++;
        _recognitionAppearanceRevision = _appearanceRevision;

        _draft = _draft with
        {
            ResourceOrigin = MemberResourceOrigin.Local,
            Visual = _draft.Visual with
            {
                BackgroundMode = MemberBackgroundMode.Default,
                BackgroundColor = null,
                BackgroundTransparency = 50,
            },
            ImageDisplay = new MemberImageDisplay(),
            Images = new MemberImageSource
            {
                Kind = MemberImageSourceKind.Automatic,
                AutoAppearance = true,
                ResponsiveMode = ResponsiveAppearanceMode.Auto,
                IconSource = IconSourcePreference.Auto,
            },
            Carousel = null,
        };
        Changed();
        RefreshFields();
        GallerySourceChanged?.Invoke();
        if (!string.IsNullOrWhiteSpace(_draft.TargetInput))
            await ApplyTargetSourceAsync(_draft.TargetInput);
        else
            await ReloadCandidatesAsync();
    }

    private void ApplyResponsiveMode(ResponsiveAppearanceMode mode)
    {
        if (_closed || _previewClosing || _draft is not TileMember) return;
        if (_draft.Images.ResponsiveMode == mode) return;
        _autoExitArmed = false;
        if (mode == ResponsiveAppearanceMode.LightAndDark)
            PromoteProbedAutomaticSeries();
        var images = _draft.Images with
        {
            AutoAppearance = false,
            ResponsiveMode = mode,
        };
        if (mode == ResponsiveAppearanceMode.None)
        {
            ResetProbedAutomaticSeries();
            _selectedAppearanceSlot = null;
        }
        else if (mode == ResponsiveAppearanceMode.Auto)
        {
            _selectedAppearanceSlot = null;
            _preparedLightSourceAsset = null;
            images = images.WithVariant(SlotLight, null);
            _autoSeriesProbeKey = null;
        }
        else if (mode == ResponsiveAppearanceMode.LightAndDark)
        {
            if (_draft.Visual.BackgroundMode == MemberBackgroundMode.Color)
            {
                var light = images.GetVariant(SlotLight) ?? new AppearanceVariant();
                if (string.IsNullOrWhiteSpace(light.BackgroundColor))
                    images = images.WithVariant(SlotLight, light with
                    {
                        BackgroundColor = _draft.Visual.BackgroundColor ?? MemberBackgroundRules.DefaultLightColor,
                    });
            }
        }
        _draft = _draft with { Images = images };
        _sourceRevision = ++_inputRevision;
        _lightFrame = null;
        Changed();
        RefreshFields();
        _pending = LoadPreviewAsync();
    }

    private async Task ApplyIconSourceAsync(IconSourcePreference preference)
    {
        if (_closed || _previewClosing || _draft is not TileMember) return;
        _autoExitArmed = false;
        ResetProbedAutomaticSeries();

        if (preference == IconSourcePreference.None)
        {
            if (_draft.Images.Kind != MemberImageSourceKind.Automatic)
            {
                RefreshAppearanceCard();
                return;
            }
            MarkExplicitImageSource();
            RestoreDisplayBeforeDefaultFit();
            _sourceDirty = false;
            _previewPath = null;
            _frame = null;
            _lightFrame = null;
            _draft = _draft with
            {
                Images = new MemberImageSource
                {
                    Kind = MemberImageSourceKind.None,
                    AutoAppearance = false,
                    ResponsiveMode = _draft.Images.ResponsiveMode,
                    IconSource = IconSourcePreference.None,
                    AppearanceVariants = StripVariantImages(_draft.Images.AppearanceVariants),
                },
                Carousel = null,
            };
            _sourceRevision = ++_inputRevision;
            Changed();
            RefreshFields();
            GallerySourceChanged?.Invoke();
            return;
        }

        var request = BeginRequest(readSource: true);
        var revision = _sourceRevision;
        try
        {
            FollowedIconSource? followed = null;
            if (preference == IconSourcePreference.Executable && ExecutableIconTarget() is { } executable)
                followed = new FollowedIconSource(FollowedIconKind.Executable, executable);

            var nextSource = new MemberImageSource
            {
                Kind = MemberImageSourceKind.Automatic,
                AutoAppearance = false,
                ResponsiveMode = _draft.Images.ResponsiveMode,
                IconSource = preference,
                FollowedIcon = followed,
                AppearanceVariants = StripVariantImages(_draft.Images.AppearanceVariants),
            };
            var candidate = _draft with { Images = nextSource, ResourceOrigin = MemberResourceOrigin.Local };
            var metrics = new WallMetrics();
            var width = Math.Max(1, (int)Math.Ceiling(metrics.WidthOf(candidate.LocalBounds.Width) * PreviewRasterizationScale));
            var height = Math.Max(1, (int)Math.Ceiling(metrics.HeightOf(candidate.LocalBounds.Height) * PreviewRasterizationScale));
            var prepared = await _images.PrepareAutomaticIconSeriesAsync(candidate, PreviewTarget(), width, height,
                request.Token, measureEdgeFit: true);
            if (!Active(request.Generation) || revision != _sourceRevision) return;
            if (prepared is null || prepared.SourceStillCurrent?.Invoke() == false)
            {
                ShowOperationReminder(T("Editor.IconSourceUnavailable"), FeedbackKind.Failure);
                RefreshFields();
                return;
            }
            MarkExplicitImageSource();
            _sourceRevision = ++_inputRevision;
            _sourceDirty = false;
            _previewPath = null;
            _lightFrame = null;
            _preparedLightSourceAsset = null;
            _draft = WallImageService.ApplyPreparedAutomaticIcon(
                _draft with { Images = nextSource, Carousel = null }, prepared, width, height, applyDefaults: !_displayExplicit);
            _preparedAutomaticSeries = prepared with { Series = _draft.Images.IconSeries! };
            Changed();
            RefreshFields();
            GallerySourceChanged?.Invoke();
            await LoadPreviewAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            if (Active(request.Generation)) { ShowError(T("Puzzle.UnavailableImage")); RefreshFields(); }
        }
        finally { EndSourceRead(request.Generation); }
    }

    private static IReadOnlyDictionary<string, AppearanceVariant>? StripVariantImages(
        IReadOnlyDictionary<string, AppearanceVariant>? variants)
    {
        if (variants is null || variants.Count == 0) return null;
        var kept = new Dictionary<string, AppearanceVariant>(StringComparer.Ordinal);
        foreach (var (key, variant) in variants)
        {
            if (variant is null || string.IsNullOrWhiteSpace(variant.BackgroundColor)) continue;
            kept[key] = new AppearanceVariant { BackgroundColor = variant.BackgroundColor };
        }
        return kept.Count == 0 ? null : kept;
    }

    private void RefreshAppearanceStrings()
    {
        AutomationProperties.SetName(_autoAppearanceSwitch, T("Editor.AutoAppearance"));
        AutomationProperties.SetName(_responsiveModeBox, T("Editor.ResponsiveMode"));
        AutomationProperties.SetName(_iconSourceBox, T("Editor.IconSource"));
        if (_transparencyPopupLabel is not null) _transparencyPopupLabel.Text = T("Editor.Opacity");
        ActionIcon.SetTip(_autoAppearanceSwitch, T("Editor.AutoAppearanceHint"));
        ActionIcon.SetTip(_responsiveModeBox, T("Editor.ResponsiveModeHint"));
        ActionIcon.SetTip(_iconSourceBox, T("Editor.IconSourceHint"));
        RebuildResponsiveModeItems();
        RebuildIconSourceItems();
    }

    private void RebuildResponsiveModeItems()
    {
        var selected = _responsiveModeBox.SelectedIndex;
        string[] labels =
        [
            T("Editor.OptionAuto"),
            T("Editor.None"),
            T("Editor.ResponsiveLightDark"),
        ];
        SyncComboItems(_responsiveModeBox, labels, selected, itemEnabled: null, itemTooltip: null);
    }

    private void RebuildIconSourceItems()
    {
        var selected = _iconSourceBox.SelectedIndex;
        var labels = new string[IconSources.Length];
        for (var i = 0; i < IconSources.Length; i++)
            labels[i] = IconSourceDisplayName(IconSources[i]);

        bool IsSourceEnabled(int index)
        {
            var pref = IconSources[index];
            if (pref is IconSourcePreference.Auto or IconSourcePreference.None) return true;
            if (pref == _draft.Images.IconSource && _draft.Images.Kind == MemberImageSourceKind.Automatic) return true;
            if (pref == IconSourcePreference.Executable && ExecutableIconTarget() is not null) return true;
            if (_availableIconSources is null) return !_probingIconSources && !string.IsNullOrWhiteSpace(_draft.TargetInput);
            return _availableIconSources.Contains(pref);
        }

        string? SourceTooltip(int index) =>
            IsSourceEnabled(index) ? null : T("Editor.IconSourceUnavailable");

        SyncComboItems(_iconSourceBox, labels, selected, IsSourceEnabled, SourceTooltip);
    }

    private string IconSourceDisplayName(IconSourcePreference pref) => pref switch
    {
        IconSourcePreference.Auto => T("Editor.OptionAuto"),
        IconSourcePreference.None => T("Editor.None"),
        IconSourcePreference.Shortcut => T("Editor.IconSourceShortcut"),
        IconSourcePreference.Package => T("Editor.IconSourcePackage"),
        IconSourcePreference.Executable => T("Editor.IconSourceExecutable"),
        IconSourcePreference.Shell => T("Editor.IconSourceShell"),
        IconSourcePreference.Bundled => T("Editor.IconSourceBundled"),
        _ => T("Editor.OptionAuto"),
    };

    private static void SyncComboItems(ComboBox box, string[] labels, int previousSelected,
        Func<int, bool>? itemEnabled, Func<int, string?>? itemTooltip)
    {
        var refreshSelection = false;
        for (var i = 0; i < labels.Length; i++)
        {
            ComboBoxItem item;
            if (i == box.Items.Count)
            {
                item = new ComboBoxItem { Content = labels[i] };
                box.Items.Add(item);
            }
            else
            {
                item = (ComboBoxItem)box.Items[i];
                if (!Equals(item.Content, labels[i]))
                {
                    item.Content = labels[i];
                    refreshSelection |= i == previousSelected;
                }
            }
            if (itemEnabled is not null) item.IsEnabled = itemEnabled(i);
            if (itemTooltip is not null) ActionIcon.SetTip(item, itemTooltip(i));
        }
        if (refreshSelection && previousSelected >= 0 && previousSelected < box.Items.Count)
        {
            box.SelectedIndex = -1;
            box.SelectedIndex = previousSelected;
        }
    }

    private void RefreshAppearanceCard()
    {
        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            var isTile = _draft is TileMember;
            var autoOn = IsAutoAppearanceActive;
            var locked = IsAutoAppearanceLocked;

            _autoAppearanceSwitch.IsEnabled = isTile && !_saving && !_pickerBusy;
            _autoAppearanceSwitch.IsOn = autoOn;

            RebuildResponsiveModeItems();
            RebuildIconSourceItems();

            _responsiveModeBox.IsEnabled = isTile && !_saving && !_pickerBusy;
            _responsiveModeBox.SelectedIndex = Array.IndexOf(ResponsiveModes, _draft.Images.ResponsiveMode);

            var iconForegroundSelected = isTile &&
                _draft.Images.Kind == MemberImageSourceKind.Automatic &&
                _draft.Images.IconSource != IconSourcePreference.None;
            _iconSourceBox.IsEnabled = iconForegroundSelected && !_saving && !_pickerBusy;
            var selectedIconSource = _draft.Images.Kind == MemberImageSourceKind.Automatic
                ? _draft.Images.IconSource
                : IconSourcePreference.None;
            _iconSourceBox.SelectedIndex = Array.IndexOf(IconSources, selectedIconSource);

            if (!_showUnavailableControls)
            {
                _autoAppearanceRow.Visibility = isTile ? Visibility.Visible : Visibility.Collapsed;
                _responsiveModeRow.Visibility = isTile ? Visibility.Visible : Visibility.Collapsed;
                _iconSourceRow.Visibility = iconForegroundSelected ? Visibility.Visible : Visibility.Collapsed;
            }

            if (_draft.Images.Kind == MemberImageSourceKind.Automatic && !_sourceDirty)
            {
                var resolved = _draft.Images.IconSource == IconSourcePreference.None
                    ? IconSourcePreference.None
                    : WallImageService.ClassifyAutomaticIconSource(EffectiveAutomaticSeries(), EffectiveAutomaticFollowedIcon());
                var label = resolved == IconSourcePreference.None ? string.Empty : IconSourceDisplayName(resolved);
                if (_sourcePath.Text != label)
                    _sourcePath.Text = label;
            }
            UpdateSourcePathTip();

            _appearanceGuardOverlay.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            _appearanceLockedContent.Opacity = locked ? 0.65 : 1.0;
            if (locked) CloseTransparencyPopup();

            if (isTile && !locked && _opened)
                EnsureIconSourceAvailabilityProbed();
        }
        finally
        {
            _refreshing = wasRefreshing;
        }
    }

    private void EnsureIconSourceAvailabilityProbed()
    {
        if (_closed || _previewClosing || _draft is not TileMember || _draft.ResourceOrigin == MemberResourceOrigin.Package) return;
        var target = PreviewTarget();
        if (string.IsNullOrWhiteSpace(target))
        {
            _availableIconSources = new HashSet<IconSourcePreference>();
            _availableIconSourcesKey = null;
            return;
        }
        var key = $"{target}|{_draft.Entry?.ObjectId}|{_targetRevision}";
        if (key == _availableIconSourcesKey) return;
        _availableIconSourcesKey = key;
        _iconSourceProbeRequest?.Cancel();
        _iconSourceProbeRequest?.Dispose();
        var request = _iconSourceProbeRequest = new CancellationTokenSource();
        var token = request.Token;
        _probingIconSources = true;
        TrackOperation(ProbeIconSourcesAsync(key, target, token));
    }

    private async Task ProbeIconSourcesAsync(string key, string target, CancellationToken token)
    {
        try
        {
            var metrics = new WallMetrics();
            var scale = PreviewRasterizationScale;
            var width = Math.Max(1, (int)Math.Ceiling(metrics.WidthOf(_draft.LocalBounds.Width) * scale));
            var height = Math.Max(1, (int)Math.Ceiling(metrics.HeightOf(_draft.LocalBounds.Height) * scale));
            var available = await _images.InspectAvailableIconSourcesAsync(_draft, target, width, height, token);
            if (token.IsCancellationRequested || _closed || _previewClosing || key != _availableIconSourcesKey) return;
            _availableIconSources = available;
            _probingIconSources = false;
            var wasRefreshing = _refreshing;
            _refreshing = true;
            try { RebuildIconSourceItems(); }
            finally { _refreshing = wasRefreshing; }
        }
        catch (OperationCanceledException) { }
        catch { _probingIconSources = false; }
    }

    private void OnPreviewSlotSelected(string slotKey)
    {
        if (_closed || _previewClosing || !CanSelectAppearanceSlot) return;
        if (slotKey is not (SlotDark or SlotLight)) return;
        _selectedAppearanceSlot = _selectedAppearanceSlot == slotKey ? null : slotKey;
        _sourceDirty = false;
        RefreshFields();
    }

    private IReadOnlyList<AppearancePreviewSlot> BuildPreviewSlots()
    {
        if (IsRecycleBinResponsiveTarget)
        {
            var emptyFrame = _recycleEmptyFrame ?? _frame;
            var fullFrame = _recycleFullFrame ?? _frame;
            return
            [
                new(SlotRecycleEmpty, T("Editor.AutoIconSlotEmpty"), ElementTheme.Default, _draft, emptyFrame, false),
                new(SlotRecycleFull, T("Editor.AutoIconSlotFull"), ElementTheme.Default, _draft, fullFrame, false),
            ];
        }
        if (IsDualThemePreviewActive)
        {
            var activeSlot = ActiveAppearanceSlotKey();
            var darkFrame = _previewAnimation?.Current is { } animated && activeSlot != SlotLight ? animated : _frame;
            var lightFrame = _previewAnimation?.Current is { } animatedLight && activeSlot == SlotLight ? animatedLight : (_lightFrame ?? _frame);
            return
            [
                new(SlotDark, T("Editor.AutoIconSlotDark"), ElementTheme.Dark, _draft, darkFrame, activeSlot == SlotDark),
                new(SlotLight, T("Editor.AutoIconSlotLight"), ElementTheme.Light, _draft, lightFrame, activeSlot == SlotLight),
            ];
        }
        return [];
    }

    private async Task LoadSecondaryAppearanceFramesAsync(WallMember member, string? target, int width, int height,
        long sourceRevision, CancellationToken token)
    {
        CancelSecondaryPreviewRequests();
        if (_embedded) return;
        if (IsDualThemePreviewActive)
        {
            var sub = _secondaryPreviewRequest = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                var lightResult = await PrepareEditorDisplayFrameForThemeAsync(member, target, width, height, _previewPath,
                    effectiveDark: false, sub.Token);
                if (sub.Token.IsCancellationRequested || _closed || _previewClosing || sourceRevision != _sourceRevision) return;
                if (lightResult.Frame is not null)
                {
                    _lightFrame = lightResult.Frame;
                    RefreshPreview();
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }
        else if (IsRecycleBinResponsiveTarget)
        {
            var sub = _secondaryPreviewRequest = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                var emptySeries = _recycleEmptySeries ??= await _images.PrepareSystemRecycleBinIconAsync(false, sub.Token);
                var fullSeries = _recycleFullSeries ??= await _images.PrepareSystemRecycleBinIconAsync(true, sub.Token);
                if (sub.Token.IsCancellationRequested || _closed || _previewClosing || sourceRevision != _sourceRevision) return;
                var darkTheme = EffectiveDialogThemeDark;
                if (emptySeries is not null)
                {
                    var emptyMember = member with
                    {
                        Images = member.Images with { IconSeries = emptySeries.Series },
                        ResourceOrigin = MemberResourceOrigin.Local,
                    };
                    var emptyResult = await _images.LoadPreparedAutomaticIconFrameAsync(emptyMember, emptySeries, width, height, sub.Token, darkTheme: darkTheme);
                    if (sub.Token.IsCancellationRequested || _closed || _previewClosing || sourceRevision != _sourceRevision) return;
                    if (emptyResult.Frame is not null) _recycleEmptyFrame = emptyResult.Frame;
                }
                if (fullSeries is not null)
                {
                    var fullMember = member with
                    {
                        Images = member.Images with { IconSeries = fullSeries.Series },
                        ResourceOrigin = MemberResourceOrigin.Local,
                    };
                    var fullResult = await _images.LoadPreparedAutomaticIconFrameAsync(fullMember, fullSeries, width, height, sub.Token, darkTheme: darkTheme);
                    if (sub.Token.IsCancellationRequested || _closed || _previewClosing || sourceRevision != _sourceRevision) return;
                    if (fullResult.Frame is not null) _recycleFullFrame = fullResult.Frame;
                }
                RefreshPreview();
            }
            catch (OperationCanceledException) { }
            catch { }
        }
    }

    private string? ActiveSlotBackgroundColor()
    {
        if (IsEditingLightSlot)
            return _draft.Images.GetVariant(SlotLight)?.BackgroundColor ??
                   (_draft.Visual.BackgroundMode == MemberBackgroundMode.Default
                       ? MemberBackgroundRules.DefaultLightColor
                       : _draft.Visual.BackgroundColor ?? MemberBackgroundRules.DefaultLightColor);
        return _draft.Visual.BackgroundMode == MemberBackgroundMode.Default
            ? MemberBackgroundRules.DefaultDarkColor
            : _draft.Visual.BackgroundColor;
    }

    private string? ActiveSlotSourcePath()
    {
        if (IsEditingLightSlot && _draft.Images.Kind == MemberImageSourceKind.Single)
            return _draft.Images.GetVariant(SlotLight)?.Path ?? string.Empty;
        return _draft.Images.Path ?? string.Empty;
    }

    private void ApplySlotBackgroundColor(Windows.UI.Color color)
    {
        var hex = MemberBackgroundPicker.ColorText(color);
        if (IsEditingLightSlot)
        {
            var light = _draft.Images.GetVariant(SlotLight) ?? new AppearanceVariant();
            var baseColor = _draft.Visual.BackgroundMode == MemberBackgroundMode.Color && _draft.Visual.BackgroundColor is not null
                ? _draft.Visual.BackgroundColor
                : MemberBackgroundRules.DefaultDarkColor;
            _draft = _draft with
            {
                Visual = _draft.Visual with { BackgroundMode = MemberBackgroundMode.Color, BackgroundColor = baseColor },
                Images = _draft.Images.WithVariant(SlotLight, light with { BackgroundColor = hex }) with
                {
                    AutoAppearance = _draft is TileMember ? false : _draft.Images.AutoAppearance,
                },
            };
        }
        else if (IsEditingDarkSlotOnly)
        {
            var images = _draft.Images with { AutoAppearance = _draft is TileMember ? false : _draft.Images.AutoAppearance };
            var existingLight = images.GetVariant(SlotLight);
            if (string.IsNullOrWhiteSpace(existingLight?.BackgroundColor))
            {
                var preservedLightColor = _draft.Visual.BackgroundMode == MemberBackgroundMode.Color && _draft.Visual.BackgroundColor is not null
                    ? _draft.Visual.BackgroundColor
                    : MemberBackgroundRules.DefaultLightColor;
                images = images.WithVariant(SlotLight, (existingLight ?? new AppearanceVariant()) with { BackgroundColor = preservedLightColor });
            }
            _draft = _draft with
            {
                Visual = _draft.Visual with { BackgroundMode = MemberBackgroundMode.Color, BackgroundColor = hex },
                Images = images,
            };
        }
        else
        {
            var images = _draft.Images with { AutoAppearance = _draft is TileMember ? false : _draft.Images.AutoAppearance };
            if (images.GetVariant(SlotLight) is { } existingLight && !string.IsNullOrWhiteSpace(existingLight.BackgroundColor))
                images = images.WithVariant(SlotLight, existingLight with { BackgroundColor = null });
            _draft = _draft with
            {
                Visual = _draft.Visual with { BackgroundMode = MemberBackgroundMode.Color, BackgroundColor = hex },
                Images = images,
            };
        }
    }

    private void PromoteProbedAutomaticSeries()
    {
        if (!CanUseProbedAutomaticSeries || _probedAutomaticSeries is not { } probed ||
            probed.SourceStillCurrent?.Invoke() == false)
            return;
        _preparedAutomaticSeries = probed;
        _probedAutomaticSeries = null;
        _draft = _draft with
        {
            Images = _draft.Images with
            {
                IconSeries = probed.Series,
                FollowedIcon = probed.FollowedIcon ?? _draft.Images.FollowedIcon,
            },
        };
    }

    private void ResetProbedAutomaticSeries()
    {
        CancelAutoSeriesProbe();
        _probedAutomaticSeries = null;
        _autoSeriesProbeKey = null;
    }

    private void EnsureAutoSeriesRefreshedIfNeeded()
    {
        if (_closed || _previewClosing || _isNew || _draft is not TileMember ||
            _draft.ResourceOrigin != MemberResourceOrigin.Local ||
            _draft.Images.Kind != MemberImageSourceKind.Automatic ||
            _draft.Images.ResponsiveMode != ResponsiveAppearanceMode.Auto ||
            _draft.Images.IconSource != IconSourcePreference.Auto ||
            _preparedAutomaticSeries is not null ||
            _draft.Images.IconSeries is not { LightFrames: null } existingSeries ||
            _images.HasBundledLightVariant(existingSeries.Identity))
            return;
        var target = PreviewTarget();
        if (string.IsNullOrWhiteSpace(target)) return;
        var key = $"{target}|{_draft.Entry?.ObjectId}|{existingSeries.Identity}|{_sourceRevision}|{_targetRevision}";
        if (key == _autoSeriesProbeKey) return;
        _autoSeriesProbeKey = key;
        CancelAutoSeriesProbe();
        var request = _autoSeriesProbeRequest = new CancellationTokenSource();
        TrackOperation(ProbeAutoSeriesAsync(key, _draft, target, _sourceRevision, request.Token));
    }

    private async Task ProbeAutoSeriesAsync(string key, WallMember member, string target, long sourceRevision,
        CancellationToken token)
    {
        try
        {
            var metrics = new WallMetrics();
            var scale = PreviewRasterizationScale;
            var width = Math.Max(1, (int)Math.Ceiling(metrics.WidthOf(member.LocalBounds.Width) * scale));
            var height = Math.Max(1, (int)Math.Ceiling(metrics.HeightOf(member.LocalBounds.Height) * scale));
            var probeMember = member with
            {
                Images = member.Images with { IconSeries = null, FollowedIcon = null },
                ResourceOrigin = MemberResourceOrigin.Local,
            };
            var prepared = await _images.PrepareAutomaticIconSeriesAsync(probeMember, target, width, height,
                token, measureEdgeFit: false);
            if (token.IsCancellationRequested || _closed || _previewClosing ||
                key != _autoSeriesProbeKey || sourceRevision != _sourceRevision ||
                _preparedAutomaticSeries is not null ||
                _draft is not TileMember ||
                _draft.ResourceOrigin != MemberResourceOrigin.Local ||
                _draft.Images.Kind != MemberImageSourceKind.Automatic ||
                _draft.Images.ResponsiveMode != ResponsiveAppearanceMode.Auto ||
                _draft.Images.IconSource != IconSourcePreference.Auto)
                return;
            if (prepared is null || prepared.SourceStillCurrent?.Invoke() == false) return;
            var hasLight = prepared.Series.LightFrames is { Count: > 0 } ||
                _images.HasBundledLightVariant(prepared.Series.Identity);
            var identityChanged = !string.Equals(prepared.Series.Identity, _draft.Images.IconSeries?.Identity, StringComparison.Ordinal);
            if (!hasLight && !identityChanged) return;
            var sized = AutomaticIconSeriesRules.SelectForSize(prepared.Series, _draft.LocalBounds.Width,
                _draft.LocalBounds.Height, width, height);
            _probedAutomaticSeries = prepared with { Series = sized };
            _lightFrame = null;
            RefreshAppearanceCard();
            RefreshPreview();
            _pending = LoadPreviewAsync();
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void CancelAutoSeriesProbe()
    {
        _autoSeriesProbeRequest?.Cancel();
        _autoSeriesProbeRequest?.Dispose();
        _autoSeriesProbeRequest = null;
    }

    private void CancelAutoSlotRequests()
    {
        CancelSecondaryPreviewRequests();
        CancelAutoSeriesProbe();
        _iconSourceProbeRequest?.Cancel();
        _iconSourceProbeRequest?.Dispose();
        _iconSourceProbeRequest = null;
    }

    private void CancelSecondaryPreviewRequests()
    {
        _secondaryPreviewRequest?.Cancel();
        _secondaryPreviewRequest?.Dispose();
        _secondaryPreviewRequest = null;
    }
}
