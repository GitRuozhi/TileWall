namespace TileWall.Core.Wall;

/// <summary>A local permission to refresh one automatic icon, not a launch instruction.</summary>
public sealed record FollowedIconSource(FollowedIconKind Kind, string Source)
{
    public string? Resource { get; init; }
    public int? ResourceIndex { get; init; }
    public string? BackingFiles { get; init; }
    public string? Observation { get; init; }

    internal bool IsValid() => Enum.IsDefined(Kind) && Source is { Length: > 0 and <= 32768 } &&
        Resource is not { Length: > 32768 } && BackingFiles is not { Length: > 65536 } &&
        Observation is null or { Length: 64 } &&
        (Kind == FollowedIconKind.Package
            ? Source.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase)
            : Path.IsPathFullyQualified(Source));
}

public enum FollowedIconKind { Executable, Shortcut, Resource, Package }
