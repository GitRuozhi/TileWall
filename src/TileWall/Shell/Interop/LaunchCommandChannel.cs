using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using TileWall.ApplicationModel;
using TileWall.Core.Shell;

namespace TileWall.Shell.Interop;

/// <summary>Delivers one command at a time to the primary instance for this runtime scope.</summary>
internal sealed class LaunchCommandChannel : IDisposable
{
    private const byte ProtocolVersion = 1;
    private const int MaximumPayloadLength = 4096;
    private const int HeaderLength = 5;
    private const int PipeClosedBeforeAccept = unchecked((int)0x800700E8); // ERROR_NO_DATA
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReplyBudget = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan TransferBudget = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        AllowDuplicateProperties = false,
        IgnoreReadOnlyProperties = true,
        MaxDepth = 4,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly LaunchCommandResult Invalid = new(2, "Invalid TileWall launch request.");
    private static readonly LaunchCommandResult Unknown = new(4, "TileWall could not confirm the result of the launch request.");
    private sealed record Reply(int Code, string? Message = null);

    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _listener;
    private int _disposed;

    internal LaunchCommandChannel(string hostName, Func<LaunchCommand, Task<LaunchCommandResult>> handle)
    {
        var shutdown = _shutdown.Token;
        _listener = Task.Run(() => ListenAsync(hostName, handle, shutdown));
    }

    internal static async Task<LaunchCommandResult> SendAsync(string hostName, LaunchCommand command)
    {
        if (!command.IsValidForDelivery()) return Invalid;

        try
        {
            var (name, session) = ResolveEndpoint(hostName);
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, Options,
                TokenImpersonationLevel.Identification);
            using var connection = new CancellationTokenSource(ConnectBudget);
            await pipe.ConnectAsync(connection.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var actualSession) || actualSession != session)
                return Unknown;

            // Once writing starts, a timeout or disconnect can mean the command already ran.
            using var reply = new CancellationTokenSource(ReplyBudget);
            await WriteFrameAsync(pipe, command, reply.Token).ConfigureAwait(false);
            var result = await ReadFrameAsync<Reply>(pipe, reply.Token).ConfigureAwait(false);
            return result is { Code: >= 0 and <= 5 } ? new(result.Code, result.Message) : Unknown;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException
            or TimeoutException or JsonException or Win32Exception)
        {
            return Unknown;
        }
    }

    private static async Task ListenAsync(string hostName, Func<LaunchCommand, Task<LaunchCommandResult>> handle,
        CancellationToken shutdown)
    {
        try
        {
            var (name, session) = ResolveEndpoint(hostName);
            while (!shutdown.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, Options);
                try
                {
                    await ServeAsync(pipe, session, handle, shutdown).ConfigureAwait(false);
                }
                catch (IOException ex) when (ex.HResult == PipeClosedBeforeAccept)
                {
                    // A client may connect and exit before the server has posted its next accept.
                }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            AppLog.Warn("LaunchCommand", $"Launch command listener stopped: {ex.Message}");
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, uint session,
        Func<LaunchCommand, Task<LaunchCommandResult>> handle, CancellationToken shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(shutdown).ConfigureAwait(false);
            try
            {
                if (GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var actualSession) && actualSession == session)
                    await ReceiveAsync(pipe, handle, shutdown).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!shutdown.IsCancellationRequested) { }
            finally { pipe.Disconnect(); }
        }
    }

    private static async Task ReceiveAsync(NamedPipeServerStream pipe, Func<LaunchCommand, Task<LaunchCommandResult>> handle,
        CancellationToken shutdown)
    {
        LaunchCommand? command;
        using (var request = CancellationTokenSource.CreateLinkedTokenSource(shutdown))
        {
            request.CancelAfter(TransferBudget);
            try { command = await ReadFrameAsync<LaunchCommand>(pipe, request.Token).ConfigureAwait(false); }
            catch (JsonException) { command = null; }
        }

        shutdown.ThrowIfCancellationRequested();
        var result = command is not null && command.IsValidForDelivery()
            ? await InvokeHandlerAsync(handle, command).WaitAsync(shutdown).ConfigureAwait(false)
            : Invalid;

        using var reply = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        reply.CancelAfter(TransferBudget);
        await WriteFrameAsync(pipe, new Reply(result.Code, result.Message), reply.Token).ConfigureAwait(false);
        // The client closes after reading the reply. Keep the handle connected until then to
        // avoid discarding unread response bytes when the server starts its next connection.
        await pipe.ReadAsync(new byte[1], reply.Token).ConfigureAwait(false);
    }

    private static async Task<LaunchCommandResult> InvokeHandlerAsync(Func<LaunchCommand, Task<LaunchCommandResult>> handle,
        LaunchCommand command)
    {
        try { return await handle(command).ConfigureAwait(false); }
        catch (Exception ex)
        {
            AppLog.Warn("LaunchCommand", $"Launch command handler failed: {ex.Message}");
            return Unknown;
        }
    }

    private static async Task<T?> ReadFrameAsync<T>(PipeStream pipe, CancellationToken cancellation) where T : class
    {
        var header = new byte[HeaderLength];
        await pipe.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (header[0] != ProtocolVersion || length is < 1 or > MaximumPayloadLength)
            throw new JsonException("Invalid TileWall launch command frame.");

        var payload = new byte[length];
        await pipe.ReadExactlyAsync(payload, cancellation).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, JsonOptions);
    }

    private static async Task WriteFrameAsync<T>(PipeStream pipe, T value, CancellationToken cancellation)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (payload.Length > MaximumPayloadLength)
            throw new IOException("TileWall launch command frame is too large.");

        var header = new byte[HeaderLength];
        header[0] = ProtocolVersion;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), payload.Length);
        await pipe.WriteAsync(header, cancellation).ConfigureAwait(false);
        await pipe.WriteAsync(payload, cancellation).ConfigureAwait(false);
    }

    private static (string Name, uint Session) ResolveEndpoint(string hostName)
    {
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User?.Value ?? throw new IOException("The Windows user SID is unavailable.");
        using var process = Process.GetCurrentProcess();
        var session = (uint)process.SessionId;
        return (FormattableString.Invariant($"{hostName}.LaunchCommand.{sid}.{session}"), session);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        _ = _listener.ContinueWith(_ => _shutdown.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);
}
