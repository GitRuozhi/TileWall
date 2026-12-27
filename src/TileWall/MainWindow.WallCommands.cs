using TileWall.Core.Wall;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    private void ConnectWallCommands(WallSurface surface, SecondaryWallWindow? origin = null)
    {
        void Report(string message) => ReportWallStatus(message, origin);

        surface.MemberInvoked += id => LaunchMember(id, elevated: false, Report, origin);
        surface.MemberAdminRequested += id => LaunchMember(id, elevated: true, Report, origin);
        surface.CanPinMember = CanPinWallMember;
        surface.FindPinnedMember = FindPinnedWallMember;
        surface.CanAdminRecent = CanAdminRecentlyAdded;
        surface.CanLocateRecent = CanLocateRecentlyAdded;
        surface.ResolveMemberMenuCapabilities = ResolveMemberMenuCapabilities;
        surface.MemberPinRequested += id => _ = PinMemberToWallAsync(id, origin);
        surface.MemberEditRequested += id => _ = EditMemberAsync(id, origin: origin);
        surface.MemberRemoveRequested += id => _ = BeginUnpinMembersAsync([id], origin);
        surface.MemberLocationRequested += id => ShowMemberLocation(id, origin);
        surface.MemberAppSettingsRequested += id => _ = OpenMemberAppSettingsAsync(id, origin);
        surface.MemberUninstallRequested += id => _ = UninstallMemberAppAsync(id, origin);
        surface.ResolveLiveTileAppMenuOptions = ResolveLiveTileAppMenuOptions;
        surface.AddLiveTileAppRequested += (entryKey, groupId, lane) => _ = AddLiveTileAppAsync(entryKey, groupId, lane, origin);
        surface.MemberEmptyRecycleBinRequested += id => _ = EmptySystemRecycleBinAsync(id, origin);
        surface.MemberComputerManagementRequested += id => OpenComputerManagement(id, origin);
        surface.MemberSystemPropertiesRequested += id => _ = OpenSystemPropertiesAsync(id, origin);
        surface.MemberSizeRequested += (id, size) => ResizeMemberPreset(id, size, origin);
        surface.SecondaryCalendarRequested += (id, identifier) => ChangeSecondaryCalendar(id, identifier, origin);
        surface.GroupRenameRequested += (id, title) => RenameGroup(id, title, origin);
        surface.GroupEditRequested += id => _ = EditGroupAsync(id, origin);
        surface.GroupUnpinRequested += id => _ = UnpinGroupAsync(id, origin);
        surface.AutomaticGroupEditRequested += id => _ = EditAutomaticGroupAsync(id, origin);
        surface.NewRecentlyUsedGroupRequested += lane => _ = AddRecentlyUsedGroupAsync(lane, origin);
        surface.NewRecentlyAddedGroupRequested += lane => _ = AddRecentlyUsedGroupAsync(lane, origin, StartGroupKind.RecentlyAdded);
        surface.NewFolderGroupRequested += lane => _ = AddFolderGroupAsync(lane, origin);
        surface.RetryFolderGroupRequested += RetryFolderGroup;
        surface.RebindFolderGroupRequested += id => _ = RebindFolderGroupAsync(id, origin);
        surface.RemoveRecentlyUsedGroupRequested += id => _ = RemoveRecentlyUsedGroupAsync(id, origin);
        surface.NewTileRequested += (groupId, lane) => _ = CreateMemberAsync(groupId, lane, origin);
        surface.MemberNextImageRequested += id =>
        {
            if (PersistenceInteractionBlocked || _modal || _viewBlocked ||
                FindMember(id)?.Images.Kind != MemberImageSourceKind.Folder) return;
            UpdatePuzzleGate();
            _puzzles.Advance(id);
        };
        surface.NewClockRequested += (groupId, lane) => _ = CreateClockAsync(groupId, lane, origin);
        surface.NewCalendarRequested += (groupId, lane) => _ = CreateCalendarAsync(groupId, lane, origin);
        surface.NewWeatherRequested += (groupId, lane, provider) => _ = CreateWeatherAsync(groupId, lane, provider, origin);
        surface.WeatherLocationRequested += id => _ = OpenWeatherAsync(id, openMap: true, origin: origin);
        surface.WeatherUnitRequested += (id, unit) => ChangeWeatherUnit(id, unit, origin);
        surface.NewSearchRequested += (groupId, lane) => _ = CreateSearchAsync(groupId, lane, origin);
        surface.SearchQueryChanged += query => OnSearchInputChanged(query, origin);
        surface.SearchSubmitted += query => SubmitSearchInput(query, origin);
        surface.SearchEscapeRequested += () => OnWallSearchEscape(origin);
        surface.SettingsRequested += () => SettingsRequested?.Invoke(origin);
        surface.ImportRequested += (_, _) => _ = OpenWallImportAsync(origin);
        surface.TitleEditFinished += () =>
        {
            QueueSecondaryPresentation();
            ImportReadinessChanged?.Invoke();
            ResumeEnvironmentAdaptation();
            QueueRecentUsageSave();
        };
    }

    private bool WallTitleEditActive => Surface.HasActiveTitleEdit ||
        _secondaryWalls.Values.Any(wall => wall.Surface.HasActiveTitleEdit);

    private string? FinishWallTitleEdits()
    {
        if (Surface.FinishActiveTitleEdit(save: true) is { } error) return error;
        foreach (var wall in _secondaryWalls.Values)
            if (wall.Surface.FinishActiveTitleEdit(save: true) is { } secondaryError) return secondaryError;
        return null;
    }

    private void ReportWallStatus(string message, SecondaryWallWindow? origin, FeedbackKind kind = FeedbackKind.Failure)
    {
        if (_viewBlocked || _windowClosing || ShutdownStarted) return;
        if (origin?.IsVisible == true) origin.ShowStatus(message, kind);
        else TransientStatus(message, kind);
    }

    private void OnWallSearchEscape(SecondaryWallWindow? origin)
    {
        if (origin is not null && CancelSecondaryPointerGesture(origin)) return;
        HandleSearchEscape();
    }
}
