using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Xunit;

namespace NoFocusSteal.Tests;

public class RobustnessTests
{
    [Theory]
    [InlineData(1000, 1000, 60000, true)]
    [InlineData(61000, 1000, 60000, true)]
    [InlineData(61001, 1000, 60000, false)]
    [InlineData(900, 1000, 60000, true)] // events handled slightly out of order
    [InlineData(int.MinValue + 10, int.MaxValue - 10, 60000, true)] // across the wraparound
    public void WithinIsSafeAcrossWraparound(int now, int then, int ms, bool expected) =>
        Assert.Equal(expected, FocusPolicy.Within(now, then, ms));

    [Fact]
    public void SomethingFromAMonthAgoIsNotRecent()
    {
        // Elapsed() is negative 25-49 days later, which used to read as "just now".
        int then = 5000;
        int monthLater = unchecked(then + (int)(uint)(30L * 24 * 3600 * 1000));
        Assert.True(FocusPolicy.Elapsed(monthLater, then) < 0);
        Assert.False(FocusPolicy.Within(monthLater, then, 60000));
    }

    [Fact]
    public void AltGrCharactersAreTypingButShortcutsAreNot()
    {
        Assert.False(InputTracker.IsRequest(0x51, ctrl: true, alt: false, altGr: true, win: false)); // AltGr+Q = @
        Assert.True(InputTracker.IsRequest(0x51, ctrl: true, alt: false, altGr: false, win: false));
        Assert.True(InputTracker.IsRequest(0x51, ctrl: false, alt: true, altGr: false, win: false));
        Assert.True(InputTracker.IsRequest(0x09, ctrl: true, alt: false, altGr: true, win: false)); // Tab switches
        Assert.False(InputTracker.IsRequest(0x51, false, false, false, false));
    }

    [Fact]
    public void AltGrIsDetectedFromTheLayout()
    {
        Assert.True(AltGrLayout.TypesWithAltGr(c => c == '@' ? (short)0x0651 : (short)0x0041)); // German
        Assert.True(AltGrLayout.TypesWithAltGr(c => c == '\u20AA' ? (short)0x0634 : (short)-1)); // Hebrew
        Assert.False(AltGrLayout.TypesWithAltGr(c => c == '@' ? (short)0x0132 : (short)-1)); // US: -1 isn't "all modifiers"
    }

    [Fact]
    public void RulesSurviveOddNamesAndCanBeTurnedOff()
    {
        var s = new Settings();
        s.Parse(new[] { "allow:a=b.exe=1", "block:x.exe|Cls=2=1", "allow:off.exe=0", "mode=7", "allow:=1" });
        Assert.Equal(AppRule.Allow, s.RuleFor("a=b.exe"));
        Assert.Equal(AppRule.Block, s.RuleFor("x.exe", "Cls=2"));
        Assert.Equal(AppRule.Default, s.RuleFor("off.exe"));
        Assert.Equal(ProtectionMode.Guard, s.Policy.Mode);
        Assert.Equal(2, s.Rules.Count);
    }

    [Fact]
    public void SecondCopySeesTheFirstAndCanSignalIt()
    {
        string name = @"Local\nfs-test-" + Guid.NewGuid();
        using var first = SingleInstance.Acquire(name, name + "-show");
        using var second = SingleInstance.Acquire(name, name + "-show");
        Assert.True(first.IsFirst);
        Assert.False(second.IsFirst);
        Assert.False(second.Unreachable);
        using var shown = new ManualResetEvent(false);
        first.Listen(() => shown.Set());
        second.SignalShow();
        Assert.True(shown.WaitOne(3000));
    }

    [Fact]
    public void CopyWeMayNotOpenIsReportedInsteadOfCrashing()
    {
        // What a normal copy meets when an older version runs as administrator.
        string name = @"Local\nfs-test-" + Guid.NewGuid();
        var rights = new MutexSecurity();
        rights.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            MutexRights.FullControl, AccessControlType.Allow));
        using var theirs = new Mutex(true, name, out _, rights);
        using var mine = SingleInstance.Acquire(name, name + "-show");
        Assert.True(mine.Unreachable);
        Assert.False(mine.IsFirst);
    }
}
