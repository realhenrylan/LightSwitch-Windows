using System.Collections.Concurrent;
using System.IO.Pipes;

namespace LightSwitch.Core.Ipc;

/// <summary>
/// Full-duplex Named Pipe IPC client supporting correlated request/response calls
/// and asynchronous daemon push events over a single connection.
/// </summary>
public sealed class IpcClient : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(15);

    private readonly string _pipeName;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcEnvelope>> _pending = new();
    private readonly CancellationTokenSource _cts = new();

    private NamedPipeClientStream? _pipe;
    private Task? _readLoop;
    private int _disposed;
    private int _disconnectedNotified;

    public IpcClient(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? IpcProtocol.DefaultPipeName : pipeName;
    }

    public string PipeName => _pipeName;

    public bool IsConnected => _pipe is { IsConnected: true } && Volatile.Read(ref _disposed) == 0;

    public event Action<IpcEnvelope>? EventReceived;

    public event Action? Disconnected;

    public async Task ConnectAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(IpcClient));
        }

        if (_pipe is not null)
        {
            throw new InvalidOperationException("IpcClient is already connected.");
        }

        var pipe = new NamedPipeClientStream(
            ".",
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            var timeoutMs = timeout is { } t ? Math.Max(1, (int)Math.Ceiling(t.TotalMilliseconds)) : 2000;
            await pipe.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            _pipe = pipe;
            _readLoop = Task.Run(() => ReadLoopAsync(pipe, _cts.Token));
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    public async Task<IpcEnvelope> RequestAsync(
        IpcEnvelope request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(IpcClient));
        }

        var pipe = _pipe ?? throw new InvalidOperationException("IpcClient is not connected.");
        request.Kind = IpcKinds.Request;
        request.Id ??= Guid.NewGuid().ToString("N");

        var tcs = new TaskCompletionSource<IpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[request.Id] = tcs;

        try
        {
            var payload = IpcProtocol.SerializeLineBytes(request);
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || !pipe.IsConnected)
                {
                    throw new IOException("IPC pipe is disconnected.");
                }

                await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Client disposed concurrently during shutdown.
                }
            }

            return await tcs.Task.WaitAsync(timeout ?? DefaultRequestTimeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(request.Id, out _);
        }
    }

    public Task<IpcEnvelope> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(IpcEnvelope.CreateRequest(IpcMethods.GetSnapshot), cancellationToken: cancellationToken);

    public Task<IpcEnvelope> SaveSettingsAsync(
        AppSettings settings,
        bool evaluate = true,
        CancellationToken cancellationToken = default)
    {
        var req = IpcEnvelope.CreateRequest(IpcMethods.SaveSettings);
        req.Settings = settings.Clone();
        req.Evaluate = evaluate;
        return RequestAsync(req, cancellationToken: cancellationToken);
    }

    public Task<IpcEnvelope> ManualApplyAsync(bool light, CancellationToken cancellationToken = default)
    {
        var req = IpcEnvelope.CreateRequest(IpcMethods.ManualApply);
        req.Light = light;
        return RequestAsync(req, cancellationToken: cancellationToken);
    }

    public Task<IpcEnvelope> RestoreAutoAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(IpcEnvelope.CreateRequest(IpcMethods.RestoreAuto), cancellationToken: cancellationToken);

    public Task<IpcEnvelope> PreviewWallpaperAsync(bool light, CancellationToken cancellationToken = default)
    {
        var req = IpcEnvelope.CreateRequest(IpcMethods.PreviewWallpaper);
        req.Light = light;
        return RequestAsync(req, cancellationToken: cancellationToken);
    }

    public Task<IpcEnvelope> ExitDaemonAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(IpcEnvelope.CreateRequest(IpcMethods.ExitDaemon), TimeSpan.FromSeconds(5), cancellationToken);

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken cancellationToken)
    {
        try
        {
            var reader = new BoundedLineReader(pipe, IpcProtocol.MaxMessageBytes);

            while (!cancellationToken.IsCancellationRequested && pipe.IsConnected)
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
                    Log.Warn($"IPC client failed to parse message: {ex.Message}");
                    continue;
                }

                if (envelope is null)
                {
                    continue;
                }

                if (string.Equals(envelope.Kind, IpcKinds.Response, StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(envelope.Id) &&
                    _pending.TryRemove(envelope.Id, out var tcs))
                {
                    tcs.TrySetResult(envelope);
                }
                else if (string.Equals(envelope.Kind, IpcKinds.Event, StringComparison.Ordinal))
                {
                    try
                    {
                        EventReceived?.Invoke(envelope);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("IPC event handler failed", ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposing.
        }
        catch (IOException)
        {
            // Pipe broken/closed.
        }
        catch (ObjectDisposedException)
        {
            // Pipe disposed.
        }
        catch (Exception ex)
        {
            Log.Warn($"IPC client read loop error: {ex.Message}");
        }
        finally
        {
            FailAllPending();
            if (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _disconnectedNotified, 1) == 0)
            {
                try
                {
                    Disconnected?.Invoke();
                }
                catch (Exception ex)
                {
                    Log.Error("IPC disconnected handler failed", ex);
                }
            }
        }
    }

    private void FailAllPending()
    {
        foreach (var (id, tcs) in _pending)
        {
            if (_pending.TryRemove(id, out _))
            {
                tcs.TrySetException(new IOException("IPC connection closed."));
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

        FailAllPending();

        if (_pipe is not null)
        {
            try
            {
                _pipe.Dispose();
            }
            catch
            {
                // Ignore.
            }
        }

        if (_readLoop is not null)
        {
            try
            {
                await _readLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore.
            }
        }

        _cts.Dispose();
        _writeGate.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
