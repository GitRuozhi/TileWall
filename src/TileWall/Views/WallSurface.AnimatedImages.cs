using TileWall.Graphics;

namespace TileWall.Views;

public sealed partial class WallSurface
{
    internal Func<string, PuzzleFrame?>? ResolveAnimatedPuzzleFrame { get; set; }

    private PuzzleFrame? WallPuzzleFrameFor(string id) =>
        ResolveAnimatedPuzzleFrame?.Invoke(id) ?? ResolvePuzzleFrame?.Invoke(id);

    internal void PresentAnimatedPuzzleFrame(string id, PuzzleFrame? frame)
    {
        if (!_puzzles.TryGetValue(id, out var tile) ||
            _puzzleFrames.TryGetValue(id, out var previous) && ReferenceEquals(previous, frame)) return;
        tile.SetFrame(frame);
        _puzzleFrames[id] = frame;
    }
}
