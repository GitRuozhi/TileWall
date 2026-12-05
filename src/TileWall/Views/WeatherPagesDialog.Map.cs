using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TileWall.ApplicationModel;
using TileWall.Core.Components;
using TileWall.Core.Wall;
using TileWall.Resources;

namespace TileWall.Views;

internal sealed partial class WeatherPagesDialog
{
    private sealed record CityChoice(string Id, string Name, string Region, WeatherCity? City, WeatherLocation? Stored);
    private WeatherMember? _mapMember;
    private TextBox? _citySearch, _typedCity;
    private Expander? _manual;
    private ListView? _cityList;
    private Button? _confirmCity, _cancelMap, _zoomIn, _zoomOut, _resetMap;
    private TextBlock? _manualHint, _locationPrivacy, _cityListHeading;
    private StatusOverlay? _mapFeedback;
    private WeatherWorldMap? _world;
    private CityChoice? _choice;
    private string? _currentCityId;
    private HashSet<string> _existingCities = [];
    private List<CityChoice> _storedCities = [];
    private readonly Dictionary<string, ListViewItem> _cityRows = new(StringComparer.Ordinal);
    private readonly TextBlock[] _legend = [Caption(string.Empty, 12), Caption(string.Empty, 12), Caption(string.Empty, 12)];
    private bool _updatingCities;
    private string? _unsupportedCityId;
    private bool _invalidManualLocation;
    private WeatherLocation? _failedCitySave;

    private Grid BuildMap(WeatherMember member)
    {
        _mapMember = member;
        _choice = null;
        ReadSavedCities(member);
        _citySearch = new TextBox();
        _typedCity = new TextBox { MaxLength = WeatherComponentRules.MaximumLocationLength };
        _manualHint = Caption(string.Empty, 12, wrap: true);
        _manual = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Spacing = 6, Children = { _typedCity, _manualHint } },
        };
        _cityList = new ListView { SelectionMode = ListViewSelectionMode.Single };
        _cityListHeading = Caption(string.Empty, strong: true);
        _mapFeedback = new();
        _unsupportedCityId = null;
        _invalidManualLocation = false;
        _failedCitySave = null;
        _locationPrivacy = Caption(string.Empty, 12, wrap: true);
        AutomationProperties.SetAutomationId(_citySearch, "weather-city-search");
        AutomationProperties.SetAutomationId(_cityList, "weather-city-list");
        AutomationProperties.SetAutomationId(_typedCity, "weather-city-manual-input");
        AutomationProperties.SetAutomationId(_manual, "weather-city-manual");
        AutomationProperties.SetAutomationId(_mapFeedback, "weather-map-feedback");

        _world = new WeatherWorldMap(_currentCityId, _existingCities, SelectFromMap);
        _zoomIn = new Button { Content = "+", Width = 36 };
        _zoomOut = new Button { Content = "−", Width = 36 };
        _resetMap = new Button { Content = "↺", Width = 36 };
        _zoomIn.Click += (_, _) => _world.ChangeZoom(1);
        _zoomOut.Click += (_, _) => _world.ChangeZoom(-1);
        _resetMap.Click += (_, _) => _world.Reset();
        _confirmCity = new Button { IsEnabled = false };
        _cancelMap = new Button();
        AutomationProperties.SetAutomationId(_confirmCity, "weather-confirm-city");
        AutomationProperties.SetAutomationId(_cancelMap, "weather-cancel-map");
        _confirmCity.Click += (_, _) => ConfirmCity();
        _cancelMap.Click += (_, _) => ShowDetail(focusCity: true);

        var sidebar = new Grid { RowSpacing = 8 };
        sidebar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        sidebar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        sidebar.RowDefinitions.Add(new() { Height = Star() });
        sidebar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Place(sidebar, _cityListHeading);
        Place(sidebar, _citySearch, row: 1);
        Place(sidebar, _cityList, row: 2);
        Place(sidebar, _manual, row: 3);

        var mapPane = new Grid { RowSpacing = 10 };
        mapPane.RowDefinitions.Add(new() { Height = Star() });
        mapPane.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var mapFrame = new Grid();
        mapFrame.Children.Add(_world);
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8),
            Children = { _zoomOut, _zoomIn, _resetMap },
        };
        mapFrame.Children.Add(controls);
        mapFrame.Children.Add(new FeedbackHost(_mapFeedback));
        mapPane.Children.Add(mapFrame);
        var legend = Columns(6, Star(), Star(), Star());
        for (var index = 0; index < _legend.Length; index++)
        {
            // RefreshStrings can run repeatedly, and the current map is rebuilt on each visit.
            _legend[index] = Caption(string.Empty, 12, wrap: true);
            Place(legend, _legend[index], column: index);
        }
        Place(mapPane, legend, row: 1);

        var columns = Columns(13, new GridLength(.29, GridUnitType.Star), new GridLength(.71, GridUnitType.Star));
        columns.ColumnDefinitions[0].MinWidth = 160;
        columns.ColumnDefinitions[0].MaxWidth = 238;
        Place(columns, sidebar);
        Place(columns, mapPane, column: 1);

        var footer = new Grid { RowSpacing = 4 };
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var footerActions = Columns(8, Star(), GridLength.Auto, GridLength.Auto);
        Place(footerActions, _cancelMap, column: 1);
        Place(footerActions, _confirmCity, column: 2);
        footer.Children.Add(footerActions);
        Place(footer, _locationPrivacy, row: 1);

        var page = new Grid { RowSpacing = 10 };
        page.RowDefinitions.Add(new() { Height = Star() });
        page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        page.Children.Add(columns);
        Place(page, footer, row: 1);

        _citySearch.TextChanged += (_, _) => RebuildCityList();
        _cityList.SelectionChanged += (_, _) =>
        {
            if (!_updatingCities && _cityList.SelectedItem is ListViewItem { Tag: CityChoice choice })
                SelectChoice(choice, focusMap: true);
        };
        _manual.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) => UpdateCityCandidate());
        _typedCity.TextChanged += (_, _) => UpdateCityCandidate();

        RefreshMapStrings();
        return page;
    }

    private void ReadSavedCities(WeatherMember active)
    {
        _existingCities.Clear();
        _storedCities = [];
        _currentCityId = null;
        foreach (var tab in _tabs)
        {
            if (_findMember(tab.Member.Id) is not { LocationKey: { Length: > 0 } key } member) continue;
            var label = CityName(member);
            var city = WeatherCityCatalog.Find(member.Provider, key, label);
            var id = city?.Id ?? $"manual-{member.Provider}-{key}";
            if (member.Id == active.Id) _currentCityId = id;
            else _existingCities.Add(id);
            if (_storedCities.Any(item => item.Id == id)) continue;
            _storedCities.Add(city is not null ? MakeChoice(city) :
                new CityChoice(id, label, ProviderName(member), null, member.Provider == active.Provider ? new WeatherLocation(key, label) : null));
        }
        _choice = _storedCities.Find(item => item.Id == _currentCityId);
    }

    private void RefreshMapStrings()
    {
        if (_mapMember is not { } member || _citySearch is null || _cityList is null ||
            _cityListHeading is null || _manual is null || _typedCity is null || _manualHint is null ||
            _locationPrivacy is null || _confirmCity is null || _cancelMap is null ||
            _zoomIn is null || _zoomOut is null || _resetMap is null || _world is null) return;
        _cityListHeading.Text = T("Cities");
        _citySearch.PlaceholderText = T("FindCity");
        AutomationProperties.SetName(_citySearch, T("FindCity"));
        AutomationProperties.SetName(_cityList, T("Cities"));
        _manual.Header = T("ManualCity");
        _typedCity.PlaceholderText = T("LocationField");
        AutomationProperties.SetName(_typedCity, T("LocationField"));
        _manualHint.Text = T(member.Provider == WeatherProvider.Dwd ? "DwdLocationHint" : "LocationHint");
        _locationPrivacy.Text = Format("LocationPrivacy", ProviderName(member));
        ActionIcon.Set(_confirmCity, T("ConfirmCity"), ActionIcon.Save);
        ActionIcon.Set(_cancelMap, ProductStrings.Get("Common.Cancel"), ActionIcon.Cancel);
        LabelMapControl(_zoomIn, "ZoomIn");
        LabelMapControl(_zoomOut, "ZoomOut");
        LabelMapControl(_resetMap, "ResetMap");
        _legend[0].Text = $"○  {T("CityUnmatched")}";
        _legend[1].Text = $"●  {T("CityExisting")}";
        _legend[2].Text = $"◎  {T("CityCurrent")}";
        _world.UpdateStrings(T("MapPage"), CityMarkerLabel);
        RebuildCityList();
        UpdateCityCandidate();
    }

    private void LabelMapControl(Button button, string key)
    {
        AutomationProperties.SetName(button, T(key));
        ActionIcon.SetTip(button, T(key));
    }

    private void RebuildCityList()
    {
        if (_cityList is null || _citySearch is null) return;
        var search = _citySearch.Text.Trim();
        var choices = _storedCities.Where(item => search.Length == 0 ||
            Culture.CompareInfo.IndexOf(item.Name + " " + item.Region, search,
                System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0);
        var results = choices.Concat(WeatherCityCatalog.Search(search, LanguageTag, limit: search.Length == 0 ? 42 : 95)
            .Select(MakeChoice)).DistinctBy(item => item.Id).ToList();
        if (_choice is { } selected && results.All(item => item.Id != selected.Id))
            results.Insert(0, selected);
        _updatingCities = true;
        try
        {
            _cityRows.Clear();
            _cityList.Items.Clear();
            foreach (var choice in results)
            {
                var state = T(CityStateKey(choice.Id));
                var caption = string.IsNullOrWhiteSpace(choice.Region) ? state : $"{choice.Region} · {state}";
                var content = new StackPanel { Spacing = 1, Children = { Caption(choice.Name, strong: true), Caption(caption, 12) } };
                var item = new ListViewItem { Content = content, Tag = choice, Padding = new Thickness(10, 7, 7, 7) };
                AutomationProperties.SetName(item, $"{choice.Name} · {caption}");
                AutomationProperties.SetAutomationId(item, "weather-city-" + choice.Id);
                ActionIcon.SetTip(item, $"{choice.Name} · {caption}");
                _cityRows.Add(choice.Id, item);
                _cityList.Items.Add(item);
            }
            if (_choice is { } current && _cityRows.TryGetValue(current.Id, out var selection))
                _cityList.SelectedItem = selection;
        }
        finally { _updatingCities = false; }
    }

    private static CityChoice MakeChoice(WeatherCity city) =>
        new(city.Id, city.GetName(LanguageTag), city.Region, city, null);

    private string CityStateKey(string id) =>
        id == _currentCityId ? "CityCurrent" : _existingCities.Contains(id) ? "CityExisting" : "CityUnmatched";

    private string CityMarkerLabel(WeatherCity city) => $"{city.GetName(LanguageTag)} · {T(CityStateKey(city.Id))}";

    private void SelectFromMap(WeatherCity city)
    {
        var choice = MakeChoice(city);
        SelectChoice(choice, focusMap: false);
        if (_cityList is null || !_cityRows.TryGetValue(choice.Id, out var row)) return;
        _updatingCities = true;
        try
        {
            _cityList.SelectedItem = row;
            _cityList.ScrollIntoView(row);
        }
        finally { _updatingCities = false; }
    }

    private void SelectChoice(CityChoice choice, bool focusMap)
    {
        _choice = choice;
        if (_manual is not null) _manual.IsExpanded = false;
        if (!_cityRows.ContainsKey(choice.Id)) RebuildCityList();
        _world?.Select(choice.City, focusMap);
        UpdateCityCandidate();
    }

    private void UpdateCityCandidate()
    {
        if (_confirmCity is null || _mapFeedback is null || _mapMember is not { } member) return;
        var typing = _manual?.IsExpanded == true;
        var sameCity = _choice?.Id == _currentCityId;
        var selected = _choice;
        var supported = selected is not null && (sameCity || CanResolve(selected, member, out _));
        _confirmCity.IsEnabled = typing
            ? !string.IsNullOrWhiteSpace(_typedCity?.Text) : !sameCity && supported;

        if (_failedCitySave is { } failed)
        {
            if (TryResolveCity(member, out var current) && current == failed) return;
            _failedCitySave = null;
            _mapFeedback.Clear();
        }
        if (_invalidManualLocation)
        {
            if (typing && !TryResolveCity(member, out _)) return;
            _invalidManualLocation = false;
            _mapFeedback.Clear();
        }

        if (typing && _unsupportedCityId is not null && !TryResolveCity(member, out _)) return;

        var unsupported = !typing && !supported ? selected : null;
        if (unsupported?.Id == _unsupportedCityId) return;
        _unsupportedCityId = unsupported?.Id;
        if (unsupported is null) _mapFeedback.Clear();
        else _mapFeedback.Show(Format("CityUnsupported", unsupported.Name, ProviderName(member)), kind: FeedbackKind.Failure);
    }

    private static bool CanResolve(CityChoice choice, WeatherMember member, out WeatherLocation location)
    {
        if (choice.City is { } city)
            return WeatherCityCatalog.TryResolve(member.Provider, city, LanguageTag, out location);
        if (choice.Stored is { } stored)
        {
            location = stored;
            return true;
        }
        location = default;
        return false;
    }

    private void ConfirmCity()
    {
        if (_mapMember is not { } member || _mapFeedback is null) return;
        if (!TryResolveCity(member, out var location))
        {
            _invalidManualLocation = _manual?.IsExpanded == true;
            _mapFeedback.Show(T(member.Provider == WeatherProvider.Dwd ? "DwdLocationInvalid" : "LocationInvalid"),
                kind: FeedbackKind.Failure);
            return;
        }

        string? error;
        try { error = _save(member, location); }
        catch (Exception exception)
        {
            error = string.Format(Culture, ProductStrings.Get("Wall.EditFailed"), exception.Message);
        }
        if (error is not null)
        {
            _failedCitySave = location;
            _mapFeedback.Show(error, kind: FeedbackKind.Failure);
            return;
        }
        ShowDetail(focusCity: true);
    }

    private bool TryResolveCity(WeatherMember member, out WeatherLocation location)
    {
        if (_manual?.IsExpanded == true)
            return WeatherLocations.TryResolve(member.Provider, _typedCity?.Text, out location);
        if (_choice is { } choice) return CanResolve(choice, member, out location);
        location = default;
        return false;
    }

    private void ClearMapFeedback()
    {
        _mapFeedback?.Clear();
        _mapFeedback = null;
        _mapMember = null;
    }
}
