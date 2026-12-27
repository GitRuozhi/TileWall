using System.Runtime.InteropServices;

namespace TileWall.Shell;

internal readonly record struct WindowsUpdateState(bool RebootRequired)
{
    public bool HasUpdates => RebootRequired;
}

/// <summary>
/// Read-only Windows Update reboot-required query for the sidebar power-menu badge.
/// Only reports pending updates that require a restart; completed results are not cached.
/// Simultaneous sidebars share only an in-flight query.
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
            try { completion.SetResult(new(QueryRebootRequired())); }
            catch (Exception) { completion.SetResult(new(false)); }
        })
        { IsBackground = true, Name = "TileWall Windows Update probe" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static bool QueryRebootRequired()
    {
        dynamic info = Create("Microsoft.Update.SystemInfo");
        try { return (bool)info.RebootRequired; }
        finally { Release((object)info); }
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
