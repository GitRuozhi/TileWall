using TileWall.ApplicationModel;
using TileWall.Core.Application;
using TileWall.Core.Configuration;
using TileWall.Core.Entries;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Resources;
using TileWall.Shell.Interop;

namespace TileWall;

public sealed partial class MainWindow
{
    private WallDocument? _freshWelcomeDocument;
    private bool _welcomeInitializationPending;
    private CancellationTokenSource? _welcomePreparation;
    private Task<string?>? _welcomeInitializationTask;

    // Called immediately after Open, before rendering can enqueue an environment adaptation.
    private void BeginFreshWelcomeInitialization(WallOpenResult result)
    {
        _freshWelcomeDocument = result.InitializedFresh ? result.Document : null;
        _welcomeInitializationPending = _freshWelcomeDocument is not null;
    }

    internal Task<string?> InitializeWelcomeWallAsync(bool fresh, CancellationToken token = default)
    {
        if (fresh && _freshWelcomeDocument is null) return Task.FromResult<string?>(null);
        if (_welcomeInitializationTask is { IsCompleted: false })
            return Task.FromResult<string?>(ProductStrings.Get("Wall.SettingsBlocked"));
        Task<string?> Reject()
        {
            if (fresh) { _freshWelcomeDocument = null; _welcomeInitializationPending = false; }
            return Task.FromResult<string?>(ProductStrings.Get("Wall.SettingsBlocked"));
        }
        if (!fresh && _welcomeInitializationPending || PersistenceInteractionBlocked ||
            !_hasDocument || _viewBlocked || SettingsPersistenceBlocked || ShutdownStarted || _windowClosing)
            return Reject();
        if (token.IsCancellationRequested)
        {
            if (fresh) { _freshWelcomeDocument = null; _welcomeInitializationPending = false; }
            return Task.FromCanceled<string?>(token);
        }
        var before = Document;
        if (fresh && (!ReferenceEquals(before, _freshWelcomeDocument) || before.EnumerateAllMembers().Any()))
            return Reject();
        _freshWelcomeDocument = null; // A failed first preparation is not retried in this process.
        _welcomeInitializationPending = true;
        var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        _welcomePreparation = request;
        return _welcomeInitializationTask = InitializeWelcomeWallCoreAsync(before, fresh, request);
    }

    internal void CancelWelcomeInitialization() => _welcomePreparation?.Cancel();

    internal async Task WaitForWelcomeInitializationAsync()
    {
        if (_welcomeInitializationTask is not { } pending) return;
        try { await pending; }
        catch (OperationCanceledException) { }
    }

    private async Task<string?> InitializeWelcomeWallCoreAsync(WallDocument before, bool fresh,
        CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            var (targets, applicationLinks) = await Task.Run(() => ReadWelcomeTargets(token), token);
            RequireCurrentWelcomeSource(before, token);
            var originals = new List<PreparedMediaAsset>();
            foreach (var name in WelcomeWallBuilder.SeasonFileNames)
            {
                var assetPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WelcomeWall", "Seasons", name);
                originals.Add(await _images.PrepareMediaAsync(assetPath, token));
                RequireCurrentWelcomeSource(before, token);
            }
            var gallery = await Task.Run(() => WelcomeWallGallerySource.Prepare(
                new LocalFileStore(), _session.DataRoot, originals, token), token);
            RequireCurrentWelcomeSource(before, token);
            var guideImage = await _images.PrepareMediaAsync(Path.Combine(AppContext.BaseDirectory,
                "Assets", "WelcomeWall", "Links", WelcomeWallBuilder.GuideImageFileName), token);
            RequireCurrentWelcomeSource(before, token);
            var showcaseImage = await _images.PrepareMediaAsync(Path.Combine(AppContext.BaseDirectory,
                "Assets", "WelcomeWall", "Links", WelcomeWallBuilder.ShowcaseImageFileName), token);
            RequireCurrentWelcomeSource(before, token);
            var (currentTargets, _) = await Task.Run(() => ReadWelcomeTargets(token, applicationLinks), token);
            RequireCurrentWelcomeSource(before, token);
            if (!targets.Items.OrderBy(item => item.Key, StringComparer.Ordinal)
                    .SequenceEqual(currentTargets.Items.OrderBy(item => item.Key, StringComparer.Ordinal)))
                throw new IOException("A welcome target changed during preparation.");
            string Text(string key) => ProductStrings.Get("Welcome." + key, before.Settings.LanguageMode);
            var names = WelcomeWallBuilder.NativeTargetKeys.Append("Settings").ToDictionary(key => key, Text, StringComparer.Ordinal);
            if (applicationLinks.TryGetValue(WelcomeWallBuilder.TerminalKey, out var terminal))
                names.Add(WelcomeWallBuilder.TerminalKey, terminal.Item.Name);
            var text = new WelcomeWallText(names);
            var prepared = WelcomeWallBuilder.Prepare(before, targets, text, _session.DataRoot, _session.ManagedGalleryPath(gallery.Reference),
                ViewportBudget(before.Settings), _metrics, gallery.Reference, guideImage.Reference, showcaseImage.Reference);
            if (prepared.Layout.Proposal is not { } proposal) return ViewportFailure(prepared.Layout);
            var nativeTargets = applicationLinks.Values.Select(link => link.Target).OfType<NativeShellTargetSnapshot>()
                .ToDictionary(target => target.ParsingName, StringComparer.Ordinal);
            var changes = prepared.EntryChanges.Select(change => change is EntryChange.CreateShellLink shell &&
                nativeTargets.TryGetValue(shell.ParsingName, out var target) ? shell with { NativeTarget = target } : change).ToArray();
            IReadOnlyList<NativeImportEntry> recentlyAdded = fresh
                ? await WindowsRecentlyAddedSource.ReadAsync(NativeImports, token) : [];
            RequireCurrentWelcomeSource(before, token);
            var (seeds, seedChanges) = PrepareRecentSeeds(recentlyAdded, _clock.UtcNow);
            // This is the acceptance boundary. Cancellation after it cannot abandon the joint transaction.
            var error = seeds.Count == 0 ? await CommitWelcomeAsync(proposal, changes) :
                await CommitWelcomeAsync(proposal with { Document = proposal.Document with { RecentSeeds = seeds } },
                    [.. changes, .. seedChanges], initializeRecentSeeds: true);
            if (seeds.Count != 0 && error is not null && ReferenceEquals(Document, before) &&
                !_session.ViewBlocked && !PersistenceWriteBlocked && !_viewBlocked && !ShutdownStarted && !_windowClosing)
            {
                // A rejected recent source must not cost a healthy first launch its welcome wall.
                AppLog.Warn("WelcomeWall", "Recent sources were rejected; continuing with the welcome wall.");
                RequireCurrentWelcomeSource(before, token);
                error = await CommitWelcomeAsync(proposal, changes);
            }
            if (error is not null) AppLog.Warn("WelcomeWall", (fresh ? "First initialization: " : "Manual initialization: ") + error);
            else if (fresh && !_viewBlocked)
            {
                HasPendingWindowsStartInvitation = true;
                WindowsStartInvitationReady?.Invoke();
            }
            return error;

            Task<string?> CommitWelcomeAsync(WallProposal candidate, IReadOnlyList<EntryChange> entryChanges,
                bool initializeRecentSeeds = false) =>
                CommitProposalAsync(candidate, entryChanges, preparedMedia: [guideImage, showcaseImage],
                    managedGalleries: [gallery], useWelcomeIconDefaults: true, initializeRecentSeeds: initializeRecentSeeds);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn("WelcomeWall", ex.Message);
            return string.Format(ProductStrings.Get("Welcome.Failed", before.Settings.LanguageMode), ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_welcomePreparation, request)) _welcomePreparation = null;
            request.Dispose();
            _welcomeInitializationPending = false;
            if (!_windowClosing && !ShutdownStarted && !_persistenceAdmissionClosed) QueueEnvironmentAdaptation();
        }
    }

    private static (IReadOnlyList<RecentSeed> Seeds, IReadOnlyList<EntryChange> Changes) PrepareRecentSeeds(
        IReadOnlyList<NativeImportEntry> entries, DateTimeOffset now)
    {
        var seeds = new List<RecentSeed>();
        var changes = new List<EntryChange>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (seeds.Count == WallDocument.RecentSeedLimit) break;
            if (entry.Error is not null || entry.Identity is not { } identity ||
                entry.Availability == TileWall.Core.Import.ImportTargetAvailability.Missing ||
                string.IsNullOrWhiteSpace(entry.Name) || entry.Directory || entry.TargetIsDirectory ||
                entry.Kind is not (NativeImportTarget.Path or NativeImportTarget.Shell or NativeImportTarget.Shortcut) ||
                !identities.Add(identity.Key)) continue;
            var id = $"recent-seed-{Guid.NewGuid():N}";
            var change = entry.CreateEntryChange(id);
            var member = new TileMember
            {
                Id = id, LocalBounds = new(0, 0, 1, 1), TargetInput = identity.Target,
                SourceShortcutPath = entry.SourcePath, TargetDisplayName = entry.Name,
                RotationInterval = MemberPresentationRules.NewRotationInterval,
            };
            seeds.Add(new(member, now));
            changes.Add(change);
        }
        return (seeds, changes);
    }

    private void RequireCurrentWelcomeSource(WallDocument before, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_windowClosing || ShutdownStarted || _persistenceAdmissionClosed || !_hasDocument ||
            _viewBlocked || SettingsPersistenceBlocked || !ReferenceEquals(Document, before) ||
            Document.Generation != before.Generation)
            throw new InvalidOperationException(ProductStrings.Get("Wall.SettingsBlocked"));
    }

    private static (WelcomeWallTargets Targets, IReadOnlyDictionary<string, ShellItemCatalog.NativeLinkObservation> ApplicationLinks)
        ReadWelcomeTargets(CancellationToken token,
            IReadOnlyDictionary<string, ShellItemCatalog.NativeLinkObservation>? expectedApplications = null)
    {
        token.ThrowIfCancellationRequested();
        var targets = new Dictionary<string, WelcomeWallTarget>(StringComparer.Ordinal);
        var applicationLinks = new Dictionary<string, ShellItemCatalog.NativeLinkObservation>(StringComparer.Ordinal);
        // The same native Shell names as SystemFeatureCatalog preserve redirected Known Folders.
        foreach (var (key, parsingName) in new[]
        {
            ("ThisPC", "shell:MyComputerFolder"), ("ControlPanel", "shell:::{26EE0668-A00A-44D7-9371-BEB064C98683}"),
            ("RecycleBin", "shell:RecycleBinFolder"), ("Network", "shell:NetworkPlacesFolder"),
            ("Desktop", "shell:Desktop"), ("Downloads", "shell:Downloads"), ("Videos", "shell:My Video"),
            ("Pictures", "shell:My Pictures"), ("Documents", "shell:Personal"), ("Music", "shell:My Music"),
        })
        {
            token.ThrowIfCancellationRequested();
            var (item, identity) = ShellItemCatalog.ReadForLink(parsingName);
            targets.Add(key, item.Path is { } path
                ? new(path) : new(item.ParsingName, identity.Key));
        }
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        foreach (var (key, name) in new[] { ("Calculator", "calc.exe"), ("Notepad", "notepad.exe"),
            ("RegistryEditor", "regedit.exe") })
        {
            token.ThrowIfCancellationRequested();
            var path = key == "RegistryEditor"
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), name)
                : Path.Combine(system, name);
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new IOException("A required Windows application is unavailable: " + name);
            targets.Add(key, new(path));
        }
        var applications = ShellItemCatalog.Enumerate("shell:AppsFolder", token);
        var calculator = applications.FirstOrDefault(item => AppId(item).Equals(
            "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase));
        var terminal = applications.FirstOrDefault(item => AppId(item).Equals(
            "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase));
        var store = applications.FirstOrDefault(item => AppId(item).StartsWith("Microsoft.WindowsStore_", StringComparison.OrdinalIgnoreCase));
        var edge = applications.Where(item => AppId(item).Equals("MSEdge", StringComparison.OrdinalIgnoreCase) ||
                AppId(item).StartsWith("MSEdge.UserData.", StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => AppId(item).Equals("MSEdge", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(AppId, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        AddApplication("Store", store);
        AddApplication("Edge", edge);
        if (calculator is not null) AddApplication("Calculator", calculator);
        if (terminal is not null) AddApplication(WelcomeWallBuilder.TerminalKey, terminal);
        foreach (var url in WelcomeWallBuilder.WebsiteUrls.Concat(
            [WelcomeWallBuilder.SettingsUrl, WelcomeWallBuilder.SearchUrl, WelcomeWallBuilder.ProjectUrl, WelcomeWallBuilder.DiscussionsUrl]))
        {
            token.ThrowIfCancellationRequested();
            if (!RegisteredUrlProtocols.IsSupported(url)) throw new IOException("A required URL protocol is unavailable: " + url);
        }
        token.ThrowIfCancellationRequested();
        return (new(targets), applicationLinks);

        static string AppId(ShellItemCatalog.Item item) => item.ParsingName.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase)
            ? item.ParsingName["shell:AppsFolder\\".Length..] : item.ParsingName;
        void AddApplication(string key, ShellItemCatalog.Item? item)
        {
            token.ThrowIfCancellationRequested();
            if (item is null) throw new IOException("A required installed application is unavailable: " + key);
            var parsingName = item.ParsingName.StartsWith("::", StringComparison.Ordinal) ||
                item.ParsingName.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                    ? item.ParsingName : "shell:AppsFolder\\" + item.ParsingName;
            var observed = ShellItemCatalog.ReadNativeLink(parsingName);
            if (expectedApplications is not null)
            {
                if (!expectedApplications.TryGetValue(key, out var expected) ||
                    expected.PackageFullName != observed.PackageFullName || expected.PackageInstallPath != observed.PackageInstallPath ||
                    !SameApplicationTarget(expected, observed))
                    throw new IOException("A welcome application changed during preparation.");
                // Keep the bytes whose raw identity was admitted, even if Windows changed the tile's presentation.
                observed = expected;
            }
            targets[key] = new(parsingName, observed.Identity.Key);
            applicationLinks.Add(key, observed);
        }

        static bool SameApplicationTarget(ShellItemCatalog.NativeLinkObservation expected, ShellItemCatalog.NativeLinkObservation current) =>
            expected.Target is { } native
                ? current.Target is { } latest && ShellItemCatalog.SameNativeTarget(native, latest)
                : current.Target is null && expected.Identity.Key == current.Identity.Key;
    }
}
