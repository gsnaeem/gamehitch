namespace GameBench.Platform;

/// <summary>One GameBench window per Windows session. Only the normal UI launch uses this: headless modes (the elevated
/// capture helper is the same exe) never do.</summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle activate) { _mutex = mutex; _activate = activate; }

    /// <summary>Returns null when another instance is running, after asking it to come to the front.</summary>
    /// <param name="beforeSignal">Lets the caller hand over its right to take the foreground.</param>
    public static SingleInstance? TryAcquire(string name = "GameBench", Action? beforeSignal = null)
    {
        try
        {
            // the event comes first, so a signal sent before the first instance listens is kept
            var activate = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.activate");
            var mutex = new Mutex(false, $@"Local\{name}.instance", out bool first);
            if (first) return new SingleInstance(mutex, activate);
            beforeSignal?.Invoke();
            activate.Set();
            mutex.Dispose(); activate.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException) { return null; }      // it is running elevated: we may not even signal it
    }

    /// <summary>Calls <paramref name="activate"/> (on a pool thread) every time another launch asks for the window.</summary>
    public void Listen(Action activate) =>
        _wait ??= ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => activate(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose() { _wait?.Unregister(null); _activate.Dispose(); _mutex.Dispose(); }
}

/// <summary>Runs the app's shutdown once, however many times the window is closed, and always ends in exit: an exception or a
/// hang must not leave a disabled window behind.</summary>
public sealed class ShutdownGate
{
    private bool _started;
    /// <summary>Shutdown has finished: the window may close.</summary>
    public bool Done { get; private set; }

    public async Task RunAsync(Func<Task> shutdown, Action exit, Action<Exception> error, TimeSpan timeout)
    {
        if (_started) return;
        _started = true;
        try { await shutdown().WaitAsync(timeout); }
        catch (Exception ex) { try { error(ex); } catch { } }
        finally { Done = true; exit(); }
    }
}
