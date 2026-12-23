using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.Win32.SafeHandles;
using Windows.Graphics;

namespace TileWall.Shell.Interop;

// The lifetime owns all calls, including draining requests, on its dispatcher.
// Thread pool waits only post to that dispatcher and never call into the DLL.
internal sealed class SystemStartMenuInterception(DispatcherQueue dispatcher, Action<SystemStartMenuInterception.StartRequest> acceptRequest,
    Action explorerExited)
{
    private const string LibraryName = "TileWall.StartInterception.dll";
    private const int RequestCapacity = 1024; // StartInterception.cpp's shared request queue.
    private Session? _session;
    private bool _ownsNativeSession;
    private bool _stopping;
    private bool _enabled;
    private Task<uint>? _stopTask;

    internal bool IsAvailable { get; private set; }
    internal uint LastSupportStatus { get; private set; }

    private static bool CanLoadComponent =>
        RuntimeInformation.ProcessArchitecture == RuntimeInformation.OSArchitecture &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64 &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, LibraryName));

    internal bool RefreshAvailability()
    {
        var (available, status) = CheckSupport();
        LastSupportStatus = status;
        IsAvailable = available;
        return available;
    }

    private static (bool Available, uint Status) CheckSupport()
    {
        if (!CanLoadComponent) return (false, 50);
        try
        {
            var status = NativeGetSupportStatus();
            return (status == 0, status);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        { return (false, 50); }
    }

    internal bool IsActive => _enabled && !_stopping;

    internal async Task PrepareAsync()
    {
        if (!CanLoadComponent) throw new Win32Exception(50);
        if (_ownsNativeSession) await StopAsync();

        var (error, notify, exit) = await Task.Run(() =>
        {
            var status = NativePrepare(out var notifyEvent, out var explorerExitEvent);
            return (status, notifyEvent, explorerExitEvent);
        });
        // A failed handshake can leave a hook awaiting removal on the Explorer thread.
        _ownsNativeSession = true;
        try
        {
            ThrowIfFailed(error);
            var session = new Session(notify, exit);
            _session = session;
            session.RequestWait = ThreadPool.RegisterWaitForSingleObject(session.Notify, (_, _) =>
            {
                if (Interlocked.Exchange(ref session.RequestQueued, 1) == 0)
                    dispatcher.TryEnqueue(() => Drain(session));
            }, null, Timeout.Infinite, executeOnlyOnce: false);
            session.ExitWait = ThreadPool.RegisterWaitForSingleObject(session.Explorer, (_, _) =>
                dispatcher.TryEnqueue(() => ExplorerExited(session)), null, Timeout.Infinite, executeOnlyOnce: true);
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    internal void Enable()
    {
        ThrowIfFailed(NativeEnable());
        _enabled = true;
    }

    internal async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_ownsNativeSession) return;
        if (_stopTask is not { IsCompleted: false })
        {
            cancellationToken.ThrowIfCancellationRequested();
            _stopTask = StopCoreAsync();
        }
        ThrowIfFailed(await _stopTask.WaitAsync(cancellationToken));
    }

    private async Task<uint> StopCoreAsync()
    {
        _stopping = true;
        try
        {
            var pending = new StartRequest[RequestCapacity];
            var (error, count) = await Task.Run(() =>
            {
                var status = NativeStop(pending, pending.Length, out var remaining);
                return (status, remaining);
            });
            // Native closes admission before waiting for removal. A failed
            // removal retains the owner so a later Stop can complete it.
            _enabled = false;
            if (error != 0) return error;
            _session?.Dispose();
            _session = null;
            _ownsNativeSession = false;
            for (var index = 0; index < count; index++) acceptRequest(pending[index]);
            return 0;
        }
        finally { _stopping = false; }
    }

    private void Drain(Session session)
    {
        Interlocked.Exchange(ref session.RequestQueued, 0);
        if (!_stopping && IsActive && ReferenceEquals(session, _session))
            while (NativeTakeRequest(out var request)) acceptRequest(request);
    }

    private void ExplorerExited(Session session)
    {
        if (!ReferenceEquals(session, _session)) return;
        Drain(session);
        if (!IsActive) return;
        _enabled = false;
        explorerExited();
    }

    private static void ThrowIfFailed(uint status)
    {
        if (status != 0) throw new Win32Exception(unchecked((int)status));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct StartRequest(int X, int Y, int HasPoint, nint ClickTray, long PressedAt)
    {
        internal PointInt32? Point => HasPoint != 0 ? new(X, Y) : null;
    }

    private sealed class Session(nint notify, nint explorer) : IDisposable
    {
        internal readonly WaitHandle Notify = new NativeWaitHandle(notify);
        internal readonly WaitHandle Explorer = new NativeWaitHandle(explorer);
        internal RegisteredWaitHandle? RequestWait;
        internal RegisteredWaitHandle? ExitWait;
        internal int RequestQueued;

        public void Dispose()
        {
            RequestWait?.Unregister(null);
            ExitWait?.Unregister(null);
            Notify.Dispose();
            Explorer.Dispose();
        }
    }

    private sealed class NativeWaitHandle : WaitHandle
    {
        internal NativeWaitHandle(nint handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    [DllImport(LibraryName, EntryPoint = "TWStartGetSupportStatus", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern uint NativeGetSupportStatus();

    [DllImport(LibraryName, EntryPoint = "TWStartPrepare", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern uint NativePrepare(out nint notifyEvent, out nint explorerExitEvent);

    [DllImport(LibraryName, EntryPoint = "TWStartEnable", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern uint NativeEnable();

    [DllImport(LibraryName, EntryPoint = "TWStartTakeRequest", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeTakeRequest(out StartRequest request);

    [DllImport(LibraryName, EntryPoint = "TWStartStop", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern uint NativeStop([Out] StartRequest[] pending, int capacity, out int pendingCount);
}
