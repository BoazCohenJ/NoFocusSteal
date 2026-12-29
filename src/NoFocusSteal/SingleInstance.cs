using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace NoFocusSteal;

/// <summary>
/// Makes sure only one copy runs per session. Plain named objects created by a copy running as administrator
/// can't be opened by a normal one, which would crash it at startup; these grant the user access either way.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private Mutex _mutex;
    private EventWaitHandle _show;

    /// <summary>This is the only copy.</summary>
    public bool IsFirst { get; private set; }

    /// <summary>Another copy is running and won't let this one talk to it (an older version, as administrator).</summary>
    public bool Unreachable { get; private set; }

    public static SingleInstance Acquire(string mutexName, string eventName)
    {
        var s = new SingleInstance();
        try
        {
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
            var mutexRights = new MutexSecurity();
            mutexRights.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
            s._mutex = new Mutex(true, mutexName, out bool first, mutexRights);
            var eventRights = new EventWaitHandleSecurity();
            eventRights.AddAccessRule(new EventWaitHandleAccessRule(user, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            s._show = new EventWaitHandle(false, EventResetMode.AutoReset, eventName, out _, eventRights);
            s.IsFirst = first;
        }
        catch (UnauthorizedAccessException)
        {
            s.Unreachable = true;
        }
        return s;
    }

    /// <summary>Asks the running copy to show its window.</summary>
    public void SignalShow() => _show?.Set();

    /// <summary>Calls <paramref name="show"/> on a background thread whenever another copy is started.</summary>
    public void Listen(Action show)
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (_show.WaitOne()) show();
            }
            catch (Exception)
            {
                // Shutting down.
            }
        }) { IsBackground = true };
        thread.Start();
    }

    public void Dispose()
    {
        _show?.Dispose();
        _mutex?.Dispose();
    }
}
