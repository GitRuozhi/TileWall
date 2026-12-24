using TileWall.Core.Wall;
using TileWall.Graphics;

namespace TileWall.ApplicationModel;

internal sealed partial class PuzzlePresentationCoordinator
{
    private HashSet<string> _animationVisibleMembers = new(StringComparer.Ordinal);

    internal event Action<string, PuzzleFrame?>? AnimatedFrameChanged;

    internal PuzzleFrame? AnimatedFrameFor(string id) => _animationsEnabled &&
        (_states.TryGetValue(id, out var state)
            ? state.AnimatedImage?.Current
            : _recentFrames.TryGetValue(id, out var recent) ? recent.AnimatedImage?.Current : null) is { } frame
        ? frame
        : null;

    private static bool MayBeAnimatedSingleImage(WallMember member)
    {
        if (member.Images.Kind != MemberImageSourceKind.Single) return false;
        var path = member.Images.Path ?? member.TargetInput;
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshAnimatedImages()
    {
        foreach (var state in _states.Values)
        {
            var member = state.Member;
            if (!_animationsEnabled)
            {
                var wasDisplayed = state.AnimatedImage?.Current is not null;
                StopAnimatedImage(state);
                if (wasDisplayed) AnimatedFrameChanged?.Invoke(member.Id, state.Frame);
                continue;
            }

            var playing = _preparationAllowed && _gate == MemberCarouselGate.Ready &&
                _animationVisibleMembers.Contains(member.Id);
            if (playing && state.AnimatedImage is null && state.CurrentPrepared && state.Frame is not null &&
                member.Images.Kind == MemberImageSourceKind.Single && ReadableSource(member))
            {
                var width = state.SourceWidth;
                var height = state.SourceHeight;
                var darkTheme = _themeDark;
                state.AnimatedImage = new MemberImagePlayback(_dispatcher,
                    token => _images.OpenMemberAnimationAsync(member, width, height, ct: token, darkTheme: darkTheme),
                    frame => AnimatedFrameChanged?.Invoke(member.Id, frame));
            }
            state.AnimatedImage?.SetPlaying(playing);
        }

        foreach (var recent in _recentFrames.Values)
        {
            var member = recent.Source;
            if (!_animationsEnabled)
            {
                var wasDisplayed = recent.AnimatedImage?.Current is not null;
                StopAnimatedImage(recent);
                if (wasDisplayed) AnimatedFrameChanged?.Invoke(member.Id, recent.Frame);
                continue;
            }

            var playing = _preparationAllowed && _gate == MemberCarouselGate.Ready &&
                _animationVisibleMembers.Contains(member.Id);
            if (playing && recent.AnimatedImage is null && recent.IsSeed && !recent.FallbackToAutomatic &&
                recent.Prepared && recent.Frame is not null && MayBeAnimatedSingleImage(member) &&
                ReadableSource(member))
            {
                var width = recent.Pixels.Width;
                var height = recent.Pixels.Height;
                var darkTheme = _themeDark;
                recent.AnimatedImage = new MemberImagePlayback(_dispatcher,
                    token => _images.OpenMemberAnimationAsync(member, width, height, ct: token, darkTheme: darkTheme),
                    frame => AnimatedFrameChanged?.Invoke(member.Id, frame));
            }
            recent.AnimatedImage?.SetPlaying(playing);
        }
    }

    private void StopAnimatedImage(State state)
    {
        if (state.AnimatedImage is not { } playback) return;
        state.AnimatedImage = null;
        TrackWork(playback.StopAsync());
    }

    private void StopAnimatedImage(RecentPresentation recent)
    {
        if (recent.AnimatedImage is not { } playback) return;
        recent.AnimatedImage = null;
        TrackWork(playback.StopAsync());
    }
}
