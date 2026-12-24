using TileWall.Core.Imaging;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;
using TileWall.Graphics;

namespace TileWall.ApplicationModel;

internal sealed partial class PuzzlePresentationCoordinator
{
    private sealed class AutomaticDisplayVariant(AutomaticDisplayDemand demand)
    {
        public AutomaticDisplayDemand Demand { get; } = demand;
        public CancellationTokenSource? Request;
        public PuzzleFrame? Frame;
    }

    private sealed record AutomaticDisplayDemand(string Series, AutomaticIconFrame Basis, AutomaticIconFrame Native,
        int Width, int Height, bool Blur, bool ThemeDark);

    internal PuzzleFrame? WallFrameFor(string id, double scale) => _states.TryGetValue(id, out var state)
        ? AutomaticDisplayVariantFor(state.AutomaticVariants, scale, VisibleFrame(state)) : FrameFor(id);

    private static PuzzleFrame? AutomaticDisplayVariantFor(Dictionary<double, AutomaticDisplayVariant> variants,
        double scale, PuzzleFrame? shared) => shared is null ? null : variants.GetValueOrDefault(scale)?.Frame ?? shared;

    private void RefreshAutomaticDisplayVariants(WallMember member, PreparedAutomaticIconSeries? draft,
        PuzzleFrame? shared, Dictionary<double, AutomaticDisplayVariant> variants, int columns, int rows, Action frameChanged)
    {
        if (_activeDisplayScales.Count == 0) return;
        var series = member.Images.IconSeries ?? draft?.Series;
        if (series is null || shared?.AutomaticDisplayMedia is not { } displayMedia)
        {
            ClearAutomaticDisplayVariants(variants);
            return;
        }

        foreach (var scale in variants.Keys.Where(scale => !_activeDisplayScales.Contains(scale)).ToArray())
            if (variants.Remove(scale, out var removed)) removed.Request?.Cancel();
        if (!_visibleMembers.Contains(member.Id)) return;

        var effectiveDark = EffectiveThemeDark(member);
        var activeFrames = AutomaticIconSeriesRules.ActiveFrames(series, effectiveDark);
        var basis = activeFrames[AutomaticIconSeriesRules.ActiveSelectedFrame(series, effectiveDark)];
        foreach (var scale in _activeDisplayScales)
        {
            var (width, height) = PixelSizeFor(columns, rows, scale);
            var request = ImageDecodeSizing.ForSeries(series, width, height, member.ImageDisplay, effectiveDark);
            var native = activeFrames[request.FrameIndex];
            // A shared plane from the same native resolution already covers
            // the lower DPI. Only load again when the native selection differs.
            if (native.Media == displayMedia && shared.IsDarkTheme == effectiveDark)
            {
                if (variants.Remove(scale, out var redundant))
                {
                    redundant.Request?.Cancel();
                    if (redundant.Frame is not null) frameChanged();
                }
                continue;
            }

            var demand = new AutomaticDisplayDemand(series.Identity, basis, native, request.Width, request.Height,
                member.Visual.BackgroundMode == MemberBackgroundMode.Blur, effectiveDark);
            var previous = variants.GetValueOrDefault(scale);
            if (previous is not null)
            {
                if (previous.Demand == demand) continue;
                previous.Request?.Cancel();
            }
            var variant = new AutomaticDisplayVariant(demand) { Frame = previous?.Frame };
            variants[scale] = variant;
            TrackWork(PrepareAutomaticDisplayVariantAsync(member, draft, variants, scale, variant, width, height, frameChanged));
        }
    }

    private async Task PrepareAutomaticDisplayVariantAsync(WallMember member, PreparedAutomaticIconSeries? draft,
        Dictionary<double, AutomaticDisplayVariant> variants, double scale, AutomaticDisplayVariant variant,
        int width, int height, Action frameChanged)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        variant.Request = request;
        try
        {
            var result = await _images.PrepareMemberDisplayFrameAsync(member, null, width, height, null, draft, request.Token,
                darkTheme: variant.Demand.ThemeDark);
            if (_stopping || !_preparationAllowed || request.IsCancellationRequested ||
                !ReferenceEquals(variants.GetValueOrDefault(scale), variant) || result.Frame is null) return;
            variant.Frame = result.Frame;
            frameChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Warn("WallImageVariant", ex.GetType().Name); }
        finally { variant.Request = null; }
    }

    private static void ClearAutomaticDisplayVariants(Dictionary<double, AutomaticDisplayVariant> variants)
    {
        foreach (var variant in variants.Values) variant.Request?.Cancel();
        variants.Clear();
    }
}
