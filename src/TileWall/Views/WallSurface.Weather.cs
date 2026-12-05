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
    private readonly Dictionary<string, WeatherMemberView> _weatherViews = new(StringComparer.Ordinal);
    internal bool HasWeatherViews => _weatherViews.Count != 0;
    internal Func<WeatherMember, WeatherDisplay?>? ResolveWeather { get; set; }
    internal event Action<string?, int, WeatherProvider>? NewWeatherRequested;
    internal event Action<string>? WeatherLocationRequested;
    internal event Action<string, WeatherTemperatureUnit>? WeatherUnitRequested;

    private Button CreateWeatherButton(WeatherMember member)
    {
        var view = WallMemberVisualFactory.CreateWeather(member, _metrics, _document!.Settings.VisualStyle,
            ResolveWeather?.Invoke(member));
        var corners = view.CornerRadius;
        var wrapper = new Grid { CornerRadius = corners };
        AutomationProperties.SetAccessibilityView(view, AccessibilityView.Raw);
        wrapper.Children.Add(view);
        var cue = new Border { CornerRadius = corners, BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent), IsHitTestVisible = false };
        wrapper.Children.Add(cue);
        _cues[member.Id] = cue;
        var button = new Button
        {
            Content = wrapper, Padding = new Thickness(0), BorderThickness = new Thickness(0), CornerRadius = corners,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Tag = $"member:{member.Id}",
        };
        AutomationProperties.SetAutomationId(button, $"member-{member.Id}");
        PresentWeatherAccessibility(button, view);
        _weatherViews.Add(member.Id, view);
        _memberInteractions[member.Id] = WallMemberVisualFactory.ConfigureInteraction(button, wrapper, corners);
        if (!IsSecondaryView) AttachMemberContextMenu(button, member);
        button.Click += (_, _) =>
        {
            if (_searchNonMatches?.Contains(member.Id) != true) MemberInvoked?.Invoke(member.Id);
        };
        return button;
    }

    internal void RefreshWeather()
    {
        foreach (var (id, view) in _weatherViews)
        {
            if (_memberModels[id] is not WeatherMember member) continue;
            view.Update(ResolveWeather?.Invoke(member));
            PresentWeatherAccessibility(_buttons[id], view);
        }
    }

    internal void RefreshWeatherAppearance()
    {
        foreach (var view in _weatherViews.Values) view.RefreshAppearance();
    }

    internal void SetWeatherAnimations(IReadOnlySet<string>? visible)
    {
        foreach (var (id, view) in _weatherViews)
            view.SetRunning(visible?.Contains(id) == true);
    }

    private static void PresentWeatherAccessibility(Button button, WeatherMemberView view)
    {
        if (AutomationProperties.GetName(button) != view.AccessibleName)
            AutomationProperties.SetName(button, view.AccessibleName);
        ActionIcon.SetTip(button, view.HoverText);
    }
}
