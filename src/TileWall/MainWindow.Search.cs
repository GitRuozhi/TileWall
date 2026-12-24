using System.ComponentModel;
using System.Diagnostics;
using TileWall.Core.Application;
using TileWall.Core.Components;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Shell.Interop;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private readonly record struct SearchSelection(string MemberId, bool RecentlyUsed);

    private string _searchQuery = string.Empty;
    private WallDocument? _searchDocument;
    private Dictionary<string, WallSearchText>? _searchIndex;
    private IReadOnlySet<string>? _searchNonMatches;
    private SearchSelection? _searchSelection;
    private CancellationTokenSource? _searchHandoff;
    private Task<bool>? _searchHandoffWork;
    private bool _searchHandoffFailedOutsideWall;

    internal bool SearchDefersAutomaticHide => _searchHandoff is not null || _searchHandoffFailedOutsideWall;

    private bool CanUseSearch => _hasDocument && !_modal && !_viewBlocked && !PersistenceInteractionBlocked &&
        (AppWindow.IsVisible || HasVisibleSecondaryWalls);

    private Task CreateSearchAsync(string? groupId, int lane, SecondaryWallWindow? origin)
    {
        if (!CanUseSearch) return Task.CompletedTask;
        return QueueUserMutationAsync(() =>
        {
            var error = Document.EnumerateAllMembers().Any(member => member is SearchMember)
                ? ProductStrings.Get("Search.Duplicate")
                : AddDefaultMember(new SearchMember
                {
                    Id = $"search-{Guid.NewGuid():N}",
                    LocalBounds = new(0, 0, 8, 1),
                }, groupId, lane);
            if (error is not null) ReportWallStatus(error, origin);
            return Task.CompletedTask;
        });
    }

    private bool UpdateSearchQuery(string query)
    {
        if (!CanUseSearch || query == _searchQuery) return false;
        CancelSearchHandoff();
        _searchQuery = query;
        RefreshSearch(Document);
        return true;
    }

    private void OnSearchInputChanged(string query, SecondaryWallWindow? origin)
    {
        if (!UpdateSearchQuery(query) || _searchSelection is null) return;
        // Let the TextBox complete its own caret and focus scrolling first.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (query == _searchQuery && CanUseSearch && (origin?.IsVisible ?? AppWindow.IsVisible))
                RevealSearchSelection(origin);
        });
    }

    private void RevealSearchSelection(SecondaryWallWindow? origin)
    {
        if ((origin?.Surface ?? Surface).SearchSelectionBounds is not { } bounds) return;
        var scroll = origin?.Scroll ?? WallScroll;
        var left = SearchRevealOffset(bounds.X, bounds.Width, scroll.HorizontalOffset, scroll.ViewportWidth, scroll.ScrollableWidth);
        var top = SearchRevealOffset(bounds.Y, bounds.Height, scroll.VerticalOffset, scroll.ViewportHeight, scroll.ScrollableHeight);
        if (left is not null || top is not null) scroll.ChangeView(left, top, null, disableAnimation: true);
    }

    private static double? SearchRevealOffset(double start, double length, double offset, double viewport, double maximum)
    {
        if (viewport <= 0 || maximum <= 0) return null;
        var endAligned = start + length - viewport;
        var nearest = Math.Clamp(offset, Math.Min(start, endAligned), Math.Max(start, endAligned));
        var target = Math.Clamp(nearest, 0, maximum);
        return Math.Abs(target - offset) > .01 ? target : null;
    }

    private void RefreshSearch(WallDocument document)
    {
        if (!ReferenceEquals(document, _searchDocument))
        {
            _searchDocument = document;
            _searchIndex = null;
            if (!document.EnumerateAllMembers().Any(member => member is SearchMember))
            {
                CancelSearchHandoff();
                _searchQuery = string.Empty;
            }
        }
        var query = _searchQuery.Trim();
        _searchNonMatches = null;
        _searchSelection = null;
        if (query.Length != 0)
        {
            _searchIndex ??= document.EnumerateAllMembers().Concat(document.RecentSeeds.Select(seed => seed.Source))
                .Concat(_recentlyAddedItems.Select(item => item.Source))
                .Concat(_folderGroups?.GetAllItems().Select(item => item.Source) ?? [])
                .Where(member => member is not SearchMember)
                .GroupBy(member => member.Id, StringComparer.Ordinal).Select(group => group.First())
                .ToDictionary(member => member.Id, member =>
                    new WallSearchText(member is TileMember or PuzzleMember ? MemberPresentationRules.ResolveTitle(member)
                        : WallMemberVisualFactory.ResolveTitle(member),
                        member is WeatherMember weather ? weather.LocationLabel ?? string.Empty
                        : _session.TargetCommand(member.Id) is { } command
                            ? string.Concat(member.TargetInput, "\n", command)
                            : member.TargetInput ?? string.Empty), StringComparer.Ordinal);
            var phonetic = WallSearchText.PhoneticQuery(query);
            _searchNonMatches = _searchIndex.Where(pair => !pair.Value.Matches(query, phonetic))
                .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
            _searchSelection = FirstSearchSelection(document, _searchNonMatches);
        }
        ApplySearchToSurface(Surface);
        foreach (var wall in _secondaryWalls.Values) ApplySearchToSurface(wall.Surface);
    }

    private SearchSelection? FirstSearchSelection(WallDocument document, IReadOnlySet<string> nonMatches)
    {
        foreach (var group in document.Lanes.SelectMany(lane => lane.Groups))
        {
            var member = group.IsAutomatic
                ? (group.Kind switch
                {
                    StartGroupKind.RecentlyUsed => _recentItems,
                    StartGroupKind.RecentlyAdded => _recentlyAddedItems,
                    StartGroupKind.Folder => _folderGroups?.GetSnapshot(group.Id)?.Items ?? [],
                    _ => [],
                }).OrderBy(item => item.Bounds.Row).ThenBy(item => item.Bounds.Column)
                    .Select(item => item.Source).FirstOrDefault(CanOpenMatch)
                : MemberLayoutOrder.Order(group.Members).FirstOrDefault(CanOpenMatch);
            if (member is not null) return new(member.Id, group.IsAutomatic);
        }
        return null;

        bool CanOpenMatch(WallMember member) => !nonMatches.Contains(member.Id) &&
            (member is WeatherMember || member is TileMember or PuzzleMember &&
                (_session.ManagedEntryPath(member) is not null || _recentlyAddedEntries.ContainsKey(member.Id) ||
                 _folderGroups?.TryResolveItem(member.Id, out _) == true));
    }

    private void ApplySearchToSurface(WallSurface surface)
    {
        surface.ApplySearch(_searchQuery, _searchNonMatches);
        surface.ShowSearchSelection(_searchSelection?.MemberId, _searchSelection?.RecentlyUsed == true);
    }

    private void ClearSearch()
    {
        CancelSearchHandoff();
        if (_searchQuery.Length == 0) return;
        _searchQuery = string.Empty;
        RefreshSearch(Document);
    }

    private void HandleSearchEscape()
    {
        if (_modal || PersistenceInteractionBlocked) return;
        if (_searchQuery.Length != 0) ClearSearch();
        else HideRequested?.Invoke();
    }

    private void CancelSearchHandoff()
    {
        var pending = _searchHandoff;
        _searchHandoff = null;
        _searchHandoffFailedOutsideWall = false;
        pending?.Cancel();
    }

    private void OpenSearchFromMenu(Action<string> reportFailure) =>
        _ = SubmitSearchAsync(_searchQuery, reportFailure, allowEmpty: true);

    private void SubmitSearchInput(string value, SecondaryWallWindow? origin)
    {
        if (!CanUseSearch || string.IsNullOrWhiteSpace(value)) return;
        UpdateSearchQuery(value);
        if (_searchSelection is { } selection)
        {
            CancelSearchHandoff();
            if ((origin?.Surface ?? Surface).SearchSelectionBounds is not null)
                LaunchMember(selection.MemberId, elevated: false, message => ReportWallStatus(message, origin), origin);
            return;
        }
        _ = SubmitSearchAsync(value, origin is null ? ShowTransientStatus : origin.ShowStatus);
    }

    private async Task SubmitSearchAsync(string value, Action<string> reportFailure, bool allowEmpty = false)
    {
        var query = value.Trim();
        if (!CanUseSearch || (!allowEmpty && query.Length == 0)) return;
        var failureKey = query.Length == 0 ? "Search.OpenFailed" : "Search.Failed";
        UpdateSearchQuery(value);
        CancelSearchHandoff();
        var initiatingWindow = GetForegroundWindow();
        if (GetWindowThreadProcessId(initiatingWindow, out var processId) == 0 || processId != (uint)Environment.ProcessId)
        {
            _searchHandoffFailedOutsideWall = true;
            reportFailure(ProductStrings.Get(failureKey));
            return;
        }

        using var request = new CancellationTokenSource();
        _searchHandoff = request;
        var opened = false;
        var reason = string.Empty;
        try
        {
            // A previous request may be inside a synchronous native UIA call.
            if (_searchHandoffWork is { IsCompleted: false } previous) await previous;
            if (request.IsCancellationRequested || !CanUseSearch) return;
            if (GetForegroundWindow() == initiatingWindow)
            {
                using var process = Process.Start(new ProcessStartInfo(WelcomeWallBuilder.SearchUrl)
                {
                    UseShellExecute = true,
                });
                _searchHandoffWork = TaskbarSearchHandoff.TryHandoffAsync(query, initiatingWindow, request.Token);
                opened = await _searchHandoffWork;
            }
        }
        catch (Exception failure) when (failure is Win32Exception or InvalidOperationException)
        {
            AppLog.Warn("WallSearch", $"Windows Search launch failed ({failure.HResult:X8})");
            if (failure is Win32Exception native) reason = new Win32Exception(native.NativeErrorCode).Message;
        }
        finally
        {
            if (ReferenceEquals(_searchHandoff, request)) _searchHandoff = null;
        }

        if (request.IsCancellationRequested || !CanUseSearch) return;
        if (opened) HideRequested?.Invoke();
        else
        {
            // A queued focus-loss check can run after a failed native handoff completes.
            _searchHandoffFailedOutsideWall = !IsForegroundWallSession();
            reportFailure(WithDiagnostic(ProductStrings.Get(failureKey), reason));
        }
    }
}
