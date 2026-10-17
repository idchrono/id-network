namespace IdNet.Client.App;

/// <summary>plan windows-client-real-service: the one-shot gate behind the client's graceful shutdown — the external
/// stop token (SCM STOP/PRESHUTDOWN) and a console signal can both fire, and whichever arrives first must run the
/// teardown exactly once; every later claim is a no-op, never a double Engine.Shutdown / app.Dispose.</summary>
public sealed class ShutdownGuard
{
    private int _claimed; // Interlocked, not a bool: the two triggers race on different threads

    /// <summary>Claims the shutdown: true exactly once per guard instance, false on every later call.</summary>
    public bool TryBegin() => Interlocked.Exchange(ref _claimed, 1) == 0;
}
