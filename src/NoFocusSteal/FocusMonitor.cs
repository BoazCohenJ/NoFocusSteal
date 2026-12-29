using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace NoFocusSteal;

/// <summary>
/// Listens for foreground-window changes, decides whether each one was asked for, and hands focus back to
/// your window when it wasn't. Everything happens from this process through public Win32 APIs: no DLL
/// injection and no API hooking in other programs.
/// </summary>
internal sealed class FocusMonitor : IDisposable
{
    // Input and focus events are stamped by a clock that ticks every ~16 ms, so allow that much slack
    // when asking whether an input came before a focus change.
    private const int ClockSlackMs = 20;
    // An app that grabs focus back this fast is fighting us in a loop; leave it alone for a while rather
    // than ping-pong. A window that grabs focus every second or two stays blocked.
    private const int FightLimit = 20;
    private const int FightWindowMs = 3000;
    private const int FightPauseMs = 60000;

    private readonly Settings _settings;
    private readonly FocusLog _log;
    private readonly InputTracker _input;
    private readonly Native.WinEventDelegate _callback;
    private readonly Queue<Pending> _pending = new();
    private bool _draining, _retry;
    // The window we're still trying to take focus back from, and how many tries that has taken. Our own retries
    // aren't new grabs: they must not make an app look like it's fighting back, or fill the log.
    private const int RetryLimit = 40;
    private IntPtr _retryHwnd;
    private int _retries;

    // Windows doesn't always announce a foreground change. An app that steals by borrowing your window's input
    // connection (AttachThreadInput) can take over with no EVENT_SYSTEM_FOREGROUND at all, or finish taking
    // over after the announcement, when asking "who's in front?" still named your window. So also check the
    // foreground window on every keyboard-focus change and about 60 times a second, and judge any change
    // nobody announced like an announced one.
    // While you're away from the keyboard and mouse there's nothing to protect, so check less often then; the first
    // input after that checks at once, before it is counted.
    private const int PollMs = 15, IdlePollMs = 100, IdleAfterMs = 5000;
    private readonly Timer _pollTimer = new() { Interval = PollMs };
    private readonly Native.WinEventDelegate _focusCallback;
    private IntPtr _focusHook;
    private IntPtr _lastSeenForeground;
    // The last window that was judged and when that was finished. One change is often noticed twice, by checking and
    // by its announcement, and the second notice can come in while the first is still being handled.
    private IntPtr _judgedHwnd;
    private int _judgedAt;
    private int _lastInputAt;
    // When we last sent a key of our own; it shows up in the system's last-input time before we see it arrive.
    private int? _ownKeyAt;
    private readonly BurstCollapser _bursts = new();
    private readonly Dictionary<string, List<int>> _recentBlocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _pausedAt = new(StringComparer.OrdinalIgnoreCase);
    // When each kind of window last grabbed focus uninvited; those get no benefit of the doubt after your clicks.
    private readonly Dictionary<string, int> _lastMisbehaved = new(StringComparer.OrdinalIgnoreCase);
    // The Windows 11 input-method bug fires on every click, so log it at most once a minute.
    private const int BogusLogIntervalMs = 60000;
    private int? _lastBogusLogged;
    private int _bogusSinceLogged;
    private const int OffenderMemoryMs = 10 * 60 * 1000;
    private readonly uint _ownPid = (uint)Process.GetCurrentProcess().Id;
    private IntPtr _hook;
    private WindowInfo _tracked;

    private sealed class Pending
    {
        public WindowInfo Window;
        public int EventTime;
        public int LastInputInfo;
    }

    public FocusMonitor(Settings settings, FocusLog log)
    {
        _settings = settings;
        _log = log;
        _input = new InputTracker { TrustInjectedInput = settings.TrustInjectedInput };
        _callback = OnWinEvent;
        _focusCallback = (_, _, _, _, _, _, _) => CheckForeground();
        _input.Received += time =>
        {
            _lastInputAt = time;
            if (_pollTimer.Interval == PollMs) return;
            _pollTimer.Interval = PollMs;
            CheckForeground();
        };
        _pollTimer.Tick += (_, _) =>
        {
            CheckForeground();
            if (_pollTimer.Interval == PollMs && !FocusPolicy.Within(Environment.TickCount, _lastInputAt, IdleAfterMs))
                _pollTimer.Interval = IdlePollMs;
            foreach (var held in _bursts.Tick(Environment.TickCount)) _log.Add(held);
        };
    }

    public event Action<LogEntry> Blocked;

    public bool InputRegistered => _input.Registered;

    public void Start()
    {
        if (_settings.Policy.Mode != ProtectionMode.Off) Listen();
    }

    private void Listen()
    {
        _tracked = null;
        IntPtr fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            var info = WindowInfo.Capture(fg);
            if (!info.IsSystemUI) _tracked = info;
        }
        _hook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _callback, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
        _focusHook = Native.SetWinEventHook(Native.EVENT_OBJECT_FOCUS, Native.EVENT_OBJECT_FOCUS,
            IntPtr.Zero, _focusCallback, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
        _lastSeenForeground = fg;
        _judgedHwnd = IntPtr.Zero;
        _retryHwnd = IntPtr.Zero;
        _lastInputAt = Environment.TickCount;
        _pollTimer.Interval = PollMs;
        _input.Listen(true);
        _pollTimer.Start();
    }

    private void StopListening()
    {
        _pollTimer.Stop();
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
        if (_focusHook != IntPtr.Zero) Native.UnhookWinEvent(_focusHook);
        _focusHook = IntPtr.Zero;
        _input.Listen(false);
        foreach (var held in _bursts.Flush()) _log.Add(held);
    }

    /// <summary>Call after changing the settings. When protection is off, nothing is watched at all.</summary>
    public void ApplySettings()
    {
        _input.TrustInjectedInput = _settings.TrustInjectedInput;
        bool wanted = _settings.Policy.Mode != ProtectionMode.Off;
        if (wanted && !_pollTimer.Enabled) Listen();
        else if (!wanted && _pollTimer.Enabled) StopListening();
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == IntPtr.Zero || idObject != 0) return;
        Enqueue(hwnd, unchecked((int)time));
    }

    private void CheckForeground()
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _lastSeenForeground) return;
        _lastSeenForeground = fg;
        if (_tracked != null && fg == _tracked.Hwnd) return;
        Enqueue(fg, Environment.TickCount);
    }

    private void Enqueue(IntPtr hwnd, int time)
    {
        try
        {
            var lii = new Native.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(Native.LASTINPUTINFO)) };
            Native.GetLastInputInfo(ref lii);
            _pending.Enqueue(new Pending
            {
                Window = WindowInfo.Capture(hwnd),
                EventTime = time,
                LastInputInfo = unchecked((int)lii.dwTime),
            });
        }
        catch (Exception ex)
        {
            Trace.WriteLine("NoFocusSteal: capture failed: " + ex);
        }
        // Judge right away: every millisecond the thief keeps focus is a keystroke that may land in it.
        // Pumping pending input can deliver further focus events re-entrantly; those just join the queue.
        if (!_draining) Drain();
    }

    private void Drain()
    {
        _draining = true;
        try
        {
            _input.ProcessPending();
        }
        finally
        {
            _draining = false;
        }
        _draining = true;
        try
        {
            DrainQueue();
        }
        finally
        {
            _draining = false;
        }
    }

    private void DrainQueue()
    {
        while (_pending.Count > 0)
        {
            var p = _pending.Dequeue();
            try
            {
                // The change we just handled, noticed a second time. If the window is in front again, it's a new one.
                if (p.Window.Hwnd == _judgedHwnd && FocusPolicy.Elapsed(p.EventTime, _judgedAt) <= 0
                    && Native.GetForegroundWindow() != p.Window.Hwnd) continue;
                _retry = false;
                Evaluate(p);
                NoteJudged(p.Window.Hwnd);
                _judgedHwnd = _retry ? IntPtr.Zero : p.Window.Hwnd;
                _judgedAt = Environment.TickCount;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("NoFocusSteal: evaluate failed: " + ex);
            }
        }
    }

    /// <summary>
    /// Remembers the foreground window once it has been judged, so the next check doesn't judge (and log) the same
    /// change again. If something else is in front by now, it hasn't been judged yet and is left for that check.
    /// </summary>
    private void NoteJudged(IntPtr judged)
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (_retry) _lastSeenForeground = IntPtr.Zero;
        else if (fg == judged || (_tracked != null && fg == _tracked.Hwnd)) _lastSeenForeground = fg;
    }

    private void Evaluate(Pending p)
    {
        WindowInfo next = p.Window;
        bool retrying = _retryHwnd != IntPtr.Zero && next.Hwnd == _retryHwnd;
        _retryHwnd = IntPtr.Zero;
        if (!retrying) _retries = 0;
        if (_tracked != null && next.Hwnd == _tracked.Hwnd) return;

        // Input that Raw Input didn't report (touch, pen, some accessibility tools) still shows up in the
        // system-wide last-input time. Count it as a deliberate action rather than risk blocking the user.
        // Compare against input seen around that moment, not the latest input: mouse moves that arrive after
        // the switch (for example once an administrator app loses focus) mustn't hide a click we never saw.
        if (p.LastInputInfo != 0 && !(_ownKeyAt is int own && FocusPolicy.Within(p.EventTime, own, 200)) && !_input.SawInputNear(p.LastInputInfo))
            _input.AddIntent(p.LastInputInfo);

        PolicyOptions options = _settings.Policy;
        if (options.Mode == ProtectionMode.Off)
        {
            if (!next.IsSystemUI) _tracked = next;
            return;
        }

        WindowInfo prev = _tracked;
        var snapshot = new FocusSnapshot
        {
            EventTime = p.EventTime,
            NextIsOwnProcess = next.ProcessId == _ownPid,
            NextIsSystemUI = next.IsSystemUI,
            NextIsBogus = next.IsBogus,
            HasPrevious = prev != null,
            PreviousGone = prev != null && WindowInfo.IsGone(prev.Hwnd),
            SameProcess = prev != null && prev.ProcessId == next.ProcessId,
            OwnerRelated = prev != null && (next.RootOwner == prev.RootOwner || next.RootOwner == prev.Hwnd
                                            || prev.RootOwner == next.Hwnd),
            LastIntent = Latest(_input.LastIntentAtOrBefore(unchecked(p.EventTime + ClockSlackMs)),
                _input.LastClickAtOrBefore(unchecked(p.EventTime + ClockSlackMs), w => prev == null || !IsWindowOf(w, prev))),
            LastClickInPrevious = prev == null ? null
                : _input.LastClickAtOrBefore(unchecked(p.EventTime + ClockSlackMs), w => IsWindowOf(w, prev)),
            InputHiddenFromUs = prev != null && prev.Elevated && !WindowInfo.SelfElevated,
            NextIsRepeatOffender = _lastMisbehaved.TryGetValue(BehaviorKey(next), out int misbehaved)
                                   && FocusPolicy.Within(p.EventTime, misbehaved, OffenderMemoryMs),
            LastTyping = _input.LastTypingAtOrBefore(p.EventTime),
            FollowsMouse = FollowsMouse(next, p.EventTime),
            NextProcessStart = next.ProcessStartTick,
            Rule = _settings.RuleFor(next.ExeName, next.ClassName),
        };

        Decision decision = FocusPolicy.Decide(snapshot, options);
        var entry = new LogEntry
        {
            Time = DateTime.Now,
            Verdict = decision.Verdict,
            Reason = decision.Reason,
            Window = next,
            Previous = prev,
        };
        if (!next.Visible) entry.Note = "(invisible window)";

        if (decision.Verdict == Verdict.Blocked)
        {
            // Bogus windows don't fight back; they get focus once per click, so never back off from them.
            if (!next.IsBogus && IsPaused(BehaviorKey(next), p.EventTime))
            {
                entry.Verdict = Verdict.Unsolicited;
                entry.Note = Join(entry.Note, "(not blocked: this app kept fighting back, paused for a minute)");
                _tracked = next;
            }
            else
            {
                bool fighting = !next.IsBogus && (retrying ? GiveUp(BehaviorKey(next), p.EventTime) : CountBlock(BehaviorKey(next), p.EventTime));
                if (!TakeFocusBack(prev, next, out bool alreadyBack))
                {
                    if (next.Elevated && !WindowInfo.SelfElevated)
                    {
                        // Windows doesn't let a normal app take focus from an administrator one; stop trying.
                        entry.Note = Join(entry.Note,
                            "(couldn't take focus back from an administrator app; run NoFocusSteal as administrator to cover it)");
                        _tracked = next;
                    }
                    else
                    {
                        // Often the switch just hasn't registered yet. Keep your window as the one you're in and
                        // look at the foreground again on the next check, which retries if the thief is still there.
                        _retry = true;
                        _retryHwnd = next.Hwnd;
                    }
                }
                else if (alreadyBack && next.IsBogus)
                {
                    // Windows handed focus back before we could act: nothing was blocked, and the brief focus
                    // loss (flicker, FPS dip in games) already happened. Say so rather than claim a block.
                    entry.Verdict = Verdict.Unsolicited;
                    entry.Note = Join(entry.Note, "(Windows gave focus back by itself; this bug can only be logged, not prevented)");
                }
                if (fighting)
                    entry.Note = Join(entry.Note, "(it keeps fighting back; leaving it alone for a minute)");
                if (retrying && !fighting) return; // logged when it was first blocked
                Flash(next);
            }
        }
        else if (!next.IsSystemUI)
        {
            _tracked = next;
        }

        if (entry.Verdict != Verdict.Allowed && !next.IsBogus) _lastMisbehaved[BehaviorKey(next)] = p.EventTime;

        if (next.IsBogus)
        {
            if (_lastBogusLogged.HasValue && FocusPolicy.Within(p.EventTime, _lastBogusLogged.Value, BogusLogIntervalMs))
            {
                _bogusSinceLogged++;
                return;
            }
            if (_bogusSinceLogged > 0)
                entry.Note = Join(entry.Note, $"(and {_bogusSinceLogged} more times in the previous minute or so)");
            _lastBogusLogged = p.EventTime;
            _bogusSinceLogged = 0;
        }

        foreach (var ready in _bursts.Add(entry, BehaviorKey(next) + "|" + entry.Verdict, p.EventTime)) _log.Add(ready);
        if (entry.Verdict == Verdict.Blocked) Blocked?.Invoke(entry);
    }

    /// <summary>
    /// With Windows' "activate a window by hovering over it" (X-Mouse) turned on, pointing at a window is how
    /// you switch to it. Treat that as yours when the pointer moved shortly before and is over the new window.
    /// </summary>
    private bool FollowsMouse(WindowInfo next, int eventTime)
    {
        if (!Native.SystemParametersInfoBool(Native.SPI_GETACTIVEWINDOWTRACKING, 0, out bool tracking, 0) || !tracking)
            return false;
        Native.SystemParametersInfoUInt(Native.SPI_GETACTIVEWNDTRKTIMEOUT, 0, out uint delay, 0);
        int? lastMove = _input.LastMouseMoveAtOrBefore(eventTime);
        if (lastMove == null || FocusPolicy.Elapsed(eventTime, lastMove.Value) > (int)Math.Min(delay, 10000) + 1000)
            return false;
        if (!Native.GetCursorPos(out Native.POINT cursor)) return false;
        IntPtr under = Native.WindowFromPoint(cursor);
        if (under == IntPtr.Zero) return false;
        IntPtr root = Native.GetAncestor(under, Native.GA_ROOTOWNER);
        return root == next.RootOwner || root == next.Hwnd || under == next.Hwnd;
    }

    private bool TakeFocusBack(WindowInfo prev, WindowInfo thief, out bool alreadyBack)
    {
        alreadyBack = false;
        IntPtr current = Native.GetForegroundWindow();
        if (current == prev.Hwnd)
        {
            alreadyBack = true;
            return true;
        }
        // Something else has come forward since; its own event will be judged on its merits.
        if (current != IntPtr.Zero && current != thief.Hwnd && Native.IsWindowVisible(current)
            && Native.GetAncestor(current, Native.GA_ROOTOWNER) != thief.RootOwner)
            return true;

        return ForceForeground(prev.Hwnd);
    }

    private bool ForceForeground(IntPtr target)
    {
        IntPtr fg = Native.GetForegroundWindow();
        uint fgThread = fg == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(fg, out _);
        uint me = Native.GetCurrentThreadId();

        // Sharing input state with the thread that currently owns the foreground lets us move it.
        bool attached = fgThread != 0 && fgThread != me && Native.AttachThreadInput(me, fgThread, true);
        try
        {
            Native.BringWindowToTop(target);
            Native.SetForegroundWindow(target);
        }
        finally
        {
            if (attached) Native.AttachThreadInput(me, fgThread, false);
        }
        if (Native.GetForegroundWindow() == target) return true;

        // Fallback: Windows lets the process that produced the most recent input set the foreground.
        // Send a key that no program uses, then try again.
        _ownKeyAt = Environment.TickCount;
        var inputs = new[]
        {
            new Native.INPUT { type = Native.INPUT_KEYBOARD, u = { ki = { wVk = Native.VK_NOOP } } },
            new Native.INPUT { type = Native.INPUT_KEYBOARD, u = { ki = { wVk = Native.VK_NOOP, dwFlags = Native.KEYEVENTF_KEYUP } } },
        };
        Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
        Native.SetForegroundWindow(target);
        return Native.GetForegroundWindow() == target;
    }

    /// <summary>
    /// What "the same offender" means: the program plus its window class. Host processes such as explorer.exe
    /// own unrelated windows (desktop, folders, copy dialogs), and one misbehaving shouldn't taint the rest.
    /// </summary>
    internal static string BehaviorKey(WindowInfo w) => w.ExeName + "|" + w.ClassName;

    private static bool IsWindowOf(IntPtr clickedRoot, WindowInfo window) =>
        clickedRoot != IntPtr.Zero && (clickedRoot == window.RootOwner || clickedRoot == window.Hwnd);

    private static int? Latest(int? a, int? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        return FocusPolicy.Elapsed(a.Value, b.Value) >= 0 ? a : b;
    }

    private static void Flash(WindowInfo thief)
    {
        IntPtr hwnd = thief.RootOwner != IntPtr.Zero && Native.IsWindowVisible(thief.RootOwner) ? thief.RootOwner : thief.Hwnd;
        if (!Native.IsWindowVisible(hwnd)) return;
        var info = new Native.FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf(typeof(Native.FLASHWINFO)),
            hwnd = hwnd,
            dwFlags = Native.FLASHW_TRAY | Native.FLASHW_TIMERNOFG,
        };
        Native.FlashWindowEx(ref info);
    }

    private bool IsPaused(string exe, int now) =>
        _pausedAt.TryGetValue(exe, out int at) && FocusPolicy.Within(now, at, FightPauseMs);

    /// <summary>Records a block and returns true if the app has now been blocked so often that we back off.</summary>
    private bool CountBlock(string exe, int now)
    {
        if (!_recentBlocks.TryGetValue(exe, out var times)) _recentBlocks[exe] = times = new List<int>();
        times.RemoveAll(t => !FocusPolicy.Within(now, t, FightWindowMs));
        times.Add(now);
        if (times.Count < FightLimit) return false;
        _pausedAt[exe] = now;
        times.Clear();
        return true;
    }

    /// <summary>Counts another try at taking focus back, and returns true if it has failed for so long that we back off.</summary>
    private bool GiveUp(string exe, int now)
    {
        if (++_retries < RetryLimit) return false;
        _pausedAt[exe] = now;
        _retries = 0;
        return true;
    }

    private static string Join(string a, string b) => a.Length == 0 ? b : a + " " + b;

    public void Dispose()
    {
        StopListening();
        _pollTimer.Dispose();
        _input.Dispose();
    }
}
