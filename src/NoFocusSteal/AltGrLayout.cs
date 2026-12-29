using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NoFocusSteal;

/// <summary>Tells whether right Alt is AltGr (it types characters) on the keyboard layout of the focused window.</summary>
internal static class AltGrLayout
{
    private const int CtrlAlt = 6;
    private static readonly Dictionary<IntPtr, bool> Known = new();

    public static bool IsActive()
    {
        uint thread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
        IntPtr layout = GetKeyboardLayout(thread);
        if (!Known.TryGetValue(layout, out bool altGr))
            Known[layout] = altGr = TypesWithAltGr(c => VkKeyScanEx(c, layout));
        return altGr;
    }

    /// <summary>True if any common character needs Ctrl+Alt, which is what AltGr stands for.
    /// <paramref name="scan"/> is VkKeyScanEx: the shift state in the high byte, -1 if the layout lacks the character.</summary>
    internal static bool TypesWithAltGr(Func<char, short> scan)
    {
        bool Needs(char c)
        {
            short r = scan(c);
            return r != -1 && ((r >> 8) & CtrlAlt) == CtrlAlt;
        }
        for (char c = '!'; c < '\u0250'; c++)
            if (Needs(c)) return true;
        return Needs('\u20AC') || Needs('\u20AA'); // euro, shekel
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint thread);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanEx(char c, IntPtr layout);
}
