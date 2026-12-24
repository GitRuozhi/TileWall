using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;

namespace TileWall.Views;

internal sealed record AutoGroupDraft(int Rows, int Days, int MediumCount, FolderGroupConfig? Folder = null);

/// <summary>Compact editor for automatic groups (RecentlyUsed, RecentlyAdded, Folder).
/// It has no preview; the wall itself is updated by the caller's transaction.</summary>
internal sealed partial class AutoGroupEditorDialog : IWallDialogSession
{
    private const double LabelWidth = 88;
    private const double FolderLabelWidth = 108;

    private static readonly (FolderGroupSortBy SortBy, string Key)[] SortByOptions =
    [
        (FolderGroupSortBy.Name, "AutoGroup.SortName"),
        (FolderGroupSortBy.ModifiedTime, "AutoGroup.SortModifiedTime"),
        (FolderGroupSortBy.FileType, "AutoGroup.SortFileType"),
        (FolderGroupSortBy.Size, "AutoGroup.SortSize"),
    ];

    private static readonly string[] GroupByKeys =
    [
        "AutoGroup.GroupByNone",
        "AutoGroup.GroupByFileType",
        "AutoGroup.GroupByModifiedDate",
        "AutoGroup.GroupByExtension",
        "AutoGroup.GroupByFirstLetter",
    ];

    private readonly Window _owner;
    private readonly StartGroup _group;
    private readonly bool _showUnavailableControls;
    private readonly Func<AutoGroupDraft, Task<string?>> _save;
    private readonly Func<AutoGroupDraft, string?>? _saveSync;
    private readonly ContentDialog _dialog;
    private readonly DialogExitPrompt _exit;
    private readonly StatusOverlay _status = new(followWallStyle: true);
    private readonly List<(TextBlock Label, string Key)> _labels = [];
    private readonly IntegerStepper _days = new() { Minimum = 1, Maximum = AutoGroupRules.MaxRecentlyAddedDays },
        _rows = new() { Minimum = 1, Maximum = AutoGroupRules.MaxRows },
        _medium = new() { Minimum = 0, Maximum = AutoGroupRules.MaxRecentlyUsedMediumCount };
    private readonly Button _saveButton = new(), _cancelButton = new();
    private readonly Button _resetDays = ResetButton("auto-group-reset-days"),
        _resetRows = ResetButton("auto-group-reset-rows"), _resetMedium = ResetButton("auto-group-reset-medium");
    private readonly TextBox _folderPathBox = new() { IsReadOnly = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _chooseFolder = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleSwitch _autoRows = new()
    {
        OnContent = string.Empty, OffContent = string.Empty,
        MinWidth = 0, Padding = new Thickness(0), Margin = new Thickness(0),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private Grid? _rowsRow;
    private readonly ComboBox _sortBy = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _sortDirButton = new() { AllowFocusOnInteraction = false, VerticalAlignment = VerticalAlignment.Center, MinHeight = 32 };
    private readonly ComboBox _groupBy = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _groupDirButton = new() { AllowFocusOnInteraction = false, VerticalAlignment = VerticalAlignment.Center, MinHeight = 32 };
    private readonly int _initialDays, _initialRows, _initialMedium;
    private readonly FolderGroupConfig? _initialFolder;
    private bool _selectedSortDescending = true;
    private bool _selectedGroupDescending;
    private string _folderPath = string.Empty;
    private Task _pending = Task.CompletedTask;
    private bool _saving, _saved, _closing, _adjusting, _pickerBusy;

    internal AutoGroupEditorDialog(Window owner, StartGroup group,
        Func<AutoGroupDraft, Task<string?>> save,
        Func<AutoGroupDraft, string?>? saveSync = null,
        bool showUnavailableControls = false)
    {
        _owner = owner;
        _group = group;
        _showUnavailableControls = showUnavailableControls;
        _save = save;
        _saveSync = saveSync;
        _initialDays = group.AutomaticRetentionDays;
        _initialRows = group.AutomaticRows;
        _initialMedium = group.AutomaticMediumCount;
        _days.Value = _initialDays;
        _rows.Value = _initialRows;
        _medium.Value = _initialMedium;

        var isFolder = group.Kind == StartGroupKind.Folder;
        var labelWidth = isFolder ? FolderLabelWidth : LabelWidth;
        var form = new StackPanel { Spacing = 12 };

        if (isFolder)
        {
            var sourceFolder = group.Folder ?? new FolderGroupConfig { Path = string.Empty };
            var normalizedInitialPath = FolderGroupRules.NormalizeFolderPath(sourceFolder.Path) ?? sourceFolder.Path;
            _initialFolder = sourceFolder with
            {
                Path = normalizedInitialPath,
                ShowHidden = false,
                HideSubfolders = false,
            };
            _folderPath = _initialFolder.Path;
            _folderPathBox.Text = _folderPath;
            var initialSortBy = Enum.IsDefined(_initialFolder.SortBy)
                ? _initialFolder.SortBy
                : FolderGroupSortBy.ModifiedTime;
            _selectedSortDescending = _initialFolder.SortDescending;
            _selectedGroupDescending = _initialFolder.GroupDescending;

            var pathValue = new Grid { ColumnSpacing = 4 };
            pathValue.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pathValue.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pathValue.Children.Add(_chooseFolder);
            Grid.SetColumn(_folderPathBox, 1);
            pathValue.Children.Add(_folderPathBox);
            form.Children.Add(FormRow("AutoGroup.FolderPath", pathValue, labelWidth));

            form.Children.Add(FormRow("AutoGroup.AutoRows", _autoRows, labelWidth));
            _rowsRow = Row("AutoGroup.Rows", _rows, "AutoGroup.RowUnit", _resetRows, labelWidth);
            form.Children.Add(_rowsRow);

            form.Children.Add(FormRow("AutoGroup.SortBy", InlineChoiceWithDirection(_sortBy, _sortDirButton), labelWidth));
            form.Children.Add(FormRow("AutoGroup.GroupBy", InlineChoiceWithDirection(_groupBy, _groupDirButton), labelWidth));

            PopulateFolderChoices();
            _adjusting = true;
            try
            {
                _autoRows.IsOn = _initialFolder.AutoRows;
                var sortIndex = Array.FindIndex(SortByOptions, option => option.SortBy == initialSortBy);
                _sortBy.SelectedIndex = sortIndex >= 0 ? sortIndex : 1;
                _groupBy.SelectedIndex = _initialFolder.GroupItems
                    ? Math.Clamp((int)_initialFolder.GroupBy, 0, 3) + 1
                    : 0;
                SyncAutoRowsState();
                SyncDirectionButtons();
            }
            finally { _adjusting = false; }
        }
        else
        {
            if (group.Kind == StartGroupKind.RecentlyAdded)
                form.Children.Add(Row("AutoGroup.Retention", _days, "AutoGroup.Days", _resetDays, labelWidth));
            form.Children.Add(Row("AutoGroup.Rows", _rows, "AutoGroup.RowUnit", _resetRows, labelWidth));
            if (group.Kind == StartGroupKind.RecentlyUsed)
                form.Children.Add(Row("AutoGroup.Medium", _medium, null, _resetMedium, labelWidth));
        }

        var pageWidth = isFolder ? 480 : 380;
        var page = new Grid
        {
            Width = pageWidth, MinWidth = pageWidth, RowSpacing = 12,
            Margin = new Thickness(4, 0, 4, 0), HorizontalAlignment = HorizontalAlignment.Center,
        };
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.Children.Add(VisualStyles.Card(form));
        var actions = VisualStyles.ActionCard(_saveButton, _cancelButton);
        Grid.SetRow(actions, 1);
        page.Children.Add(actions);
        // Feedback is a floating layer, exactly like the settings and edit pages.
        // It occupies the form region without contributing to the page's measured size.
        var feedback = new FeedbackHost(_status);
        page.Children.Add(feedback);

        _dialog = new ContentDialog
        {
            XamlRoot = (owner.Content as FrameworkElement)?.XamlRoot, Content = page,
            DefaultButton = ContentDialogButton.None,
        };
        OwnedDialogWindow.EnablePageChrome(_dialog, page);
        AutomationProperties.SetAutomationId(_dialog, "auto-group-editor");
        AutomationProperties.SetAutomationId(_rows, "auto-group-rows");
        AutomationProperties.SetAutomationId(_days, "auto-group-days");
        AutomationProperties.SetAutomationId(_medium, "auto-group-medium");
        AutomationProperties.SetAutomationId(_folderPathBox, "auto-group-folder-path");
        AutomationProperties.SetAutomationId(_chooseFolder, "auto-group-choose-folder");
        AutomationProperties.SetAutomationId(_autoRows, "auto-group-auto-rows");
        AutomationProperties.SetAutomationId(_sortBy, "auto-group-sort-by");
        AutomationProperties.SetAutomationId(_sortDirButton, "auto-group-sort-dir");
        AutomationProperties.SetAutomationId(_groupBy, "auto-group-group-by");
        AutomationProperties.SetAutomationId(_groupDirButton, "auto-group-group-dir");
        AutomationProperties.SetAutomationId(_saveButton, "auto-group-save");
        AutomationProperties.SetAutomationId(_cancelButton, "auto-group-cancel");
        AutomationProperties.SetAutomationId(_status, "auto-group-status");
        _resetDays.Click += (_, _) => ResetDays();
        _resetRows.Click += (_, _) => ResetRows();
        _resetMedium.Click += (_, _) => ResetMedium();
        _chooseFolder.Click += (_, _) => _ = ChooseFolderAsync();
        _sortDirButton.Click += (_, _) =>
        {
            if (_adjusting || _saving || _closing || _pickerBusy) return;
            _selectedSortDescending = !_selectedSortDescending;
            SyncDirectionButtons();
            SettingChanged();
        };
        _groupDirButton.Click += (_, _) =>
        {
            if (_adjusting || _saving || _closing || _pickerBusy || _groupBy.SelectedIndex <= 0) return;
            _selectedGroupDescending = !_selectedGroupDescending;
            SyncDirectionButtons();
            SettingChanged();
        };
        _saveButton.Click += (_, _) => StartSave();
        _cancelButton.Click += (_, _) => RequestDismiss();
        _rows.ValueChanged += _ => SettingChanged();
        _autoRows.Toggled += (_, _) =>
        {
            if (_adjusting) return;
            SyncAutoRowsState();
            SettingChanged();
        };
        _days.ValueChanged += _ => SettingChanged();
        _medium.ValueChanged += _ => SettingChanged();
        _sortBy.SelectionChanged += (_, _) => SettingChanged();
        _groupBy.SelectionChanged += (_, _) =>
        {
            SyncDirectionButtons();
            SettingChanged();
        };
        _exit = new DialogExitPrompt(_dialog);
        _dialog.Closing += (_, e) =>
        {
            if (_exit.IsActive) { e.Cancel = true; _exit.Cancel(); }
            else if ((_saving && !_saved) || _pickerBusy) e.Cancel = true;
            else if (!_saved && !_closing && HasUnsavedDraft) { e.Cancel = true; PromptDiscard(); }
        };
        RefreshStrings();
    }

    private int Rows => _group.Kind == StartGroupKind.RecentlyUsed
        ? AutoGroupRules.RowsForMedium(_rows.Value, Medium)
        : _rows.Value;
    private int Days => _days.Value;
    private int Medium => _medium.Value;

    private static Button ResetButton(string id)
    {
        var button = new Button { AllowFocusOnInteraction = false, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    private Grid FormRow(string labelKey, FrameworkElement value, double labelWidth)
    {
        var label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Left, HorizontalAlignment = HorizontalAlignment.Left,
        };
        _labels.Add((label, labelKey));
        return VisualStyles.FormRow(label, value, labelWidth, 8);
    }

    private Grid Row(string labelKey, IntegerStepper stepper, string? unitKey, Button reset, double labelWidth)
    {
        var label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Left, HorizontalAlignment = HorizontalAlignment.Left,
        };
        _labels.Add((label, labelKey));
        var value = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        value.Children.Add(reset);
        value.Children.Add(stepper);
        if (unitKey is not null)
        {
            var unit = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Left, HorizontalAlignment = HorizontalAlignment.Left,
            };
            _labels.Add((unit, unitKey));
            value.Children.Add(unit);
        }
        return VisualStyles.FormRow(label, value, labelWidth, 8);
    }

    private static Grid InlineChoiceWithDirection(ComboBox combo, Button directionButton)
    {
        var row = new Grid { ColumnSpacing = 4 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(combo);
        Grid.SetColumn(directionButton, 1);
        row.Children.Add(directionButton);
        return row;
    }

    private void SyncAutoRowsState()
    {
        if (_group.Kind != StartGroupKind.Folder) return;
        var auto = _autoRows.IsOn;
        _rows.IsEnabled = !auto;
        _resetRows.IsEnabled = !auto;
        if (_rowsRow is not null)
            _rowsRow.Visibility = auto && !_showUnavailableControls ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncDirectionButtons()
    {
        var sortDirText = ProductStrings.Get(_selectedSortDescending ? "AutoGroup.SortDescending" : "AutoGroup.SortAscending");
        ActionIcon.Set(_sortDirButton, sortDirText,
            _selectedSortDescending ? ActionIcon.SortDown : ActionIcon.SortUp);
        ActionIcon.SetTip(_sortDirButton, ProductStrings.Get(_selectedSortDescending
            ? "AutoGroup.SortDirDescendingHint" : "AutoGroup.SortDirAscendingHint"));

        var groupDirText = ProductStrings.Get(_selectedGroupDescending ? "AutoGroup.SortDescending" : "AutoGroup.SortAscending");
        ActionIcon.Set(_groupDirButton, groupDirText,
            _selectedGroupDescending ? ActionIcon.SortDown : ActionIcon.SortUp);
        ActionIcon.SetTip(_groupDirButton, ProductStrings.Get(_selectedGroupDescending
            ? "AutoGroup.SortDirDescendingHint" : "AutoGroup.SortDirAscendingHint"));
        _groupDirButton.IsEnabled = _groupBy.SelectedIndex > 0;
    }

    private FolderGroupConfig BuildFolderConfig()
    {
        var sortIndex = _sortBy.SelectedIndex;
        var sortBy = sortIndex >= 0 && sortIndex < SortByOptions.Length
            ? SortByOptions[sortIndex].SortBy
            : FolderGroupSortBy.ModifiedTime;
        var groupIndex = _groupBy.SelectedIndex;
        var groupItems = groupIndex is >= 1 and <= 4;
        var groupBy = groupItems
            ? (FolderGroupGrouping)(groupIndex - 1)
            : FolderGroupGrouping.FileType;
        var path = FolderGroupRules.NormalizeFolderPath(_folderPath) ?? _folderPath;
        return (_initialFolder ?? new FolderGroupConfig { Path = string.Empty }) with
        {
            Path = path,
            SortBy = sortBy,
            SortDescending = _selectedSortDescending,
            GroupItems = groupItems,
            GroupBy = groupBy,
            GroupDescending = _selectedGroupDescending,
            AutoRows = _autoRows.IsOn,
            ShowHidden = false,
            HideSubfolders = false,
        };
    }

    private AutoGroupDraft CurrentDraft() => _group.Kind == StartGroupKind.Folder
        ? new AutoGroupDraft(Rows, 0, 0, BuildFolderConfig())
        : new AutoGroupDraft(Rows, Days, Medium);

    private async Task ChooseFolderAsync()
    {
        if (_saving || _closing || _pickerBusy) return;
        _pickerBusy = true;
        _chooseFolder.IsEnabled = _saveButton.IsEnabled = _cancelButton.IsEnabled = false;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = completion.Task;
        try
        {
            var owner = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(_owner));
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(owner);
            TargetItemPicker.SetSuggestedFolder(picker, _folderPath);
            var picked = await picker.PickSingleFolderAsync();
            if (!_closing && picked is { Path.Length: > 0 })
            {
                var normalized = FolderGroupRules.NormalizeFolderPath(picked.Path) ?? picked.Path;
                _folderPath = normalized;
                _folderPathBox.Text = normalized;
                SettingChanged();
            }
        }
        catch (Exception ex)
        {
            if (!_closing) ShowError(string.Format(ProductStrings.Get("Puzzle.PickerFailed"), ex.Message));
        }
        finally
        {
            _pickerBusy = false;
            completion.TrySetResult();
            if (!_closing)
            {
                _chooseFolder.IsEnabled = true;
                _saveButton.IsEnabled = _cancelButton.IsEnabled = !_saving;
            }
        }
    }

    private void PopulateFolderChoices()
    {
        SetChoices(_sortBy, "AutoGroup.SortBy", SortByOptions.Select(option => option.Key).ToArray());
        SetChoices(_groupBy, "AutoGroup.GroupBy", GroupByKeys);
        SyncDirectionButtons();
    }

    private static void SetChoices(ComboBox box, string headerKey, string[] keys)
    {
        box.Header = null;
        AutomationProperties.SetName(box, ProductStrings.Get(headerKey));
        var selected = box.SelectedIndex;
        var refreshSelection = false;
        for (var index = 0; index < keys.Length; index++)
        {
            var text = ProductStrings.Get(keys[index]);
            if (index == box.Items.Count) box.Items.Add(new ComboBoxItem { Content = text });
            else if (box.Items[index] is ComboBoxItem item && !Equals(item.Content, text))
            {
                item.Content = text;
                refreshSelection |= index == selected;
            }
        }
        if (refreshSelection)
        {
            box.SelectedIndex = -1;
            box.SelectedIndex = selected;
        }
    }

    private void SettingChanged()
    {
        if (_adjusting) return;
        _adjusting = true;
        try
        {
            if (_group.Kind == StartGroupKind.RecentlyUsed)
            {
                var minimum = Medium > 0 ? Math.Max(2, AutoGroupRules.RowsForMedium(1, Medium)) : 1;
                if (_rows.Minimum != minimum) _rows.Minimum = minimum;
                var required = AutoGroupRules.RowsForMedium(_rows.Value, Medium);
                if (_rows.Value < required) _rows.Value = required;
            }
            _status.Clear();
        }
        finally { _adjusting = false; }
    }

    private void ResetDays()
    {
        if (_saving || _closing || _pickerBusy) return;
        _days.Value = AutoGroupRules.DefaultRecentlyAddedDays;
        ResetShown();
    }

    private void ResetRows()
    {
        if (_saving || _closing || _pickerBusy) return;
        _rows.Value = _group.Kind switch
        {
            StartGroupKind.RecentlyUsed => AutoGroupRules.DefaultRecentlyUsedRows,
            StartGroupKind.RecentlyAdded => AutoGroupRules.DefaultRecentlyAddedRows,
            StartGroupKind.Folder => AutoGroupRules.DefaultFolderRows,
            _ => AutoGroupRules.DefaultRecentlyUsedRows,
        };
        ResetShown();
    }

    private void ResetMedium()
    {
        if (_saving || _closing || _pickerBusy) return;
        _medium.Value = AutoGroupRules.DefaultRecentlyUsedMediumCount;
        ResetShown();
    }

    private void ResetShown()
    {
        _status.Show(ProductStrings.Get("Settings.DefaultsRestored"), transient: true, kind: FeedbackKind.Success);
    }

    private bool CommitInputs()
    {
        var valid = _rows.CommitPendingInput();
        if (_group.Kind == StartGroupKind.Folder)
        {
            valid &= FolderGroupRules.IsValidFolderPath(_folderPath);
        }
        else
        {
            valid &= _group.Kind == StartGroupKind.RecentlyAdded
                ? _days.CommitPendingInput()
                : _medium.CommitPendingInput();
        }
        if (!valid) ShowError(ProductStrings.Get("Common.CheckInput"));
        return valid;
    }

    private void ShowError(string message)
    {
        if (!_closing) _status.Show(message, kind: FeedbackKind.Failure);
    }

    internal async Task ShowAsync()
    {
        try { await OwnedDialogWindow.ShowAsync(_dialog); }
        finally { _closing = true; }
    }

    public bool HasUnsavedDraft => _group.Kind == StartGroupKind.Folder
        ? !_saved && ((!_autoRows.IsOn && (Rows != _initialRows || _rows.HasPendingInput)) || BuildFolderConfig() != _initialFolder)
        : !_saved && (Rows != _initialRows || Days != _initialDays || Medium != _initialMedium ||
            _rows.HasPendingInput || _days.HasPendingInput || _medium.HasPendingInput);

    public string? TrySaveNow()
    {
        if (_saving || _pickerBusy) return ProductStrings.Get("Wall.SettingsSaving");
        try
        {
            if (!CommitInputs()) return ProductStrings.Get("Common.CheckInput");
            var error = _saveSync is null
                ? ProductStrings.Get("Wall.SettingsSaving")
                : _saveSync(CurrentDraft());
            if (error is null) _saved = true;
            return error;
        }
        catch (Exception ex)
        {
            return string.Format(ProductStrings.Get("Common.SaveFailed"), ex.Message);
        }
    }

    public async Task WaitForPendingAsync() => await _pending;

    public Task<ExitDecision> ConfirmExitAsync() => _exit.ConfirmAsync();

    public void DiscardDraft() => Close();

    public void RequestDismiss()
    {
        if (_pickerBusy) return;
        if (HasUnsavedDraft) { _ = PromptDiscardAsync(); return; }
        Close();
    }

    public void Close()
    {
        if (_saving || _pickerBusy) return;
        _closing = true;
        _dialog.Hide();
    }

    public void RefreshStrings()
    {
        if (_exit.IsActive) return;
        var title = _group.Kind switch
        {
            StartGroupKind.RecentlyUsed => ProductStrings.Get("Wall.RecentlyUsedGroup.Title"),
            StartGroupKind.RecentlyAdded => ProductStrings.Get("Wall.RecentlyAddedGroup.Title"),
            StartGroupKind.Folder => !string.IsNullOrWhiteSpace(_group.Title)
                ? _group.Title
                : FolderGroupRules.DefaultDisplayTitle(_folderPath) is { Length: > 0 } leaf
                    ? leaf
                    : ProductStrings.Get("Wall.FolderGroup.Title"),
            _ => ProductStrings.Get("Wall.RecentlyAddedGroup.Title"),
        };
        AutomationProperties.SetName(_dialog, $"{ProductStrings.Get("Wall.Edit")} {title}");
        ActionIcon.Set(_saveButton, ProductStrings.Get("Common.Save"), ActionIcon.Save);
        ActionIcon.Set(_cancelButton, ProductStrings.Get("Common.Cancel"), ActionIcon.Cancel);
        ActionIcon.SetIcon(_resetDays, ProductStrings.Get("AutoGroup.ResetRetention"), ActionIcon.Reset);
        ActionIcon.SetIcon(_resetRows, ProductStrings.Get("AutoGroup.ResetRows"), ActionIcon.Reset);
        ActionIcon.SetIcon(_resetMedium, ProductStrings.Get("AutoGroup.ResetMedium"), ActionIcon.Reset);
        foreach (var (label, key) in _labels) label.Text = ProductStrings.Get(key);
        _days.SetNames(ProductStrings.Get("AutoGroup.Retention"), "− 1", "+ 1");
        _rows.SetNames(ProductStrings.Get("AutoGroup.Rows"),
            ProductStrings.Get("Layout.RemoveRow"), ProductStrings.Get("Layout.AddRow"));
        _medium.SetNames(ProductStrings.Get("AutoGroup.Medium"), "−", "+");

        if (_group.Kind == StartGroupKind.Folder)
        {
            _adjusting = true;
            try
            {
                PopulateFolderChoices();
            }
            finally { _adjusting = false; }
            AutomationProperties.SetName(_folderPathBox, ProductStrings.Get("AutoGroup.FolderPath"));
            AutomationProperties.SetName(_autoRows, ProductStrings.Get("AutoGroup.AutoRows"));
            ActionIcon.SetTip(_folderPathBox, ProductStrings.Get("AutoGroup.FolderPathHint"));
            ActionIcon.SetTip(_autoRows, ProductStrings.Get("AutoGroup.AutoRowsHint"));
            ActionIcon.SetIcon(_chooseFolder, ProductStrings.Get("AutoGroup.ChooseFolder"), ActionIcon.OpenFolderHorizontal);
        }
    }

    private void StartSave()
    {
        if (_saving || _closing || _pickerBusy) return;
        if (!CommitInputs()) return;
        _ = SaveAsync();
    }

    private async Task SaveAsync()
    {
        _saving = true;
        _saveButton.IsEnabled = _cancelButton.IsEnabled = _chooseFolder.IsEnabled = false;
        _status.Clear();
        try
        {
            var operation = _save(CurrentDraft());
            _pending = operation;
            var error = await operation;
            if (_closing) return;
            if (error is null)
            {
                _saved = true;
                _closing = true;
                _dialog.Hide();
            }
            else ShowError(error);
        }
        finally
        {
            _saving = false;
            _saveButton.IsEnabled = _cancelButton.IsEnabled = _chooseFolder.IsEnabled = true;
        }
    }

    private async Task PromptDiscardAsync()
    {
        var decision = await _exit.ConfirmAsync();
        switch (decision)
        {
            case ExitDecision.SaveAndExit:
                if (CommitInputs()) await SaveAsync();
                break;
            case ExitDecision.DiscardAndExit: Close(); break;
            default: _exit.Cancel(); break;
        }
    }

    private void PromptDiscard() => _ = PromptDiscardAsync();
}
