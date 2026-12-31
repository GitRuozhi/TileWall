using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;
using TileWall.ApplicationModel;
using TileWall.Core.Application;
using TileWall.Core.Configuration;
using TileWall.Core.Entries;
using TileWall.Core.Exchange;
using TileWall.Core.Import;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;
using TileWall.Resources;
using TileWall.Shell.Interop;
using TileWall.Views;

namespace TileWall;

public sealed partial class MainWindow
{
    internal event Action? ImportReadinessChanged;
    internal Func<WallSettings, bool, Func<WallSettings, Task<string?>>, Task<string?>>? ApplyPackageSettingsAsync { get; set; }
    internal bool CanShowExternalImportNotice => !_welcomeInitializationPending && !PersistenceInteractionBlocked && !_modal && !_resizing && !WallPointerGestureActive && !WallTitleEditActive;
    internal bool CanProcessExternalImport => _hasDocument && !_viewBlocked && CanShowExternalImportNotice;
    private LaunchIdentityService ImportIdentities => new(new LocalFileStore(), _session.LinkFiles);
    private WallPackageReader CreateWallPackageReader() => new(
        _session.ObservePackageEntryAsync, _images.VerifyPackageImageAsync);
    private StartMenuImportCoordinator? _startMenuImports;
    private readonly StartMenuImportProjection _importSourceProjection = new();
    private NativeImportCatalog? _nativeImports;
    private NativeImportCatalog NativeImports => _nativeImports ??= new(_session.DataRoot, _session.LinkFiles);
    private readonly Dictionary<ImportPageSourceKind, Task<IReadOnlyList<NativeImportEntry>>> _nativeRefreshes = [];
    private readonly Dictionary<ImportPageSourceKind, Task<IReadOnlyList<NativeImportEntry>>> _nativeCacheReads = [];
    private readonly IWallStorageExecutor _importSourceExecutor = new ImportSourceExecutor();
    private sealed class ImportSourceExecutor : IWallStorageExecutor
    {
        private int _stopped;
        // Short native descriptions own their own MTA; no COM object or long source scan occupies formal persistence.
        public Task<T> ExecuteAsync<T>(Func<T> work)
        {
            ArgumentNullException.ThrowIfNull(work);
            if (Volatile.Read(ref _stopped) != 0) throw new ObjectDisposedException(nameof(ImportSourceExecutor));
            return Task.Run(() => ShellItemCatalog.InApartment(work));
        }
        public Task ShutdownAsync()
        {
            // StopStartMenuRefreshAsync first drains the coordinator, which awaits every returned job.
            // This adapter has no thread/message loop or independent producer to drain a second time.
            Interlocked.Exchange(ref _stopped, 1);
            return Task.CompletedTask;
        }
    }
    private readonly CancellationTokenSource _nativeImportLifetime = new();
    private ImportPageSourceKind? _lastImportSource;
    private readonly HashSet<string> _knownImportPackages = new(StringComparer.OrdinalIgnoreCase);
    private StartMenuImportCoordinator StartMenuImports => _startMenuImports ??= new(_session.DataRoot,
        _importSourceExecutor, ImportIdentities, _session.LinkFiles)
    {
        IconPrepare = PrewarmStartMenuIconAsync,
        YieldBackgroundAsync = WaitForImportIdleAsync,
    };

    internal async Task StopStartMenuRefreshAsync()
    {
        _nativeImportLifetime.Cancel();
        await (_startMenuImports?.StopAsync() ?? Task.CompletedTask);
        if (_recentAppsCatalog is { } recent) await recent.StopAsync();
        var tasks = _nativeRefreshes.Values.Concat(_nativeCacheReads.Values).Cast<Task>()
            .Concat(new Task?[] { _importPreparationWork, _importIconWork, _windowsStartPreparation }.OfType<Task>()).ToArray();
        try { await Task.WhenAll(tasks); }
        catch (Exception ex) when (ImportPreparationFailure(ex)) { }
        finally { await _importSourceExecutor.ShutdownAsync(); }
    }

    private Task OpenWallImportAsync(SecondaryWallWindow? origin) => OpenImportPageAsync(ImportPageMode.Export, origin);

    internal Task OpenCommandImportAsync(ImportPageMode mode) => OpenImportPageAsync(mode);

    private async Task OpenImportPageAsync(ImportPageMode mode, SecondaryWallWindow? origin = null)
    {
        if (PersistenceInteractionBlocked || _modal || _viewBlocked || !_hasDocument) return;
        try
        {
            if (!await BeginModalAsync(origin)) return;
            _importSourceProjection.BeginPage();
            _lastImportSource = null;
            var dialog = new ImportDialog(DialogOwner, _images, StartMenuImports, CreateWallPackageReader(),
                ReadImportContextAsync, (source, path, token) => ReadImportSourceAsync(_importSourceProjection, source, path, token),
                (context, source, projection, token) => PrepareImportPageAsync(_importSourceProjection, context, source, projection, token),
                SaveImportAsync, SaveExportAsync, IsImportContextCurrent, Document.Settings.VisualStyle, mode, LoadImportIconAsync,
                KnownFolderPaths.Desktop, RestoreRecycledMembersAsync, Settings.ShowUnavailableControls);
            ActiveDialog = dialog;
            await dialog.ShowAsync();
        }
        catch (Exception ex) { ReportWallStatus(string.Format(ProductStrings.Get("Import.Failed"), ex.Message), origin); }
        finally { EndModal(); }
    }

    private Task<PuzzleFrameResult> LoadImportIconAsync(ImportSourceCandidate candidate, int width, int height, CancellationToken token) =>
        _images.LoadMemberFrameAsync(candidate.Member, candidate.SourceKind is ImportPageSourceKind.CurrentWall or ImportPageSourceKind.RecycleBin
                ? _session.ManagedEntryPath(candidate.Member) ?? candidate.Member.TargetInput
                : candidate.SourceKind == ImportPageSourceKind.WallPackage ? null : candidate.Member.SourceShortcutPath ?? candidate.Member.TargetInput ?? candidate.Identity?.Target,
            width, height, ct: token);

    private bool IsImportContextCurrent(ImportPageContext context) => _hasDocument && !_viewBlocked &&
        !_session.ResultUnknown && !_session.RequiresReopen && !_session.RecoveryBlocked &&
        Document.Generation == context.Document.Generation && CurrentViewportBudget == context.Budget;

    private Task<ImportPageContext> ReadImportContextAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = Document;
        var budget = CurrentViewportBudget;
        var context = new ImportPageContext(current, budget, new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal),
            ProductStrings.Get("Import.Group.WindowsApps", current.Settings.LanguageMode));
        if (!IsImportContextCurrent(context)) throw new ImportSourceChangedException("The import source changed.");
        return Task.FromResult(context);
    }

    private async Task<ImportPagePreparation> PrepareImportPageAsync(StartMenuImportProjection sourceProjection,
        ImportPageContext context, ImportPageSource source, ImportSourceProjection projection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsImportContextCurrent(context) || projection.Generation != context.Document.Generation)
            throw new ImportSourceChangedException("The import source changed.");
        // Availability filtering can move surviving candidates to different groups.
        source = await sourceProjection.PrepareAvailabilityAsync(source, token);
        // Restore the actual raw keys before considering any source-specific overlay.
        // In particular an AppsFolder match must not leak into a later package/source page.
        Dictionary<string, string>? restored = null;
        foreach (var (memberId, native) in context.ObservedNativeLinks)
        {
            var key = LaunchIdentityService.ForShellIdList(native.Fields.ShellIdListHash!, null,
                native.Fields.Arguments, native.Fields.WorkingDirectory).Key;
            if (context.ExistingIdentities.GetValueOrDefault(memberId) == key) continue;
            restored ??= new(context.ExistingIdentities, StringComparer.Ordinal);
            restored[memberId] = key;
        }
        if (restored is not null) context = context with { ExistingIdentities = restored };
        projection = context.Project(source.Candidates, projection.RecognizeGroups, projection.AutoFilter);
        var current = context.Document;
        var destinationIds = projection.Groups.Select(group => group.DestinationGroupId).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        if (source.Package is not null)
        {
            // A recorded group ID is only a candidate until its members are observed.
            var packageGroups = source.Candidates.Select(candidate => candidate.SourceGroup?.Key)
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            destinationIds.UnionWith(current.Lanes.SelectMany(lane => lane.Groups).Select(group => group.Id)
                .Where(packageGroups.Contains));
        }
        destinationIds.ExceptWith(context.ObservedDestinationGroups);
        // Group assignment is pure data. No entry in an unrelated wall group is
        // opened while presenting or refreshing source candidates.
        if (destinationIds.Count != 0)
        {
            var observations = await (_storageExecutor ?? throw new InvalidOperationException()).ExecuteAsync(() =>
            {
                var files = new LocalFileStore();
                var guarded = new GuardedWallFiles(files, new WallStoragePaths(files, _session.DataRoot));
                var identities = ImportIdentities;
                var result = new Dictionary<string, string>(context.ExistingIdentities, StringComparer.Ordinal);
                var hashes = new Dictionary<string, string>(context.ExistingEntrySha256, StringComparer.Ordinal);
                var nativeLinks = new Dictionary<string, (LinkFields Fields, ReadOnlyMemory<byte> IdList)>(context.ObservedNativeLinks, StringComparer.Ordinal);
                var entries = new Dictionary<string, LaunchIdentity>(context.ObservedEntries, StringComparer.Ordinal);
                foreach (var member in current.Lanes.SelectMany(lane => lane.Groups)
                             .Where(group => destinationIds.Contains(group.Id)).SelectMany(group => group.Members))
                {
                    token.ThrowIfCancellationRequested();
                    if (member.Entry is not { } entry) continue;
                    var path = _session.ManagedEntryPath(member) ?? throw new IOException("Invalid formal entry path.");
                    using var stream = guarded.OpenReadProtected(path);
                    if (stream.Length is < 1 or > EntryObservation.MaximumBytes) throw new InvalidDataException("Invalid formal entry length.");
                    var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
                    ReadOnlyMemory<byte> idList = default;
                    var fields = entry.Kind == ManagedEntryKind.Lnk ? _session.LinkFiles.ReadWithIdList(path, out idList) : null;
                    var identity = EntryObservation.Observe(identities, entry.Kind, path, bytes, fields, idList);
                    result[member.Id] = identity.Key;
                    entries[member.Id] = identity;
                    hashes[member.Id] = Convert.ToHexString(SHA256.HashData(bytes));
                    if (member.ResourceOrigin != MemberResourceOrigin.Package && fields is { HasIdList: true, ShellIdListHash: not null } && !idList.IsEmpty)
                        nativeLinks[member.Id] = (fields, idList);
                }
                return (Identities: result, Hashes: hashes, NativeLinks: nativeLinks, Entries: entries);
            });
            token.ThrowIfCancellationRequested();
            var observedGroups = context.ObservedDestinationGroups.Concat(destinationIds).ToHashSet(StringComparer.Ordinal);
            context = context with { ExistingIdentities = observations.Identities, ExistingEntrySha256 = observations.Hashes,
                ObservedDestinationGroups = observedGroups, ObservedNativeLinks = observations.NativeLinks, ObservedEntries = observations.Entries };
        }
        if (source.Package is not null)
        {
            var registered = await ConfirmWallPackageApplicationsAsync(source.Candidates, context.ObservedEntries.Values, token);
            context = context with { RegisteredPackageApplications = registered };
        }
        var matched = source.Candidates.FirstOrDefault()?.SourceKind is ImportPageSourceKind.InstalledApplications or ImportPageSourceKind.WindowsStart
            ? NativeImports.MatchStoredBackgroundVariants(source, context.ExistingIdentities, context.ObservedNativeLinks,
                source.WindowsStart?.ToNativeEntries())
            : context.ExistingIdentities;
        if (!ReferenceEquals(matched, context.ExistingIdentities)) context = context with { ExistingIdentities = matched };
        token.ThrowIfCancellationRequested();
        if (!IsImportContextCurrent(context)) throw new ImportSourceChangedException("The import source changed.");
        return new(context, source);
    }

    private async Task<ImportPageSource> ReadImportSourceAsync(StartMenuImportProjection projection, ImportPageSourceKind source,
        string? path, CancellationToken token)
    {
        var switched = _lastImportSource != source;
        _lastImportSource = source;
        if (source == ImportPageSourceKind.WindowsStart)
        {
            var catalog = NativeImports;
            WindowsStartImportSnapshot snapshot;
            try { snapshot = await ReadPreparedWindowsStartAsync(switched, token); }
            catch (InvalidDataException ex) { throw new IOException(ProductStrings.Get("WindowsStartImport.Invalid"), ex); }
            catch (IOException ex) { throw new IOException(ProductStrings.Get("WindowsStartImport.Failed"), ex); }
            return catalog.Project(source, snapshot.ToNativeEntries(), refreshing: false) with { WindowsStart = snapshot };
        }
        if (source == ImportPageSourceKind.StartMenu)
        {
            var clock = Stopwatch.StartNew();
            var cacheRead = StartMenuImports.ReadCachedAsync();
            var memoryReady = cacheRead.IsCompletedSuccessfully;
            await cacheRead.WaitAsync(token);
            var snapshot = StartMenuImports.Snapshot;
            if (switched && AppLog.IsTraceEnabled("ImportSources")) AppLog.Trace("ImportSources", JsonSerializer.Serialize(new { source = "StartMenu", stage = "cache",
                cacheMs = clock.Elapsed.TotalMilliseconds, memoryReady, count = snapshot.Sources.Count, refreshing = snapshot.Refreshing }));
            return await Task.Run(() => projection.FromStartMenu(snapshot, StartMenuImports.IconsDirectory, token), token);
        }
        if (source is ImportPageSourceKind.Desktop or ImportPageSourceKind.InstalledApplications or ImportPageSourceKind.SystemFeatures)
        {
            var clock = Stopwatch.StartNew();
            var native = NativeImports;
            var memoryHit = native.TryMemory(source, out var cached);
            if (!memoryHit)
            {
                if (!_nativeCacheReads.TryGetValue(source, out var cacheRead))
                    _nativeCacheReads[source] = cacheRead = native.CachedAsync(source, _nativeImportLifetime.Token);
                cached = await cacheRead.WaitAsync(token);
            }
            token.ThrowIfCancellationRequested();
            var cacheMs = clock.Elapsed.TotalMilliseconds;
            var readyFromStartup = _startupImportSources.Remove(source);
            var refresh = RequestNativeImportRefresh(source, switched && !readyFromStartup);
            if (refresh.IsFaulted) throw refresh.Exception!.GetBaseException();
            if (refresh.IsCanceled) throw new ImportSourceChangedException("The native source scope changed.");
            var visible = native.Snapshot(source);
            var projected = native.Project(source, visible.Count != 0 || refresh.IsCompleted ? visible : cached);
            if (switched && AppLog.IsTraceEnabled("ImportSources")) AppLog.Trace("ImportSources", JsonSerializer.Serialize(new { source = source.ToString(),
                stage = "cache", cacheMs, memoryHit, count = projected.Candidates.Count, refreshing = projected.Refreshing }));
            return projected;
        }
        if (source == ImportPageSourceKind.CurrentWall) return await ReadCurrentWallSourceAsync(token);
        if (source == ImportPageSourceKind.RecycleBin)
        {
            var recycle = await _session.ReadRecycleBinAsync(Document.Generation, token);
            var rows = recycle.Members.Select((member, index) =>
            {
                token.ThrowIfCancellationRequested();
                return new ImportSourceCandidate("recycle:" + member.Id, RecycleBinPresentation.Title(member), member)
                {
                    SourceKind = source, Policy = ImportSourcePolicy.Attributed,
                    SourceGroup = new("recycle", ProductStrings.Get("Recycle.Title"), 0), SourceOrder = index,
                    HasRecordedSize = true, HasLaunchTarget = member.Entry is not null,
                    TargetKind = member.Entry is null ? ImportTargetKind.Component : ImportTargetKind.Unknown,
                };
            }).ToArray();
            return new(rows, new Dictionary<string, StartMenuImportCandidate>(), Scanned: rows.Length) { AvailabilityPrepared = true };
        }
        if (source != ImportPageSourceKind.WallPackage || path is null) return new([], new Dictionary<string, StartMenuImportCandidate>());
        _knownImportPackages.Add(Path.GetFullPath(path));
        var reader = CreateWallPackageReader();
        var read = await Task.Run(() => reader.ReadPreviewAsync(path, token: token), token);
        token.ThrowIfCancellationRequested();
        if (read.Preview is null) throw new IOException(read.Status == WallPackageReadStatus.UnsupportedFormat
            ? ProductStrings.Get("Import.FutureFormat") : string.Format(ProductStrings.Get("Import.PackageInvalid"), read.Diagnostic));
        var resolveTitle = CaptureImportTitleResolver();
        return await Task.Run(() => projection.FromPackage(read.Preview, resolveTitle, token), token);
    }

    private async Task<IReadOnlyList<NativeImportEntry>> RefreshNativeSourceAsync(ImportPageSourceKind kind)
    {
        void Changed()
        {
            if (!_nativeImportLifetime.IsCancellationRequested)
                DispatcherQueue.TryEnqueue(() => { if (ActiveDialog is ImportDialog dialog) dialog.SourceChanged(kind); });
        }
        try { return await NativeImports.ReadAsync(kind, _nativeImportLifetime.Token, Changed); }
        finally { Changed(); }
    }

    private async Task<ImportPageSource> ReadCurrentWallSourceAsync(CancellationToken token)
    {
        var document = Document;
        var resolveTitle = CaptureImportTitleResolver();
        return await (_storageExecutor ?? throw new InvalidOperationException()).ExecuteAsync(() =>
        {
            var rows = new List<ImportSourceCandidate>();
            var sourceGroups = document.Lanes.SelectMany((lane, laneIndex) => lane.Groups.Select((group, order) =>
                StartMenuImportProjection.DescribeSourceGroup(lane.Groups, order, laneIndex)))
                .ToDictionary(group => group.Key, StringComparer.Ordinal);
            foreach (var (lane, laneIndex) in document.Lanes.Select((lane, index) => (lane, index)))
            foreach (var (group, groupIndex) in lane.Groups.Select((group, index) => (group, index)))
            foreach (var (member, memberIndex) in group.Members.Select((member, index) => (member, index)))
            {
                token.ThrowIfCancellationRequested();
                LaunchIdentity? identity = null;
                if (member.Entry is not null)
                {
                    try { identity = ImportIdentities.ResolveMember(member, _session.ManagedEntryPath(member)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException) { }
                }
                var target = member.ResourceOrigin == MemberResourceOrigin.Package
                    ? new StartMenuImportProjection.TargetObservation(ImportTargetAvailability.Unknown, null)
                    : StartMenuImportProjection.ObserveTarget(identity);
                var title = resolveTitle(member);
                rows.Add(new(member.Id, string.IsNullOrWhiteSpace(title) ? member.Id : title, member)
                {
                    SourceKind = ImportPageSourceKind.CurrentWall, Policy = ImportSourcePolicy.Attributed,
                    SourceGroup = sourceGroups[group.Id], SourceOrder = memberIndex,
                    HasRecordedPosition = true, HasRecordedSize = true, Identity = identity,
                    HasLaunchTarget = member.Entry is not null, TargetKind = StartMenuImportProjection.ContentKind(identity, member.Entry is not null, target.IsDirectory),
                    TargetAvailability = target.Availability,
                });
            }
            return new ImportPageSource(rows, new Dictionary<string, StartMenuImportCandidate>(), Scanned: rows.Count) { AvailabilityPrepared = true };
        });
    }

    private static Func<WallMember, string> CaptureImportTitleResolver()
    {
        var clockTitle = ProductStrings.Get("Wall.Clock");
        var calendarTitle = ProductStrings.Get("Wall.Calendar");
        var searchTitle = ProductStrings.Get("Search.Component");
        var weatherTitles = Enum.GetValues<WeatherProvider>()
            .ToDictionary(provider => provider, provider => ProductStrings.Get($"Weather.Add.{provider}"));
        return member => member switch
        {
            ClockMember => clockTitle,
            CalendarMember => calendarTitle,
            SearchMember => searchTitle,
            WeatherMember weather => weatherTitles[weather.Provider],
            _ => WallMemberVisualFactory.ResolveTitle(member),
        };
    }

    private async Task<ImportPageResult> SaveExportAsync(ImportPageExportRequest request)
    {
        if (!request.IsCurrent() || !IsImportContextCurrent(request.Context) || PersistenceInteractionBlocked)
            return new(ProductStrings.Get("Import.SourceChanged"), true);
        try
        {
            using var snapshot = await _session.CapturePackageSnapshotAsync(request.Context.Document.Generation,
                request.SelectedMemberIds, CancellationToken.None,
                new WallPackageExportOptions(IncludeSettings: request.ExportSettings, IncludeGalleries: request.ExportGalleries, IncludeLinks: request.ExportTileLinks));
            void RequireCurrent()
            {
                if (!request.IsCurrent() || !IsImportContextCurrent(request.Context) || PersistenceInteractionBlocked || ShutdownStarted)
                    throw new ImportSourceChangedException("The export source changed.");
            }
            async Task RequireEntryCurrentAsync(WallMember member, string? path)
            {
                RequireCurrent();
                if (snapshot.EntrySha256(member.Id) is not { } expected) return;
                await (_storageExecutor ?? throw new InvalidOperationException()).ExecuteAsync(() =>
                {
                    var files = new LocalFileStore();
                    var guarded = new GuardedWallFiles(files, new WallStoragePaths(files, _session.DataRoot));
                    using var stream = guarded.OpenReadProtected(path ?? throw new IOException("Missing formal export entry."));
                    if (stream.Length is < 1 or > EntryObservation.MaximumBytes || Convert.ToHexString(SHA256.HashData(stream)) != expected)
                        throw new ImportSourceChangedException("The export entry changed.");
                    return true;
                });
                RequireCurrent();
            }
            var images = new Dictionary<string, PreparedAutomaticIconSeries?>(StringComparer.Ordinal);
            long preparedBytes = 0;
            var preparedHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in snapshot.AutomaticImageMembers)
            {
                RequireCurrent();
                PreparedAutomaticIconSeries? image = null;
                if (member.ResourceOrigin == MemberResourceOrigin.Local)
                {
                    var path = _session.ManagedEntryPath(member) ?? member.SourceShortcutPath ?? member.TargetInput;
                    await RequireEntryCurrentAsync(member, path);
                    var reserve = member.ImageDisplay.Mode == TileWall.Core.Imaging.ImageDisplayMode.Custom
                        ? Math.Max(1, member.ImageDisplay.CustomScale) : 1;
                    image = await _images.PrepareAutomaticExportImageAsync(member, path,
                        (int)Math.Clamp(Math.Ceiling(_metrics.WidthOf(member.LocalBounds.Width) * request.RasterizationScale * reserve), 1, 4096),
                        (int)Math.Clamp(Math.Ceiling(_metrics.HeightOf(member.LocalBounds.Height) * request.RasterizationScale * reserve), 1, 4096),
                        CancellationToken.None);
                    await RequireEntryCurrentAsync(member, path);
                }
                foreach (var asset in image?.Assets ?? [])
                    if (preparedHashes.Add(asset.Reference.Sha256))
                    {
                        preparedBytes = checked(preparedBytes + asset.Reference.Length);
                        if (preparedBytes > new WallPackageLimits().MaximumPreparedMediaBytes)
                            throw new IOException("Automatic foregrounds exceed the export preparation budget.");
                    }
                images.Add(member.Id, image);
            }
            RequireCurrent();
            snapshot.CompleteAutomaticImages(images);
            var bundledLight = new Dictionary<string, (AutomaticIconFrame Frame, PreparedMediaAsset Asset)>(StringComparer.Ordinal);
            foreach (var member in snapshot.Content.Members)
            {
                if (member.Images.Kind != MemberImageSourceKind.Automatic ||
                    member.Images.IconSeries is not { LightFrames: null } series ||
                    !_images.HasBundledLightVariant(series.Identity))
                    continue;
                if (await _images.TryPrepareBundledLightMediaAssetAsync(series.Identity, CancellationToken.None) is not { } lightAsset)
                    continue;
                if (preparedHashes.Add(lightAsset.Reference.Sha256))
                {
                    preparedBytes = checked(preparedBytes + lightAsset.Reference.Length);
                    if (preparedBytes > new WallPackageLimits().MaximumPreparedMediaBytes)
                        throw new IOException("Automatic foregrounds exceed the export preparation budget.");
                }
                var reference = series.Frames[series.SelectedFrame];
                bundledLight[member.Id] = (new AutomaticIconFrame(lightAsset.Reference, reference.Width, reference.Height), lightAsset);
            }
            if (bundledLight.Count > 0) snapshot.AttachBundledLightFrames(bundledLight);
            if (!request.ExportTileLinks) snapshot.FinalizeStrippedLinks();
            if (request.ExportGalleries && snapshot.ExternalGalleryMembers.Count > 0)
            {
                var galleries = new Dictionary<string, PreparedManagedGallery?>(StringComparer.Ordinal);
                var sources = new Dictionary<string, (PreparedManagedGallery? Gallery, IReadOnlyList<string> SourcePaths)>(StringComparer.OrdinalIgnoreCase);
                foreach (var member in snapshot.ExternalGalleryMembers)
                {
                    var path = member.Images.Path ?? throw new IOException("Missing external gallery path.");
                    if (!sources.TryGetValue(path, out var gallery))
                        sources.Add(path, gallery = await _images.PrepareExportGalleryAsync(path, CancellationToken.None));
                    RequireCurrent();
                    galleries.Add(member.Id, gallery.Gallery);
                }
                snapshot.CompleteExternalGalleries(galleries, sources.Values.SelectMany(source => source.SourcePaths));
            }
            var preview = await RenderPackagePreviewAsync(snapshot, request.RasterizationScale, CancellationToken.None);
            RequireCurrent();
            var result = await new WallPackageWriter(CreateWallPackageReader()).WriteAsync(snapshot, request.Destination.ZipPath,
                ProductVersion.PackageVersion, additionalProtectedPaths: _knownImportPackages.Concat(preview.ProtectedSourcePaths),
                token: CancellationToken.None, previewJpeg: preview.Jpeg, confirmedDestination: request.Destination);
            if (result.Status == WallPackageWriteStatus.Saved)
            {
                var saved = string.Format(ProductStrings.Get("Import.ExportPairSaved"), request.Destination.ZipPath, request.Destination.JpegPath);
                TransientStatus(result.PreservedPath is null ? saved : saved + "\n" + result.Diagnostic + "\n" + result.PreservedPath);
                return new();
            }
            if (result.Status == WallPackageWriteStatus.ResultUnknown)
                return new(string.Format(ProductStrings.Get("Import.ExportPairUnknown"), request.Destination.ZipPath, request.Destination.JpegPath)
                    + "\n" + result.Diagnostic + (result.PreservedPath is { } kept ? "\n" + kept : ""));
            if (result.PreservedPath is { } preserved)
                return new(string.Format(ProductStrings.Get("Import.ExportConflict"), preserved) + "\n" + result.Diagnostic);
            return new(string.Format(ProductStrings.Get("Import.ExportFailed"), result.Diagnostic ?? result.Status.ToString()));
        }
        catch (ImportSourceChangedException) { return new(ProductStrings.Get("Import.SourceChanged"), true); }
        catch (Exception ex) { return new(string.Format(ProductStrings.Get("Import.ExportFailed"), ex.Message)); }
    }

    private async Task<IReadOnlyDictionary<string, NativeImportEntry>> ConfirmNativeImportAsync(ImportPageSource source,
        ImportPageSourceKind kind, IReadOnlyCollection<string> keys, bool refresh, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyDictionary<string, NativeImportEntry> confirmed;
        if (source.WindowsStart is { } pinned)
        {
            confirmed = await new WindowsStartImportSource(NativeImports).ConfirmAsync(pinned, keys, token);
        }
        else
        {
            // InstalledApplications ConfirmMany already performs a full independent shell:AppsFolder
            // enumeration and re-verifies every selected item's target, registration, company and facts.
            if (refresh && kind != ImportPageSourceKind.InstalledApplications)
                try { await NativeImports.ReadAsync(kind, token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
                { throw new ImportSourceChangedException("The native source changed.", error); }
            token.ThrowIfCancellationRequested();
            confirmed = await (_storageExecutor ?? throw new InvalidOperationException())
                .ExecuteAsync(() => NativeImports.ConfirmMany(kind, keys, token));
        }
        token.ThrowIfCancellationRequested();
        foreach (var key in keys)
            if (!confirmed.TryGetValue(key, out var entry) ||
                source.AvailabilityFacts.GetValueOrDefault(key) != NativeImportCatalog.Facts(entry))
                throw new ImportSourceChangedException("The import source changed.");
        return confirmed;
    }

    private async Task<ImportPageResult> SaveImportAsync(ImportPageRequest request)
    {
        var plan = request.Plan;
        var operation = request.Operation;
        var token = request.CancellationToken;
        ImportPageResult SourceChanged()
        {
            operation.Finish(ImportOutcome.Rejected, "SourceChanged");
            return new(ProductStrings.Get("Import.SourceChanged"), true);
        }
        bool Current() => request.IsCurrent() && IsImportContextCurrent(request.Context) && !PersistenceInteractionBlocked;
        if (token.IsCancellationRequested)
        {
            operation.Finish(ImportOutcome.Canceled, "OperationCanceled");
            return new();
        }
        if (!Current() || request.Source.Refreshing || !request.Source.AvailabilityPrepared || !request.Context.Covers(request.Projection))
            return SourceChanged();
        if (plan.Status == ImportPlanStatus.NoChange && !request.ImportSettings)
        {
            operation.Finish(ImportOutcome.NoChange, "NoAddableItems");
            return new();
        }
        if (!request.ImportSettings && (plan.Status != ImportPlanStatus.Ready || plan.Proposal is null))
        {
            operation.Finish(ImportOutcome.Rejected, plan.Rejection.ToString());
            return new(ProductStrings.Get("Import.LayoutRejected"));
        }
        operation.Stage("preparation");
        var kind = request.Source.Package is not null ? ImportPageSourceKind.WallPackage : request.Source.Candidates[0].SourceKind;
        var native = kind is ImportPageSourceKind.Desktop or ImportPageSourceKind.InstalledApplications or
            ImportPageSourceKind.SystemFeatures or ImportPageSourceKind.WindowsStart;
        var changes = new List<EntryChange>();
        var expectedEntrySha256 = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<PreparedMediaAsset> media = [];
        IReadOnlyList<PreparedManagedGallery> galleries = [];
        var destinationContext = request.Context;
        try
        {
            token.ThrowIfCancellationRequested();
            // One protected confirmation scope rehashes the package once and
            // owns reading the requested settings, entry bytes and media closure.
            using var batch = request.Source.Package is { } package ? await CreateWallPackageReader().OpenImportAsync(package, token) : null;
            if (request.ImportSettings)
            {
                if (batch is null || !Current()) return SourceChanged();
                var imported = await batch.ReadSettingsAsync(request.Context.Document.Settings, token);
                if (!Current()) return SourceChanged();
                (plan, destinationContext) = await PlanPackageSettingsImportAsync(request, imported);
                if (!Current()) return SourceChanged();
                operation.Plan(request.Context.Document, plan.Proposal, plan.AddedCount, plan.Status.ToString());
                if (plan.Status != ImportPlanStatus.Ready || plan.Proposal is null)
                {
                    operation.Finish(ImportOutcome.Rejected, plan.Rejection.ToString());
                    return new(ProductStrings.Get(plan.Detail == "LAYOUT_LOCKED" ? "Wall.LayoutLocked" : "Import.LayoutRejected"));
                }
            }
            var proposal = plan.Proposal!;
            var keys = plan.Accepted.Select(accepted => accepted.SourceKey).ToArray();
            var destinationIds = plan.Accepted.Select(accepted => accepted.GroupId).ToHashSet(StringComparer.Ordinal);
            // Matching and placement used the observed destination entries.
            // Protect those same entries at the formal commit boundary.
            foreach (var member in request.Context.Document.Lanes.SelectMany(lane => lane.Groups)
                         .Where(group => destinationIds.Contains(group.Id)).SelectMany(group => group.Members))
            {
                if (member.Entry is null) continue;
                if (!destinationContext.ExistingEntrySha256.TryGetValue(member.Id, out var hash)) return SourceChanged();
                expectedEntrySha256.Add(member.Id, hash);
            }
            if (batch is not null)
            {
                foreach (var accepted in plan.Accepted)
                {
                    token.ThrowIfCancellationRequested();
                    var source = request.Source.Candidates.Single(candidate => candidate.SourceKey == accepted.SourceKey);
                    if (source.Member.Entry is null) continue;
                    var entry = await batch.ReadEntryAsync(source.SourceKey, token);
                    if (entry.Identity.Key != source.Identity?.Key) return SourceChanged();
                    changes.Add(new EntryChange.FromPackage(accepted.MemberId, entry));
                }
                var reusable = await _session.ReusablePackageMediaAsync(request.Context.Document.Generation, token);
                var acceptedIds = plan.Accepted.Select(accepted => accepted.SourceKey).ToHashSet(StringComparer.Ordinal);
                var requiredGalleries = request.Source.Candidates.Where(candidate => acceptedIds.Contains(candidate.SourceKey))
                    .Select(candidate => candidate.Member.Images.ManagedGallery).OfType<ManagedGalleryReference>().Distinct();
                var reusableGalleries = await _session.ReusablePackageGalleriesAsync(request.Context.Document.Generation, token);
                var resources = await batch.PrepareResourcesAsync(plan.ReferencedMedia, requiredGalleries, reusable, reusableGalleries,
                    token: token, includeSettings: request.ImportSettings);
                media = resources.MediaAssets;
                galleries = resources.ManagedGalleries;
            }
            else if (native)
            {
                var confirmed = await ConfirmNativeImportAsync(request.Source, kind, keys, refresh: true, token);
                foreach (var accepted in plan.Accepted)
                    changes.Add(confirmed[accepted.SourceKey].CreateEntryChange(accepted.MemberId));
            }
            else
            {
                var startMenuChanges = await (_storageExecutor ?? throw new InvalidOperationException()).ExecuteAsync(() =>
                {
                    var result = new List<EntryChange>(plan.Accepted.Count);
                    foreach (var accepted in plan.Accepted)
                    {
                        token.ThrowIfCancellationRequested();
                        var source = request.Source.StartMenuSources[accepted.SourceKey];
                        var candidate = source.Candidate;
                        if (!StartMenuImportCoordinator.SnapshotRootMatches(candidate, requireAvailable: true) ||
                            !source.CanAdd) throw new ImportSourceChangedException("The import source changed.");
                        var before = StartMenuImportScan.ReadSource(candidate, token);
                        var fields = candidate.Kind == EntryKind.Lnk ? _session.LinkFiles.Read(candidate.FullPath) : null;
                        var identity = EntryObservation.Observe(ImportIdentities,
                            candidate.Kind == EntryKind.Lnk ? ManagedEntryKind.Lnk : ManagedEntryKind.Url, candidate.FullPath, before.Bytes, fields);
                        var after = StartMenuImportScan.ReadSource(candidate, token);
                        if (identity.Key != source.Identity?.Key || before.Sha256 != after.Sha256 ||
                            !before.Sha256.Equals(source.SourceSha256, StringComparison.OrdinalIgnoreCase))
                            throw new ImportSourceChangedException("The import source changed.");
                        if (identity.IsUrl && !identity.Key.StartsWith("opaque-url:", StringComparison.Ordinal) && !RegisteredUrlProtocols.IsSupported(identity.Target))
                            throw new IOException(ProductStrings.Get("Import.UnsupportedProtocol"));
                        result.Add(new EntryChange.CopyShortcut(accepted.MemberId, candidate.FullPath, before.Sha256));
                    }
                    return result;
                });
                changes.AddRange(startMenuChanges);
            }
            if (request.Source.Package is null)
            {
                void RequireCurrent()
                {
                    token.ThrowIfCancellationRequested();
                    if (!Current()) throw new ImportSourceChangedException("The import source changed.");
                }
                var sourceByKey = request.Source.Candidates.ToDictionary(candidate => candidate.SourceKey, StringComparer.Ordinal);
                var placed = proposal.Document.EnumerateAllMembers().ToDictionary(member => member.Id, StringComparer.Ordinal);
                var inputs = plan.Accepted.Where(accepted => ImportTargetRecognition.AppliesTo(sourceByKey[accepted.SourceKey]))
                    .Select(accepted =>
                    {
                        var source = sourceByKey[accepted.SourceKey];
                        var known = request.RecognizedTargets.GetValueOrDefault(accepted.SourceKey);
                        return (Member: placed[accepted.MemberId], Input: source.Member.SourceShortcutPath ?? source.Member.TargetInput,
                            Inference: known?.Matches(request.Source, source) == true ? known.Result : null);
                    }).ToArray();
                var prepared = await PrepareAcceptedTargetImagesAsync(inputs, request.Context.Document.Generation,
                    request.Context.Document.Settings, request.RasterizationScale, RequireCurrent, token);
                proposal = WithPreparedTargetImages(proposal, prepared.Members);
                media = prepared.Assets;
                // Native direct paths have no copied shortcut bytes for Store to compare.
                // Reconfirm their source stamp after image preparation as well as before it.
                if (native) await ConfirmNativeImportAsync(request.Source, kind, keys, refresh: false, token);
                await RequireTargetSourcesCurrentAsync(prepared.Sources, prepared.IconObservations, RequireCurrent, token);
            }
            token.ThrowIfCancellationRequested();
            operation.Prepared(plan.AddedCount);
            if (!Current()) return SourceChanged();
            // Admission is the last cancellation boundary; once CommitAsync starts it drains atomically.
            Task<string?> CommitAsync(WallSettings settings)
            {
                if (!Current()) return Task.FromResult<string?>(SourceChanged().Error);
                return CommitProposalAsync(proposal with { Document = proposal.Document with { Settings = settings } }, changes,
                    preparedMedia: media, expectedEntrySha256: expectedEntrySha256, managedGalleries: galleries, importOperation: operation);
            }
            var error = request.ImportSettings
                ? await (ApplyPackageSettingsAsync ?? throw new InvalidOperationException("Settings owner is unavailable."))
                    (proposal.Document.Settings, batch!.HasRunAtLoginSetting, CommitAsync)
                : await CommitAsync(proposal.Document.Settings);
            if (error is not null && request.ImportSettings) operation.Finish(ImportOutcome.Rejected, "SettingsOrCommitRejected");
            if (error?.Contains(WallStore.ImportDestinationChanged, StringComparison.Ordinal) == true)
                return new(ProductStrings.Get("Import.SourceChanged"), true);
            if (error == ProductStrings.Get("Import.SourceChanged")) return new(error, true);
            if (error is null) ReportWallStatus(request.ImportSettings
                ? string.Format(ProductStrings.Get("Import.SettingsApplied"), plan.AddedCount)
                : string.Format(ProductStrings.Get("Import.Added"), plan.AddedCount), _modalOrigin, FeedbackKind.Information);
            return new(error);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            operation.Finish(ImportOutcome.Canceled, "OperationCanceled");
            return new();
        }
        catch (Exception ex)
        {
            if (ex.Message.Contains(WallStore.ImportDestinationChanged, StringComparison.Ordinal))
                return SourceChanged();
            foreach (var accepted in plan.Accepted)
                if (request.Source.StartMenuSources.TryGetValue(accepted.SourceKey, out var source)) StartMenuImports.InvalidateSource(source.Candidate);
            var changed = ex is ImportSourceChangedException || ex.Message == ProductStrings.Get("Import.SourceChanged") ||
                ex.Message == "Wall file changed after preview." || ex is FileNotFoundException or DirectoryNotFoundException;
            if (changed && request.Source.Candidates.FirstOrDefault()?.SourceKind is { } sourceKind &&
                sourceKind is ImportPageSourceKind.Desktop or ImportPageSourceKind.InstalledApplications or ImportPageSourceKind.SystemFeatures)
                _nativeRefreshes.Remove(sourceKind);
            operation.Finish(changed ? ImportOutcome.Rejected : ex is OperationCanceledException ? ImportOutcome.Canceled : ImportOutcome.Failed,
                changed ? "SourceChanged" : ex.GetType().Name);
            return new(changed ? ProductStrings.Get("Import.SourceChanged") : string.Format(ProductStrings.Get("Import.Failed"), ex.Message), changed &&
                !_session.ResultUnknown && !_session.RequiresReopen && !_session.RecoveryBlocked);
        }
    }

    private async Task<(ImportSourcePlan Plan, ImportPageContext Context)> PlanPackageSettingsImportAsync(
        ImportPageRequest request, WallSettings settings)
    {
        var current = request.Context.Document;
        var old = current.Settings;
        if (old.LayoutLocked && (settings.AnchorCorner != old.AnchorCorner || settings.FullScreen != old.FullScreen ||
            settings.ExpandColumns != old.ExpandColumns || settings.MenuStart != old.MenuStart))
            return (new(ImportPlanStatus.Rejected, null, [], WallRejection.InvalidAction, "LAYOUT_LOCKED"), request.Context);
        if (settings.LayoutLocked && !old.LayoutLocked)
            settings = settings with { WindowedViewportWidthDip = CurrentWindowedViewportWidthDip(current) };
        var baseline = current with { Settings = settings };
        if (settings.FullScreen != old.FullScreen || settings.ExpandColumns != old.ExpandColumns || settings.MenuStart != old.MenuStart)
        {
            var mode = ProposeMode(current, settings);
            if (mode.Proposal is null) return (new(ImportPlanStatus.Rejected, null, [], mode.Rejection, mode.Detail), request.Context);
            baseline = mode.Proposal.Document with { Generation = current.Generation };
        }
        var budget = RecoverableViewportBudget(baseline.Settings);
        // The current lock governs this placement, even if the imported
        // preference unlocks it, or locks the resulting wall for future edits.
        var planning = baseline with { Settings = baseline.Settings with { LayoutLocked = old.LayoutLocked } };
        var projected = request.Context with { Document = planning };
        var projection = projected.Project(request.Source.Candidates, request.Projection.RecognizeGroups, request.Projection.AutoFilter);
        if (!projected.Covers(projection))
        {
            var prepared = await PrepareImportPageAsync(_importSourceProjection, projected, request.Source, projection, CancellationToken.None);
            projected = prepared.Context;
            projection = projected.Project(prepared.Source.Candidates, projection.RecognizeGroups, projection.AutoFilter);
            if (!projected.Covers(projection)) throw new ImportSourceChangedException("The import destination changed.");
        }
        var plan = ImportSourcePlanner.TryPlan(planning, current.Generation, projection, request.SelectedSourceKeys,
            request.DefaultSize, request.InsertionPosition, _metrics, budget);
        if (plan.Status == ImportPlanStatus.Rejected) return (plan, projected);
        var next = plan.Proposal?.Document ?? planning with { Generation = checked(current.Generation + 1) };
        next = next with { Settings = next.Settings with { LayoutLocked = settings.LayoutLocked } };
        var fit = WallViewportPolicy.Validate(next, budget, _metrics);
        if (fit.Proposal is null) return (new(ImportPlanStatus.Rejected, null, [], fit.Rejection, fit.Detail), projected);
        if (WallLayoutEngine.ValidateLockedChange(current, fit.Proposal.Document, _metrics) is not null)
            return (new(ImportPlanStatus.Rejected, null, [], WallRejection.InvalidAction, "LAYOUT_LOCKED"), projected);
        return (plan with { Status = ImportPlanStatus.Ready, Proposal = fit.Proposal }, projected);
    }

    internal async Task<ExternalImportResult> ImportExternalBatchAsync(ExplorerAddMessage message, double? rasterizationScale,
        CancellationToken token)
    {
        // Reserve the user's append intent before waiting for an accepted background
        // save. Read the wall and source facts only after that save is adopted.
        ExternalImportResult result = new(ProductStrings.Get("Import.SourceChanged"), false, 0);
        await QueueUserMutationAsync(async () => result = await ImportExternalBatchCoreAsync(message, rasterizationScale, token));
        return result;
    }

    private async Task<ExternalImportResult> ImportExternalBatchCoreAsync(ExplorerAddMessage message, double? rasterizationScale,
        CancellationToken token)
    {
        if (message.Paths.Count == 0) return new(ProductStrings.Get("Import.NoAddableObjects"), false, 0);
        try
        {
            if (!CanProcessExternalImport || _windowClosing || ShutdownStarted)
                throw new IOException(ProductStrings.Get("Wall.ViewBlocked"));
            var current = Document;
            var settings = current.Settings;
            var budget = CurrentViewportBudget;
            var scale = rasterizationScale ?? PrimaryDisplayScale;
            var identities = ImportIdentities;
            var executor = _storageExecutor ?? throw new InvalidOperationException("Storage worker is unavailable.");
            var lastGroup = current.Lanes.SelectMany(lane => lane.Groups).LastOrDefault(group => !group.IsAutomatic);
            void RequireCurrent()
            {
                token.ThrowIfCancellationRequested();
                if (!CanProcessExternalImport || _windowClosing || ShutdownStarted || !ReferenceEquals(Document, current) ||
                    Document.Generation != current.Generation || CurrentViewportBudget != budget ||
                    (rasterizationScale is null && PrimaryDisplayScale != scale) ||
                    _session.ResultUnknown || _session.RequiresReopen || _session.RecoveryBlocked)
                    throw new ImportSourceChangedException("The import source changed.");
            }
            RequireCurrent();
            var observed = await executor.ExecuteAsync(() =>
            {
                var incoming = message.Paths.Select(path => ObserveExternalItem(ImportBatchItem.Create(path, settings.DefaultTileSize), identities, token)).ToArray();
                var keys = incoming.ToDictionary(item => item.Member.Id, item => item.ExpectedIdentityKey!, StringComparer.Ordinal);
                var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                var files = new LocalFileStore();
                var guarded = new GuardedWallFiles(files, new WallStoragePaths(files, _session.DataRoot));
                if (lastGroup is not null)
                    foreach (var member in lastGroup.Members)
                    {
                        token.ThrowIfCancellationRequested();
                        if (member.Entry is not { } entry)
                        {
                            if (identities.ResolveMember(member, null) is { } identity) keys[member.Id] = identity.Key;
                            continue;
                        }
                        var observedEntry = ObserveManagedImportEntry(member, entry, guarded, identities);
                        keys[member.Id] = observedEntry.Identity.Key;
                        hashes[member.Id] = observedEntry.Hash;
                    }
                return (Items: incoming, Keys: keys, Hashes: hashes);
            });
            RequireCurrent();
            var items = observed.Items;
            var plan = WallBatchPlanner.TryPlan(current, items.Select(item => item.Member).ToArray(), lastGroup?.Id, null,
                "external-group-" + items[0].Member.Id, WorkWidthDip, WorkHeightDip, _metrics,
                appendOnly: true, launchIdentityKeys: observed.Keys);
            if (plan.Proposal is null) return new(string.Format(ProductStrings.Get("Import.NoSpace"),
                ProductStrings.WallRejectionReason(plan.Rejection)), false, 0);
            var placedIds = plan.Proposal.Document.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
                .Select(member => member.Id).ToHashSet(StringComparer.Ordinal);
            var accepted = items.Where(item => placedIds.Contains(item.Member.Id)).ToArray();
            var skippedCount = items.Length - accepted.Length;
            string? error = null;
            if (accepted.Length != 0)
            {
                // Placement and destination-scoped duplicate elimination precede
                // every image read, media preparation and formal entry change.
                var placed = plan.Proposal.Document.EnumerateAllMembers().ToDictionary(member => member.Id, StringComparer.Ordinal);
                var prepared = await PrepareAcceptedTargetImagesAsync(accepted.Select(item =>
                    (Member: placed[item.Member.Id], Input: (string?)item.SourcePath, Inference: (TargetImageSourceResult?)null)).ToArray(),
                    current.Generation, settings, scale, RequireCurrent, token, initialIconFitPercent: settings.DefaultIconFitPercent);
                await executor.ExecuteAsync(() =>
                {
                    foreach (var item in accepted)
                    {
                        var latest = ObserveExternalItem(item, identities, token);
                        if (latest.ExpectedIdentityKey != item.ExpectedIdentityKey || latest.ExpectedSourceSha256 != item.ExpectedSourceSha256 ||
                            latest.ExpectedSourceStamp != item.ExpectedSourceStamp)
                            throw new ImportSourceChangedException("The import source changed.");
                    }
                    return true;
                });
                RequireCurrent();
                await RequireTargetSourcesCurrentAsync(prepared.Sources, prepared.IconObservations, RequireCurrent, token);
                RequireCurrent();
                var proposal = WithPreparedTargetImages(plan.Proposal, prepared.Members);
                var changes = accepted.Select(item => item.Kind == ExplorerAddKind.CopyShortcut
                    ? (EntryChange)new EntryChange.CopyShortcut(item.Member.Id, item.SourcePath, item.ExpectedSourceSha256)
                    : new EntryChange.CreateLink(item.Member.Id, item.SourcePath)).ToArray();
                // Admission is the last cancellation boundary. Accepted persistence
                // drains through its own task even if exit cancels further preparation.
                error = await CommitProposalAsync(proposal, changes, preparedMedia: prepared.Assets, expectedEntrySha256: observed.Hashes);
            }
            var text = error is null ? string.Format(ProductStrings.Get("Import.Added"), accepted.Length)
                : string.Format(ProductStrings.Get("Import.Failed"), error);
            if (skippedCount != 0) text += " " + string.Format(ProductStrings.Get("Import.SkippedDuplicates"), skippedCount);
            if (message.Truncated) text += " " + ProductStrings.Get("Import.Truncated");
            return new(text, error is null, error is null ? accepted.Length : 0);
        }
        catch (OperationCanceledException)
        {
            return new(ProductStrings.Get("Import.SourceChanged"), false, 0);
        }
        catch (Exception ex)
        {
            return new(string.Format(ProductStrings.Get("Import.Failed"), ex.Message)
                + (message.Truncated ? " " + ProductStrings.Get("Import.Truncated") : string.Empty), false, 0);
        }
    }

    private async Task<(IReadOnlyDictionary<string, WallMember> Members, IReadOnlyList<PreparedMediaAsset> Assets,
        IReadOnlyList<TargetImageSourceResult> Sources, IReadOnlyList<Func<bool>> IconObservations)> PrepareAcceptedTargetImagesAsync(
        IReadOnlyList<(WallMember Member, string? Input, TargetImageSourceResult? Inference)> inputs,
        long generation, WallSettings settings, double scale, Action requireCurrent, CancellationToken token,
        int? initialIconFitPercent = null)
    {
        var members = new Dictionary<string, WallMember>(StringComparer.Ordinal);
        var assets = new Dictionary<string, PreparedMediaAsset>(StringComparer.Ordinal);
        var sources = new List<TargetImageSourceResult>(inputs.Count);
        var iconObservations = new List<Func<bool>>();
        if (inputs.Count == 0) return (members, [], sources, iconObservations);

        requireCurrent(); token.ThrowIfCancellationRequested();
        var results = new (WallMember Member, TargetImageSourceResult Source, IReadOnlyList<PreparedMediaAsset> Assets, Func<bool>? IconObservation)[inputs.Count];
        var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        await Parallel.ForEachAsync(Enumerable.Range(0, inputs.Count),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
            async (index, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var input = inputs[index];
                // TargetInput is the target observed together with the source entry bytes.
                // Keep Input as the original shortcut for automatic icons and launch presentation.
                var source = input.Inference ?? await _images.ResolveTargetSourceAsync(input.Member.TargetInput ?? input.Input, ct).ConfigureAwait(false)
                    ?? throw new OperationCanceledException(ct);
                if (input.Inference is not null && !await _images.IsTargetSourceCurrentAsync(source, ct).ConfigureAwait(false))
                    throw new ImportSourceChangedException("The import source changed.");
                var member = MemberPresentationRules.ApplyInitialTileBackground(source.ApplyTo(input.Member), settings);
                IReadOnlyList<PreparedMediaAsset> itemAssets = [];
                Func<bool>? iconObservation = null;
                if (source.Source.Kind == MemberImageSourceKind.Single)
                {
                    var asset = await _images.PrepareMediaAsync(source.Source.Path ?? throw new IOException("Missing image source."), ct).ConfigureAwait(false);
                    if (!await _images.IsTargetSourceCurrentAsync(source, ct).ConfigureAwait(false))
                        throw new ImportSourceChangedException("The import source changed.");
                    itemAssets = [asset];
                    member = member with { Images = member.Images with { Media = asset.Reference } };
                }
                else if (member.ResourceOrigin == MemberResourceOrigin.Local && member.Images.Kind == MemberImageSourceKind.Automatic &&
                    member.Images.IconSeries is null)
                {
                    var pixelWidth = _metrics.WidthOf(member.LocalBounds.Width) * scale;
                    var pixelHeight = _metrics.HeightOf(member.LocalBounds.Height) * scale;
                    var width = (int)Math.Clamp(Math.Ceiling(pixelWidth), 1, 4096);
                    var height = (int)Math.Clamp(Math.Ceiling(pixelHeight), 1, 4096);
                    var fitPercent = member is TileMember ? initialIconFitPercent : null;
                    var reserve = fitPercent is null && member.ImageDisplay.Mode == TileWall.Core.Imaging.ImageDisplayMode.Custom
                        ? Math.Max(1, member.ImageDisplay.CustomScale) : 1;
                    var prepared = await _images.PrepareAutomaticIconSeriesAsync(member, input.Input,
                        (int)Math.Clamp(Math.Ceiling(pixelWidth * reserve), 1, 4096),
                        (int)Math.Clamp(Math.Ceiling(pixelHeight * reserve), 1, 4096), ct, initialFitPercent: fitPercent,
                        measureEdgeFit: true).ConfigureAwait(false);
                    if (!await _images.IsTargetSourceCurrentAsync(source, ct).ConfigureAwait(false))
                        throw new ImportSourceChangedException("The import source changed.");
                    if (prepared is not null)
                    {
                        // This method only receives newly accepted pure-source/Explorer members.
                        // Attributed records retain their saved display and never enter this preparation.
                        member = WallImageService.ApplyPreparedAutomaticIcon(member, prepared, width, height,
                            fitPercent: fitPercent ?? 100);
                        iconObservation = prepared.SourceStillCurrent;
                        itemAssets = prepared.Assets;
                    }
                }
                results[index] = (member, source, itemAssets, iconObservation);
            });

        requireCurrent(); token.ThrowIfCancellationRequested();
        IReadOnlySet<string>? reusable = null;
        long newBytes = 0;
        for (var index = 0; index < results.Length; index++)
        {
            var item = results[index];
            sources.Add(item.Source);
            if (item.IconObservation is { } observation) iconObservations.Add(observation);
            foreach (var asset in item.Assets)
            {
                reusable ??= (await _session.ReusablePackageMediaAsync(generation, token)).Select(media => media.Sha256).ToHashSet(StringComparer.Ordinal);
                requireCurrent();
                // Reuse the Store's verified resource closure for the batch budget.
                // Keep only one frozen copy per digest; the transaction still checks its own budget.
                if (assets.TryAdd(asset.Reference.Sha256, asset) && !reusable.Contains(asset.Reference.Sha256))
                {
                    newBytes = checked(newBytes + asset.Reference.Length);
                    if (newBytes > PreparedManagedGallery.MaximumTotalBytes)
                        throw new IOException("Selected original images exceed the combined preparation budget.");
                }
            }
            members.Add(item.Member.Id, item.Member);
        }
        return (members, assets.Values.ToArray(), sources, iconObservations);
    }

    private async Task RequireTargetSourcesCurrentAsync(IReadOnlyList<TargetImageSourceResult> sources,
        IReadOnlyList<Func<bool>> iconObservations, Action requireCurrent, CancellationToken token)
    {
        requireCurrent(); token.ThrowIfCancellationRequested();
        if (sources.Count != 0)
        {
            var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
            await Parallel.ForEachAsync(sources,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
                async (source, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!await _images.IsTargetSourceCurrentAsync(source, ct).ConfigureAwait(false))
                        throw new ImportSourceChangedException("The import source changed.");
                });
        }
        requireCurrent();
        if (iconObservations.Count != 0 && !await Task.Run(() =>
            iconObservations.All(observe => { token.ThrowIfCancellationRequested(); return observe(); }), token))
            throw new ImportSourceChangedException("The import icon source changed.");
        requireCurrent();
    }

    private static WallProposal WithPreparedTargetImages(WallProposal proposal, IReadOnlyDictionary<string, WallMember> members) =>
        proposal with { Document = proposal.Document with
        {
            Lanes = proposal.Document.Lanes.Select(lane => lane with
            {
                Groups = lane.Groups.Select(group => group with
                { Members = group.Members.Select(member => members.GetValueOrDefault(member.Id) ?? member).ToArray() }).ToArray(),
            }).ToArray(),
        } };

    private ImportBatchItem ObserveExternalItem(ImportBatchItem item, LaunchIdentityService identities, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!item.StillValid()) throw new IOException(string.Format(ProductStrings.Get("Import.SourceMissing"), item.SourcePath));
        var attributes = File.GetAttributes(item.SourcePath);
        var directory = (attributes & FileAttributes.Directory) != 0;
        FileSystemInfo info = directory ? new DirectoryInfo(item.SourcePath) : new FileInfo(item.SourcePath);
        var stamp = FormattableString.Invariant($"{(directory ? "directory" : "file")}|{info.CreationTimeUtc.Ticks}|{info.LastWriteTimeUtc.Ticks}|{(info is FileInfo file ? file.Length : 0)}");
        LaunchIdentity identity;
        string? hash = null;
        string? shortcutTarget = null;
        if (item.Kind == ExplorerAddKind.CopyShortcut)
        {
            using var stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bytes = ReadExternalEntryBytes(stream);
            var kind = Path.GetExtension(item.SourcePath).Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                ? ManagedEntryKind.Lnk : ManagedEntryKind.Url;
            var fields = kind == ManagedEntryKind.Lnk ? _session.LinkFiles.Read(item.SourcePath) : null;
            identity = EntryObservation.Observe(identities, kind, item.SourcePath, bytes, fields);
            shortcutTarget = kind == ManagedEntryKind.Url ? UrlShortcut.ReadUrlLine(bytes)
                : fields?.TargetPath ?? fields?.ShellParsingName;
            hash = Convert.ToHexString(SHA256.HashData(bytes));
        }
        else identity = LaunchIdentityService.ForPath(item.SourcePath);
        token.ThrowIfCancellationRequested();
        if (identity.IsUrl && (identity.Key.StartsWith("opaque-url:", StringComparison.Ordinal) || !RegisteredUrlProtocols.IsSupported(identity.Target)))
            throw new IOException(ProductStrings.Get("Import.UnsupportedProtocol"));
        return item with
        {
            Member = item.Member with
            {
                TargetInput = item.Kind == ExplorerAddKind.CopyShortcut
                    ? shortcutTarget ?? (identity.Key.StartsWith("opaque", StringComparison.Ordinal) ? item.Member.TargetInput : identity.Target)
                    : item.Member.TargetInput,
                SourceShortcutPath = item.Kind == ExplorerAddKind.CopyShortcut ? item.SourcePath : null,
                TargetDisplayName = MemberPresentationRules.AutomaticTitle(item.SourcePath, directory),
                ResourceOrigin = MemberResourceOrigin.Local,
            },
            ExpectedIdentityKey = identity.Key, ExpectedSourceSha256 = hash, ExpectedSourceStamp = stamp,
        };
    }

    private (LaunchIdentity Identity, string Hash, LinkFields? Fields, ReadOnlyMemory<byte> IdList) ObserveManagedImportEntry(
        WallMember member, ManagedEntryReference entry, GuardedWallFiles guarded, LaunchIdentityService identities,
        bool includeIdList = false)
    {
        var path = _session.ManagedEntryPath(member) ?? throw new IOException("Invalid formal entry path.");
        using var stream = guarded.OpenReadProtected(path);
        var bytes = ReadExternalEntryBytes(stream);
        ReadOnlyMemory<byte> idList = default;
        var fields = entry.Kind != ManagedEntryKind.Lnk ? null :
            includeIdList ? _session.LinkFiles.ReadWithIdList(path, out idList) : _session.LinkFiles.Read(path);
        return (EntryObservation.Observe(identities, entry.Kind, path, bytes, fields, idList),
            Convert.ToHexString(SHA256.HashData(bytes)), fields, idList);
    }

    private static byte[] ReadExternalEntryBytes(Stream stream)
    {
        if (stream.Length is < 1 or > EntryObservation.MaximumBytes) throw new InvalidDataException("Invalid or oversized shortcut.");
        var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes); return bytes;
    }
}
