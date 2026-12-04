using TileWall.Core.Wall;
using TileWall.Graphics;

namespace TileWall.ApplicationModel;

internal sealed partial class PuzzlePresentationCoordinator
{
    private HashSet<string> _animationVisibleMembers = new(StringComparer.Ordinal);

    internal event Action<string, PuzzleFrame?>? AnimatedFrameChanged;

    internal PuzzleFrame? AnimatedFrameFor(string id) => _animationsEnabled &&
        _states.TryGetValue(id, out var state) ? state.AnimatedImage?.Current : null;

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
                state.AnimatedImage = new MemberImagePlayback(_dispatcher,
                    token => _images.OpenMemberAnimationAsync(member, width, height, ct: token),
                    frame => AnimatedFrameChanged?.Invoke(member.Id, frame));
            }
            state.AnimatedImage?.SetPlaying(playing);
        }
    }

    private void StopAnimatedImage(State state)
    {
        if (state.AnimatedImage is not { } playback) return;
        state.AnimatedImage = null;
        TrackWork(playback.StopAsync());
    }
}
