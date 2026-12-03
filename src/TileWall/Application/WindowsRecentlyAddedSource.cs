using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using TileWall.Core.Shell;
using TileWall.Shell.Interop;

namespace TileWall.ApplicationModel;

internal static class WindowsRecentlyAddedSource
{
    private const string LogCategory = "WindowsRecentlyAdded";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    internal static async Task<IReadOnlyList<NativeImportEntry>> ReadAsync(NativeImportCatalog catalog, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(ReadTimeout);
        var readToken = budget.Token;
        var read = Task.Run(() => Read(catalog, readToken), readToken);
        try
        {
            // A slow Shell or accessibility provider cannot hold up the welcome wall.
            return await read.WaitAsync(readToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            AppLog.Info(LogCategory, "Windows Start source timed out.");
            return [];
        }
    }

    private static IReadOnlyList<NativeImportEntry> Read(NativeImportCatalog catalog, CancellationToken token)
    {
        try
        {
            var snapshot = WindowsRecentlyAddedAutomation.Read(token);
            if (snapshot.Status != WindowsRecentlyAddedAutomation.ReadStatus.Observed)
            {
                AppLog.Info(LogCategory, $"Windows Start state={snapshot.Status}.");
                return [];
            }

            var ids = snapshot.ApplicationIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var applications = ShellItemCatalog.FindApplicationsById(ids, token);
            var entries = new List<NativeImportEntry>();
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in snapshot.ApplicationIds)
            {
                token.ThrowIfCancellationRequested();
                if (!applications.TryGetValue(id, out var item)) continue;
                try
                {
                    var entry = catalog.ObservePinnedApplication(item, token);
                    if (entry is not { Error: null, Identity: { } identity, TargetIsDirectory: false } ||
                        entry.Kind == NativeImportTarget.Shell && entry.NativeTarget is null ||
                        entry.Kind == NativeImportTarget.Shortcut && (entry.SourcePath is null || entry.Sha256 is null))
                        continue;
                    if (identities.Add(identity.Key)) entries.Add(entry);
                }
                catch (Exception error) when (SourceFailure(error)) { }
            }
            token.ThrowIfCancellationRequested();
            AppLog.Info(LogCategory, $"Windows Start state={snapshot.Status} items={snapshot.ItemCount} " +
                $"matchedIds={applications.Count} accepted={entries.Count}.");
            return entries.AsReadOnly();
        }
        catch (Exception error) when (SourceFailure(error))
        {
            AppLog.Info(LogCategory, $"Windows Start source unavailable ({error.GetType().Name}).");
            return [];
        }
    }

    private static bool SourceFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or COMException or InvalidCastException or Win32Exception or SecurityException;
}
