using System.Collections.Concurrent;
using LightSwitch.Core;

namespace LightSwitch.Daemon;

/// <summary>
/// Marshals background callbacks (IPC requests, Night Light registry watcher)
/// onto the STA Win32 message-loop thread without WinUI DispatcherQueue.
/// </summary>
internal sealed class Win32Dispatcher
{
    private readonly int _threadId;
    private readonly IntPtr _hwnd;
    private readonly ConcurrentQueue<Action> _queue = new();

    public Win32Dispatcher(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            throw new ArgumentException("Dispatcher requires a valid window handle.", nameof(hwnd));
        }

        _threadId = Environment.CurrentManagedThreadId;
        _hwnd = hwnd;
    }

    public bool HasThreadAccess => Environment.CurrentManagedThreadId == _threadId;

    public void Post(Action action)
    {
        _queue.Enqueue(action);
        NativeMethods.PostMessageW(_hwnd, NativeMethods.MsgDispatch, IntPtr.Zero, IntPtr.Zero);
    }

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        if (HasThreadAccess)
        {
            return Task.FromResult(func());
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    public void Drain()
    {
        while (_queue.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error("Dispatcher callback failed", ex);
            }
        }
    }
}
