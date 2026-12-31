using TileWall.Core.LiveTiles;
using TileWall.Core.Wall;

namespace TileWall.Views;

internal sealed record LiveTileAppMenuOption(string EntryKey, string DisplayName, string AppUserModelId);

public sealed partial class WallSurface
{
    internal Func<string, LiveTileSnapshot?>? ResolveLiveTile { get; set; }
    internal Func<string, string, string?>? ResolveLiveTileImage { get; set; }
    internal Func<IReadOnlyList<LiveTileAppMenuOption>>? ResolveLiveTileAppMenuOptions { get; set; }
    internal event Action<string, string?, int>? AddLiveTileAppRequested;

    internal void RefreshLiveTiles()
    {
        foreach (var (id, tile) in _puzzles)
        {
            if (tile.Member is not TileMember member) continue;
            ApplyLiveTileToMember(id, member, tile);
        }
    }

    internal void SetLiveTileAnimations(IReadOnlySet<string>? visible)
    {
        foreach (var (id, tile) in _puzzles)
        {
            if (tile.Member is TileMember)
                tile.SetLiveTileRunning(visible?.Contains(id) == true);
        }
    }

    internal bool SuppressLiveTilesForCapture(bool suppress)
    {
        var changed = false;
        foreach (var tile in _puzzles.Values)
            if (tile.Member is TileMember)
                changed |= tile.SetLiveTileSuppressedForCapture(suppress);
        return changed;
    }

    private WallMenuCommand BuildLiveTileAppMenuCommand(string? ordinaryGroupId, int lane)
    {
        var apps = ResolveLiveTileAppMenuOptions?.Invoke() ?? [];
        if (apps.Count == 0)
            return new WallMenuCommand(() => { }, IsEnabled: false, HelpResourceKey: "Wall.LiveTileAppsEmpty");

        var children = apps.Select(app => new WallDynamicSubMenuItem(
            Id: app.AppUserModelId,
            Label: app.DisplayName,
            Execute: () => AddLiveTileAppRequested?.Invoke(app.EntryKey, ordinaryGroupId, lane),
            Glyph: ActionIcon.Tiles)).ToArray();

        return new WallMenuCommand(() => { }, IsEnabled: true, DynamicChildren: children);
    }

    private void ApplyLiveTileToMember(string id, TileMember member, MemberTile tile)
    {
        var snapshot = ResolveLiveTile?.Invoke(id);
        var title = WallMemberVisualFactory.ResolveTitle(member);
        tile.SetLiveTile(snapshot, ResolveLiveTileImage, title);
    }
}
