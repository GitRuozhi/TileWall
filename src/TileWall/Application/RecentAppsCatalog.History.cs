using System.Security.Principal;
using Microsoft.Win32;
using TileWall.Core.Shell;

namespace TileWall.ApplicationModel;

internal sealed partial class RecentAppsCatalog
{
    private static readonly TimeSpan EventQueryOverlap = TimeSpan.FromSeconds(2);
    private IReadOnlyList<MsiInstallCompletion> _msiHistory = [];
    private IReadOnlyList<AppxInstallCompletion> _appxHistory = [];
    private DateTimeOffset? _msiHistoryThrough, _appxHistoryThrough;

    private void RefreshInstallHistory(DateTimeOffset now, bool refreshAppx, CancellationToken token)
    {
        ReadInstallHistory(ref _msiHistory, ref _msiHistoryThrough, now, MsiInstallHistory.Read,
            static item => item.CompletedAt, "MSI", token);
        if (refreshAppx)
            ReadInstallHistory(ref _appxHistory, ref _appxHistoryThrough, now, AppxInstallHistory.Read,
                static item => item.CompletedAt, "AppX", token);
    }

    private static void ReadInstallHistory<T>(ref IReadOnlyList<T> retained, ref DateTimeOffset? through,
        DateTimeOffset now, Func<DateTimeOffset, DateTimeOffset, CancellationToken, IReadOnlyList<T>> read,
        Func<T, DateTimeOffset> completedAt, string source, CancellationToken token)
    {
        var cutoff = now - Retention;
        var since = through is { } last && last <= now && last - EventQueryOverlap > cutoff
            ? last - EventQueryOverlap : cutoff;
        try
        {
            token.ThrowIfCancellationRequested();
            var incoming = read(since, now, token);
            token.ThrowIfCancellationRequested();
            retained = retained.Concat(incoming).Where(item => completedAt(item) > cutoff && completedAt(item) <= now)
                .Distinct().ToArray();
            through = now;
        }
        catch (Exception ex) when (SourceReadFailure(ex))
        { AppLog.Warn("RecentApps", $"{source} install history deferred: {ex.GetType().Name}."); }
    }

    private DateTimeOffset? MsiCompletionTime(Registration product, IEnumerable<Registration> registrations)
    {
        if (_msiHistory.Count == 0 || product.ProductCode is not { } code ||
            ParseVersion(product.DisplayVersion) is not { } version) return null;
        var perUser = product.Root.Hive == RegistryHive.CurrentUser;
        using var identity = perUser ? WindowsIdentity.GetCurrent() : null;
        var userSid = identity?.User?.Value;
        DateTimeOffset? latest = null;
        foreach (var completion in _msiHistory)
        {
            if (perUser && (userSid is null || !IdentityComparer.Equals(completion.UserId, userSid))) continue;
            if (ParseVersion(completion.Version) != version) continue;
            if (completion.ProductCode is { } eventCode)
            {
                if (eventCode != code) continue;
            }
            else
            {
                if (!MatchesProduct(completion, product, version) || registrations.Any(other =>
                        other.ProductCode is not null && other.ProductCode != code && MatchesProduct(completion, other, version))) continue;
            }
            if (latest is null || completion.CompletedAt > latest) latest = completion.CompletedAt;
        }
        return latest;

        static bool MatchesProduct(MsiInstallCompletion completion, Registration registration, Version version) =>
            IdentityComparer.Equals(completion.ProductName, registration.DisplayName) &&
            !string.IsNullOrWhiteSpace(completion.Publisher) && IdentityComparer.Equals(completion.Publisher, registration.Publisher) &&
            ParseVersion(registration.DisplayVersion) == version;
    }
}
