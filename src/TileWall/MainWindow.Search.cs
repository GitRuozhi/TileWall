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
    private string _searchQuery = string.Empty;
    private WallDocument? _searchDocument;
    private Dictionary<string, WallSearchText>? _searchIndex;
    private IReadOnlySet<string>? _searchNonMatches;
    private CancellationTokenSource? _searchHandoff;
    private Task<bool>? _searchHandoffWork;
    private bool _searchHandoffFailedOutsideWall;

    internal bool SearchDefersAutomaticHide => _searchHandoff is not null || _searchHandoffFailedOutsideWall;

    private bool CanUseSearch => _hasDocument && !_modal && !_viewBlocked && !PersistenceInteractionBlocked &&
        (AppWindow.IsVisible || HasVisibleSecondaryWalls);

    private Task CreateSearchAsync(string? groupId, int lane)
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
            if (error is not null) Status(error);
            return Task.CompletedTask;
        });
    }

    private void UpdateSearchQuery(string query)
    {
        if (!CanUseSearch || query == _searchQuery) return;
        CancelSearchHandoff();
        _searchQuery = query;
        RefreshSearch(Document);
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
        if (query.Length != 0)
        {
            _searchIndex ??= document.EnumerateAllMembers().Concat(document.RecentSeeds.Select(seed => seed.Source))
                .Where(member => member is not SearchMember)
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
        }
        Surface.ApplySearch(_searchQuery, _searchNonMatches);
        foreach (var wall in _secondaryWalls.Values) wall.Surface.ApplySearch(_searchQuery, _searchNonMatches);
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
