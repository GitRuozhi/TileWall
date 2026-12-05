using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TileWall.ApplicationModel;
using TileWall.Core.Settings;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;
using VirtualKey = Windows.System.VirtualKey;

namespace TileWall.Views;

internal sealed record WeatherPageTab(WeatherMember Member, string? GroupTitle);

internal sealed partial class WeatherPagesDialog : IWallDialogSession
{
    private readonly ContentDialog _dialog;
    private readonly Grid _page = new() { RowSpacing = 12, Padding = new Thickness(22, 16, 22, 18) };
    private readonly Grid _body = new();
    private readonly Button _back = new();
    private readonly Button _close = new();
    private readonly TextBlock _title = Caption(string.Empty, 20, strong: true);
    private readonly DispatcherQueueTimer _clock;
    private readonly IReadOnlyList<WeatherPageTab> _tabs;
    private readonly Func<string, WeatherMember?> _findMember;
    private readonly Func<WeatherMember, WeatherDisplay?> _displayFor;
    private readonly Func<WeatherMember, WeatherLocation, string?> _save;
    private readonly Action _demandChanged;
    private string _activeId;
    private bool _showingMap, _closed;

    internal WeatherPagesDialog(Window owner, IReadOnlyList<WeatherPageTab> tabs, string selectedId,
        Func<string, WeatherMember?> findMember, Func<WeatherMember, WeatherDisplay?> displayFor,
        Func<WeatherMember, WeatherLocation, string?> save, Action demandChanged)
    {
        _tabs = tabs;
        _activeId = selectedId;
        _findMember = findMember;
        _displayFor = displayFor;
        _save = save;
        _demandChanged = demandChanged;

        var budget = OwnedDialogWindow.ContentBudget(owner, previewPage: true);
        _page.Width = Math.Min(940, budget.Width);
        _page.MinWidth = Math.Min(572, _page.Width);
        _page.Height = Math.Min(680, budget.Height);
        _page.MinHeight = Math.Min(408, _page.Height);
        _page.MaxHeight = budget.Height;
        _page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _page.RowDefinitions.Add(new() { Height = Star() });
        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level1);
        AutomationProperties.SetAutomationId(_back, "weather-page-back");
        AutomationProperties.SetAutomationId(_close, "weather-page-close");
        _back.Click += (_, _) => ShowDetail(focusCity: true);
        _close.Click += (_, _) => Close();
        var header = Columns(8, GridLength.Auto, Star(), GridLength.Auto);
        Place(header, _back, column: 0);
        Place(header, _title, column: 1);
        Place(header, _close, column: 2);
        _page.Children.Add(header);
        Place(_page, _body, row: 1);

        _dialog = new ContentDialog
        {
            XamlRoot = (owner.Content as FrameworkElement)?.XamlRoot,
            Content = _page, DefaultButton = ContentDialogButton.None,
        };
        _dialog.Resources["ContentDialogMaxWidth"] = budget.Width + 48;
        _dialog.Resources["ContentDialogMaxHeight"] = budget.Height + 180;
        OwnedDialogWindow.EnablePageChrome(_dialog, _page);
        OwnedDialogWindow.EnableUserResize(_dialog);
        AutomationProperties.SetAutomationId(_dialog, "weather-pages");
        _dialog.Opened += (_, _) => FocusPage();
        _dialog.Closing += (_, _) => _closed = true;
        _page.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key != VirtualKey.Escape) return;
            if (_showingMap) ShowDetail(focusCity: true);
            else Close();
            args.Handled = true;
        }), true);
        _clock = _page.DispatcherQueue.CreateTimer();
        _clock.Interval = TimeSpan.FromMinutes(1);
        _clock.Tick += (_, _) => RefreshReading();
    }

    internal WeatherMember? DetailMember => !_showingMap && !_closed ? _findMember(_activeId) : null;

    internal async Task ShowAsync(bool openMap)
    {
        try
        {
            if (openMap) ShowMap(focus: false);
            else ShowDetail();
            _clock.Start();
            await OwnedDialogWindow.ShowAsync(_dialog);
        }
        finally
        {
            _closed = true;
            _clock.Stop();
            ClearMapFeedback();
        }
    }

    private void ShowDetail(bool focusCity = false)
    {
        _showingMap = false;
        ClearMapFeedback();
        _body.Children.Clear();
        _body.Children.Add(BuildDetail());
        SetHeader();
        _demandChanged();
        RefreshReading();
        if (focusCity) FocusPage();
    }

    private void ShowMap(bool focus = true)
    {
        if (_findMember(_activeId) is not { } member) return;
        _showingMap = true;
        _body.Children.Clear();
        _body.Children.Add(BuildMap(member));
        SetHeader();
        _demandChanged();
        if (focus) FocusPage();
    }

    private void SetHeader()
    {
        _title.Text = T(_showingMap ? "MapPage" : "DetailsPage");
        _back.Visibility = _showingMap ? Visibility.Visible : Visibility.Collapsed;
        ActionIcon.SetIcon(_back, T("BackToWeather"), ActionIcon.Previous);
        ActionIcon.SetIcon(_close, ProductStrings.Get("Common.Close"), ActionIcon.Cancel);
        OwnedDialogWindow.SetPageName(_dialog, _title.Text);
    }

    private void FocusPage()
    {
        Control? control = _showingMap ? _citySearch : _cityButton;
        if (control is null) return;
        if (control.IsLoaded) OwnedDialogWindow.RestorePageFocus(_dialog, control);
        else control.Loaded += RestoreFocus;

        void RestoreFocus(object sender, RoutedEventArgs args)
        {
            control.Loaded -= RestoreFocus;
            OwnedDialogWindow.RestorePageFocus(_dialog, control);
        }
    }

    public bool HasUnsavedDraft => false;
    public Task<ExitDecision> ConfirmExitAsync() => Task.FromResult(ExitDecision.DiscardAndExit);
    public string? TrySaveNow() => null;
    public void DiscardDraft() { }
    public Task WaitForPendingAsync() => Task.CompletedTask;
    public void RequestDismiss() => Close();

    public void Close()
    {
        _closed = true;
        _dialog.Hide();
    }

    public void RefreshStrings()
    {
        SetHeader();
        if (_showingMap) RefreshMapStrings();
        else
        {
            RefreshTabLabels();
            _readingStamp = null;
            RefreshReading();
        }
    }

    private static string T(string key) => ProductStrings.Get("Weather." + key);
    private static string LanguageTag => WallLanguages.ResolveTag(ProductStrings.Language);
    private static CultureInfo Culture => CultureInfo.GetCultureInfo(LanguageTag);
    private static string Format(string key, params object[] args) => string.Format(Culture, T(key), args);
    private static GridLength Star() => new(1, GridUnitType.Star);
    private static GridLength Pixels(double width) => new(width);

    private static Grid Columns(double gap, params GridLength[] widths)
    {
        var grid = new Grid { ColumnSpacing = gap };
        foreach (var width in widths) grid.ColumnDefinitions.Add(new() { Width = width });
        return grid;
    }

    private static void Place(Grid grid, FrameworkElement element, int row = 0, int column = 0)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static TextBlock Caption(string text, double font = 14, bool strong = false, bool wrap = false) => new()
    {
        Text = text, FontSize = font, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static string CityName(WeatherMember member) =>
        string.IsNullOrWhiteSpace(member.LocationLabel) ? T("Configure") : member.LocationLabel;

    private static string ProviderName(WeatherMember member) => T($"Provider.{member.Provider}");
}
