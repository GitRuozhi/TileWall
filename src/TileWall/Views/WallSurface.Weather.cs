using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TileWall.ApplicationModel;
using TileWall.Core.Wall;

namespace TileWall.Views;

public sealed partial class WallSurface
{
    internal bool HasWeatherViews => _puzzles.Values.Any(tile => tile.Weather is not null);
    internal Func<WeatherMember, WeatherDisplay?>? ResolveWeather { get; set; }
    internal event Action<string?, int, WeatherProvider>? NewWeatherRequested;
    internal event Action<string>? WeatherLocationRequested;
    internal event Action<string, WeatherTemperatureUnit>? WeatherUnitRequested;

    internal void RefreshWeather()
    {
        foreach (var tile in _puzzles.Values)
        {
            if (tile.Member is not WeatherMember member || tile.Weather is not { } view) continue;
            view.Update(ResolveWeather?.Invoke(member));
            PresentWeatherAccessibility(tile);
        }
    }

    internal void RefreshWeatherAppearance()
    {
        foreach (var tile in _puzzles.Values) tile.Weather?.RefreshAppearance();
    }

    internal void SetWeatherAnimations(IReadOnlySet<string>? visible)
    {
        foreach (var (id, tile) in _puzzles)
            tile.Weather?.SetRunning(visible?.Contains(id) == true);
    }

    internal bool SuppressWeatherForCapture(bool suppress)
    {
        if (!HasWeatherViews) return false;
        if (suppress)
        {
            foreach (var tile in _puzzles.Values)
                if (tile.Member is WeatherMember && tile.Weather is { } view)
                    view.Update(null);
            return true;
        }
        RefreshWeather();
        return true;
    }

    private static void PresentWeatherAccessibility(MemberTile tile)
    {
        if (tile.Weather is not { } view || tile.Activation is not { } button) return;
        if (AutomationProperties.GetName(button) != view.AccessibleName)
            AutomationProperties.SetName(button, view.AccessibleName);
        tile.SetTooltipText(view.HoverText);
    }
}
