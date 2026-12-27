using System.Collections.Frozen;
using System.Runtime.InteropServices;
using TileWall.Core.Components;
using TileWall.Core.Configuration;
using TileWall.Core.Entries;
using TileWall.Core.Exchange;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using System.Text.Json;

namespace TileWall.Core.Application;

/// <summary>The sole owner of the committed, frozen wall snapshot in the UI process.</summary>
internal sealed class WallSession
{
    private readonly WallStore _store;
    private readonly object _gate = new();
    private readonly bool _commitPerformanceEnabled = AppLog.IsTraceEnabled("CommitPerformance") || Environment.GetEnvironmentVariable("TILEWALL_PERF") == "1";
    private WallDocument? _current;
    private WallDocument? _freshSeedSnapshot;
    private string? _manifestSha256;
    private FrozenDictionary<string, string> _targetCommands = FrozenDictionary<string, string>.Empty;
    private FrozenDictionary<string, string> _launchIdentities = FrozenDictionary<string, string>.Empty;
    private FrozenDictionary<string, string> _appsFolderLaunchKeys = FrozenDictionary<string, string>.Empty;
    private readonly List<RecentLaunch> _queuedRecentLaunches = [];
    private bool _recentCleanupRequested;
    private TaskCompletionSource? _writeReleased;
    private Action<WallDocument>? _refreshView;
    private IWallStorageExecutor? _executor;
    private Func<Action, Task>? _acceptOnUi;
    private bool _writePending;
    private UiCommitReservation? _activeUiCommit;
    private bool _storeRecoveryBlocked;
    private bool _resultUnknown;

    private sealed class UiCommitReservation { }

    public WallSession(string dataRoot)
        : this(dataRoot, new LocalFileStore(), new ShellLinkFileService()) { }

    internal WallSession(string dataRoot, IFileStore files, ILnkFileService links)
    {
        DataRoot = dataRoot;
        LinkFiles = links;
        _store = new WallStore(files, links, dataRoot);
    }

    public string DataRoot { get; }
    public ILnkFileService LinkFiles { get; }
    public WallDocument Current => _current ?? throw new InvalidOperationException("Wall is not open.");
    public bool ViewBlocked { get; private set; }
    public bool RequiresReopen { get; private set; }
    public bool RecoveryBlocked => _storeRecoveryBlocked;
    public bool ResultUnknown => _resultUnknown;
    public bool WritePending { get { lock (_gate) return _writePending; } }
    public bool HasPendingRecentUsage { get { lock (_gate) return _queuedRecentLaunches.Count > 0 || _recentCleanupRequested; } }
    public event Action? RecentUsageChanged;

    public IReadOnlyList<RecentWallItem> GetRecentItems(DateTimeOffset now)
    {
        lock (_gate) return _current is { } current ? RecentUsageRules.Project(current, _launchIdentities, now) : [];
    }

    internal TileMember? FindRecentSeedSource(string memberId)
    {
        lock (_gate)
            return !ViewBlocked && _launchIdentities.ContainsKey(memberId)
                ? _current?.RecentSeeds.FirstOrDefault(seed => seed.Source.Id == memberId)?.Source : null;
    }

    internal string? LaunchIdentityKey(string memberId)
    {
        lock (_gate) return ViewBlocked ? null : _launchIdentities.GetValueOrDefault(memberId);
    }

    internal string? AppsFolderLaunchKey(string memberId)
    {
        lock (_gate) return ViewBlocked ? null : _appsFolderLaunchKeys.GetValueOrDefault(memberId);
    }

    public void QueueSuccessfulLaunch(string memberId)
    {
        lock (_gate)
            if (!ViewBlocked && _launchIdentities.TryGetValue(memberId, out var identity))
                _queuedRecentLaunches.Add(new(memberId, identity, DateTimeOffset.UtcNow));
    }

    public void QueueRecentUsageCleanup()
    {
        lock (_gate)
            if (!ViewBlocked && _current is { } current && RecentUsageRules.HasExpiredRecords(current, _launchIdentities, DateTimeOffset.UtcNow))
                _recentCleanupRequested = true;
    }

    /// <summary>The application holds its interaction reservation until the pending activity is on disk.</summary>
    public async Task DrainRecentUsageAsync()
    {
        while (true)
        {
            Task idle;
            Task<WallSessionResult>? commit = null;
            lock (_gate)
            {
                if (_writePending)
                    idle = (_writeReleased ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                else
                {
                    if (!HasPendingRecentUsage) return;
                    if (ViewBlocked) throw new InvalidOperationException(ViewBlockedDiagnostic());
                    if (_executor is null || _acceptOnUi is null)
                        throw new InvalidOperationException("Asynchronous storage has not been configured.");
                    var before = Current;
                    if (before.Generation == long.MaxValue)
                        throw new InvalidOperationException("Wall generation overflow.");
                    var usage = TakeRecentUsage(activityOnly: true);
                    var reservation = new UiCommitReservation();
                    _writePending = true;
                    _activeUiCommit = reservation;
                    var proposed = before with { Generation = before.Generation + 1 };
                    commit = CommitReservedAsync(before, new(proposed, WallLayoutEngine.Measure(proposed)), [], [], [],
                        null, _manifestSha256!, reservation, _executor, _acceptOnUi, false, usage);
                    idle = commit;
                }
            }
            await idle.ConfigureAwait(false);
            if (commit is null) continue;
            var result = await commit.ConfigureAwait(false);
            if (!result.Committed && result.Diagnostics.Count > 0)
                throw new IOException(string.Join(Environment.NewLine, result.Diagnostics));
            if (result.ViewFailed) throw new InvalidOperationException(ViewBlockedDiagnostic());
        }
    }

    // Activity collected before an ordinary save belongs to the same serialized batch.
    private RecentUsageChange? TakeRecentUsage(string? fixedMemberId = null, bool activityOnly = false)
    {
        if (_queuedRecentLaunches.Count == 0 && !_recentCleanupRequested && fixedMemberId is null) return null;
        var usage = new RecentUsageChange(DateTimeOffset.UtcNow, fixedMemberId, _queuedRecentLaunches.ToArray(),
            _recentCleanupRequested, activityOnly);
        _queuedRecentLaunches.Clear();
        _recentCleanupRequested = false;
        return usage;
    }

    private void RestoreRecentUsage(RecentUsageChange? usage, WallCommitResult result)
    {
        if (usage is null || ViewBlocked || result.Status != WallCommitStatus.Rejected || result.Diagnostics.Count == 0)
            return;
        _queuedRecentLaunches.InsertRange(0, usage.Launches ?? []);
        _recentCleanupRequested |= usage.CleanExpired;
    }

    // Called under the session lock by every asynchronous storage reservation.
    private void ReleaseWrite()
    {
        _writePending = false;
        _writeReleased?.TrySetResult();
        _writeReleased = null;
    }

    public void ConfigureAsyncExecution(IWallStorageExecutor executor, Func<Action, Task> acceptOnUi)
    {
        lock (_gate)
        {
            if (_writePending) throw new InvalidOperationException("A storage operation is pending.");
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            _acceptOnUi = acceptOnUi ?? throw new ArgumentNullException(nameof(acceptOnUi));
        }
    }

    public void SetViewRefresh(Action<WallDocument> refreshView)
    {
        _refreshView = refreshView ?? throw new ArgumentNullException(nameof(refreshView));
    }

    public bool RefreshViewFromCurrent()
    {
        lock (_gate) return !_writePending && !RequiresReopen && !_storeRecoveryBlocked && !_resultUnknown && RefreshViewCore();
    }

    private bool RefreshViewCore()
    {
        try
        {
            _refreshView?.Invoke(Current);
            ViewBlocked = false;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("ViewRefresh", ex.ToString());
            ViewBlocked = true;
            return false;
        }
    }

    public string? ManagedEntryPath(WallMember member)
    {
        if (member.Entry is not { } entry ||
            !EntryPathGuard.IsEntryRelativePathAllowed(DataRoot, member.Id, entry.RelativePath))
            return null;
        return Path.GetFullPath(Path.Combine(DataRoot,
            entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
    }

    internal string? TargetCommand(string memberId) => _targetCommands.GetValueOrDefault(memberId);

    public (LinkFields? Link, string? Url, string Sha256)? ObserveManagedEntry(string memberId)
    {
        lock (_gate)
        {
            if (_current is null || _writePending || ViewBlocked || RequiresReopen || _storeRecoveryBlocked || _resultUnknown)
                throw new IOException("The committed wall is unavailable for shortcut observation.");
            var member = _current.EnumerateAllMembers().FirstOrDefault(item => item.Id == memberId);
            return member?.Entry is { } entry ? _store.ObserveManagedEntry(entry) : null;
        }
    }

    public string? ManagedMediaPath(ManagedMediaReference? media) =>
        media is null ? null : _store.ManagedMediaPath(media);

    public string ManagedGalleryPath(ManagedGalleryReference gallery) => _store.ManagedGalleryPath(gallery);

    public IDisposable AcquireResourceReadLease(ManagedGalleryReference? gallery = null, ManagedMediaReference? media = null) =>
        _store.AcquireResourceReadLease(gallery, media);

    // The app schedules this on its storage executor and yields it before synchronous writes.
    internal void ReclaimUnreferencedResources(CancellationToken token) =>
        _store.TryReclaimUnreferencedResources(token: token);

    public Task<WallPackageSnapshot> CapturePackageSnapshotAsync(long expectedGeneration,
        IEnumerable<string> selectedMemberIds, CancellationToken token = default, WallPackageExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(selectedMemberIds);
        var selected = selectedMemberIds.ToArray();
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_writePending || ViewBlocked || RequiresReopen || _storeRecoveryBlocked || _resultUnknown)
                throw new InvalidOperationException("Wall is unavailable for export.");
            if (_executor is null) throw new InvalidOperationException("Asynchronous storage has not been configured.");
            var current = Current;
            if (current.Generation != expectedGeneration) throw new IOException("Committed wall changed before export.");
            _writePending = true;
            return CapturePackageSnapshotReservedAsync(current, expectedGeneration, selected, _manifestSha256!, _executor, token, options);
        }
    }

    public Task<IReadOnlyList<ManagedMediaReference>> ReusablePackageMediaAsync(long expectedGeneration,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_writePending || ViewBlocked || RequiresReopen || _storeRecoveryBlocked || _resultUnknown || Current.Generation != expectedGeneration)
                throw new InvalidOperationException("Wall is unavailable for original reuse observation.");
            if (_executor is null) throw new InvalidOperationException("Asynchronous storage has not been configured.");
            _writePending = true;
            return ReadReusablePackageMediaReservedAsync(Current, _manifestSha256!, _executor, token);
        }
    }

    public Task<RecycleBinSnapshot> ReadRecycleBinAsync(long expectedGeneration, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_writePending || ViewBlocked || RequiresReopen || _storeRecoveryBlocked || _resultUnknown || Current.Generation != expectedGeneration)
                throw new InvalidOperationException("Wall is unavailable for recycle-bin observation.");
            if (_executor is null) throw new InvalidOperationException("Asynchronous storage has not been configured.");
            _writePending = true;
            return ReadRecycleBinReservedAsync(Current, expectedGeneration, _manifestSha256!, _executor, token);
        }
    }

    private async Task<RecycleBinSnapshot> ReadRecycleBinReservedAsync(WallDocument current, long generation,
        string manifestSha256, IWallStorageExecutor executor, CancellationToken token)
    {
        try { return await executor.ExecuteAsync(() => _store.ReadRecycleBin(current, generation, token, manifestSha256)).ConfigureAwait(false); }
        finally { lock (_gate) ReleaseWrite(); }
    }

    public Task<IReadOnlyList<ManagedGalleryReference>> ReusablePackageGalleriesAsync(long expectedGeneration,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_writePending || ViewBlocked || RequiresReopen || _storeRecoveryBlocked || _resultUnknown || Current.Generation != expectedGeneration)
                throw new InvalidOperationException("Wall is unavailable for gallery reuse observation.");
            if (_executor is null) throw new InvalidOperationException("Asynchronous storage has not been configured.");
            _writePending = true;
            return ReadReusablePackageGalleriesReservedAsync(Current, _manifestSha256!, _executor, token);
        }
    }

    private async Task<IReadOnlyList<ManagedGalleryReference>> ReadReusablePackageGalleriesReservedAsync(WallDocument current,
        string manifestSha256, IWallStorageExecutor executor, CancellationToken token)
    {
        try { return await executor.ExecuteAsync(() => { token.ThrowIfCancellationRequested(); return _store.ReusablePackageGalleries(current, manifestSha256); }).ConfigureAwait(false); }
        finally { lock (_gate) ReleaseWrite(); }
    }

    private async Task<IReadOnlyList<ManagedMediaReference>> ReadReusablePackageMediaReservedAsync(WallDocument current,
        string manifestSha256, IWallStorageExecutor executor, CancellationToken token)
    {
        try { return await executor.ExecuteAsync(() => { token.ThrowIfCancellationRequested(); return _store.ReusablePackageMedia(current, manifestSha256); }).ConfigureAwait(false); }
        finally { lock (_gate) ReleaseWrite(); }
    }

    private async Task<WallPackageSnapshot> CapturePackageSnapshotReservedAsync(WallDocument current, long generation,
        string[] selected, string manifestSha256, IWallStorageExecutor executor, CancellationToken token,
        WallPackageExportOptions? options)
    {
        try { return await executor.ExecuteAsync(() => _store.CapturePackageSnapshot(current, generation, selected, token, manifestSha256, options)).ConfigureAwait(false); }
        finally { lock (_gate) ReleaseWrite(); }
    }

    public Task<LaunchIdentity> ObservePackageEntryAsync(ManagedEntryKind kind, ReadOnlyMemory<byte> bytes,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is < 1 or > EntryObservation.MaximumBytes) throw new InvalidDataException("Invalid shortcut byte budget.");
        var frozen = bytes.ToArray();
        lock (_gate)
        {
            if (_executor is null) throw new InvalidOperationException("Asynchronous storage has not been configured.");
            return _executor.ExecuteAsync(() => _store.ObservePackageEntry(kind, frozen, token));
        }
    }

    public WallOpenResult Open(int initialColumns, int initialRows)
    {
        lock (_gate)
        {
            if (_writePending) throw new InvalidOperationException("A storage operation is pending.");
            return AcceptOpenResult(ReadOpenResult(initialColumns, initialRows));
        }
    }

    // Only the startup error page may retry in-process. A loaded session must obey
    // the existing exit/reopen contract, including after an uncertain commit.
    public Task<WallOpenResult> OpenInitialAsync(int initialColumns, int initialRows,
        Func<WallDocument, Task>? upgradeStarting = null) =>
        StartInitialOpenAsync(initialColumns, initialRows, upgradeStarting);

    public Task<WallOpenResult> RetryInitialOpenAsync(int initialColumns, int initialRows,
        Func<WallDocument, Task>? upgradeStarting = null) =>
        StartInitialOpenAsync(initialColumns, initialRows, upgradeStarting);

    private Task<WallOpenResult> StartInitialOpenAsync(int initialColumns, int initialRows,
        Func<WallDocument, Task>? upgradeStarting)
    {
        lock (_gate)
        {
            if (_writePending || _current is not null || RequiresReopen || _resultUnknown)
                throw new InvalidOperationException("The current session requires a full reopen or has pending storage work.");
            if (_executor is null || _acceptOnUi is null)
                throw new InvalidOperationException("Asynchronous storage has not been configured.");
            _writePending = true;
            return RetryInitialOpenReservedAsync(initialColumns, initialRows, _executor, _acceptOnUi, upgradeStarting);
        }
    }

    private async Task<WallOpenResult> RetryInitialOpenReservedAsync(int columns, int rows,
        IWallStorageExecutor executor, Func<Action, Task> acceptOnUi, Func<WallDocument, Task>? upgradeStarting)
    {
        WallOpenResult? stored = null, accepted = null;
        var live = true;
        try
        {
            stored = await executor.ExecuteAsync(() => ReadInitialOpenResult(columns, rows)).ConfigureAwait(false);
            if (NeedsStartupConversion(stored))
            {
                if (upgradeStarting is not null)
                {
                    Task? notification = null;
                    await acceptOnUi(() =>
                    {
                        lock (_gate)
                        {
                            if (!live || notification is not null) return;
                            notification = upgradeStarting(stored.Document!.ActiveView());
                        }
                    }).ConfigureAwait(false);
                    await (notification ?? throw new InvalidOperationException("The UI dispatcher did not announce the data upgrade.")).ConfigureAwait(false);
                }
                var trusted = stored;
                stored = await executor.ExecuteAsync(() => UpgradeOpenResult(trusted)).ConfigureAwait(false);
            }
            await acceptOnUi(() =>
            {
                lock (_gate)
                {
                    if (!live || accepted is not null) return;
                    accepted = AcceptOpenResult(stored);
                }
            }).ConfigureAwait(false);
            lock (_gate)
            {
                live = false;
                if (accepted is null)
                    throw new InvalidOperationException("The UI dispatcher completed without accepting the opened snapshot.");
                return accepted;
            }
        }
        catch
        {
            // Initialization/recovery may have published a manifest before an
            // executor or acceptance failure. Never offer another in-process try.
            lock (_gate)
            {
                live = false;
                if (accepted is not null) return accepted;
                if (stored?.Document is not null) MarkRequiresReopen();
                else MarkResultUnknown();
            }
            throw;
        }
        finally { lock (_gate) { live = false; ReleaseWrite(); } }
    }

    public string ValidatedDataRoot() => _store.ValidatedDataRoot();

    private WallOpenResult ReadOpenResult(int initialColumns, int initialRows)
        => UpgradeOpenResult(ReadInitialOpenResult(initialColumns, initialRows));

    private WallOpenResult ReadInitialOpenResult(int initialColumns, int initialRows)
    {
        var result = _store.Open();
        if (result.Status == WallOpenStatus.Fresh)
        {
            result = _store.InitializeFresh(WallDocument.Empty(initialColumns, initialRows));
            if (result.Status == WallOpenStatus.Loaded && result.Document is not null)
                result = result with { InitializedFresh = true };
        }
        return result;
    }

    private bool NeedsStartupConversion(WallOpenResult result) =>
        result.Status is WallOpenStatus.Loaded or WallOpenStatus.RecoveredPrevious &&
        result.Document is { } document && (UserDataSnapshotJson.RequiresUpgrade(document) || !document.RecycleBinEnabled ||
            ClockComponentRules.RequiresUpgrade(document) ||
            TileMigrationPipeline.Default.RequiresMigration(document, ReadManagedShellTarget));

    private WallOpenResult UpgradeOpenResult(WallOpenResult result)
    {
        if (NeedsStartupConversion(result))
        {
            var document = result.Document!;
            // Upgrade the complete trusted snapshot before it becomes editable UI state.
            // This uses the ordinary joint transaction, independently of icon preparation.
            if (document.Generation == long.MaxValue)
                return new(WallOpenStatus.OpenFailed, null, ["Data upgrade generation overflow."])
                    { BlockReason = WallOpenBlockReason.StorageAccess };
            var clockUpgraded = ClockComponentRules.UpgradeActive(document);
            TileMigrationPlan migration;
            try
            {
                migration = TileMigrationPipeline.Default.Plan(clockUpgraded, ReadManagedShellTarget, ResolveShellIdentityKey);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or COMException)
            {
                return new(WallOpenStatus.OpenFailed, null, [ex.Message])
                    { BlockReason = WallOpenBlockReason.StorageAccess };
            }
            var upgraded = _store.Commit(document, new(document.Generation,
                migration.Document with { Generation = document.Generation + 1, RecycleBinEnabled = true },
                migration.EntryChanges)
                { ExpectedManifestSha256 = result.ManifestSha256 });
            if (upgraded.Status is WallCommitStatus.Committed or WallCommitStatus.CommittedNeedsCleanup &&
                upgraded.CommittedDocument is { } committed)
                result = result with { Document = committed, ManifestSha256 = upgraded.ManifestSha256, WasUpgraded = true,
                    LaunchCommands = upgraded.LaunchCommands, LaunchIdentities = upgraded.LaunchIdentities,
                    AppsFolderLaunchKeys = upgraded.AppsFolderLaunchKeys,
                    Diagnostics = result.Diagnostics.Concat(upgraded.Diagnostics).ToArray() };
            else
                return new(upgraded.Status == WallCommitStatus.RecoveryBlocked ? WallOpenStatus.RecoveryBlocked : WallOpenStatus.OpenFailed,
                    null, upgraded.Diagnostics)
                    { BlockReason = upgraded.Status == WallCommitStatus.RecoveryBlocked ? WallOpenBlockReason.RecoveryMaterials : WallOpenBlockReason.StorageAccess };
        }
        return result;
    }

    private string? ReadManagedShellTarget(WallMember member)
    {
        if (member.Entry is not { Kind: ManagedEntryKind.Lnk }) return null;
        if (ManagedEntryPath(member) is not { } path) return null;
        try { return LinkFiles.Read(path).ShellParsingName; }
        catch (Exception) { return null; }
    }

    private string ResolveShellIdentityKey(string parsingName)
    {
        if (LinkFiles is ShellLinkFileService && OperatingSystem.IsWindows())
        {
            Marshal.ThrowExceptionForHR(SHParseDisplayName(parsingName, IntPtr.Zero, out var pidl, 0, out _));
            if (pidl == IntPtr.Zero) throw new InvalidDataException("The native Shell target is unavailable.");
            try { return LaunchIdentityService.ForShellIdList(ShellLinkFileService.IdListHash(pidl), parsingName).Key; }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }
        return LaunchIdentityService.ForShell(parsingName).Key;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl, uint attributes, out uint returnedAttributes);

    private WallOpenResult AcceptOpenResult(WallOpenResult result)
    {
        if (result.Document is not null && result.Status is WallOpenStatus.Loaded or WallOpenStatus.RecoveredPrevious)
        {
            result = result with { Document = result.Document.ActiveView() };
            _manifestSha256 = result.ManifestSha256 ?? throw new InvalidOperationException("The opened manifest fingerprint is unavailable.");
            _current = result.Document;
            _freshSeedSnapshot = result.InitializedFresh ? _current : null;
            _targetCommands = result.LaunchCommands;
            _launchIdentities = result.LaunchIdentities;
            _appsFolderLaunchKeys = result.AppsFolderLaunchKeys;
            DropInvalidLaunchObservations();
            RequiresReopen = false;
            _storeRecoveryBlocked = false;
            _resultUnknown = false;
            ViewBlocked = false;
        }
        else if (result.Status == WallOpenStatus.RecoveryBlocked)
        {
            MarkStoreRecoveryBlocked();
        }
        else if (result.Status == WallOpenStatus.OpenFailed)
        {
            // No recovery latch. An existing document or latch stays blocked.
            if (RequiresReopen || _storeRecoveryBlocked || _resultUnknown || _current is not null)
                ViewBlocked = true;
        }
        else if (RequiresReopen || _storeRecoveryBlocked || _resultUnknown)
        {
            // A failed attempt to read the committed snapshot must not unlock the
            // old in-memory document or make it look current again.
            ViewBlocked = true;
        }
        return result;
    }

    public WallLayoutResult Propose(WallAction action, double workWidthDip, double workHeightDip,
        WallMetrics? metrics = null)
    {
        lock (_gate)
        {
            if (_writePending)
                return new(null, WallRejection.StaleGeneration, "A storage operation is pending.");
            if (ViewBlocked)
                return new(null, WallRejection.StaleGeneration, ViewBlockedDiagnostic());
            return WallLayoutEngine.TryApply(Current, action, workWidthDip, workHeightDip, metrics);
        }
    }

    public WallSessionResult Commit(WallProposal proposal, IReadOnlyList<EntryChange>? changes = null,
        IReadOnlyList<PreparedMediaAsset>? mediaAssets = null,
        IReadOnlyDictionary<string, string>? expectedEntrySha256 = null,
        IReadOnlyList<PreparedManagedGallery>? managedGalleries = null, string? recordFixedMemberId = null)
    {
        var timings = CreateCommitTimings();
        var total = timings?.Measure("session.total");
        var outcome = "exception";
        long? generation = null;
        try
        {
            lock (_gate)
            {
                if (_writePending) return BusyResult();
                if (ViewBlocked)
                {
                    outcome = RequiresReopen ? "requires-reopen" : "view-blocked";
                    return BlockedViewResult();
                }
                var before = Current;
                generation = before.Generation;
                // The store plans and validates the same request inside Commit; planning here
                // duplicated the full-wall traversal for every save.
                var request = new WallCommitRequest(before.Generation, proposal.Document, changes ?? [], mediaAssets,
                    expectedEntrySha256?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal), managedGalleries?.ToArray())
                {
                    PreserveStoredRecycleBin = true, RecycleBin = FreezeRecycleBin(proposal.RecycleBin),
                    ClearRecycleBin = proposal.ClearRecycleBin,
                    ExpectedManifestSha256 = _manifestSha256,
                    RecentUsage = TakeRecentUsage(recordFixedMemberId),
                };
                WallCommitResult result;
                try { result = _store.Commit(before, request, timings); }
                catch (Exception)
                {
                    MarkResultUnknown();
                    throw;
                }
                RestoreRecentUsage(request.RecentUsage, result);
                if (timings is not null) outcome = result.Status.ToString();
                if (result.Status is not (WallCommitStatus.Committed or WallCommitStatus.CommittedNeedsCleanup) ||
                    result.CommittedDocument is not { } committedDocument)
                {
                    if (result.Status == WallCommitStatus.RecoveryBlocked)
                        MarkStoreRecoveryBlocked();
                    return new(false, false, result.Diagnostics);
                }

                var accepted = AcceptCommitted(result, committedDocument, timings);
                if (timings is not null && accepted.ViewFailed) outcome += ":view-failed";
                return accepted;
            }
        }
        finally
        {
            total?.Dispose();
            if (timings is not null)
            {
                // One aggregate after the operation; logging/serialization cannot affect its outcome.
                try
                {
                    AppLog.Trace("CommitPerformance", JsonSerializer.Serialize(new
                    {
                        schema = 1, measurement = "wall-time", generation,
                        entryChanges = changes?.Count ?? 0, outcome,
                        stages = timings.Snapshot(),
                    }));
                }
                catch { }
            }
        }
    }

    public Task<WallSessionResult> CommitAsync(WallProposal proposal, IReadOnlyList<EntryChange>? changes = null,
        IReadOnlyList<PreparedMediaAsset>? mediaAssets = null,
        IReadOnlyDictionary<string, string>? expectedEntrySha256 = null,
        IReadOnlyList<PreparedManagedGallery>? managedGalleries = null, bool deferResourceReclamation = false,
        string? recordFixedMemberId = null, bool initializeRecentSeeds = false)
    {
        lock (_gate)
        {
            if (_writePending) return Task.FromResult(BusyResult());
            if (ViewBlocked) return Task.FromResult(BlockedViewResult());
            if (_executor is null || _acceptOnUi is null)
                throw new InvalidOperationException("Asynchronous storage has not been configured.");
            var before = Current;
            if (initializeRecentSeeds && !ReferenceEquals(before, _freshSeedSnapshot))
                return Task.FromResult(new WallSessionResult(false, false, ["Recently added sources require a fresh wall."]));
            var frozen = proposal with { Document = WallJson.Freeze(proposal.Document), RecycleBin = FreezeRecycleBin(proposal.RecycleBin) };
            var entryChanges = changes?.ToArray() ?? [];
            var preparedMedia = mediaAssets?.ToArray() ?? [];
            var preconditions = expectedEntrySha256?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var reservation = new UiCommitReservation();
            if (initializeRecentSeeds) _freshSeedSnapshot = null;
            _writePending = true;
            _activeUiCommit = reservation;
            return CommitReservedAsync(before, frozen, entryChanges, preparedMedia, managedGalleries?.ToArray() ?? [],
                preconditions, _manifestSha256!, reservation, _executor, _acceptOnUi, deferResourceReclamation,
                TakeRecentUsage(recordFixedMemberId), initializeRecentSeeds);
        }
    }

    private async Task<WallSessionResult> CommitReservedAsync(WallDocument before, WallProposal proposal,
        IReadOnlyList<EntryChange> changes, IReadOnlyList<PreparedMediaAsset> mediaAssets,
        IReadOnlyList<PreparedManagedGallery> managedGalleries, IReadOnlyDictionary<string, string>? expectedEntrySha256,
        string manifestSha256, UiCommitReservation reservation,
        IWallStorageExecutor executor, Func<Action, Task> acceptOnUi, bool deferResourceReclamation, RecentUsageChange? recentUsage,
        bool initializeRecentSeeds = false)
    {
        var timings = CreateCommitTimings();
        var total = timings?.Measure("session.total");
        var outcome = "exception";
        var storageThread = 0;
        var acceptanceThread = 0;
        WallCommitResult? stored = null;
        WallSessionResult? accepted = null;
        try
        {
            stored = await executor.ExecuteAsync(() =>
            {
                storageThread = Environment.CurrentManagedThreadId;
                // Commit owns planning; a second PlanEntries here duplicated the full wall.
                return _store.Commit(before,
                    new WallCommitRequest(before.Generation, proposal.Document, changes, mediaAssets, expectedEntrySha256, managedGalleries)
                    {
                        PreserveStoredRecycleBin = true, RecycleBin = proposal.RecycleBin,
                        ClearRecycleBin = proposal.ClearRecycleBin,
                        ExpectedManifestSha256 = manifestSha256,
                        RecentUsage = recentUsage,
                        InitializeRecentSeeds = initializeRecentSeeds,
                    },
                    timings, deferResourceReclamation);
            }).ConfigureAwait(false);
            outcome = stored.Status.ToString();
            if (stored.Status == WallCommitStatus.RecoveryBlocked)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_activeUiCommit, reservation))
                        MarkStoreRecoveryBlocked();
                }
            }
            // A rejected/recovery-blocked transaction has nothing to publish on the UI
            // thread. Requiring a dispatcher turn here turned a clean rejection into a
            // dispatcher exception during shutdown.
            if (stored.Status is not (WallCommitStatus.Committed or WallCommitStatus.CommittedNeedsCleanup))
            {
                return new(false, false, stored.Diagnostics);
            }
            if (stored.CommittedDocument is not { } committedDocument)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_activeUiCommit, reservation))
                    {
                        MarkRequiresReopen();
                        _activeUiCommit = null;
                    }
                }
                throw new InvalidOperationException("The committed wall snapshot is unavailable for UI acceptance.");
            }

            await acceptOnUi(() =>
            {
                lock (_gate)
                {
                    // A dispatcher may invoke its callback after returning or more than
                    // once. Only the live reservation can publish this disk snapshot.
                    if (!ReferenceEquals(_activeUiCommit, reservation) || accepted is not null) return;
                    acceptanceThread = Environment.CurrentManagedThreadId;
                    accepted = AcceptCommitted(stored, committedDocument, timings, recentUsage?.ActivityOnly == true);
                }
            }).ConfigureAwait(false);
            lock (_gate)
            {
                if (ReferenceEquals(_activeUiCommit, reservation))
                {
                    if (accepted is null) MarkRequiresReopen();
                    _activeUiCommit = null;
                }
            }
            if (accepted is null)
                throw new InvalidOperationException("The UI dispatcher completed without accepting the committed snapshot.");
            if (accepted.ViewFailed) outcome += ":view-failed";
            return accepted;
        }
        catch
        {
            // A committed disk snapshot must never be rolled back merely because its
            // UI dispatcher disappeared. Normal exit drains before closing that dispatcher.
            lock (_gate)
            {
                if (ReferenceEquals(_activeUiCommit, reservation))
                {
                    if (stored is null)
                        MarkResultUnknown();
                    else if (stored.Status == WallCommitStatus.RecoveryBlocked)
                        MarkStoreRecoveryBlocked();
                    else if (stored.Status is WallCommitStatus.Committed or WallCommitStatus.CommittedNeedsCleanup && accepted is null)
                        MarkRequiresReopen();
                    _activeUiCommit = null;
                }
            }
            // Once Current was published, an exception raised by the dispatcher after
            // running the callback does not turn that accepted commit into an unknown one.
            if ((stored?.Status is WallCommitStatus.Committed or WallCommitStatus.CommittedNeedsCleanup) && accepted is not null)
            {
                outcome += ":dispatcher-failed-after-accept";
                return accepted;
            }
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeUiCommit, reservation)) _activeUiCommit = null;
                if (stored is not null) RestoreRecentUsage(recentUsage, stored);
                ReleaseWrite();
            }
            total?.Dispose();
            if (timings is not null)
            {
                try
                {
                    AppLog.Trace("CommitPerformance", JsonSerializer.Serialize(new
                    {
                        schema = 2, measurement = "wall-time", generation = before.Generation,
                        entryChanges = changes.Count, outcome, asynchronous = true,
                        storageThread, acceptanceThread, stages = timings.Snapshot(),
                    }));
                }
                catch { }
            }
        }
    }

    private WallSessionResult AcceptCommitted(WallCommitResult result,
        WallDocument committedDocument, WallCommitTimings? timings, bool activityOnly = false)
    {
        // Called only on the UI acceptance path; disk replacement is the commit point.
        // WallStore returns a frozen snapshot from every accepting path.
        _manifestSha256 = result.ManifestSha256 ?? throw new InvalidOperationException("The committed manifest fingerprint is unavailable.");
        using (timings?.Measure("session.publish"))
        {
            _current = committedDocument.ActiveView();
            _freshSeedSnapshot = null;
            _targetCommands = result.LaunchCommands;
            _launchIdentities = result.LaunchIdentities;
            _appsFolderLaunchKeys = result.AppsFolderLaunchKeys;
            DropInvalidLaunchObservations();
        }
        bool viewOkay;
        using (timings?.Measure("session.viewRefresh"))
            viewOkay = activityOnly ? NotifyRecentUsageChanged() : RefreshViewCore();
        return new(true, result.Status == WallCommitStatus.CommittedNeedsCleanup,
            viewOkay ? result.Diagnostics : [.. result.Diagnostics, "Committed on disk; view refresh failed."], !viewOkay);
    }

    private void DropInvalidLaunchObservations() => _queuedRecentLaunches.RemoveAll(launch =>
        _launchIdentities.GetValueOrDefault(launch.MemberId) != launch.Identity);

    private bool NotifyRecentUsageChanged()
    {
        try { RecentUsageChanged?.Invoke(); }
        catch (Exception ex)
        {
            AppLog.Error("ViewRefresh", ex.ToString());
            ViewBlocked = true;
        }
        return !ViewBlocked;
    }

    private static WallSessionResult BusyResult() => new(false, false, ["A storage operation is pending."]);

    private static RecycleBinSnapshot? FreezeRecycleBin(RecycleBinSnapshot? snapshot) => snapshot is null ? null : snapshot with
    {
        Members = WallJson.Freeze(WallDocument.Empty(1, 1) with { InactiveMembers = snapshot.Members }).InactiveMembers,
    };

    private WallSessionResult BlockedViewResult() =>
        new(false, false, [ViewBlockedDiagnostic()]);

    private string ViewBlockedDiagnostic() => _resultUnknown
        ? "The storage result is unknown; reopen the wall before continuing."
        : RequiresReopen
        ? "The committed wall snapshot was not accepted by the UI; reopen the wall from disk before continuing."
        : _storeRecoveryBlocked
            ? "Storage recovery is blocked; reopen the wall after recovery succeeds before continuing."
            : "View is blocked until rebuilt from Current.";

    private void MarkStoreRecoveryBlocked()
    {
        _storeRecoveryBlocked = true;
        ViewBlocked = true;
    }

    private void MarkResultUnknown()
    {
        _resultUnknown = true;
        ViewBlocked = true;
    }

    private void MarkRequiresReopen()
    {
        RequiresReopen = true;
        ViewBlocked = true;
    }

    private WallCommitTimings? CreateCommitTimings()
    {
        if (!_commitPerformanceEnabled) return null;
        try { return new WallCommitTimings(); }
        catch { return null; }
    }

}

internal sealed record WallSessionResult(bool Committed, bool NeedsCleanup,
    IReadOnlyList<string> Diagnostics, bool ViewFailed = false);

internal interface IWallStorageExecutor
{
    Task<T> ExecuteAsync<T>(Func<T> work);
    Task ShutdownAsync();
}
