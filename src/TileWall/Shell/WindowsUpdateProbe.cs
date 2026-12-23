using System.Runtime.InteropServices;

namespace TileWall.Shell;

internal readonly record struct WindowsUpdateState(bool RebootRequired, int SoftwareUpdates)
{
    public bool HasUpdates => RebootRequired || SoftwareUpdates > 0;
}

/// <summary>
/// Read-only Windows Update query for the sidebar badge. Every wall-open probe asks
/// Windows Update online; completed results are not cached. Simultaneous sidebars
/// share only an in-flight query so they cannot start duplicate scans.
/// </summary>
internal static class WindowsUpdateProbe
{
    private static readonly object Gate = new();
    private static Task<WindowsUpdateState>? _inFlight;

    internal static Task<WindowsUpdateState> GetAsync()
    {
        lock (Gate)
        {
            if (_inFlight is { } running) return running;
            var query = Query();
            _inFlight = query;
            _ = ClearWhenCompletedAsync(query);
            return query;
        }
    }

    private static async Task ClearWhenCompletedAsync(Task<WindowsUpdateState> query)
    {
        try { await query.ConfigureAwait(false); }
        catch (Exception) { }
        lock (Gate)
        {
            if (ReferenceEquals(_inFlight, query)) _inFlight = null;
        }
    }

    private static Task<WindowsUpdateState> Query()
    {
        var completion = new TaskCompletionSource<WindowsUpdateState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(QueryCore()); }
            catch (Exception) { completion.SetResult(new(false, 0)); }
        })
        { IsBackground = true, Name = "TileWall Windows Update probe" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static WindowsUpdateState QueryCore()
    {
        var rebootRequired = false;
        try { rebootRequired = QueryRebootRequired(); }
        catch (Exception) { }

        var softwareUpdates = 0;
        try { softwareUpdates = QuerySoftwareUpdateCount(); }
        catch (Exception) { }

        return new(rebootRequired, softwareUpdates);
    }

    private static bool QueryRebootRequired()
    {
        dynamic info = Create("Microsoft.Update.SystemInfo");
        try { return (bool)info.RebootRequired; }
        finally { Release((object)info); }
    }

    private static int QuerySoftwareUpdateCount()
    {
        dynamic session = Create("Microsoft.Update.Session");
        object? searcher = null;
        object? result = null;
        try
        {
            searcher = session.CreateUpdateSearcher();
            dynamic search = searcher;
            search.Online = true;
            result = search.Search("IsInstalled=0 and IsHidden=0");
            dynamic found = result;
            dynamic updates = found.Updates;
            var total = (int)updates.Count;
            var count = 0;
            for (var i = 0; i < total; i++)
            {
                dynamic update = updates.Item(i);
                if ((int)update.Type == 1) count++; // Software; drivers do not raise the badge.
            }
            return count;
        }
        finally
        {
            Release(result);
            Release(searcher);
            Release((object)session);
        }
    }

    private static object Create(string progId)
    {
        var type = Type.GetTypeFromProgID(progId, throwOnError: true)
            ?? throw new InvalidOperationException($"{progId} is unavailable.");
        return Activator.CreateInstance(type)
            ?? throw new InvalidOperationException($"{progId} could not be created.");
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }
}
