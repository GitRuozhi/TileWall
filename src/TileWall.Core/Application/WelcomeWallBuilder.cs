using TileWall.Core.Grid;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Core.Wall;

namespace TileWall.Core.Application;

internal sealed record WelcomeWallTarget(string Input, string? ShellIdentityKey = null);
internal sealed record WelcomeWallTargets(IReadOnlyDictionary<string, WelcomeWallTarget> Items);
internal sealed record WelcomeWallText(IReadOnlyDictionary<string, string> Items);

/// <summary>Builds a complete ordinary proposal; neither trigger nor disk state belongs here.</summary>
internal static class WelcomeWallBuilder
{
    internal const string SettingsUrl = "ms-settings:";
    internal const string SearchUrl = "ms-search://search/";
    internal const string ProjectUrl = "https://github.com/GitRuozhi/TileWall";
    internal const string DiscussionsUrl = ProjectUrl + "/discussions";
    internal const string TerminalKey = "Terminal";
    internal const string WeatherKey = "Weather";
    internal static readonly string[] NativeTargetKeys =
        ["ThisPC", "RecycleBin", "Calculator", "Notepad", "Store", "Edge"];
    internal static readonly string[] SeasonFileNames = ["01-spring.png", "02-summer.png", "03-autumn.png", "04-winter.png"];
    internal static readonly string[] WebsiteUrls =
        ["https://www.bilibili.com/", "https://www.youtube.com/", "https://github.com/", "https://store.steampowered.com/"];

    internal static (WallLayoutResult Layout, IReadOnlyList<EntryChange> EntryChanges) Prepare(
        WallDocument before, WelcomeWallTargets targets, WelcomeWallText text,
        string dataRoot, string galleryFolder, WallViewportBudget budget, WallMetrics? metrics = null,
        ManagedGalleryReference? managedGallery = null)
    {
        metrics ??= new();
        if (budget.MaxColumns < 1 || budget.MaxRows < 1)
            return (new(null, WallRejection.WorkAreaTooSmall, "CONTENT_TOO_LARGE"), []);
        if (before.Generation >= long.MaxValue - 1)
            return (new(null, WallRejection.InvalidDocument, "GENERATION_OVERFLOW"), []);
        var hasTerminal = targets.Items.TryGetValue(TerminalKey, out var terminal);
        var hasWeather = targets.Items.TryGetValue(WeatherKey, out var weather);
        if (!Path.IsPathFullyQualified(dataRoot) || !Path.IsPathFullyQualified(galleryFolder) || NativeTargetKeys.Any(key =>
                !targets.Items.TryGetValue(key, out var target) || string.IsNullOrWhiteSpace(target.Input) ||
                (target.ShellIdentityKey is null ? !Path.IsPathFullyQualified(target.Input) : string.IsNullOrWhiteSpace(target.ShellIdentityKey))) ||
            hasTerminal && (terminal is null || string.IsNullOrWhiteSpace(terminal.Input) || string.IsNullOrWhiteSpace(terminal.ShellIdentityKey)) ||
            hasWeather && (weather is null || string.IsNullOrWhiteSpace(weather.Input) || string.IsNullOrWhiteSpace(weather.ShellIdentityKey)))
            return (new(null, WallRejection.InvalidAction, "Invalid welcome content source."), []);

        // Include retained members: replacing Lanes alone would silently retain unpinned content.
        var changes = before.EnumerateAllMembers().Where(member => member.Entry is not null)
            .Select(member => (EntryChange)new EntryChange.Remove(member.Id)).ToList();
        static string NewId() => "welcome-" + Guid.NewGuid().ToString("N");
        static MemberVisual Title(string title) => new() { TitleMode = MemberTitleMode.Manual, Title = title };
        string Label(string key, string fallback) =>
            text.Items.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;
        TileMember Native(string key, GridRect bounds)
        {
            var target = targets.Items[key];
            var member = new TileMember { Id = NewId(), LocalBounds = bounds, TargetInput = target.Input,
                RotationInterval = MemberPresentationRules.NewRotationInterval,
                Visual = Title(Label(key, key)) };
            changes.Add(target.ShellIdentityKey is { } identity
                ? new EntryChange.CreateShellLink(member.Id, target.Input, identity)
                : new EntryChange.CreateLink(member.Id, target.Input));
            return member;
        }
        TileMember Url(string title, string target, GridRect bounds)
        {
            var member = new TileMember { Id = NewId(), LocalBounds = bounds, TargetInput = target, Visual = Title(title),
                RotationInterval = MemberPresentationRules.NewRotationInterval };
            changes.Add(new EntryChange.CreateUrl(member.Id, target));
            return member;
        }

        var recentlyAdded = new StartGroup
        {
            Id = NewId(), Kind = StartGroupKind.RecentlyAdded, ReservedRows = 1, Members = [],
        };
        var windowMembers = new List<WallMember>
        {
            Native("ThisPC", new(0, 0, 2, 2)),
            Url(Label("Settings", "Settings"), SettingsUrl, new(2, 0, 2, 2)),
            Native("RecycleBin", new(4, 0, 1, 1)),
        };
        if (hasTerminal) windowMembers.Add(Native(TerminalKey, new(5, 0, 1, 1)));
        windowMembers.Add(Native("Calculator", new(6, 0, 1, 1)));
        windowMembers.Add(Native("Notepad", new(7, 0, 1, 1)));
        var windows = new StartGroup
        {
            Id = NewId(), Title = Label("GroupWindows", "Windows"), Members = windowMembers,
        };
        var internet = new StartGroup
        {
            Id = NewId(), Title = Label("GroupInternet", "Internet"),
            Members = [
                Native("Store", new(0, 0, 2, 2)),
                Native("Edge", new(2, 0, 2, 2)),
                Url("Bilibili", WebsiteUrls[0], new(4, 0, 1, 1)),
                Url("YouTube", WebsiteUrls[1], new(5, 0, 1, 1)),
                Url("GitHub", WebsiteUrls[2], new(6, 0, 1, 1)),
                Url("Steam", WebsiteUrls[3], new(7, 0, 1, 1)),
            ],
        };
        var search = new StartGroup
        {
            Id = NewId(), Title = Label("GroupSearch", "Search"),
            Members = [new SearchMember
            {
                Id = NewId(), LocalBounds = new(0, 0, 8, 1),
                RotationInterval = MemberPresentationRules.NewRotationInterval,
            }],
        };

        var todayMembers = new List<WallMember>();
        if (hasWeather) todayMembers.Add(Native(WeatherKey, new(0, 0, 4, 2)));
        todayMembers.Add(new ClockMember
        {
            Id = NewId(), LocalBounds = new(4, 0, 4, 2),
            RotationInterval = MemberPresentationRules.NewRotationInterval,
        });
        todayMembers.Add(new CalendarMember
        {
            Id = NewId(), LocalBounds = new(4, 2, 4, 4),
            RotationInterval = MemberPresentationRules.NewRotationInterval,
        });
        var puzzle = new PuzzleMember
        {
            Id = NewId(), LocalBounds = new(0, 3, 4, 3), TargetInput = dataRoot,
            Visual = Title(Label("PuzzleAlbum", "Puzzle Album")),
            Images = new() { Kind = MemberImageSourceKind.Folder, Path = galleryFolder, ManagedGallery = managedGallery },
            ImageDisplay = new() { Mode = ImageDisplayMode.Fill },
            RotationInterval = MemberPresentationRules.NewRotationInterval,
            Partitions = [new(0, 0, 4, 1), new(0, 1, 1, 2), new(3, 1, 1, 2), new(1, 1, 2, 1), new(1, 2, 2, 1)],
        };
        changes.Add(new EntryChange.CreateLink(puzzle.Id, dataRoot));
        todayMembers.Add(puzzle);
        var today = new StartGroup
        {
            Id = NewId(), Title = Label("GroupToday", "Today"), Members = todayMembers,
        };

        var seed = before with
        {
            Columns = 2, Rows = 256, InactiveMembers = [],
            Lanes = [
                new WallLane { Groups = [recentlyAdded, windows, internet, search] },
                new WallLane { Groups = [today] },
            ],
        };
        var settings = before.Settings with { RecentlyAddedGroupInitialized = true };
        var columns = Math.Min(2, budget.MaxColumns);
        // Replace content layout and empty tail rows, preserving saved window preferences.
        var rows = Math.Min(11, budget.MaxRows);
        var layout = WallViewportPolicy.TryResize(seed, columns, rows, settings, budget, metrics);
        if (!layout.Success && rows < budget.MaxRows)
            layout = WallViewportPolicy.TryResize(seed, columns, budget.MaxRows, settings, budget, metrics);
        if (layout.Proposal is { } proposal)
            layout = layout with { Proposal = proposal with { ClearRecycleBin = true } };
        return (layout, layout.Success ? changes.ToArray() : []);
    }
}
