namespace TileWall.Core.Updates;

internal enum UpdateChannel { GitHub, MicrosoftStore }

internal sealed record UpdateNotice(UpdateChannel Channel, string? ReleaseTag = null);

internal static class UpdateCheck
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
    internal const string StorePackageFamily = "Ruozhi.TileWall_k0yb5fxbm3zce";

    internal static UpdateChannel? ChannelFor(bool hasPackageIdentity, bool storeSigned = false, string? familyName = null)
    {
        if (!hasPackageIdentity) return UpdateChannel.GitHub;
        return storeSigned && IsStoreMainPackage(familyName, isResourcePackage: false) ? UpdateChannel.MicrosoftStore : null;
    }

    private static bool IsStoreMainPackage(string? familyName, bool isResourcePackage) =>
        !isResourcePackage && string.Equals(familyName, StorePackageFamily, StringComparison.OrdinalIgnoreCase);

    internal static UpdateNotice? StoreNotice(IEnumerable<(string FamilyName, bool IsResourcePackage)> packages) =>
        packages.Any(package => IsStoreMainPackage(package.FamilyName, package.IsResourcePackage))
            ? new UpdateNotice(UpdateChannel.MicrosoftStore) : null;

    internal static async Task<UpdateNotice?> AfterDelayAsync(TimeSpan delay,
        Func<CancellationToken, Task<UpdateNotice?>> query, CancellationToken token)
    {
        await Task.Delay(delay, token);
        token.ThrowIfCancellationRequested();
        var notice = await query(token);
        token.ThrowIfCancellationRequested();
        return notice;
    }
}
