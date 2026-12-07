namespace AgentCue.App.Services;

internal static class SingleInstanceManager
{
    internal const string MutexName = @"Global\AgentCue.SingleInstance";
    internal const string FallbackMutexName = @"Local\AgentCue.SingleInstance";

    private static Mutex? _mutex;

    public static bool TryAcquire()
    {
        _mutex = Create();
        try
        {
            if (_mutex.WaitOne(0))
            {
                return true;
            }
        }
        catch (AbandonedMutexException)
        {
            return true;
        }

        _mutex.Dispose();
        _mutex = null;
        return false;
    }

    public static void Release()
    {
        var mutex = _mutex;
        _mutex = null;
        if (mutex is null)
        {
            return;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }
        finally
        {
            mutex.Dispose();
        }
    }

    private static Mutex Create()
    {
        try
        {
            return new Mutex(false, MutexName);
        }
        catch (UnauthorizedAccessException)
        {
            return new Mutex(false, FallbackMutexName);
        }
    }
}
