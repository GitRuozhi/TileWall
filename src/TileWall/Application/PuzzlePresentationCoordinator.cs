using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using TileWall.Core.Shell;
using TileWall.Core.Wall;
using TileWall.Core.Imaging;
using TileWall.Core.Storage;
using TileWall.Graphics;
using TileWall.Resources;
using Windows.Foundation.Metadata;
using Windows.UI.ViewManagement;

namespace TileWall.ApplicationModel;

internal sealed record AutomaticIconSeriesBinding(WallMember Member, PreparedAutomaticIconSeries Prepared,
    Func<bool> StillCurrent);

/// <summary>Owns shared tile/puzzle frames and animation clocks; persisted state belongs to WallSession.</summary>
internal sealed partial class PuzzlePresentationCoordinator : IDisposable
{
    private sealed class State(WallMember member)
    {
        public WallMember Member = member;
        public PuzzleFrame? Frame;
        public PuzzleFrame? NextFrame;
        public PuzzleFrame? PreviousFrame;
        public MemberImagePlayback? AnimatedImage;
        public MemberSwitchCapture? Capture;
        public MemberCarouselRuntime Runtime = new(false, 0, [], null);
        public IReadOnlyList<string>? Candidates;
        public bool RefreshCandidatesOnResume;
        public string? SourceVersion;
        public PuzzleCandidateResult? PendingGallery;
        public CancellationTokenSource? Cancellation;
        public long Generation;
        public long FlipStarted;
        public bool Flipping;
        public bool NeedsInitial = true;
        public bool CurrentPrepared;
        public bool PreparingCurrent;
        public PreparedAutomaticIconSeries? PreparedAutomaticSeries;
        public PreparedAutomaticIconSeries? RuntimeAutomaticSeries;
        public bool ValidateAutomatic;
        public bool FrameLoadUnavailable;
        public bool Persisting;
        public int PendingPages;
        public bool ManualLoading;
        public double Progress = 1;
        public MemberTransitionEffect Effect;
        public IReadOnlyList<int>? PartitionOrdinals;
        public int SourceWidth;
        public int SourceHeight;
        public readonly Dictionary<double, AutomaticDisplayVariant> AutomaticVariants = [];
    }

    private sealed record CurrentFrameKey(MemberImageSource Source, MemberResourceOrigin Origin,
        string? Entry, string? Target, string? SourceShortcut, int Width, int Height, MemberImageDisplay Display,
        bool Blur, string? Image, string? SourceVersion, string? IconIdentity, AutomaticIconFrame? IconFrame,
        AutomaticIconFrame? DisplayFrame, bool ThemeDark);

    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<CurrentFrameKey, Task<PuzzleFrameResult>> _currentLoads = [];
    private readonly ConditionalWeakTable<PuzzleFrame, CurrentFrameKey> _frameKeys = new();
    private HashSet<string> _visibleMembers = new(StringComparer.Ordinal);
    private bool _themeDark = true;
    private bool _preparationAllowed = true;
    private bool _presentedBefore;
    private readonly WallImageService _images;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly DispatcherQueueTimer _animationTimer;
    private readonly Func<string, ImageCarouselState, Func<bool>, Task<string?>> _persist;
    private readonly Func<double> _scale;
    private HashSet<double> _activeDisplayScales = [];
    private double? _sharedDisplayScale;
    private double SharedDisplayScale => _sharedDisplayScale ?? _scale();
    private readonly Action<string> _error;
    private readonly bool _trace;
    private readonly Random _effectRandom = new();
    private readonly UISettings _uiSettings = new();
    private bool _animationsEnabled = true;
    private bool _animationEventSubscribed;
    private MemberCarouselGate _gate = MemberCarouselGate.Hidden;
    private bool _disposed;
    private bool _stopping;
    private Task? _shutdown;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<Task> _work = [];
    private bool _queued;
    private bool _queuedExplicit;
    private bool _persistenceBusy;
    private sealed record AutomaticPreparationCandidate(State State, WallMember Member, int Width, int Height);
    private readonly Dictionary<string, AutomaticPreparationCandidate> _automaticWave = new(StringComparer.Ordinal);
    private long _automaticWaveProgress;
    private int _automaticWavePending;
    private bool _automaticBatchPersisting;
    private long _automaticBatchDeferred;
    private bool _animationClockRunning;
    private readonly WallMetrics _metrics = new();
    private MemberImageSource? _editorGallery;
    private sealed class GalleryRequest(MemberImageSource source, CancellationTokenSource cancellation)
    {
        public MemberImageSource Source { get; } = source;
        public CancellationTokenSource Cancellation { get; } = cancellation;
    }
    private readonly Dictionary<string, GalleryRequest> _galleryRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _galleryDiagnostics = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, PuzzleFrame?, double>? FrameChanged;
    public event Action<MemberImageSource, PuzzleCandidateResult>? GalleryCandidatesChanged;
    public Func<WallMember, string?>? ResolveEntryPath { get; set; }
    public Func<IReadOnlyList<AutomaticIconSeriesBinding>, Task<(bool Accepted, string? Error)>>? PersistAutomaticSeries { get; set; }

    internal (int Members, int Frames, int Bitmaps, long PixelBytes) ResidentMemory
    {
        get
        {
            var frames = new HashSet<PuzzleFrame>(ReferenceEqualityComparer.Instance);
            var bitmaps = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var members = 0;
            long bytes = 0;
            foreach (var state in _states.Values)
            {
                if (state.Frame is not null) members++;
                AddFrame(state.Frame);
                AddFrame(state.NextFrame);
                AddFrame(state.PreviousFrame);
                AddFrame(state.AnimatedImage?.Current);
                foreach (var variant in state.AutomaticVariants.Values) AddFrame(variant.Frame);
            }
            foreach (var recent in _recentFrames.Values)
            {
                if (recent.Frame is not null) members++;
                AddFrame(recent.Frame);
                AddFrame(recent.PreviousFrame);
                AddFrame(recent.AnimatedImage?.Current);
                foreach (var variant in recent.AutomaticVariants.Values) AddFrame(variant.Frame);
            }

            void AddFrame(PuzzleFrame? frame)
            {
                if (frame is null || !frames.Add(frame)) return;
                if (bitmaps.Add(frame.Sharp)) bytes += 4L * (long)frame.SharpDecodedPixels.Width * (long)frame.SharpDecodedPixels.Height;
                if (frame.BlurredUnderfill is { } blur && bitmaps.Add(blur))
                    bytes += 4L * (long)frame.BlurDecodedPixels.Width * (long)frame.BlurDecodedPixels.Height;
            }
            // Counts XAML bitmap pixels, including current transition layers. The
            // service history cache and any device copies are separate allocations.
            return (members, frames.Count, bitmaps.Count, bytes);
        }
    }

    public PuzzlePresentationCoordinator(WallImageService images, DispatcherQueue dispatcher,
        Func<double> scale, Func<string, ImageCarouselState, Func<bool>, Task<string?>> persist,
        Action<string> error, bool trace)
    {
        _images = images;
        _dispatcher = dispatcher;
        _scale = scale;
        _persist = persist;
        _error = error;
        _trace = trace;
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) => { Trace("TimerFire"); Check(false); };
        // Rendering notifications alone do not keep a static XAML scene advancing.
        // Run a clock only while a visual transition is active, then stop it.
        _animationTimer = dispatcher.CreateTimer();
        _animationTimer.Interval = TimeSpan.FromMilliseconds(16);
        _animationTimer.IsRepeating = true;
        _animationTimer.Tick += OnAnimationTick;
        _animationsEnabled = ReadAnimationsEnabled();
        // This event was added in Windows 10 2004; the property is available on our minimum OS.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
            ApiInformation.IsEventPresent("Windows.UI.ViewManagement.UISettings", "AnimationsEnabledChanged"))
        {
            _uiSettings.AnimationsEnabledChanged += OnAnimationsEnabledChanged;
            _animationEventSubscribed = true;
        }
    }

    public PuzzleFrame? FrameFor(string id) => _states.TryGetValue(id, out var state)
        ? VisibleFrame(state) : _recentFrames.GetValueOrDefault(id) is { IsSeed: true } seed ? seed.Frame : null;

    /// <summary>Borrow an already prepared external gallery frame for the exact committed selection.</summary>
    internal PuzzleFrame? PreparedExternalFrameFor(WallMember member)
    {
        if (member.Images is not { Kind: MemberImageSourceKind.Folder, ManagedGallery: null, Path: not null } ||
            member.Carousel?.CurrentImageId is not { Length: > 0 } image || !Path.IsPathFullyQualified(image) ||
            !_states.TryGetValue(member.Id, out var state) || state.FrameLoadUnavailable ||
            !SameSource(state.Member.Images, member.Images) || state.Member.ResourceOrigin != member.ResourceOrigin ||
            state.Member.ImageDisplay != member.ImageDisplay || state.Member.LocalBounds != member.LocalBounds ||
            state.Member.Visual.BackgroundMode != member.Visual.BackgroundMode ||
            !StringComparer.OrdinalIgnoreCase.Equals(state.Member.Carousel?.CurrentImageId, image)) return null;

        var expected = FrameKeyFor(state, image, null);
        return Matches(state.NextFrame) ? state.NextFrame : Matches(state.Frame) ? state.Frame : null;

        bool Matches(PuzzleFrame? frame) => frame is not null &&
            StringComparer.OrdinalIgnoreCase.Equals(frame.CanonicalPath, image) &&
            _frameKeys.TryGetValue(frame, out var key) && key == expected;
    }

    public PreparedAutomaticIconSeries? PreparedSeriesFor(string id) => _states.TryGetValue(id, out var state)
        ? state.PreparedAutomaticSeries : null;
    public double ProgressFor(string id) => _states.TryGetValue(id, out var state) ? state.Progress : 1;
    public MemberTransition? TransitionFor(string id, double scale) => _states.TryGetValue(id, out var state)
        ? state.Flipping
            ? new(state.PreviousFrame, state.NextFrame, state.Effect, state.Progress, state.PartitionOrdinals)
            : new(null, WallFrameFor(id, scale), MemberTransitionEffect.None, 1)
        : null;

    public void SetDisplayScales(HashSet<double> scales)
    {
        if (_disposed || _stopping || _activeDisplayScales.SetEquals(scales)) return;
        _activeDisplayScales = scales;
        // A hidden wall keeps its last prepared planes. As soon as any wall
        // is visible, only the visible windows determine shared pixel demand.
        if (scales.Count != 0) _sharedDisplayScale = scales.Max();
        SetRecentFrameDemand(_recentItems);
        QueueCheck(false);
    }

    /// <summary>Visibility controls presentation and carousel commits; the wall owns every current frame.</summary>
    public void SetVisibleMembers(IReadOnlySet<string> ids, IReadOnlySet<string> animationIds)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (_disposed || _stopping) return;
        if (!_animationVisibleMembers.SetEquals(animationIds))
        {
            _animationVisibleMembers = new HashSet<string>(animationIds, StringComparer.Ordinal);
            RefreshAnimatedImages();
        }
        if (_visibleMembers.SetEquals(ids)) return;
        var previous = _visibleMembers;
        _visibleMembers = new HashSet<string>(ids, StringComparer.Ordinal);
        foreach (var state in _states.Values)
            if (previous.Contains(state.Member.Id) && !IsPresented(state.Member.Id)) SuspendPresentation(state);
        UpdateRecentTransitions();
        CancelUnusedGalleryRequests();
        UpdateAnimationClock();
        QueueCheck(false);
    }

    private bool IsPresented(string id) => _gate != MemberCarouselGate.Hidden && _visibleMembers.Contains(id);

    public void SetPreparationAllowed(bool allowed)
    {
        if (_disposed || _stopping || _preparationAllowed == allowed) return;
        _preparationAllowed = allowed;
        if (!allowed)
        {
            foreach (var state in _states.Values)
            {
                Cancel(state);
                ClearAutomaticDisplayVariants(state.AutomaticVariants);
            }
            foreach (var recent in _recentFrames.Values)
            {
                recent.Request?.Cancel();
                ClearAutomaticDisplayVariants(recent.AutomaticVariants);
            }
            UpdateRecentTransitions();
            UpdateAnimationClock();
        }
        RefreshAnimatedImages();
        QueueCheck(false);
    }

    private void SuspendPresentation(State state)
    {
        if (!state.PreparingCurrent && !(state.PreparedAutomaticSeries is not null && _gate == MemberCarouselGate.Ready))
            Cancel(state);
        if (state.Flipping) FinishFlip(state);
    }

    private bool ReadAnimationsEnabled()
    {
        try { return _uiSettings.AnimationsEnabled; }
        catch { return false; }
    }

    private void OnAnimationsEnabledChanged(UISettings sender, object args)
    {
        if (_disposed || _stopping) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || _stopping) return;
            ApplyAnimationPreference();
            QueueCheck(false);
        });
    }

    private void ApplyAnimationPreference()
    {
        var enabled = ReadAnimationsEnabled();
        if (enabled != _animationsEnabled)
        {
            _animationsEnabled = enabled;
            RefreshAnimatedImages();
        }
        if (_animationsEnabled) return;
        foreach (var state in _states.Values.ToArray())
            if (state.Flipping) FinishFlip(state);
        UpdateRecentTransitions();
        UpdateAnimationClock();
    }

    public bool CanAdvance(string id) => !_disposed && !_stopping &&
        _states.TryGetValue(id, out var state) &&
        state.Member.Images.Kind == MemberImageSourceKind.Folder && state.Candidates is not { Count: <= 1 };

    public void Advance(string id)
    {
        if (!_preparationAllowed || _gate != MemberCarouselGate.Ready || !CanAdvance(id)) return;
        // A background save delays this request in Check; it must not consume the click.
        _states[id].PendingPages++;
        QueueCheck(false);
    }

    private static bool ReadableSource(WallMember member) => member.ResourceOrigin != MemberResourceOrigin.Package ||
        member.Images.Kind == MemberImageSourceKind.Automatic && member.Images.IconSeries is not null ||
        member.Images.Kind == MemberImageSourceKind.Single && member.Images.Media is not null ||
        member.Images.Kind == MemberImageSourceKind.Folder ||
        member.Images.Kind == MemberImageSourceKind.None;

    public void SetEditorGallerySource(MemberImageSource? source)
    {
        if (_disposed || _stopping) return;
        _editorGallery = source?.Kind == MemberImageSourceKind.Folder ? source : null;
        CancelUnusedGalleryRequests();
        QueueCheck(false);
    }

    public void Sync(WallDocument document)
    {
        if (_disposed || _stopping) return;
        var members = document.Lanes.SelectMany(l => l.Groups).SelectMany(g => g.Members)
            .Where(m => m is TileMember or PuzzleMember).ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var id in _states.Keys.Except(members.Keys).ToArray())
        {
            ReleaseFrames(_states[id]);
            _states.Remove(id);
        }
        foreach (var (id, member) in members)
        {
            var (width, height) = PixelSizeFor(member.LocalBounds.Width, member.LocalBounds.Height, SharedDisplayScale);
            if (!_states.TryGetValue(id, out var state))
                _states[id] = state = new State(member) { SourceWidth = width, SourceHeight = height };
            else
            {
                var automaticEntryChanged = state.Member.Images.Kind == MemberImageSourceKind.Automatic &&
                    (state.Member.TargetInput != member.TargetInput || state.Member.Entry != member.Entry ||
                     state.Member.SourceShortcutPath != member.SourceShortcutPath);
                var changed = state.Member.ResourceOrigin != member.ResourceOrigin ||
                    !SameSource(state.Member.Images, member.Images) || automaticEntryChanged;
                var followedRefresh = !automaticEntryChanged &&
                    state.Member.Images.FollowedIcon is { } before &&
                    member.Images.FollowedIcon is { } after && before.Kind == after.Kind &&
                    string.Equals(before.Source, after.Source, StringComparison.OrdinalIgnoreCase);
                var qualityChanged = state.Member.ImageDisplay.Mode != member.ImageDisplay.Mode ||
                    state.Member.ImageDisplay.CustomScale != member.ImageDisplay.CustomScale;
                var sizeChanged = CanRefreshPixelDemand(state) && (state.SourceWidth != width || state.SourceHeight != height);
                var partitionsChanged = state.Member is PuzzleMember previousPuzzle && member is PuzzleMember puzzle &&
                    !previousPuzzle.Partitions.SequenceEqual(puzzle.Partitions);
                if (sizeChanged)
                {
                    state.SourceWidth = width;
                    state.SourceHeight = height;
                }
                var selectedChanged = !StringComparer.OrdinalIgnoreCase.Equals(
                    state.Member.Carousel?.CurrentImageId, member.Carousel?.CurrentImageId);
                var blurChanged = (state.Member.Visual.BackgroundMode == MemberBackgroundMode.Blur)
                    != (member.Visual.BackgroundMode == MemberBackgroundMode.Blur);
                // Only acceptance of this state's already displayed capture can bind
                // formal media without replacing the frame. A different source or
                // display demand must still reject/cancel the old preparation below.
                var adoptPrepared = changed && !automaticEntryChanged && !sizeChanged && !qualityChanged &&
                    !blurChanged && !selectedChanged && !partitionsChanged && !state.Flipping &&
                    state.CurrentPrepared && !state.FrameLoadUnavailable && state.Frame is not null &&
                    state.Member.ResourceOrigin == MemberResourceOrigin.Local && member.ResourceOrigin == MemberResourceOrigin.Local &&
                    state.Member.Images.Kind == MemberImageSourceKind.Automatic && state.Member.Images.IconSeries is null &&
                    state.PreparedAutomaticSeries is { } prepared &&
                    AutomaticIconSeriesRules.SameSeries(prepared.Series, member.Images.IconSeries) &&
                    SameSource(state.Member.Images, member.Images with { IconSeries = null });
                state.Member = member;
                if (adoptPrepared)
                {
                    changed = false;
                    state.PreparedAutomaticSeries = null;
                    state.NeedsInitial = false;
                    state.ValidateAutomatic = false;
                    var frame = state.Frame!;
                    _frameKeys.Remove(frame);
                    _frameKeys.Add(frame, FrameKeyFor(state, null, null));
                    Trace($"AdoptedAutomaticSeries member={member.Id}");
                }
                if (partitionsChanged && state.Flipping) FinishFlip(state);
                if (changed || sizeChanged || qualityChanged || blurChanged || selectedChanged && !state.Persisting)
                {
                    // Only a different image source invalidates the enumerated snapshot.
                    // Size, display quality, blur demand and the selected image reload frames from it.
                    if (changed)
                    {
                        state.Candidates = null;
                        state.SourceVersion = null;
                        state.PendingGallery = null;
                        state.PreparedAutomaticSeries = null;
                        if (automaticEntryChanged || member.Images.Kind != MemberImageSourceKind.Automatic)
                            state.RuntimeAutomaticSeries = null;
                        if (!followedRefresh) ClearAutomaticDisplayVariants(state.AutomaticVariants);
                    }
                    ResetFrameRequest(state, clearFrame: changed && !followedRefresh || selectedChanged && !state.Persisting);
                }
            }
        }
        UpdateAnimationClock();
        CancelUnusedGalleryRequests();
        QueueCheck(false);
        TraceResidentMemory();
    }

    private bool CanRefreshPixelDemand(State state) =>
        !state.Persisting && !(_automaticBatchPersisting && state.PreparedAutomaticSeries is not null);

    private void RefreshWallPixelDemand(State state)
    {
        var size = state.Member.LocalBounds;
        var (width, height) = PixelSizeFor(size.Width, size.Height, SharedDisplayScale);
        // Let an accepted carousel or automatic-series save finish with the
        // generation it captured. The next check will ask for the new pixels.
        if (!CanRefreshPixelDemand(state) || (state.SourceWidth, state.SourceHeight) == (width, height)) return;
        state.SourceWidth = width;
        state.SourceHeight = height;
        ResetFrameRequest(state, clearFrame: false);
    }

    private void ResetFrameRequest(State state, bool clearFrame)
    {
        StopAnimatedImage(state);
        Cancel(state);
        // A captured next image is already committed. Keep that frame available
        // during a size or quality change while the replacement is prepared.
        state.Frame = clearFrame ? null : state.NextFrame ?? state.Frame;
        state.CurrentPrepared = false;
        state.ValidateAutomatic = false;
        state.Flipping = false;
        state.Capture = null;
        state.NextFrame = null;
        state.PreviousFrame = null;
        state.Progress = 1;
        state.Effect = MemberTransitionEffect.None;
        state.PartitionOrdinals = null;
        state.NeedsInitial = true;
        state.FrameLoadUnavailable = false;
        state.Runtime = new(false, 0, [], null);
        Publish(state);
    }

    public void SetGate(MemberCarouselGate gate)
    {
        if (_disposed || _stopping || _gate == gate) return;
        var previousGate = _gate;
        _gate = gate;
        if (gate == MemberCarouselGate.Ready && previousGate == MemberCarouselGate.Hidden)
        {
            if (_presentedBefore)
                foreach (var state in _states.Values)
                    state.ValidateAutomatic = state.Member.Images.Kind == MemberImageSourceKind.Automatic &&
                        state.Member.Images.IconSeries is null &&
                        state.Frame is { MemoryCacheAllowed: true };
            _presentedBefore = true;
        }
        Trace($"Gate={gate}");
        _timer.Stop();
        if (gate != MemberCarouselGate.Ready)
        {
            foreach (var state in _states.Values.ToArray())
            {
                SuspendPresentation(state);
            }
            UpdateRecentTransitions();
            Trace("HideCancelOrSuspend");
        }
        RefreshAnimatedImages();
        CancelUnusedGalleryRequests();
        UpdateAnimationClock();
        QueueCheck(gate == MemberCarouselGate.Ready && previousGate == MemberCarouselGate.Hidden);
    }

    public void SetPersistenceBusy(bool busy)
    {
        if (_disposed || _stopping || _persistenceBusy == busy) return;
        _persistenceBusy = busy;
        QueueCheck(false);
        // Unlike a visibility/gesture gate, this does not cancel a captured save.
    }

    private void UpdateAnimationClock()
    {
        var needed = !_disposed && !_stopping && _gate == MemberCarouselGate.Ready &&
            (_states.Values.Any(s => IsPresented(s.Member.Id) && s.Flipping) ||
             _recentFrames.Values.Any(recent => recent.PreviousFrame is not null && CanAnimateRecent(recent.Source.Id)));
        if (needed == _animationClockRunning) return;
        _animationClockRunning = needed;
        if (needed) _animationTimer.Start();
        else _animationTimer.Stop();
    }

    private void OnAnimationTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _stopping || _gate != MemberCarouselGate.Ready) return;
        foreach (var state in _states.Values.ToArray())
        {
            if (!IsPresented(state.Member.Id) || !state.Flipping) continue;
            state.Progress = Math.Clamp(Stopwatch.GetElapsedTime(state.FlipStarted).TotalMilliseconds /
                PartitionTransitionTiming.DurationMilliseconds(state.PartitionOrdinals?.Count ?? 1), 0, 1);
            if (state.Progress >= 1) FinishFlip(state);
            else Publish(state);
        }
        UpdateRecentTransitions();
        UpdateAnimationClock();
    }

    private void QueueCheck(bool explicitCheck)
    {
        if (_disposed || _stopping) return;
        _queuedExplicit |= explicitCheck;
        if (_queued) return;
        _queued = _dispatcher.TryEnqueue(() =>
        {
            _queued = false;
            Check(false);
        });
    }

    private void Check(bool explicitCheck)
    {
        _queuedExplicit |= explicitCheck;
        if (_disposed || _stopping) return;
        _timer.Stop();
        if (!_preparationAllowed) return;
        foreach (var state in _states.Values.ToArray()) RefreshWallPixelDemand(state);
        UpdateAnimationClock();
        // Also covers OS versions without the preference-change event.
        if (_gate == MemberCarouselGate.Ready) ApplyAnimationPreference();
        RefreshAnimatedImages();
        EnsureAutomaticPreparationWave();
        // These reads never select a different gallery image or save carousel state.
        // Queue the first viewport first, then actively prepare the rest of the wall.
        foreach (var state in _states.Values.OrderByDescending(state => _visibleMembers.Contains(state.Member.Id)).ToArray())
        {
            if (state.Cancellation is null)
            {
                if (!state.CurrentPrepared) TrackWork(PrepareCurrentAsync(state));
                else if (state.ValidateAutomatic) TrackWork(ValidateCurrentAutomaticAsync(state));
            }
            if (state.CurrentPrepared && (_activeDisplayScales.Count > 1 && _visibleMembers.Contains(state.Member.Id) ||
                state.AutomaticVariants.Count != 0))
            {
                var bounds = state.Member.LocalBounds;
                RefreshAutomaticDisplayVariants(MemberForRuntimeAutomaticSeries(state),
                    state.RuntimeAutomaticSeries ?? state.PreparedAutomaticSeries, state.Frame,
                    state.AutomaticVariants, bounds.Width, bounds.Height, () => Publish(state));
            }
        }
        foreach (var recent in _recentFrames.Values.ToArray())
            CheckRecentFrame(recent, _states.GetValueOrDefault(recent.Source.Id));
        // Directory deadlines belong to visible sources, independently of the
        // carousel's modal/gesture/save gate and of empty/passive shuffle queues.
        var wake = CheckGallerySources();
        if (_persistenceBusy || _gate != MemberCarouselGate.Ready) { ScheduleWake(wake); return; }
        explicitCheck = _queuedExplicit;
        _queuedExplicit = false;
        CheckAutomaticSeriesBatch(explicitCheck, ref wake);
        if (_persistenceBusy || _automaticBatchPersisting) { ScheduleWake(wake); return; }
        foreach (var state in _states.Values.ToArray())
        {
            // Native captures are adopted together when their fixed wave settles.
            if (state.PreparedAutomaticSeries is not null) continue;
            // An explicit request from the menu list also applies when this
            // member's wall region has scrolled away. Automatic work stays visible-only.
            var presented = IsPresented(state.Member.Id);
            if (!presented && state.PendingPages == 0) continue;
            if (state.PendingGallery is { } snapshot && state.Cancellation is null && !state.Flipping)
            { state.PendingGallery = null; ApplyGallerySnapshot(state, snapshot); }
            if (state.Flipping)
            {
                // The bounded animation clock advances active transitions; this
                // deadline timer only wakes idle carousel deadlines.
                continue;
            }
            if (state.Cancellation is not null) continue;
            if (state.PendingPages > 0)
            {
                // A queued request may outlive an edit or a gallery refresh.
                if (!CanAdvance(state.Member.Id)) { state.PendingPages = 0; continue; }
                state.PendingPages--;
                state.Runtime = new(false, 0, [], null);
                TrackWork(LoadNextAsync(state, NextPageDecision(state), manual: true));
                continue;
            }
            if (!presented) continue;
            if (explicitCheck && state.Member.Images.Kind == MemberImageSourceKind.Folder &&
                (state.Frame is null || state.FrameLoadUnavailable))
                state.NeedsInitial = true;
            if (state.NeedsInitial)
            {
                if (!state.Runtime.Passive || explicitCheck) TrackWork(LoadInitialAsync(state));
                continue;
            }
            if (state.Member.Images.Kind != MemberImageSourceKind.Folder) continue;
            var decision = MemberCarouselRules.Evaluate(state.Candidates ?? [], state.Member.Carousel,
                state.Runtime, DateTimeOffset.UtcNow, _gate, explicitCheck, RandomIndex(), state.Member.RotationInterval);
            state.Runtime = decision.Runtime;
            if (decision.Kind == MemberCarouselDecisionKind.Prepare) TrackWork(LoadNextAsync(state, decision));
            else if (decision.Remaining is { } remaining) wake = Earlier(wake, remaining);
        }
        ScheduleWake(wake);
    }

    internal static bool CanBindPreparedAutomaticSeries(WallMember requested, WallMember current) =>
        requested is TileMember or PuzzleMember && requested.GetType() == current.GetType() &&
        requested.Id == current.Id && requested.ResourceOrigin == MemberResourceOrigin.Local &&
        current.ResourceOrigin == MemberResourceOrigin.Local &&
        requested.Images is { Kind: MemberImageSourceKind.Automatic, IconSeries: null } &&
        current.Images is { Kind: MemberImageSourceKind.Automatic, IconSeries: null } &&
        SameSource(requested.Images, current.Images) && requested.Entry == current.Entry &&
        requested.TargetInput == current.TargetInput && requested.SourceShortcutPath == current.SourceShortcutPath &&
        requested.LocalBounds.Size == current.LocalBounds.Size &&
        requested.ImageDisplay.Mode == current.ImageDisplay.Mode &&
        requested.ImageDisplay.CustomScale == current.ImageDisplay.CustomScale &&
        (requested.Visual.BackgroundMode == MemberBackgroundMode.Blur) ==
        (current.Visual.BackgroundMode == MemberBackgroundMode.Blur);

    private bool AutomaticCandidateCurrent(AutomaticPreparationCandidate candidate) =>
        _states.TryGetValue(candidate.Member.Id, out var current) && ReferenceEquals(current, candidate.State) &&
        candidate.Width == current.SourceWidth && candidate.Height == current.SourceHeight &&
        CanBindPreparedAutomaticSeries(candidate.Member, current.Member);

    private void EnsureAutomaticPreparationWave()
    {
        if (_automaticBatchPersisting) return;
        foreach (var (id, candidate) in _automaticWave.ToArray())
            if (!AutomaticCandidateCurrent(candidate)) _automaticWave.Remove(id);
        if (_automaticWave.Count != 0) return;
        foreach (var state in _states.Values)
            if (CanBindPreparedAutomaticSeries(state.Member, state.Member) &&
                (!state.CurrentPrepared || state.PreparedAutomaticSeries is not null &&
                    (!state.Runtime.Passive || _queuedExplicit)))
                _automaticWave.Add(state.Member.Id, new(state, state.Member, state.SourceWidth, state.SourceHeight));
        _automaticWavePending = _automaticWave.Values.Count(candidate => !candidate.State.CurrentPrepared);
        _automaticWaveProgress = Stopwatch.GetTimestamp();
    }

    private void CheckAutomaticSeriesBatch(bool explicitCheck, ref TimeSpan? wake)
    {
        if (_automaticBatchPersisting || PersistAutomaticSeries is null || _automaticWave.Count == 0) return;
        foreach (var (id, candidate) in _automaticWave.ToArray())
            if (!AutomaticCandidateCurrent(candidate)) _automaticWave.Remove(id);
        var pending = _automaticWave.Values.Count(candidate => !candidate.State.CurrentPrepared);
        if (pending != _automaticWavePending)
        {
            _automaticWavePending = pending;
            _automaticWaveProgress = Stopwatch.GetTimestamp();
        }
        var ready = _automaticWave.Values.Where(candidate => candidate.State is
            { CurrentPrepared: true, Cancellation: null, PreparedAutomaticSeries: not null,
              Frame: not null, FrameLoadUnavailable: false } &&
            (!candidate.State.Runtime.Passive || explicitCheck)).ToArray();
        if (ready.Length == 0)
        {
            if (pending == 0) _automaticWave.Clear();
            return;
        }
        // A normal wave is one transaction. If native work stops making progress,
        // settle the ready subset without cancelling or pretending the rest finished.
        var remaining = TimeSpan.FromSeconds(2) - Stopwatch.GetElapsedTime(_automaticWaveProgress);
        if (pending > 0 && remaining > TimeSpan.Zero) { wake = Earlier(wake, remaining); return; }
        if (_automaticBatchDeferred != 0)
        {
            var retry = TimeSpan.FromMilliseconds(250) - Stopwatch.GetElapsedTime(_automaticBatchDeferred);
            if (retry > TimeSpan.Zero) { wake = Earlier(wake, retry); return; }
        }
        _automaticBatchPersisting = true;
        TrackWork(PersistAutomaticSeriesBatchAsync(ready));
    }

    private async Task PersistAutomaticSeriesBatchAsync(IReadOnlyList<AutomaticPreparationCandidate> candidates)
    {
        var bindings = candidates.Select(candidate =>
        {
            var state = candidate.State;
            var generation = state.Generation;
            var prepared = state.PreparedAutomaticSeries!;
            var frame = state.Frame;
            return new AutomaticIconSeriesBinding(candidate.Member, prepared,
                () => !_disposed && !_stopping && _preparationAllowed && AutomaticCandidateCurrent(candidate) &&
                    state.Generation == generation && ReferenceEquals(state.PreparedAutomaticSeries, prepared) &&
                    ReferenceEquals(state.Frame, frame) && state.CurrentPrepared && !state.FrameLoadUnavailable);
        }).ToArray();
        var accepted = false;
        try
        {
            var result = await PersistAutomaticSeries!(bindings);
            accepted = result.Accepted;
            if (!accepted) return;
            foreach (var binding in bindings)
            {
                _automaticWave.Remove(binding.Member.Id);
                if (result.Error is not null && binding.StillCurrent() && _states.TryGetValue(binding.Member.Id, out var state))
                    state.Runtime = state.Runtime with { Passive = true };
            }
            if (result.Error is not null) _error(result.Error);
            Trace($"AutomaticSeriesBatch members={bindings.Length} error={result.Error}");
        }
        catch (Exception ex)
        {
            accepted = true;
            foreach (var binding in bindings)
            {
                _automaticWave.Remove(binding.Member.Id);
                if (binding.StillCurrent() && _states.TryGetValue(binding.Member.Id, out var state))
                    state.Runtime = state.Runtime with { Passive = true };
            }
            _error(string.Format(ProductStrings.Get("Wall.PuzzlePersistFailed"), ex.Message));
        }
        finally
        {
            _automaticBatchPersisting = false;
            _automaticBatchDeferred = accepted ? 0 : Stopwatch.GetTimestamp();
            QueueCheck(false);
        }
    }

    private void ScheduleWake(TimeSpan? wake)
    {
        if (wake is { } delay && !_disposed && !_stopping)
        {
            _timer.Interval = delay < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : delay;
            _timer.Start();
            Trace($"TimerSchedule milliseconds={_timer.Interval.TotalMilliseconds:F0}");
        }
    }

    private TimeSpan? CheckGallerySources()
    {
        IEnumerable<MemberImageSource> wallSources = _states.Values.Where(state => IsPresented(state.Member.Id) && ReadableSource(state.Member)).Select(state => state.Member.Images)
            .Where(source => source.Kind == MemberImageSourceKind.Folder);
        IEnumerable<MemberImageSource> editorSources = _editorGallery is { } editor ? [editor] : [];
        var sources = wallSources.Concat(editorSources)
            .Where(source => !string.IsNullOrWhiteSpace(source.Path)).DistinctBy(source => Path.GetFullPath(source.Path!), StringComparer.OrdinalIgnoreCase).ToArray();
        TimeSpan? wake = null;
        foreach (var source in sources)
        {
            var key = Path.GetFullPath(source.Path!);
            if (_galleryRequests.ContainsKey(key)) continue;
            var remaining = _images.GalleryCheckDue(source) - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                var request = new GalleryRequest(source, CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token));
                _galleryRequests.Add(key, request);
                TrackWork(RefreshGallerySourceAsync(request, key));
            }
            else wake = Earlier(wake, remaining);
        }
        return wake;
    }

    private bool HasResidentSource(MemberImageSource source) => _states.Values.Any(state =>
        IsPresented(state.Member.Id) && ReadableSource(state.Member) && SameSource(state.Member.Images, source));

    private void CancelUnusedGalleryRequests()
    {
        foreach (var request in _galleryRequests.Values.ToArray())
            if (!HasResidentSource(request.Source) &&
                !(_editorGallery is { } editor && SameSource(editor, request.Source))) request.Cancellation.Cancel();
    }

    private async Task RefreshGallerySourceAsync(GalleryRequest request, string key)
    {
        var source = request.Source;
        try
        {
            var snapshot = await _images.RefreshGalleryAsync(source, request.Cancellation.Token);
            if (_disposed || _stopping || request.Cancellation.IsCancellationRequested || snapshot.Status == WallImageStatus.Cancelled) return;
            var wallVisible = HasResidentSource(source);
            if (_editorGallery is { } editor && SameSource(editor, source)) GalleryCandidatesChanged?.Invoke(source, snapshot);
            if (wallVisible)
                foreach (var state in _states.Values.Where(state => IsPresented(state.Member.Id) && ReadableSource(state.Member) && SameSource(state.Member.Images, source)))
                    state.PendingGallery = snapshot;
            if (WallImageService.DescribeCandidateDiagnostic(snapshot) is { Length: > 0 } diagnostic && wallVisible && _galleryDiagnostics.GetValueOrDefault(key) != diagnostic)
                _error(diagnostic);
            _galleryDiagnostics[key] = WallImageService.DescribeCandidateDiagnostic(snapshot);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_disposed && !_stopping && HasResidentSource(source)) _error(ex.Message); }
        finally
        {
            if (_galleryRequests.TryGetValue(key, out var current) && ReferenceEquals(current, request)) _galleryRequests.Remove(key);
            request.Cancellation.Dispose();
            QueueCheck(false);
        }
    }

    private void ApplyGallerySnapshot(State state, PuzzleCandidateResult snapshot)
    {
        // A complete check may have repaired a disposable package without changing
        // its source identity. Only failed frame reads earn this periodic retry;
        // a rejected formal carousel save must stay passive until explicit input.
        var retryFrame = snapshot.IsComplete && snapshot.Paths.Count > 0 && state.FrameLoadUnavailable;
        if (snapshot.SourceVersion is not null && snapshot.SourceVersion == state.SourceVersion &&
            state.Candidates?.SequenceEqual(snapshot.Paths, StringComparer.OrdinalIgnoreCase) == true && !retryFrame) return;
        if (!snapshot.IsComplete && snapshot.Paths.Count == 0) return;
        state.SourceVersion = snapshot.SourceVersion; state.Candidates = snapshot.Paths;
        state.RefreshCandidatesOnResume = false;
        if (snapshot.IsComplete && snapshot.Paths.Count == 0)
        {
            state.Frame = state.NextFrame = state.PreviousFrame = null;
            state.FrameLoadUnavailable = false;
            state.NeedsInitial = false; state.Runtime = new(true, 0, [], null); state.Progress = 1;
            Publish(state); return;
        }
        var current = state.Frame?.CanonicalPath;
        if (retryFrame)
        {
            state.FrameLoadUnavailable = false;
            state.Runtime = new(false, 0, [], null);
        }
        else state.Runtime = state.Runtime with { Passive = false };
        if (current is null || !snapshot.Paths.Contains(current, StringComparer.OrdinalIgnoreCase) || snapshot.ChangedPaths.Contains(current))
        { state.NeedsInitial = true; state.Runtime = new(false, 0, [], null); }
    }

    private async Task PrepareCurrentAsync(State state)
    {
        var (generation, token) = BeginRequest(state, preparingCurrent: true);
        try
        {
            var folder = state.Member.Images.Kind == MemberImageSourceKind.Folder;
            var current = state.Member.Carousel?.CurrentImageId;
            if (!ReadableSource(state.Member))
            {
                state.CurrentPrepared = true;
                state.NeedsInitial = false;
                state.Frame = null;
                Publish(state);
                return;
            }
            // A gallery with no committed selection belongs to the normal visible
            // initialization transaction. Do not enumerate or consume its queue here.
            if (folder && string.IsNullOrWhiteSpace(current))
            { state.CurrentPrepared = true; return; }
            if (state.RuntimeAutomaticSeries is null && state.Member.Images.Kind == MemberImageSourceKind.Automatic && state.Member.Images.IconSeries is null &&
                state.Member.ResourceOrigin == MemberResourceOrigin.Local && state.PreparedAutomaticSeries is null)
            {
                var requested = state.Member;
                var entry = ResolveEntryPath?.Invoke(requested) ?? requested.SourceShortcutPath ?? requested.TargetInput;
                var prepared = await _images.PrepareAutomaticIconSeriesAsync(requested, entry,
                    state.SourceWidth, state.SourceHeight, token);
                if (!Current(state, generation)) return;
                if (prepared is not null)
                    state.PreparedAutomaticSeries = prepared;
            }
            var result = state.RuntimeAutomaticSeries is { } runtimeSeries
                ? await _images.LoadPreparedAutomaticIconFrameAsync(MemberForRuntimeAutomaticSeries(state), runtimeSeries,
                    state.SourceWidth, state.SourceHeight, token, darkTheme: _themeDark)
                : state.PreparedAutomaticSeries is { } draftSeries
                ? await _images.PrepareMemberDisplayFrameAsync(state.Member, null,
                    state.SourceWidth, state.SourceHeight, null, draftSeries, token, darkTheme: _themeDark)
                : await RequestFrameAsync(state, folder ? current : null, token);
            if (!Current(state, generation)) return;
            state.CurrentPrepared = true;
            if (result.Frame is { } frame) state.Frame = frame;
            else if (result.Status == WallImageStatus.None) state.Frame = null;
            var available = result.Frame is not null || result.Status == WallImageStatus.None;
            state.FrameLoadUnavailable = !available;
            state.NeedsInitial = folder ? !available || state.Member.Carousel?.LastSwitchUtc is null
                : state.PreparedAutomaticSeries is not null || !available;
            state.Runtime = new(!available, 0, [], null);
            Publish(state);
            Trace($"PreparedCurrent member={state.Member.Id} status={result.Status} hidden={_gate == MemberCarouselGate.Hidden} " +
                $"demand={state.SourceWidth}x{state.SourceHeight} media={result.Frame?.AutomaticDisplayMedia?.Sha256} diagnostic={result.Diagnostic}");
            TraceResidentMemory();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Current(state, generation))
            {
                state.CurrentPrepared = true;
                Fail(state, ex);
            }
        }
        finally { EndRequest(state, generation); }
    }

    private static WallMember MemberForRuntimeAutomaticSeries(State state) =>
        state.RuntimeAutomaticSeries is { } prepared ? state.Member with
        {
            ResourceOrigin = MemberResourceOrigin.Local,
            Images = state.Member.Images with { IconSeries = prepared.Series },
        } : state.Member;

    internal void SetThemeDark(bool dark)
    {
        if (_disposed || _stopping || _themeDark == dark) return;
        _themeDark = dark;
        var changed = false;
        foreach (var state in _states.Values)
        {
            if (!HasThemeIconVariant(state.Member, state.PreparedAutomaticSeries?.Series) &&
                !UsesUnserializedAutomaticIcon(state.Member, state.PreparedAutomaticSeries?.Series)) continue;
            StopAnimatedImage(state);
            ClearAutomaticDisplayVariants(state.AutomaticVariants);
            ResetFrameRequest(state, clearFrame: false);
            changed = true;
        }
        foreach (var recent in _recentFrames.Values)
        {
            if (!HasThemeIconVariant(recent.Source, recent.PreparedSeries?.Series) &&
                !UsesUnserializedAutomaticIcon(recent.Source, recent.PreparedSeries?.Series) &&
                !(recent.FallbackToAutomatic && recent.Source.Images.IsResponsiveEnabled)) continue;
            StopAnimatedImage(recent);
            ClearAutomaticDisplayVariants(recent.AutomaticVariants);
            recent.Request?.Cancel();
            recent.Request = null;
            recent.Prepared = false;
            changed = true;
        }
        if (changed) QueueCheck(false);
    }

    private static bool UsesUnserializedAutomaticIcon(WallMember member, AutomaticIconSeries? draftSeries) =>
        member.Images.IsResponsiveEnabled && member.Images.Kind == MemberImageSourceKind.Automatic &&
        member.Images.IconSeries is null && draftSeries is null;

    private bool HasThemeIconVariant(WallMember member, AutomaticIconSeries? draftSeries)
    {
        if (!member.Images.IsResponsiveEnabled) return false;
        if (member.Images.Kind == MemberImageSourceKind.Single)
        {
            var light = member.Images.GetVariant(AppearanceVariantKeys.Light);
            return light?.Media is not null || !string.IsNullOrWhiteSpace(light?.Path);
        }
        if (member.Images.Kind != MemberImageSourceKind.Automatic) return false;
        var series = member.Images.IconSeries ?? draftSeries;
        if (series is null) return false;
        if (series.LightFrames is { Count: > 0 }) return true;
        return member.ResourceOrigin == MemberResourceOrigin.Local && _images.HasBundledLightVariant(series.Identity);
    }

    internal void SetSystemRecycleBinIcon(IReadOnlySet<string> memberIds, PreparedAutomaticIconSeries? prepared)
    {
        if (_disposed || _stopping) return;
        foreach (var state in _states.Values)
        {
            var next = memberIds.Contains(state.Member.Id) ? prepared : null;
            if (ReferenceEquals(next, state.RuntimeAutomaticSeries)) continue;
            state.RuntimeAutomaticSeries = next;
            state.PreparedAutomaticSeries = null;
            ClearAutomaticDisplayVariants(state.AutomaticVariants);
            ResetFrameRequest(state, clearFrame: false);
        }
        QueueCheck(false);
    }

    private async Task ValidateCurrentAutomaticAsync(State state)
    {
        var (generation, token) = BeginRequest(state, preparingCurrent: true);
        var frame = state.Frame!;
        try
        {
            var valid = await _images.IsAutomaticFrameCurrentAsync(frame,
                ResolveEntryPath?.Invoke(state.Member) ?? state.Member.TargetInput, token, heldByCurrentWall: true);
            if (!Current(state, generation) || !ReferenceEquals(frame, state.Frame)) return;
            state.ValidateAutomatic = false;
            if (!valid)
            {
                _frameKeys.Remove(frame);
                state.CurrentPrepared = false;
                state.NeedsInitial = true;
                state.Runtime = new(false, 0, [], null);
            }
            Trace($"ValidateCurrent member={state.Member.Id} current={valid}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Current(state, generation))
            { state.ValidateAutomatic = false; AppLog.Warn("PuzzleSourceValidation", ex.GetType().Name); }
        }
        finally { EndRequest(state, generation); }
    }

    private async Task LoadInitialAsync(State state)
    {
        var (generation, token) = BeginRequest(state);
        try
        {
            if (!ReadableSource(state.Member)) { state.NeedsInitial = false; return; }
            if (state.Member.Images.Kind != MemberImageSourceKind.Folder)
            {
                var staticFrame = await RequestFrameAsync(state, null, token);
                Trace($"StaticFrame member={state.Member.Id} status={staticFrame.Status} diagnostic={staticFrame.Diagnostic}");
                if (!Current(state, generation)) return;
                if (staticFrame.Frame is { } loaded) state.Frame = loaded;
                else if (staticFrame.Status == WallImageStatus.None) state.Frame = null;
                var available = staticFrame.Frame is not null || staticFrame.Status == WallImageStatus.None;
                state.NeedsInitial = !available;
                state.FrameLoadUnavailable = !available;
                state.Progress = 1;
                state.Runtime = new(!available, 0, [], null);
                Publish(state);
                return;
            }
            // Sync clears Candidates when the folder source changes. Reuse the
            // ordered snapshot for display/next-page requests instead of re-probing
            // every file in the folder each time.
            var candidateSnapshot = state.Candidates is null || state.RefreshCandidatesOnResume
                ? await _images.EnumerateMemberCandidatesAsync(state.Member.Images, token) : null;
            var candidates = candidateSnapshot?.Paths ?? state.Candidates!;
            if (!Current(state, generation)) return;
            state.Candidates = candidates;
            state.RefreshCandidatesOnResume = false;
            if (candidateSnapshot is not null) state.SourceVersion = candidateSnapshot.SourceVersion;
            if (candidates.Count == 0)
            {
                if (candidateSnapshot?.IsComplete != false) { state.Frame = null; Publish(state); }
                state.NeedsInitial = candidateSnapshot?.IsComplete == false;
                state.FrameLoadUnavailable = state.NeedsInitial;
                state.Runtime = new(true, 0, [], null); return;
            }
            var current = state.Member.Carousel?.CurrentImageId;
            var restoring = candidates.FirstOrDefault(path => StringComparer.OrdinalIgnoreCase.Equals(path, current));
            var tentative = state.Member.Carousel;
            var attempts = Math.Min(3, candidates.Count);
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var restore = attempt == 0 && restoring is not null;
                if (!restore) tentative = ImageCarouselSequence.Next(candidates, tentative,
                    DateTimeOffset.UtcNow);
                var candidate = restore ? restoring! : tentative?.CurrentImageId;
                if (candidate is null) break;
                var result = await LoadAsync(state, candidate, token);
                if (!Current(state, generation)) return;
                if (result.Frame is not { } frame) continue;
                state.FrameLoadUnavailable = false;
                state.NeedsInitial = false;
                state.Progress = 1;
                state.Runtime = new(false, 0, [], null);
                if (!restore && tentative is not null)
                    state.Runtime = state.Runtime with { PendingImageId = candidate, PendingState = tentative };
                if (state.Frame is { } previous &&
                    !StringComparer.OrdinalIgnoreCase.Equals(previous.CanonicalPath, frame.CanonicalPath))
                {
                    // Restoration may need a visual flip from the previous frame without changing
                    // the time already committed for this exact image.
                    var restoreSaved = StringComparer.OrdinalIgnoreCase.Equals(frame.CanonicalPath, current) &&
                        state.Member.Carousel?.LastSwitchUtc is not null;
                    await StartFlipAsync(state, frame, generation, captureSwitch: !restoreSaved);
                    return;
                }
                // Restoration of the same saved image must preserve its original time base.
                if (!StringComparer.OrdinalIgnoreCase.Equals(frame.CanonicalPath, current) ||
                    state.Member.Carousel?.LastSwitchUtc is null)
                {
                    state.PreviousFrame = state.Frame;
                    state.Capture = MemberCarouselRules.EnterFlip(state.Member.Carousel, state.Runtime,
                        frame.CanonicalPath, DateTimeOffset.UtcNow);
                    Trace($"DirectCapture member={state.Member.Id} generation={generation} image={frame.CanonicalPath} utc={state.Capture.EnteredFlipUtc:O}");
                    if (!await PersistCaptureAsync(state)) return;
                }
                state.Frame = frame;
                state.PreviousFrame = null;
                Publish(state);
                return;
            }
            state.FrameLoadUnavailable = true;
            state.Runtime = state.Runtime with { Passive = true };
            Trace($"InitialUnavailable member={state.Member.Id} generation={generation}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (Current(state, generation)) Fail(state, ex); }
        finally { EndRequest(state, generation); }
    }

    private async Task LoadNextAsync(State state, MemberCarouselDecision decision, bool manual = false)
    {
        state.ManualLoading = manual;
        var (generation, token) = BeginRequest(state);
        try
        {
            if (!ReadableSource(state.Member)) return;
            // A folder is sampled at a due read, never polled while hidden or watched in the background.
            // Sync discards the candidate snapshot on source changes; until then, reuse it.
            if ((state.Candidates is null || state.RefreshCandidatesOnResume) &&
                (state.Member.Images.Kind == MemberImageSourceKind.Folder || manual))
            {
                var candidates = await _images.EnumerateMemberCandidatesAsync(state.Member.Images, token);
                if (!Current(state, generation)) return;
                state.Candidates = candidates.Paths;
                state.SourceVersion = candidates.SourceVersion;
                state.RefreshCandidatesOnResume = false;
                state.Runtime = MemberCarouselRules.AbandonPending(state.Runtime);
                decision = manual ? NextPageDecision(state)
                    : MemberCarouselRules.Evaluate(state.Candidates, state.Member.Carousel,
                        state.Runtime, DateTimeOffset.UtcNow, _gate, false, RandomIndex(), state.Member.RotationInterval);
                state.Runtime = decision.Runtime;
            }
            else state.Runtime = decision.Runtime;
            while (decision.Kind == MemberCarouselDecisionKind.Prepare && decision.CandidateImageId is { } path)
            {
                var result = await LoadAsync(state, path, token);
                if (!Current(state, generation)) return;
                if (result.Frame is { } frame)
                {
                    state.FrameLoadUnavailable = false;
                    if (manual) state.NeedsInitial = false;
                    await StartFlipAsync(state, frame, generation);
                    return;
                }
                state.FrameLoadUnavailable = true;
                Trace($"LoadFailure member={state.Member.Id} generation={generation} image={path} status={result.Status}");
                decision = MemberCarouselRules.ReportLoadFailure(state.Candidates ?? [], state.Member.Carousel,
                    state.Runtime, RandomIndex());
                state.Runtime = decision.Runtime;
            }

            // A manual next-page request with no alternative must not suppress the initial
            // frame load when the member has not displayed any image yet.
            if (manual && state.NeedsInitial && decision.Kind != MemberCarouselDecisionKind.Prepare)
                state.Runtime = state.Runtime with { Passive = false };
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (Current(state, generation)) Fail(state, ex); }
        finally { EndRequest(state, generation); }
    }

    private static MemberCarouselDecision NextPageDecision(State state)
        => MemberCarouselRules.Evaluate(state.Candidates ?? [], state.Member.Carousel,
            state.Runtime, DateTimeOffset.UtcNow, MemberCarouselGate.Ready, false, RandomIndex(),
            state.Member.RotationInterval, manual: true);

    private Task<PuzzleFrameResult> LoadAsync(State state, string path, CancellationToken token) =>
        RequestFrameAsync(state, path, token);

    private bool EffectiveThemeDark(WallMember member) => _themeDark || !member.Images.IsResponsiveEnabled;

    private CurrentFrameKey FrameKeyFor(State state, string? image, string? entry)
    {
        var effectiveDark = EffectiveThemeDark(state.Member);
        var boundAutomatic = state.Member.Images.Kind == MemberImageSourceKind.Automatic && state.Member.Images.IconSeries is not null;
        var series = boundAutomatic ? state.Member.Images.IconSeries : null;
        var activeFrames = series is null ? null : AutomaticIconSeriesRules.ActiveFrames(series, effectiveDark);
        return new CurrentFrameKey(state.Member.Images with { IconSeries = null }, state.Member.ResourceOrigin, boundAutomatic ? null : entry,
            state.Member.Images.Kind == MemberImageSourceKind.Automatic ? state.Member.TargetInput : null,
            state.Member.Images.Kind == MemberImageSourceKind.Automatic ? state.Member.SourceShortcutPath : null,
            state.SourceWidth, state.SourceHeight, state.Member.ImageDisplay,
            state.Member.Visual.BackgroundMode == MemberBackgroundMode.Blur, image, state.SourceVersion,
            series?.Identity, activeFrames is null ? null : activeFrames[AutomaticIconSeriesRules.ActiveSelectedFrame(series!, effectiveDark)],
            activeFrames is null ? null :
                activeFrames[AutomaticIconSeriesRules.SelectForDisplay(series!, state.SourceWidth, state.SourceHeight, state.Member.ImageDisplay, effectiveDark)],
            effectiveDark);
    }

    private async Task<PuzzleFrameResult> RequestFrameAsync(State state, string? image, CancellationToken token)
    {
        var entry = state.Member.Images.Kind == MemberImageSourceKind.Automatic
            ? ResolveEntryPath?.Invoke(state.Member) ?? state.Member.TargetInput : null;
        var key = FrameKeyFor(state, image, entry);
        foreach (var other in _states.Values)
            if (other.Frame is { MemoryCacheAllowed: true } held &&
                _frameKeys.TryGetValue(held, out var heldKey) && heldKey == key)
            {
                return new(held, WallImageStatus.Loaded);
            }
        PuzzleFrameResult result;
        if (state.Member.Images.Kind == MemberImageSourceKind.Automatic)
        {
            // Some native results explicitly prohibit cross-request reuse. Their
            // owning member still retains its display frame for the whole session.
            result = await _images.PrepareMemberDisplayFrameAsync(state.Member, entry,
                state.SourceWidth, state.SourceHeight, image, null, token, darkTheme: _themeDark);
        }
        else
        {
            if (!_currentLoads.TryGetValue(key, out var shared))
            {
                shared = _images.PrepareMemberDisplayFrameAsync(state.Member, entry,
                    state.SourceWidth, state.SourceHeight, image, null, _lifetime.Token, darkTheme: _themeDark);
                _currentLoads.Add(key, shared);
                TrackWork(shared);
                var producer = shared;
                _ = shared.ContinueWith(_ => _dispatcher.TryEnqueue(() =>
                {
                    if (_currentLoads.TryGetValue(key, out var current) && ReferenceEquals(current, producer))
                        _currentLoads.Remove(key);
                }), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            result = await shared.WaitAsync(token);
        }
        token.ThrowIfCancellationRequested();
        if (result.Frame is { } loaded) _frameKeys.GetValue(loaded, _ => key);
        return result;
    }

    private (int Width, int Height) PixelSizeFor(int columns, int rows, double scale) =>
        (Math.Max(1, (int)Math.Ceiling(_metrics.WidthOf(columns) * scale)),
         Math.Max(1, (int)Math.Ceiling(_metrics.HeightOf(rows) * scale)));

    private async Task StartFlipAsync(State state, PuzzleFrame frame, long generation, bool captureSwitch = true)
    {
        state.PreviousFrame = state.Frame;
        state.Capture = captureSwitch ? MemberCarouselRules.EnterFlip(state.Member.Carousel, state.Runtime,
            frame.CanonicalPath, DateTimeOffset.UtcNow) : null;
        if (!await PersistCaptureAsync(state) || !Current(state, generation)) return;
        state.NextFrame = frame;
        ApplyAnimationPreference();
        // Menu-only requests publish the committed frame immediately; invisible
        // wall regions do not run an animation clock.
        if (state.PreviousFrame is null || !_animationsEnabled || !IsPresented(state.Member.Id))
        {
            FinishFlip(state);
            return;
        }
        // A separate draw is independent of ImageCarouselSequence and its persisted queue.
        state.Effect = (MemberTransitionEffect)_effectRandom.Next(1, 9);
        state.PartitionOrdinals = PartitionTransitionTiming.ShuffledOrdinals(
            state.Member is PuzzleMember puzzle ? puzzle.Partitions.Count : 1, _effectRandom);
        state.FlipStarted = Stopwatch.GetTimestamp();
        state.Progress = 0;
        state.Flipping = true;
        UpdateAnimationClock();
        Trace($"EnterFlip member={state.Member.Id} generation={generation} image={frame.CanonicalPath} effect={state.Effect} capture={captureSwitch}");
        Publish(state);
    }

    private void FinishFlip(State state)
    {
        state.Flipping = false;
        state.Frame = state.NextFrame ?? state.Frame;
        state.NextFrame = null;
        state.PreviousFrame = null;
        state.Effect = MemberTransitionEffect.None;
        state.PartitionOrdinals = null;
        state.Progress = 1;
        Trace($"CompleteFlip member={state.Member.Id} image={state.Frame?.CanonicalPath}");
        Publish(state);
        UpdateAnimationClock();
        QueueCheck(false);
    }

    private async Task<bool> PersistCaptureAsync(State state)
    {
        if (state.Capture is not { } capture) return true;
        var generation = state.Generation;
        string? error;
        state.Persisting = true;
        try { error = await _persist(state.Member.Id, capture.NextPersistedState,
            () => Current(state, generation) && ReferenceEquals(state.Capture, capture)); }
        catch (Exception ex) { error = ex.Message; }
        finally { state.Persisting = false; }
        if (!Current(state, generation) || !ReferenceEquals(state.Capture, capture)) return false;
        if (error is not null)
        {
            // A failed switch never survives into a later edit generation as a stale capture.
            state.Frame = state.PreviousFrame;
            state.PreviousFrame = null;
            state.NextFrame = null;
            state.Flipping = false;
            state.Progress = 1;
            state.Effect = MemberTransitionEffect.None;
            state.PartitionOrdinals = null;
            state.Capture = null;
            state.FrameLoadUnavailable = false;
            state.Runtime = new(true, 0, [], null);
            state.NeedsInitial = state.Frame is null || state.Member.Carousel?.LastSwitchUtc is null;
            Publish(state);
            UpdateAnimationClock();
            Trace($"PersistFailedReverted member={state.Member.Id}");
            _error(string.Format(ProductStrings.Get("Wall.PuzzlePersistFailed"), error));
            return false;
        }
        state.Member = state.Member with { Carousel = capture.NextPersistedState };
        // Both direct initial presentation and animated switches finish their pending
        // queue operation here. Keeping PendingImageId after the save suppresses every
        // later deadline in Evaluate, even though the captured image is already committed.
        state.Runtime = capture.Runtime;
        state.Capture = null;
        Trace($"Persisted member={state.Member.Id} image={capture.NextPersistedState.CurrentImageId} utc={capture.EnteredFlipUtc:O}");
        return true;
    }

    private (long Generation, CancellationToken Token) BeginRequest(State state, bool preparingCurrent = false)
    {
        state.PreparingCurrent = preparingCurrent;
        state.Cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var generation = ++state.Generation;
        Trace($"Request member={state.Member.Id} generation={generation}");
        return (generation, state.Cancellation.Token);
    }
    private bool Current(State state, long generation) => !_disposed && !_stopping && _preparationAllowed &&
        (state.PreparingCurrent || _gate == MemberCarouselGate.Ready &&
            (IsPresented(state.Member.Id) || state.ManualLoading || state.PreparedAutomaticSeries is not null)) &&
        state.Generation == generation && _states.TryGetValue(state.Member.Id, out var existing) &&
        ReferenceEquals(existing, state) && state.Cancellation?.IsCancellationRequested == false;
    private void EndRequest(State state, long generation)
    {
        if (state.Generation != generation) return;
        state.Cancellation?.Dispose();
        state.Cancellation = null;
        state.PreparingCurrent = false;
        state.ManualLoading = false;
        QueueCheck(false);
    }
    private void Cancel(State state)
    {
        // Gate changes can interrupt a load before a valid frame is ready. Keep that click queued.
        if (state.ManualLoading && !state.Flipping) state.PendingPages++;
        state.ManualLoading = false;
        state.Generation++;
        state.Cancellation?.Cancel();
        state.Cancellation?.Dispose();
        state.Cancellation = null;
        state.PreparingCurrent = false;
        state.Runtime = MemberCarouselRules.AbandonPending(state.Runtime);
    }

    private void ReleaseFrames(State state)
    {
        StopAnimatedImage(state);
        Cancel(state);
        ClearAutomaticDisplayVariants(state.AutomaticVariants);
        state.Frame = state.NextFrame = state.PreviousFrame = null;
        state.Capture = null;
        state.Flipping = false;
        state.Progress = 1;
        state.Effect = MemberTransitionEffect.None;
        state.PartitionOrdinals = null;
        state.PendingPages = 0;
        state.NeedsInitial = true;
        state.CurrentPrepared = false;
        Publish(state);
    }
    private void Fail(State state, Exception error)
    {
        state.FrameLoadUnavailable = state.Member.Images.Kind == MemberImageSourceKind.Folder;
        state.Runtime = MemberCarouselRules.AbandonPending(state.Runtime) with { Passive = true };
        _error(string.Format(ProductStrings.Get("Wall.PuzzleLoadFailed"), error.Message));
    }
    private static PuzzleFrame? VisibleFrame(State state) => state.Flipping && state.Progress >= 0.5
        ? state.NextFrame : state.Frame;
    private void Publish(State state)
    {
        FrameChanged?.Invoke(state.Member.Id, VisibleFrame(state), state.Progress);
        if (state.Member.Images.Kind == MemberImageSourceKind.Folder &&
            _recentFrames.TryGetValue(state.Member.Id, out var recent)) CheckRecentFrame(recent, state);
    }
    private static TimeSpan Earlier(TimeSpan? first, TimeSpan second) => first is { } value && value < second ? value : second;
    private static uint RandomIndex() => (uint)Random.Shared.Next();
    private static bool SameSource(MemberImageSource left, MemberImageSource right) => left.Kind == right.Kind &&
        StringComparer.OrdinalIgnoreCase.Equals(left.Path, right.Path) && left.Media == right.Media &&
        left.ResponsiveMode == right.ResponsiveMode && left.IconSource == right.IconSource &&
        MemberImageSource.VariantsEqual(left.AppearanceVariants, right.AppearanceVariants) &&
        left.ManagedGallery == right.ManagedGallery && AutomaticIconSeriesRules.SameSelectedFrame(left.IconSeries, right.IconSeries);
    private void Trace(string message)
    {
        if (!_trace && !AppLog.IsTraceEnabled("Phase3Puzzle")) return;
        AppLog.Trace("Phase3Puzzle", message);
        AppLog.Flush();
    }

    private void TraceResidentMemory()
    {
        if (!_trace) return;
        var memory = ResidentMemory;
        Trace($"Residency members={memory.Members} frames={memory.Frames} bitmaps={memory.Bitmaps} xamlBitmapBytes={memory.PixelBytes}");
    }

    internal bool HasPendingPresentationWork => _work.Any(task => !task.IsCompleted) ||
        _states.Values.Any(state => state.AnimatedImage?.HasPendingRead == true) ||
        _recentFrames.Values.Any(recent => recent.AnimatedImage?.HasPendingRead == true);

    private void TrackWork(Task task)
    {
        // Includes each request's generation checks, publishing and persisted flip,
        // not only the service task it awaited. All access is on the UI thread.
        _work.RemoveWhere(completed => completed.IsCompletedSuccessfully || completed.IsCanceled);
        _work.Add(task);
    }

    public Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();

    private async Task ShutdownCoreAsync()
    {
        StopRequests();
        try { await Task.WhenAll(_work); }
        catch (Exception ex) { AppLog.Warn("PuzzleShutdown", ex.Message); }
        finally { _work.Clear(); _lifetime.Dispose(); }
    }

    private void StopRequests()
    {
        if (_stopping) return;
        _stopping = true;
        _gate = MemberCarouselGate.Hidden;
        _editorGallery = null;
        _timer.Stop();
        _animationTimer.Stop();
        _animationClockRunning = false;
        _lifetime.Cancel();
        foreach (var recent in _recentFrames.Values)
        {
            StopAnimatedImage(recent);
            ClearAutomaticDisplayVariants(recent.AutomaticVariants);
        }
        _recentFrames.Clear();
        foreach (var state in _states.Values) ReleaseFrames(state);
        _automaticWave.Clear();
        _currentLoads.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        StopRequests();
        _disposed = true;
        if (_animationEventSubscribed && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            _uiSettings.AnimationsEnabledChanged -= OnAnimationsEnabledChanged;
        _states.Clear();
    }
}
