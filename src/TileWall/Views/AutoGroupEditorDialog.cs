using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;

namespace TileWall.Views;

internal sealed record AutoGroupDraft(int Rows, int Days, int MediumCount);

/// <summary>Compact editor for the two automatic groups. It has no preview;
/// the wall itself is updated by the caller's transaction.</summary>
internal sealed partial class AutoGroupEditorDialog : IWallDialogSession
{
    private const double LabelWidth = 88;

    private readonly StartGroup _group;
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
    private readonly int _initialDays, _initialRows, _initialMedium;
    private Task _pending = Task.CompletedTask;
    private bool _saving, _saved, _closing, _adjusting;

    internal AutoGroupEditorDialog(Window owner, StartGroup group,
        Func<AutoGroupDraft, Task<string?>> save,
        Func<AutoGroupDraft, string?>? saveSync = null)
    {
        _group = group;
        _save = save;
        _saveSync = saveSync;
        _initialDays = group.AutomaticRetentionDays;
        _initialRows = group.AutomaticRows;
        _initialMedium = group.AutomaticMediumCount;
        _days.Value = _initialDays;
        _rows.Value = _initialRows;
        _medium.Value = _initialMedium;

        var form = new StackPanel { Spacing = 12 };
        if (group.Kind == StartGroupKind.RecentlyAdded)
            form.Children.Add(Row("AutoGroup.Retention", _days, "AutoGroup.Days", _resetDays));
        form.Children.Add(Row("AutoGroup.Rows", _rows, "AutoGroup.RowUnit", _resetRows));
        if (group.Kind == StartGroupKind.RecentlyUsed)
            form.Children.Add(Row("AutoGroup.Medium", _medium, null, _resetMedium));

        var page = new Grid
        {
            Width = 380, MinWidth = 380, RowSpacing = 12,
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
        AutomationProperties.SetAutomationId(_saveButton, "auto-group-save");
        AutomationProperties.SetAutomationId(_cancelButton, "auto-group-cancel");
        AutomationProperties.SetAutomationId(_status, "auto-group-status");
        _resetDays.Click += (_, _) => ResetDays();
        _resetRows.Click += (_, _) => ResetRows();
        _resetMedium.Click += (_, _) => ResetMedium();
        _saveButton.Click += (_, _) => StartSave();
        _cancelButton.Click += (_, _) => RequestDismiss();
        _rows.ValueChanged += _ => SettingChanged();
        _days.ValueChanged += _ => SettingChanged();
        _medium.ValueChanged += _ => SettingChanged();
        _exit = new DialogExitPrompt(_dialog);
        _dialog.Closing += (_, e) =>
        {
            if (_exit.IsActive) { e.Cancel = true; _exit.Cancel(); }
            else if (_saving && !_saved) e.Cancel = true;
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

    private Grid Row(string labelKey, IntegerStepper stepper, string? unitKey, Button reset)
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
        return VisualStyles.FormRow(label, value, LabelWidth, 8);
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
        if (_saving || _closing) return;
        _days.Value = AutoGroupRules.DefaultRecentlyAddedDays;
        ResetShown();
    }

    private void ResetRows()
    {
        if (_saving || _closing) return;
        _rows.Value = _group.Kind == StartGroupKind.RecentlyUsed
            ? AutoGroupRules.DefaultRecentlyUsedRows : AutoGroupRules.DefaultRecentlyAddedRows;
        ResetShown();
    }

    private void ResetMedium()
    {
        if (_saving || _closing) return;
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
        valid &= _group.Kind == StartGroupKind.RecentlyAdded
            ? _days.CommitPendingInput()
            : _medium.CommitPendingInput();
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

    public bool HasUnsavedDraft =>
        !_saved && (Rows != _initialRows || Days != _initialDays || Medium != _initialMedium ||
            _rows.HasPendingInput || _days.HasPendingInput || _medium.HasPendingInput);

    public string? TrySaveNow()
    {
        if (_saving) return ProductStrings.Get("Wall.SettingsSaving");
        try
        {
            if (!CommitInputs()) return ProductStrings.Get("Common.CheckInput");
            var error = _saveSync is null
                ? ProductStrings.Get("Wall.SettingsSaving")
                : _saveSync(new AutoGroupDraft(Rows, Days, Medium));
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
        if (HasUnsavedDraft) { _ = PromptDiscardAsync(); return; }
        Close();
    }

    public void Close()
    {
        if (_saving) return;
        _closing = true;
        _dialog.Hide();
    }

    public void RefreshStrings()
    {
        if (_exit.IsActive) return;
        var title = ProductStrings.Get(_group.Kind == StartGroupKind.RecentlyUsed
            ? "Wall.RecentlyUsedGroup.Title" : "Wall.RecentlyAddedGroup.Title");
        AutomationProperties.SetName(_dialog, $"{ProductStrings.Get("Wall.Edit")} {title}");
        ActionIcon.Set(_saveButton, ProductStrings.Get("Common.Save"), ActionIcon.Save);
        ActionIcon.Set(_cancelButton, ProductStrings.Get("Common.Cancel"), ActionIcon.Cancel);
        ActionIcon.SetIcon(_resetDays, $"{ProductStrings.Get("Settings.Reset")} {ProductStrings.Get("AutoGroup.Retention")}", ActionIcon.Reset);
        ActionIcon.SetIcon(_resetRows, $"{ProductStrings.Get("Settings.Reset")} {ProductStrings.Get("AutoGroup.Rows")}", ActionIcon.Reset);
        ActionIcon.SetIcon(_resetMedium, $"{ProductStrings.Get("Settings.Reset")} {ProductStrings.Get("AutoGroup.Medium")}", ActionIcon.Reset);
        foreach (var (label, key) in _labels) label.Text = ProductStrings.Get(key);
        _days.SetNames(ProductStrings.Get("AutoGroup.Retention"), "− 1", "+ 1");
        _rows.SetNames(ProductStrings.Get("AutoGroup.Rows"),
            ProductStrings.Get("Layout.RemoveRow"), ProductStrings.Get("Layout.AddRow"));
        _medium.SetNames(ProductStrings.Get("AutoGroup.Medium"), "−", "+");
    }

    private void StartSave()
    {
        if (_saving || _closing) return;
        if (!CommitInputs()) return;
        _ = SaveAsync();
    }

    private async Task SaveAsync()
    {
        _saving = true;
        _saveButton.IsEnabled = _cancelButton.IsEnabled = false;
        _status.Clear();
        try
        {
            var operation = _save(new AutoGroupDraft(Rows, Days, Medium));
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
            _saveButton.IsEnabled = _cancelButton.IsEnabled = true;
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
