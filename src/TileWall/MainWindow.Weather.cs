using Microsoft.UI.Windowing;
using TileWall.ApplicationModel;
using TileWall.Core.Components;
using TileWall.Core.Settings;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private WeatherRefreshCoordinator? _weather;
    private WeatherPagesDialog? _weatherPages;

    private bool WeatherWallVisible => !_viewBlocked && !_windowClosing && !ShutdownStarted &&
        (HasVisibleSecondaryWalls || AppWindow.IsVisible &&
            AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized });

    internal void ConnectWeather(WeatherRefreshCoordinator weather)
    {
        _weather = weather;
        Surface.ResolveWeather = weather.DisplayFor;
        weather.Changed += () =>
        {
            _weatherPages?.RefreshReading();
            if (!WeatherWallVisible) return;
            if (Surface.ImagesActive) Surface.RefreshWeather();
            foreach (var wall in _secondaryWalls.Values)
                if (wall.IsVisible) wall.Surface.RefreshWeather();
        };
    }

    private void SynchronizeWeather(WallDocument document)
    {
        var detail = _weatherPages?.DetailMember;
        _weather?.Synchronize(document, WeatherWallVisible,
            detail is null ? null : FindMember(detail.Id) as WeatherMember);
    }

    private Task CreateWeatherAsync(string? groupId, int lane, WeatherProvider provider, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || !_hasDocument) return Task.CompletedTask;
        return QueueUserMutationAsync(() =>
        {
            var place = WeatherLocations.GetDefault(provider, WallLanguages.ResolveTag(Settings.LanguageMode));
            var error = AddDefaultMember(new WeatherMember
            {
                Id = $"weather-{Guid.NewGuid():N}",
                Provider = provider,
                LocationKey = place.Key,
                LocationLabel = place.Label,
                LocalBounds = WeatherComponentRules.Bounds(WeatherComponentRules.DefaultSize),
            }, groupId, lane);
            if (error is null) ReportWallStatus(string.Format(ProductStrings.Get("Weather.DefaultNotice"), place.Label), origin, FeedbackKind.Information);
            else ReportWallStatus(error, origin);
            return Task.CompletedTask;
        });
    }

    private async Task OpenWeatherAsync(string id, bool openMap = false, SecondaryWallWindow? origin = null)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || FindMember(id) is not WeatherMember) return;
        try
        {
            if (!await BeginModalAsync(origin) || FindMember(id) is not WeatherMember) return;
            var tabs = Document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group =>
                MemberLayoutOrder.Order(group.Members).OfType<WeatherMember>()
                    .Select(member => new WeatherPageTab(member, group.Title))).ToArray();
            _weatherPages = new WeatherPagesDialog(DialogOwner, tabs, id,
                memberId => FindMember(memberId) as WeatherMember, member => _weather?.DisplayFor(member),
                SaveWeatherLocation, () => SynchronizeWeather(Document));
            ActiveDialog = _weatherPages;
            await _weatherPages.ShowAsync(openMap);
        }
        catch (Exception error)
        {
            ReportWallStatus(string.Format(ProductStrings.Get("Wall.EditFailed"), error.Message), origin);
        }
        finally
        {
            _weatherPages = null;
            if (_hasDocument) SynchronizeWeather(Document);
            EndModal();
        }
    }

    private string? SaveWeatherLocation(WeatherMember original, WeatherLocation place)
    {
        if (PersistenceInteractionBlocked || _windowClosing || ShutdownStarted)
            return ProductStrings.Get("Wall.SettingsSaving");
        if (FindMember(original.Id) is not WeatherMember current || current.Provider != original.Provider ||
            current.LocationKey != original.LocationKey || current.LocationLabel != original.LocationLabel)
            return ProductStrings.Get("Wall.Rejection.ObjectNotFound");
        if (current.LocationKey == place.Key && current.LocationLabel == place.Label) return null;
        return Apply(new ReplaceMemberAction(Document.Generation, current.Id, current with
            { LocationKey = place.Key, LocationLabel = place.Label }));
    }

    private void ChangeWeatherUnit(string id, WeatherTemperatureUnit unit, SecondaryWallWindow? origin)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || _windowClosing || ShutdownStarted) return;
        _ = QueueUserMutationAsync(() =>
        {
            if (PersistenceMutationBlocked || _modal || _viewBlocked ||
                FindMember(id) is not WeatherMember member || member.TemperatureUnit == unit)
                return Task.CompletedTask;
            var error = Apply(new ReplaceMemberAction(Document.Generation, id, member with { TemperatureUnit = unit }));
            if (error is not null) ReportWallStatus(error, origin);
            return Task.CompletedTask;
        });
    }
}
