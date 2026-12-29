using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace NoFocusSteal;

/// <summary>Settings kept in %APPDATA%\NoFocusSteal\settings.ini, a plain key=value file you can edit by hand.</summary>
internal sealed class Settings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "NoFocusSteal";

    public static readonly string ConfigDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NoFocusSteal");

    public static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NoFocusSteal");

    private static string FilePath => Path.Combine(ConfigDir, "settings.ini");

    public PolicyOptions Policy { get; } = new PolicyOptions();
    public bool Notify = true;
    public bool TrustInjectedInput;
    /// <summary>Stay in the tray on launch, however the app is started (own shortcut, Task Scheduler, ...).</summary>
    public bool StartMinimized;
    public bool FirstRun = true;
    public Dictionary<string, AppRule> Rules { get; } = new(StringComparer.OrdinalIgnoreCase);

    public AppRule RuleFor(string exeName) => Rules.TryGetValue(exeName, out var r) ? r : AppRule.Default;

    /// <summary>The key of a rule that covers one kind of window of an app: <c>exe|WindowClass</c>.</summary>
    public static string WindowKey(string exeName, string className) => exeName + "|" + className;

    /// <summary>A rule for this exact window class wins over the rule for the whole app.</summary>
    public AppRule RuleFor(string exeName, string className) =>
        className.Length > 0 && Rules.TryGetValue(WindowKey(exeName, className), out var r) ? r : RuleFor(exeName);

    public void SetRule(string exeName, AppRule rule)
    {
        if (rule == AppRule.Default) Rules.Remove(exeName);
        else Rules[exeName] = rule;
    }

    public static Settings Load()
    {
        var s = new Settings();
        try
        {
            if (!File.Exists(FilePath)) return s;
            s.FirstRun = false;
            s.Parse(ReadLines(FilePath));
        }
        catch
        {
            // A broken settings file shouldn't stop protection; fall back to defaults.
        }
        return s;
    }

    /// <summary>Reads the file, waiting out an editor or antivirus that has it open: falling back to defaults here
    /// would lose the user's rules at the next save.</summary>
    private static string[] ReadLines(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllLines(path);
            }
            catch (IOException) when (attempt < 10)
            {
                System.Threading.Thread.Sleep(50);
            }
        }
    }

    internal void Parse(IEnumerable<string> lines)
    {
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
            bool allow = line.StartsWith("allow:", StringComparison.OrdinalIgnoreCase);
            bool rule = allow || line.StartsWith("block:", StringComparison.OrdinalIgnoreCase);
            // File names and window classes may contain "=" themselves; the value of a rule never does.
            int eq = rule ? line.LastIndexOf('=') : line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line.Substring(0, eq).Trim();
            string value = line.Substring(eq + 1).Trim();

            if (!rule) Apply(key, value);
            else if (key.Length > 6 && ParseBool(value, true)) Rules[key.Substring(6).Trim()] = allow ? AppRule.Allow : AppRule.Block;
        }
    }

    private void Apply(string key, string value)
    {
        switch (key.ToLowerInvariant())
        {
            case "mode":
                if (Enum.TryParse(value, true, out ProtectionMode mode) && Enum.IsDefined(typeof(ProtectionMode), mode)) Policy.Mode = mode;
                break;
            case "typingwindowms":
                Policy.TypingWindowMs = ParseMs(value, Policy.TypingWindowMs);
                break;
            case "intentwindowms":
                Policy.IntentWindowMs = ParseMs(value, Policy.IntentWindowMs);
                break;
            case "launchgracems":
                Policy.LaunchGraceMs = ParseMs(value, Policy.LaunchGraceMs);
                break;
            case "notify":
                Notify = ParseBool(value, Notify);
                break;
            case "startminimized":
                StartMinimized = ParseBool(value, StartMinimized);
                break;
            case "trustinjectedinput":
                TrustInjectedInput = ParseBool(value, TrustInjectedInput);
                break;
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var lines = new List<string>
            {
                "# NoFocusSteal settings. Edit while the app is closed, or use the tray menu.",
                "# mode: Off | LogOnly | Guard | Strict",
                "mode=" + Policy.Mode,
                "# How recent a keypress must be for you to count as typing.",
                "typingWindowMs=" + Policy.TypingWindowMs.ToString(CultureInfo.InvariantCulture),
                "# Strict mode: how long after a click or shortcut a focus change still counts as yours.",
                "intentWindowMs=" + Policy.IntentWindowMs.ToString(CultureInfo.InvariantCulture),
                "# Strict mode: how long an app you just launched may take to show its window.",
                "launchGraceMs=" + Policy.LaunchGraceMs.ToString(CultureInfo.InvariantCulture),
                "notify=" + (Notify ? "true" : "false"),
                "# Stay in the tray when started, without opening the focus log window.",
                "startMinimized=" + (StartMinimized ? "true" : "false"),
                "# Count software-generated input (remote desktop, KVM and on-screen keyboard tools) as yours.",
                "trustInjectedInput=" + (TrustInjectedInput ? "true" : "false"),
                "",
                "# Per-app rules: allow:<exe>=1 never blocks it, block:<exe>=1 blocks it even when you aren't typing.",
                "# Per-window rules add the window class: allow:explorer.exe|Shell_TrayWnd=1 (a window rule beats the app rule).",
            };
            lines.AddRange(Rules.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
                .Select(r => (r.Value == AppRule.Allow ? "allow:" : "block:") + r.Key + "=1"));
            // Replace the file in one step, so a crash or power cut can't leave half of it.
            string temp = FilePath + ".tmp";
            File.WriteAllLines(temp, lines);
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
            else File.Move(temp, FilePath);
            FirstRun = false;
        }
        catch
        {
            // Read-only profile or similar: keep running with in-memory settings.
        }
    }

    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunValue, StartupCommand);
            else key.DeleteValue(RunValue, false);
        }
    }

    private static string StartupCommand => "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --tray";

    /// <summary>If "Start with Windows" is on but points at an old location of the exe, point it at this one.</summary>
    public static void RepairStartupEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key?.GetValue(RunValue) is string current && !current.Equals(StartupCommand, StringComparison.OrdinalIgnoreCase))
                key.SetValue(RunValue, StartupCommand);
        }
        catch
        {
            // Registry locked down: leave the entry as it is.
        }
    }

    private static int ParseMs(string value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v >= 0 && v <= 600000 ? v : fallback;

    private static bool ParseBool(string value, bool fallback) =>
        value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1" ? true
        : value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0" ? false
        : fallback;
}
