using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LightSwitch.Core.Ipc;

/// <summary>
/// Multi-client Named Pipe server using CurrentUserOnly ACL isolation and
/// bounded UTF-8 newline-delimited JSON framing.
/// </summary>
public sealed partial class IpcServer : IAsyncDisposable, IDisposable
{
    private readonly string _pipeName;
    private readonly Func<IpcEnvelope, CancellationToken, Task<IpcEnvelope>> _requestHandler;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<long, ClientConnection> _clients = new();

    private long _nextClientId;
    private Task? _acceptLoop;
    private int _disposed;

    public IpcServer(Func<IpcEnvelope, CancellationToken, Task<IpcEnvelope>> requestHandler, string? pipeName = null)
    {
        _requestHandler = requestHandler ?? throw new ArgumentNullException(nameof(requestHandler));
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? IpcProtocol.DefaultPipeName : pipeName;
    }

    public string PipeName => _pipeName;

    public int ConnectedClientCount => _clients.Count;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(IpcServer));
        }

        _acceptLoop ??= Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public IReadOnlyList<uint> GetConnectedClientProcessIds()
    {
        var pids = new List<uint>(_clients.Count);
        foreach (var client in _clients.Values)
        {
            if (client.ClientProcessId != 0 && !pids.Contains(client.ClientProcessId))
            {
                pids.Add(client.ClientProcessId);
            }
        }

        return pids;
    }

    public async Task BroadcastAsync(IpcEnvelope evt, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || _clients.IsEmpty)
        {
            return;
        }

        var payload = IpcProtocol.SerializeLineBytes(evt);
        foreach (var (id, client) in _clients)
        {
            try
            {
                await client.SendBytesAsync(payload, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (_clients.TryRemove(id, out var dead))
                {
                    await dead.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    IpcProtocol.MaxServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                uint pid = 0;
                try
                {
                    if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out pid))
                    {
                        pid = 0;
                    }
                }
                catch
                {
                    pid = 0;
                }

                var id = Interlocked.Increment(ref _nextClientId);
                var connection = new ClientConnection(id, server, pid);
                server = null; // Ownership transferred to ClientConnection.

                _clients[id] = connection;
                _ = Task.Run(() => RunClientLoopAsync(connection, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                Log.Warn($"IPC accept error on '{_pipeName}': {ex.Message}");
                try
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task RunClientLoopAsync(ClientConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var reader = new BoundedLineReader(connection.Stream, IpcProtocol.MaxMessageBytes);

            while (!cancellationToken.IsCancellationRequested && connection.Stream.IsConnected)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                IpcEnvelope? envelope;
                try
                {
                    envelope = IpcProtocol.DeserializeLine(line);
                }
                catch (Exception ex)
                {
                    Log.Warn($"IPC server failed to parse message: {ex.Message}");
                    continue;
                }

                if (envelope is null || !string.Equals(envelope.Kind, IpcKinds.Request, StringComparison.Ordinal))
                {
                    continue;
                }

                IpcEnvelope response;
                try
                {
                    response = await _requestHandler(envelope, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"IPC request '{envelope.Method}' failed", ex);
                    response = IpcEnvelope.CreateResponse(envelope, ok: false, error: ex.Message);
                }

                response.Kind = IpcKinds.Response;
                response.Id ??= envelope.Id;
                response.Method ??= envelope.Method;

                var responseBytes = IpcProtocol.SerializeLineBytes(response);
                await connection.SendBytesAsync(responseBytes, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Server shutting down.
        }
        catch (IOException)
        {
            // Client disconnected.
        }
        catch (ObjectDisposedException)
        {
            // Pipe closed.
        }
        catch (Exception ex)
        {
            Log.Warn($"IPC client loop ended unexpectedly: {ex.Message}");
        }
        finally
        {
            if (_clients.TryRemove(connection.Id, out var removed))
            {
                await removed.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // Ignore.
        }

        foreach (var (id, client) in _clients)
        {
            if (_clients.TryRemove(id, out _))
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown wait timeout.
            }
        }

        _cts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    private sealed class ClientConnection : IAsyncDisposable
    {
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private int _disposed;

        public ClientConnection(long id, NamedPipeServerStream stream, uint clientProcessId)
        {
            Id = id;
            Stream = stream;
            ClientProcessId = clientProcessId;
        }

        public long Id { get; }

        public NamedPipeServerStream Stream { get; }

        public uint ClientProcessId { get; }

        public async Task SendBytesAsync(byte[] payload, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || !Stream.IsConnected)
                {
                    return;
                }

                await Stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Connection disposed concurrently during shutdown.
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }

            try
            {
                Stream.Dispose();
            }
            catch
            {
                // Ignore.
            }

            _writeGate.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
