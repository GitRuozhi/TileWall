using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.UI.Dispatching;
using Microsoft.Win32.SafeHandles;
using TileWall.Core.Configuration;
using TileWall.Core.Storage;
using Windows.Graphics;

namespace TileWall.Shell.Interop;

// The lifetime owns all calls, including draining requests, on its dispatcher.
// Thread pool waits only post to that dispatcher and never call into the DLL.
internal sealed class SystemStartMenuInterception(DispatcherQueue dispatcher, string dataRoot,
    Action<SystemStartMenuInterception.StartRequest> acceptRequest,
    Action explorerExited)
{
    private const string LibraryName = "TileWall.StartInterception.dll";
    private const string RuntimeDirectoryName = "Runtime";
    private const string StagingDirectoryName = "StartInterception";
    private const int RequestCapacity = 1024; // StartInterception.cpp's shared request queue.
    private readonly WallStoragePaths _paths = new(new LocalFileStore(), dataRoot);
    private LoadedLibrary? _stagedLibrary;
    private Session? _session;
    private bool _ownsNativeSession;
    private bool _stopping;
    private bool _enabled;
    private Task<uint>? _stopTask;

    internal bool IsAvailable { get; private set; }
    internal uint LastSupportStatus { get; private set; }

    private static string SourceLibraryPath => Path.Combine(AppContext.BaseDirectory, LibraryName);

    private static bool CanLoadComponent =>
        RuntimeInformation.ProcessArchitecture == RuntimeInformation.OSArchitecture &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64 &&
        File.Exists(SourceLibraryPath);

    internal bool RefreshAvailability()
    {
        var (available, status) = CheckSupport();
        LastSupportStatus = status;
        IsAvailable = available;
        return available;
    }

    private (bool Available, uint Status) CheckSupport()
    {
        if (!CanLoadComponent) return (false, 50);
        try
        {
            if (_stagedLibrary is { } activeLibrary)
            {
                var activeStatus = activeLibrary.GetSupportStatus();
                return (activeStatus == 0, activeStatus);
            }

            // Probe directly from the install directory so turning the feature off never writes to Runtime/.
            using var probeLibrary = LoadedLibrary.Load(SourceLibraryPath);
            var status = probeLibrary.GetSupportStatus();
            return (status == 0, status);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
        { return (false, 50); }
    }

    internal bool IsActive => _enabled && !_stopping;

    internal async Task PrepareAsync()
    {
        if (!CanLoadComponent) throw new Win32Exception(50);
        if (_ownsNativeSession) await StopAsync();

        var (library, error, notify, exit) = await Task.Run(() =>
        {
            var stagedPath = StageLibrary();
            var loaded = LoadedLibrary.Load(stagedPath);
            try
            {
                var status = loaded.Prepare(out var notifyEvent, out var explorerExitEvent);
                return (loaded, status, notifyEvent, explorerExitEvent);
            }
            catch
            {
                loaded.Dispose();
                throw;
            }
        });
        // A failed handshake can leave a hook awaiting removal on the Explorer thread.
        _stagedLibrary = library;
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
        if (_stagedLibrary is not { } library) throw new Win32Exception(5023); // ERROR_INVALID_STATE
        ThrowIfFailed(library.Enable());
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
            var library = _stagedLibrary;
            if (library is null)
            {
                _enabled = false;
                _session?.Dispose();
                _session = null;
                _ownsNativeSession = false;
                return 0;
            }

            var pending = new StartRequest[RequestCapacity];
            var (error, count) = await Task.Run(() =>
            {
                var status = library.Stop(pending, pending.Length, out var remaining);
                return (status, remaining);
            });
            // Native closes admission before waiting for removal. A failed
            // removal retains the owner and loaded DLL so a later Stop can complete it.
            _enabled = false;
            if (error != 0) return error;
            _session?.Dispose();
            _session = null;
            _ownsNativeSession = false;
            _stagedLibrary = null;
            library.Dispose();
            for (var index = 0; index < count; index++) acceptRequest(pending[index]);
            return 0;
        }
        finally { _stopping = false; }
    }

    private string StageLibrary()
    {
        var sourceBytes = File.ReadAllBytes(SourceLibraryPath);
        var hashPrefix = Convert.ToHexStringLower(SHA256.HashData(sourceBytes))[..16];

        var runtimeRoot = _paths.Under(RuntimeDirectoryName);
        EnsureDirectory(runtimeRoot);
        var stagingRoot = _paths.Under(RuntimeDirectoryName, StagingDirectoryName);
        EnsureDirectory(stagingRoot);
        var versionDirectory = _paths.Under(RuntimeDirectoryName, StagingDirectoryName, hashPrefix);
        EnsureDirectory(versionDirectory);

        var targetPath = _paths.Under(RuntimeDirectoryName, StagingDirectoryName, hashPrefix, LibraryName);
        _paths.Guard(targetPath);

        if (!HasIdenticalFile(targetPath, sourceBytes))
        {
            var tempPath = _paths.Under(RuntimeDirectoryName, StagingDirectoryName, hashPrefix,
                $"{LibraryName}.{Guid.NewGuid():N}.tmp");
            _paths.Guard(tempPath);
            try
            {
                File.WriteAllBytes(tempPath, sourceBytes);
                _paths.Guard(tempPath);
                _paths.Guard(targetPath);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        CleanupStaleCopies(stagingRoot, hashPrefix);
        return targetPath;
    }

    private void EnsureDirectory(string path)
    {
        _paths.Guard(path);
        Directory.CreateDirectory(path);
        _paths.Guard(path);
    }

    private bool HasIdenticalFile(string path, byte[] expectedBytes)
    {
        _paths.Guard(path);
        if (!File.Exists(path)) return false;
        try
        {
            var existing = File.ReadAllBytes(path);
            return existing.AsSpan().SequenceEqual(expectedBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void CleanupStaleCopies(string stagingRoot, string activeHashPrefix)
    {
        try
        {
            _paths.Guard(stagingRoot);
            foreach (var file in Directory.EnumerateFiles(stagingRoot))
            {
                try { _paths.Guard(file); File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var directory in Directory.EnumerateDirectories(stagingRoot))
            {
                var name = Path.GetFileName(directory);
                if (string.Equals(name, activeHashPrefix, StringComparison.Ordinal)) continue;
                try { DeleteDirectorySafely(directory); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void DeleteDirectorySafely(string directory)
    {
        _paths.Guard(directory);
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            _paths.Guard(file);
            File.Delete(file);
        }
        foreach (var child in Directory.EnumerateDirectories(directory))
            DeleteDirectorySafely(child);
        _paths.Guard(directory);
        Directory.Delete(directory);
    }

    private void Drain(Session session)
    {
        Interlocked.Exchange(ref session.RequestQueued, 0);
        if (!_stopping && IsActive && ReferenceEquals(session, _session) && _stagedLibrary is { } library)
            while (library.TakeRequest(out var request)) acceptRequest(request);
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

    private sealed class LoadedLibrary : IDisposable
    {
        private nint _handle;
        private readonly GetSupportStatusDelegate _getSupportStatus;
        private readonly PrepareDelegate _prepare;
        private readonly EnableDelegate _enable;
        private readonly TakeRequestDelegate _takeRequest;
        private readonly StopDelegate _stop;

        private LoadedLibrary(nint handle)
        {
            _handle = handle;
            _getSupportStatus = Export<GetSupportStatusDelegate>(handle, "TWStartGetSupportStatus");
            _prepare = Export<PrepareDelegate>(handle, "TWStartPrepare");
            _enable = Export<EnableDelegate>(handle, "TWStartEnable");
            _takeRequest = Export<TakeRequestDelegate>(handle, "TWStartTakeRequest");
            _stop = Export<StopDelegate>(handle, "TWStartStop");
        }

        internal static LoadedLibrary Load(string fullPath)
        {
            var handle = NativeLibrary.Load(fullPath);
            try { return new LoadedLibrary(handle); }
            catch
            {
                NativeLibrary.Free(handle);
                throw;
            }
        }

        internal uint GetSupportStatus() => _getSupportStatus();
        internal uint Prepare(out nint notifyEvent, out nint explorerExitEvent) => _prepare(out notifyEvent, out explorerExitEvent);
        internal uint Enable() => _enable();
        internal bool TakeRequest(out StartRequest request) => _takeRequest(out request);
        internal uint Stop(StartRequest[] pending, int capacity, out int pendingCount) => _stop(pending, capacity, out pendingCount);

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _handle, 0);
            if (handle != 0) NativeLibrary.Free(handle);
        }

        private static T Export<T>(nint handle, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint GetSupportStatusDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint PrepareDelegate(out nint notifyEvent, out nint explorerExitEvent);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint EnableDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private delegate bool TakeRequestDelegate(out StartRequest request);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint StopDelegate([Out] StartRequest[] pending, int capacity, out int pendingCount);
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
}
