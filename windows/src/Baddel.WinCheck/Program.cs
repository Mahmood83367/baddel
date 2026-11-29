// Developer check tool for Windows. It runs the real correction engine, and the
// real app, against a throwaway window that it creates itself, and writes
// outcome codes to a results file. It never prints or stores field text.
//
//   baddel-wincheck --dump-layouts <dir>
//   baddel-wincheck --engine --out results.txt
//   baddel-wincheck --e2e <path to Baddel.exe> --out results.txt [--notepad]
//   baddel-wincheck --update-old <package.zip> --update-new <newer package.zip> --out results.txt
//   baddel-wincheck --clipboard <path to Baddel.exe> --out results.txt
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Baddel.Core;
using Baddel.Windows;

namespace Baddel.WinCheck;

internal static class Program
{
    private static readonly List<string> Lines = new();
    private static int failures;
    private static string? outFile;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? className, string? title);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    private static void Log(string line)
    {
        Lines.Add(line);
        if (outFile is not null) File.WriteAllLines(outFile, Lines, new UTF8Encoding(false));
    }

    /// <summary>
    /// Progress with times, in a file of its own next to the results, so that a
    /// check that stops responding shows where it stopped. Step names only.
    /// </summary>
    private static void Progress(string step)
    {
        if (outFile is null) return;
        try
        {
            File.AppendAllText(outFile + ".trace", $"{DateTime.UtcNow:HH:mm:ss.fff} {step}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch (IOException)
        {
        }
    }

    private static void Check(string name, bool passed, string detail = "")
    {
        if (!passed) failures++;
        Log($"{(passed ? "PASS" : "FAIL")} {name}{(detail.Length > 0 ? " [" + detail + "]" : string.Empty)}");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string? Option(string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
        bool Flag(string name) => Array.IndexOf(args, name) >= 0;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        outFile = Option("--out");

        if (Flag("--host"))
        {
            (int, int)? selection = null;
            if (Option("--select") is { } raw)
            {
                var parts = raw.Split(',').Select(int.Parse).ToArray();
                selection = (parts[0], parts[1]);
            }
            Application.EnableVisualStyles();
            Application.Run(new HostForm(
                Option("--control") ?? "plain",
                File.ReadAllText(Option("--text-file")!, Encoding.UTF8),
                Option("--caret") is { } caret ? int.Parse(caret, CultureInfo.InvariantCulture) : null,
                selection, Option("--layout"), Option("--ready")!));
            return 0;
        }

        try
        {
            if (Option("--dump-layouts") is { } directory) return DumpLayouts(directory);
            Log($"machine={Environment.MachineName} os={Environment.OSVersion.Version} session={Process.GetCurrentProcess().SessionId} interactive={Environment.UserInteractive}");
            Log($"installedLayoutIds={string.Join(",", InputLanguageSwitcher.InstalledLayouts().Select(l => InputLanguageSwitcher.KlidOf(l) ?? "unknown"))}");
            if (Flag("--engine")) EngineChecks();
            if (Option("--e2e") is { } app) EndToEnd(app, Flag("--notepad"));
            if (Option("--update-old") is { } oldPackage && Option("--update-new") is { } newPackage) UpdateChecks(oldPackage, newPackage);
            if (Option("--clipboard") is { } clipboardApp) ClipboardChecks(clipboardApp);
        }
        catch (Exception exception)
        {
            // Type and location only: exception messages could quote field text.
            failures++;
            Log($"FAIL unexpected-exception [{exception.GetType().Name} at {exception.TargetSite?.DeclaringType?.Name}.{exception.TargetSite?.Name}]");
        }
        Log(failures == 0 ? "RESULT all checks passed" : $"RESULT {failures} check(s) failed");
        return failures == 0 ? 0 : 1;
    }

    // Layout data -------------------------------------------------------------

    private static int DumpLayouts(string directory)
    {
        Directory.CreateDirectory(directory);
        var layouts = new[]
        {
            ("00000409", "us-english-windows", "US English (Windows)", "latin"),
            ("00000809", "uk-english-windows", "UK English (Windows)", "latin"),
            ("00000401", "arabic-windows-101", "Arabic (101)", "arabic"),
            ("00010401", "arabic-windows-102", "Arabic (102)", "arabic"),
        };
        foreach (var (klid, id, name, script) in layouts)
        {
            var keys = LayoutDumper.Dump(klid);
            if (keys is null)
            {
                Console.Error.WriteLine($"missing layout {klid}");
                return 1;
            }
            var builder = new StringBuilder();
            builder.Append("{\n");
            builder.Append($"  \"id\": \"{id}\",\n  \"name\": \"{name}\",\n  \"script\": \"{script}\",\n");
            builder.Append($"  \"platformIds\": {{ \"windows\": [\"{klid}\"] }},\n  \"keys\": [\n");
            builder.Append(string.Join(",\n", keys.Select(k =>
                $"    {{ \"code\": \"{k.Code}\", \"base\": {Escape(k.Base)}, \"shift\": {Escape(k.Shift)} }}")));
            builder.Append("\n  ]\n}\n");
            File.WriteAllText(Path.Combine(directory, id + ".json"), builder.ToString(), new UTF8Encoding(false));
        }
        return 0;
    }

    private static string Escape(string value)
    {
        var builder = new StringBuilder("\"");
        foreach (var c in value)
        {
            if (c == '"') builder.Append("\\\"");
            else if (c == '\\') builder.Append("\\\\");
            else if ((c >= 0x20 && c <= 0x7E) || (c >= 0x0621 && c <= 0x064A)) builder.Append(c);
            else builder.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
        }
        return builder.Append('"').ToString();
    }

    // Fixture host ------------------------------------------------------------

    private sealed class Host : IDisposable
    {
        public Process Process = null!;
        public IntPtr Window;
        private string directory = null!;

        public static Host? Start(string kind, string text, int? caret = null, (int, int)? selection = null, string? layout = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), "baddel-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var textFile = Path.Combine(directory, "text.txt");
            var ready = Path.Combine(directory, "ready.txt");
            File.WriteAllText(textFile, text, new UTF8Encoding(false));
            var arguments = new List<string> { "--host", "--control", kind, "--text-file", textFile, "--ready", ready };
            if (caret is { } c) arguments.AddRange(new[] { "--caret", c.ToString(CultureInfo.InvariantCulture) });
            if (selection is { } s) arguments.AddRange(new[] { "--select", $"{s.Item1},{s.Item2}" });
            if (layout is not null) arguments.AddRange(new[] { "--layout", layout });
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            var host = new Host { Process = Process.Start(info)!, directory = directory };
            var deadline = Environment.TickCount64 + 15000;
            while (!File.Exists(ready) && Environment.TickCount64 < deadline) Thread.Sleep(50);
            if (!File.Exists(ready))
            {
                host.Dispose();
                return null;
            }
            Thread.Sleep(150);
            host.Window = new IntPtr(long.Parse(File.ReadAllText(ready), CultureInfo.InvariantCulture));
            return host;
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited) Process.Kill();
                Process.WaitForExit(3000);
            }
            catch (Exception)
            {
            }
            try
            {
                Directory.Delete(directory, true);
            }
            catch (Exception)
            {
            }
        }
    }

    private static string? Read(IntPtr window)
    {
        try
        {
            return new FocusProvider(window).FocusedField()?.ReadText();
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Engine against a real control --------------------------------------------

    private static void EngineChecks()
    {
        var store = EmbeddedLayouts.Load();

        void Case(
            string name, string kind, string initial, string? expected, CorrectionMode mode,
            int? caret = null, (int, int)? selection = null, Rejection? reject = null, bool tamper = false, bool eitherWay = false,
            string? arabic = null)
        {
            var pair = EmbeddedLayouts.Pair(store, arabic);
            using var host = Host.Start(kind, initial, caret, selection);
            if (host is null)
            {
                Check(name, false, "host-did-not-start");
                return;
            }
            var focus = new FocusProvider(host.Window);
            var engine = new CorrectionEngine(new CorrectionPlanner(pair), focus, new InertLayoutSwitcher(Script.Latin));
            var field = focus.FocusedField();
            if (field is null)
            {
                Check(name, false, "no-focused-field");
                return;
            }
            var path = field.GetType().Name;
            // What the control itself reports before the attempt (a control may
            // report line breaks differently from the text it was given).
            var before = Read(host.Window);
            var result = engine.Correct(mode, field);

            if (result.Success is not { } success)
            {
                var unchanged = kind == "password" || (before is not null && Read(host.Window) == before);
                var acceptable = reject == result.Rejection || eitherWay;
                Check(name, acceptable && unchanged, $"path={path} rejected={result.Rejection} fieldUnchanged={unchanged}");
                return;
            }
            // The engine re-reads the focused field; that object performed the write.
            field = success.Undo.Field;
            var strategy = (field as IAnchoredField)?.LastWriteStrategy;
            if (reject is not null || Read(host.Window) != expected)
            {
                Check(name, false, $"path={path} strategy={strategy} textMatches={Read(host.Window) == expected}");
                return;
            }
            var anchor = (field as IAnchoredField)?.TextAnchor() is not null;
            if (tamper)
            {
                // Change the field behind the engine's back; undo must refuse.
                field.SetSelection(new Utf16Range(0, 0));
                field.Replace(new Utf16Range(0, 0), expected!, "x");
                var refused = engine.Undo(success.Undo);
                Check(name, refused == Rejection.UndoStateChanged && Read(host.Window) == "x" + expected,
                    $"path={path} strategy={strategy} undoAfterEdit={refused}");
                return;
            }
            var undo = engine.Undo(success.Undo);
            Check(name, undo is null && Read(host.Window) == initial,
                $"path={path} strategy={strategy} caretAnchor={anchor} undo={(undo is null ? "ok" : undo.ToString())}");
        }

        Log("-- engine against a real control (no keyboard or mouse input) --");
        Case("edit: whole field, then undo", "plain", "hgsghl ugd;l", "السلام عليكم", CorrectionMode.WholeField);
        Case("edit: last word, trailing spaces, RTL context", "plain", "مرحبا ugd;l  ", "مرحبا عليكم  ", CorrectionMode.SelectionOrLastWord, caret: 13);
        Case("edit: exact selection; undo refused after an edit", "plain", "say ugd;l now", "say عليكم now", CorrectionMode.SelectionOrLastWord, selection: (4, 5), tamper: true);
        Case("edit: UTF-16 offsets after an emoji", "plain", "😀 ugd;l", "😀 عليكم", CorrectionMode.SelectionOrLastWord, caret: 8);
        Case("edit: Arabic typed instead of English", "plain", "اثممخ", "hello", CorrectionMode.SelectionOrLastWord, caret: 5);
        Case("edit: nothing before the caret", "plain", "   ", null, CorrectionMode.SelectionOrLastWord, caret: 3, reject: Rejection.NoWord);
        Case("multi-line edit: last word on the second line", "multi", "first line\r\nugd;l", "first line\r\nعليكم", CorrectionMode.SelectionOrLastWord, caret: 17);
        Case("multi-line edit: whole field keeps line breaks", "multi", "hgsghl\r\nugd;l", "السلام\r\nعليكم", CorrectionMode.WholeField);
        Case("password field is skipped", "password", "ugd;l", null, CorrectionMode.WholeField, reject: Rejection.SecureField);
        Case("read-only field is skipped", "readonly", "ugd;l", null, CorrectionMode.WholeField, reject: Rejection.UnsupportedField);
        Case("rich edit, single line: last word", "rich", "hgsghl ugd;l", "hgsghl عليكم", CorrectionMode.SelectionOrLastWord, caret: 12);
        // The backslash key types a letter on Arabic (102) and a backslash on Arabic (101).
        Case("Arabic (101) selected: variant-specific key", "plain", "\\hg", "\\ال", CorrectionMode.WholeField, arabic: "arabic-windows-101");
        Case("Arabic (102) selected: variant-specific key", "plain", "\\hg", "ذال", CorrectionMode.WholeField, arabic: "arabic-windows-102");
        Case("rich edit, multi-line: refused without touching the text", "rich", "hgsghl\nugd;l", null, CorrectionMode.WholeField, reject: Rejection.WriteFailed);
    }

    // The running app, with real input ----------------------------------------

    private static bool EnsureForeground(IntPtr window)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (GetForegroundWindow() == window) return true;
            SetForegroundWindow(window);
            Thread.Sleep(150);
        }
        return GetForegroundWindow() == window;
    }

    private static IntPtr FindUndoPopup()
    {
        var deadline = Environment.TickCount64 + 2500;
        while (Environment.TickCount64 < deadline)
        {
            var popup = FindWindowW(null, "Baddel Undo");
            if (popup != IntPtr.Zero && IsWindowVisible(popup)) return popup;
            Thread.Sleep(50);
        }
        return IntPtr.Zero;
    }

    private static void EndToEnd(string appPath, bool notepad)
    {
        Log("-- running app with real key presses and mouse clicks --");
        if (Process.GetProcessesByName("Baddel").Length > 0)
        {
            Check("app not already running", false, "close Baddel first");
            return;
        }
        var originalCursor = Cursor.Position;
        try
        {
            WithApp(appPath, null, hotKey =>
            {
                AppCase(hotKey, "one press fixes only the last word", "hgsghl ugd;l", "hgsghl عليكم", 12, 1, 0, "ar", false, null);
                AppCase(hotKey, "two presses 120 ms apart fix the whole field once", "hgsghl ugd;l", "السلام عليكم", 12, 2, 120, "ar", false, null);
                AppCase(hotKey, "English typed as Arabic: layout switches to Arabic", "ugd;l", "عليكم", 5, 1, 0, "en", true, Script.Arabic, "00000401");
                AppCase(hotKey, "Arabic typed as English: layout switches to English", "اثممخ", "hello", 5, 1, 0, "ar", true, Script.Latin, "00000409");
                if (notepad) NotepadCase(hotKey);
            });
            // A terminal window in front, on a new installation (no shell integration
            // has asked for the key) with the paste option on: the worst case for the
            // desktop shortcut. Nothing may reach the terminal.
            WithApp(appPath, new AppSettings { PasteFallback = true }, hotKey =>
            {
                TerminalCase(hotKey, "Classic console", "conhost.exe", Array.Empty<string>());
                var windowsTerminal = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
                    .Where(folder => folder.Length > 0).Select(folder => Path.Combine(folder, "wt.exe")).FirstOrDefault(File.Exists);
                if (windowsTerminal is not null) TerminalCase(hotKey, "Windows Terminal", windowsTerminal, new[] { "-w", "new" });
                else Log("SKIP Windows Terminal [wt.exe is not installed on this machine]");
            });
            // Settings are read from a throwaway folder, never from the real profile.
            WithApp(appPath, new AppSettings { ArabicLayout = "arabic-windows-102", Shortcut = "Ctrl+Shift+F9" }, hotKey =>
            {
                AppCase(hotKey, "settings: Arabic (102) and a custom shortcut are used", "\\hg", "ذال", 3, 1, 0, "ar", false, null);
            });
            // A chosen variant decides both the table and which installed layout is
            // selected. If that exact layout is not installed, nothing is switched.
            WithApp(appPath, new AppSettings { ArabicLayout = "arabic-windows-102" }, hotKey =>
            {
                AppCase(hotKey, "Arabic (102) chosen: converted with its table", "\\hg", "ذال", 3, 1, 0, "en", false, null, "00010401");
            });
            // The pound key: UK types # on the key that is backslash on Arabic (101);
            // on the US layout # is Shift+3, which is # on Arabic (101) as well.
            WithApp(appPath, new AppSettings { EnglishLayout = "uk-english-windows" }, hotKey =>
            {
                AppCase(hotKey, "UK English chosen: converted with the UK table", "ugd;l#", "عليكم\\", 6, 1, 0, "en", false, null);
                AppCase(hotKey, "UK English chosen: switching back to English", "اثممخ", "hello", 5, 1, 0, "ar", false, null, "00000809");
            });
            WithApp(appPath, new AppSettings { EnglishLayout = "us-english" }, hotKey =>
            {
                AppCase(hotKey, "US English chosen: converted with the US table", "ugd;l#", "عليكم#", 6, 1, 0, "en", false, null);
            });
            // A settings file written by 0.1.0 has no English choice: US English.
            WithApp(appPath, null, hotKey =>
            {
                AppCase(hotKey, "no English choice stored: US English", "ugd;l#", "عليكم#", 6, 1, 0, "en", false, null);
            }, rawSettings: "{ \"Shortcut\": \"Ctrl+Alt+Space\", \"ArabicLayout\": \"arabic-windows-101\", \"DoublePressMs\": 300, \"SwitchLayout\": true, \"PasteFallback\": false }");
            // A user-supplied layout: US English with a section sign on the 1 key.
            // It is validated and loaded from the settings folder, converts by its
            // own table, and - having no Windows layout behind it - never switches.
            var customJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                id = "custom-check", name = "Check layout", script = "arabic",
                platformIds = new Dictionary<string, string[]>(),
                keys = EmbeddedLayouts.Load().Get("arabic-windows-101").Keys.Select(k => new
                {
                    code = k.Code, @base = k.Code == "Digit1" ? "\u0661" : k.Base, shift = k.Shift,
                }),
            });
            WithApp(appPath, new AppSettings { ArabicLayout = "custom-check" }, hotKey =>
            {
                AppCase(hotKey, "custom layout from a file: converted with its table", "ugd;l1", "عليكم\u0661", 6, 1, 0, "en", false, null);
                AppCase(hotKey, "custom layout: the keyboard is not switched", "ugd;l", "عليكم", 5, 1, 0, "en", false, null, InputLanguageSwitcher.NoSystemLayout);
            }, customLayout: customJson);
            // A broken custom file is ignored and the default is used.
            WithApp(appPath, new AppSettings { ArabicLayout = "custom-check" }, hotKey =>
            {
                AppCase(hotKey, "invalid custom layout is ignored: default Arabic (101) is used", "ugd;l1", "عليكم1", 6, 1, 0, "en", false, null);
            }, customLayout: customJson.Replace("\"Digit1\"", "\"NotAKey\""));
            WithApp(appPath, new AppSettings { ArabicLayout = "arabic-windows-101" }, hotKey =>
            {
                AppCase(hotKey, "settings: Arabic (101) is used", "\\hg", "\\ال", 3, 1, 0, "ar", false, null);
            });
        }
        finally
        {
            Cursor.Position = originalCursor;
        }
    }

    private static void WithApp(string appPath, AppSettings? settings, Action<HotKey> body, string? rawSettings = null, string? customLayout = null)
    {
        var settingsDirectory = Path.Combine(Path.GetTempPath(), "baddel-check-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(settingsDirectory);
        if (settings is not null) File.WriteAllText(Path.Combine(settingsDirectory, "settings.json"), settings.Serialize());
        if (rawSettings is not null) File.WriteAllText(Path.Combine(settingsDirectory, "settings.json"), rawSettings);
        if (customLayout is not null)
        {
            Directory.CreateDirectory(Path.Combine(settingsDirectory, "layouts"));
            File.WriteAllText(Path.Combine(settingsDirectory, "layouts", "check.json"), customLayout);
        }
        var info = new ProcessStartInfo(appPath) { UseShellExecute = false };
        info.Environment["BADDEL_SETTINGS_DIR"] = settingsDirectory;
        // The packaged app is self-contained; make sure it is not helped by a shared runtime.
        info.Environment.Remove("DOTNET_ROOT");
        using var app = Process.Start(info)!;
        try
        {
            Thread.Sleep(3000);
            Check("app starts and keeps running", !app.HasExited);
            body((settings ?? new AppSettings()).HotKey);
        }
        finally
        {
            try
            {
                if (!app.HasExited) app.Kill();
                app.WaitForExit(3000);
            }
            catch (Exception)
            {
            }
            try
            {
                Directory.Delete(settingsDirectory, true);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void AppCase(
        HotKey hotKey, string name, string initial, string expected, int caret, int presses, int gapMs, string layout, bool undo, Script? layoutAfter,
        string? expectedKlid = null)
    {
        var installed = InputLanguageSwitcher.InstalledLayouts().Select(InputLanguageSwitcher.ScriptOf).ToArray();
        if (layoutAfter is not null && !(installed.Contains(Script.Arabic) && installed.Contains(Script.Latin)))
        {
            // Without both an Arabic and an English layout installed there is
            // nothing to switch to; the text correction is still checked.
            Log("NOTE layout switching not exercised: this account has no Arabic or no English layout installed");
            layoutAfter = null;
        }
        using var host = Host.Start("plain", initial, caret, null, layout);
        if (host is null || !EnsureForeground(host.Window))
        {
            Check(name, false, host is null ? "host-did-not-start" : "host-not-foreground");
            return;
        }
        var switcher = new InputLanguageSwitcher(host.Window);
        var layoutBefore = switcher.CurrentScript();
        for (var press = 0; press < presses; press++)
        {
            if (press > 0) Thread.Sleep(gapMs);
            if (!InputSender.PressHotKey(hotKey))
            {
                Check(name, false, "input-not-accepted");
                return;
            }
        }
        Thread.Sleep(1300);
        var corrected = Read(host.Window) == expected;
        var scriptAfter = switcher.CurrentScript();
        var layoutOk = layoutAfter is null || scriptAfter == layoutAfter;
        Check(name, corrected && layoutOk, $"textMatches={corrected} layout={layoutBefore}->{scriptAfter}");
        if (expectedKlid is not null && corrected)
        {
            // The layout Windows is now using must be the very layout whose table
            // did the conversion - or, if that layout is not installed, unchanged.
            var installedNow = InputLanguageSwitcher.IsInstalled(expectedKlid);
            var klidAfter = switcher.CurrentKlid();
            Check(
                name + (installedNow ? " / Windows switched to the same layout used for conversion" : " / layout not installed, keyboard left as it was"),
                installedNow ? string.Equals(klidAfter, expectedKlid, StringComparison.OrdinalIgnoreCase) : scriptAfter == layoutBefore,
                $"wanted={expectedKlid} installed={installedNow} active={klidAfter}");
        }
        if (!undo || !corrected) return;

        var popup = FindUndoPopup();
        if (popup == IntPtr.Zero || !GetWindowRect(popup, out var rect))
        {
            Check(name + " / undo popup", false, "popup-not-found");
            return;
        }
        var caretRect = (new FocusProvider(host.Window).FocusedField() as IAnchoredField)?.TextAnchor();
        var gap = caretRect is { } anchorRect ? rect.Top - anchorRect.Bottom : int.MinValue;
        Check(name + " / undo popup is next to the caret", gap is >= 0 and <= 16, $"gapPx={gap}");
        InputSender.Click(rect.Right - 38, (rect.Top + rect.Bottom) / 2);
        Thread.Sleep(1000);
        var restored = Read(host.Window) == initial;
        var stillForeground = GetForegroundWindow() == host.Window;
        var scriptRestored = switcher.CurrentScript();
        Check(name + " / click Undo restores text, focus stays in the field",
            restored && stillForeground && scriptRestored == layoutBefore,
            $"restored={restored} focusKept={stillForeground} layout={scriptAfter}->{scriptRestored}");
    }

    /// <summary>
    /// One correction in a real Notepad window holding a throwaway file. Skipped if
    /// Notepad is already open, so no existing Notepad window can be affected.
    /// </summary>
    private static void NotepadCase(HotKey hotKey)
    {
        const string name = "Notepad: one press fixes the last word";
        if (Process.GetProcessesByName("notepad").Length > 0)
        {
            Log("SKIP " + name + " [Notepad is already open]");
            return;
        }
        var directory = Path.Combine(Path.GetTempPath(), "baddel-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var fileName = "baddel-fixture-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt";
        var file = Path.Combine(directory, fileName);
        File.WriteAllText(file, "hgsghl ugd;l", new UTF8Encoding(false));
        Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = false, ArgumentList = { file } });
        try
        {
            IntPtr window = IntPtr.Zero;
            var deadline = Environment.TickCount64 + 15000;
            while (window == IntPtr.Zero && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(200);
                window = Process.GetProcessesByName("notepad")
                    .Select(p => p.MainWindowHandle)
                    .FirstOrDefault(h => h != IntPtr.Zero);
            }
            if (window == IntPtr.Zero || !EnsureForeground(window))
            {
                Check(name, false, "notepad-window-not-foreground");
                return;
            }
            Thread.Sleep(1200);
            var focus = new FocusProvider(window);
            var field = focus.FocusedField();
            if (field is null || SafeText(field) != "hgsghl ugd;l")
            {
                // Not our fixture (for example a restored tab): leave it alone.
                Log("SKIP " + name + $" [path={field?.GetType().Name ?? "none"} fixture-not-focused]");
                return;
            }
            field.SetSelection(new Utf16Range(12, 0));
            InputSender.PressHotKey(hotKey);
            Thread.Sleep(1500);
            var after = SafeText(focus.FocusedField());
            var corrected = after == "hgsghl عليكم";
            var unchanged = after == "hgsghl ugd;l";
            Check(name, corrected || unchanged,
                $"path={field.GetType().Name} class={(field as Win32EditField)?.ClassName ?? (field as UiaField)?.ControlTypeName} outcome={(corrected ? "corrected" : unchanged ? "safely-refused" : "unexpected")}");
            if (corrected)
            {
                var popup = FindUndoPopup();
                if (popup != IntPtr.Zero && GetWindowRect(popup, out var rect))
                {
                    InputSender.Click(rect.Right - 38, (rect.Top + rect.Bottom) / 2);
                    Thread.Sleep(1000);
                    Check("Notepad: click Undo restores the text", SafeText(focus.FocusedField()) == "hgsghl ugd;l");
                }
                else
                {
                    Check("Notepad: undo popup", false, "popup-not-found");
                }
            }
        }
        finally
        {
            // Only Notepad processes started by this check exist (none ran before).
            foreach (var process in Process.GetProcessesByName("notepad"))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception)
                {
                }
            }
            try
            {
                Directory.Delete(directory, true);
            }
            catch (Exception)
            {
            }
        }
    }

    // A real update of a portable folder -----------------------------------------

    private static SortedDictionary<string, string> Snapshot(string folder)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, entry).Replace(Path.DirectorySeparatorChar, '/');
            result[relative] = Directory.Exists(entry) ? "<folder>" : UpdateFile.Sha256(entry)?.Hex ?? "<unreadable>";
        }
        return result;
    }

    private static string VersionOf(string package)
    {
        var name = Path.GetFileName(package);
        return name.StartsWith("Baddel-", StringComparison.Ordinal) && name.EndsWith("-windows-x64.zip", StringComparison.Ordinal)
            ? name.Substring(7, name.Length - 7 - "-windows-x64.zip".Length)
            : string.Empty;
    }

    private static InstallablePackage Describe(string zip, string version)
    {
        var digest = UpdateFile.Sha256(zip)!.Value;
        var name = UpdatePackageKind.WindowsPortable.FileName(version);
        return new InstallablePackage(
            UpdatePackageKind.WindowsPortable, version, name, UpdateCheck.OfficialReleasePrefix + $"download/v{version}/{name}", digest.Size, digest.Hex,
            UpdateCheck.OfficialReleasePrefix + $"tag/v{version}");
    }

    /// <summary>
    /// Updates a real portable folder from one packaged version to a newer one,
    /// the way the app does it, with the old version running throughout: unpack,
    /// swap, ask the new program whether it starts, start it, and let it remove
    /// the old files. Before that, the same with a "new version" that cannot
    /// start, which must leave the folder exactly as it was.
    ///
    /// What this does not exercise is how the app decides to trust a download (the
    /// signed manifest): the two packages are handed to it directly. It also ends
    /// the old version itself where the app would exit on its own.
    /// Everything happens in a throwaway folder with throwaway settings.
    /// </summary>
    private static void UpdateChecks(string oldZip, string newZip)
    {
        Log("-- a real update of a portable folder: the packaged old version running, the packaged new one taking over --");
        if (Process.GetProcessesByName("Baddel").Length > 0)
        {
            Check("app not already running", false, "close Baddel first");
            return;
        }
        var oldVersion = VersionOf(oldZip);
        var newVersion = VersionOf(newZip);
        var older = SemanticVersion.Parse(oldVersion);
        var newer = SemanticVersion.Parse(newVersion);
        if (older is null || newer is null || older.CompareTo(newer) >= 0)
        {
            Check("two packages, the second one newer", false, $"old={oldVersion} new={newVersion}");
            return;
        }
        Log($"oldVersion={oldVersion} newVersion={newVersion}");
        var root = Path.Combine(Path.GetTempPath(), "baddel-update-check-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        var settings = Path.Combine(root, "settings");
        var updates = Path.Combine(settings, "Updates");
        var folder = Path.Combine(root, "Baddel");
        var started = new List<Process>();
        Process StartApp(string arguments)
        {
            var info = new ProcessStartInfo(Path.Combine(folder, "Baddel.exe"), arguments) { UseShellExecute = false, WorkingDirectory = folder };
            info.Environment["BADDEL_SETTINGS_DIR"] = settings;
            info.Environment.Remove("DOTNET_ROOT");
            var process = Process.Start(info)!;
            started.Add(process);
            return process;
        }
        try
        {
            Directory.CreateDirectory(updates);
            ZipFile.ExtractToDirectory(oldZip, Path.Combine(root, "unpacked"));
            Directory.Move(Directory.GetDirectories(Path.Combine(root, "unpacked")).Single(), folder);
            // Things in the same folder that are not Baddel's, some with names an updater might use.
            File.WriteAllText(Path.Combine(folder, "my-notes.txt"), "mine");
            Directory.CreateDirectory(Path.Combine(folder, ".baddel-update"));
            File.WriteAllText(Path.Combine(folder, ".baddel-update", "keep.txt"), "mine");
            File.WriteAllText(Path.Combine(folder, ".baddel-write-check"), "mine");
            var settingsText = new AppSettings { Shortcut = "Ctrl+Shift+F9" }.Serialize();
            File.WriteAllText(Path.Combine(settings, "settings.json"), settingsText);
            var before = Snapshot(folder);
            var packageFile = Path.Combine(updates, UpdatePackageKind.WindowsPortable.FileName(newVersion));

            // A package of the new version whose program is not a program.
            var brokenRoot = Path.Combine(root, "broken");
            ZipFile.ExtractToDirectory(newZip, brokenRoot);
            var brokenFolder = Directory.GetDirectories(brokenRoot).Single();
            File.WriteAllText(Path.Combine(brokenFolder, "Baddel.exe"), "this is not a program");
            var brokenHash = UpdateFile.Sha256(Path.Combine(brokenFolder, "Baddel.exe"))!.Value.Hex;
            var sums = Path.Combine(brokenFolder, DirectorySwap.ChecksumsName);
            File.WriteAllText(sums, string.Join("\n", File.ReadAllLines(sums).Select(line => line.EndsWith("  Baddel.exe", StringComparison.Ordinal) ? brokenHash + "  Baddel.exe" : line)) + "\n");
            var brokenZip = Path.Combine(root, UpdatePackageKind.WindowsPortable.FileName(newVersion));
            ZipFile.CreateFromDirectory(brokenFolder, brokenZip, CompressionLevel.Fastest, includeBaseDirectory: true);

            Progress("start old version");
            var old = StartApp(string.Empty);
            Thread.Sleep(3000);
            Check("the old version is running from the folder", !old.HasExited);
            Check("its probe answers with the old version", RunProbe(folder, oldVersion) == 0 && RunProbe(folder, newVersion) == 3);

            Progress("install broken package");
            File.Copy(brokenZip, packageFile, overwrite: true);
            var refused = PortableInstaller.Install(folder, updates, packageFile, Describe(brokenZip, newVersion), UpdateChannel.Stable, oldVersion, start: false);
            Progress("broken package returned");
            var afterRefusal = Snapshot(folder);
            Check(
                "a new version that does not start: reported, and the folder is exactly as before",
                refused is not null && afterRefusal.SequenceEqual(before) && !old.HasExited,
                $"reported={refused is not null} entriesBefore={before.Count} entriesAfter={afterRefusal.Count} oldStillRunning={!old.HasExited}");

            Progress("install new package");
            File.Copy(newZip, packageFile, overwrite: true);
            var error = PortableInstaller.Install(folder, updates, packageFile, Describe(newZip, newVersion), UpdateChannel.Stable, oldVersion, start: false);
            Progress("new package returned");
            Check("unpacked, swapped and probed while the old version is running", error is null && !old.HasExited, $"refused={error is not null}");
            Check("the program in the folder now answers as the new version", RunProbe(folder, newVersion) == 0 && RunProbe(folder, oldVersion) == 3);
            Check("the old files are set aside, not deleted, until the new version has started",
                Directory.GetDirectories(folder, PortableUpdate.WorkFolderPrefix + "*").Length == 1 && File.Exists(Path.Combine(updates, UpdateState.RecordName)));

            Progress("start new version");
            var next = StartApp("--after-update");
            Thread.Sleep(2500);
            Check("the new version waits while the old one is still there", !next.HasExited && !old.HasExited);
            // In the app the old version exits by itself at this point.
            Progress("end old version");
            old.Kill();
            old.WaitForExit(5000);
            var deadline = Environment.TickCount64 + 25000;
            bool Cleaned() => Directory.GetDirectories(folder, PortableUpdate.WorkFolderPrefix + "*").Length == 0 && !Directory.EnumerateFiles(updates).Any();
            while (!Cleaned() && Environment.TickCount64 < deadline) Thread.Sleep(250);
            Check("the new version started, removed the old files, and left nothing in the updates folder",
                !next.HasExited && Cleaned(),
                $"newRunning={!next.HasExited} workFolders={Directory.GetDirectories(folder, PortableUpdate.WorkFolderPrefix + "*").Length} updateFiles={Directory.EnumerateFiles(updates).Count()}");

            Progress("compare folder");
            var after = Snapshot(folder);
            var expectedFolder = Path.Combine(root, "expected");
            ZipFile.ExtractToDirectory(newZip, expectedFolder);
            var expected = Snapshot(Directory.GetDirectories(expectedFolder).Single());
            Check("every file of the new package is installed unchanged", expected.All(entry => after.TryGetValue(entry.Key, out var hash) && hash == entry.Value),
                $"packageEntries={expected.Count}");
            Check("files and folders that are not Baddel's are exactly as before",
                new[] { "my-notes.txt", ".baddel-update", ".baddel-update/keep.txt", ".baddel-write-check" }.All(name => after.TryGetValue(name, out var hash) && hash == before[name])
                && after.Count == expected.Count + 4,
                $"entries={after.Count}");
            Check("the settings are untouched", File.ReadAllText(Path.Combine(settings, "settings.json")) == settingsText);
        }
        finally
        {
            Progress("clean up");
            foreach (var process in started)
            {
                try
                {
                    if (!process.HasExited) process.Kill();
                    process.WaitForExit(3000);
                    process.Dispose();
                }
                catch (Exception)
                {
                }
            }
            Thread.Sleep(500);
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception)
            {
            }
            Progress("done");
        }
    }

    private static int RunProbe(string folder, string version)
    {
        Progress("probe " + version);
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(folder, "Baddel.exe"), "--update-probe " + version) { UseShellExecute = false, CreateNoWindow = true })!;
        if (!process.WaitForExit(30000))
        {
            process.Kill();
            return -1;
        }
        return process.ExitCode;
    }

    /// <summary>
    /// Opens a terminal window of its own, running a PowerShell that reads two
    /// lines and writes them to a file. The check types the same three letters on
    /// both lines; on the second it also presses Baddel's shortcut, once and then
    /// twice quickly, before Enter. If the shortcut put anything on the command
    /// line, pasted, deleted or submitted, the two lines differ. The typing and the
    /// Enter are this check's own; Baddel must do nothing at all.
    /// </summary>
    private static void TerminalCase(HotKey hotKey, string label, string host, string[] hostArguments)
    {
        var id = Guid.NewGuid().ToString("N").Substring(0, 8);
        var title = "BADDEL-TERM-" + id;
        var directory = Path.Combine(Path.GetTempPath(), "baddel-term-" + id);
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, "lines.txt");
        var script = "$host.UI.RawUI.WindowTitle = '" + title + "'; Write-Host 'hgsghl ugd;l BADDEL-SENTINEL'; "
            + "$a = Read-Host; $b = Read-Host; [IO.File]::WriteAllText('" + output.Replace("'", "''") + "', '[' + $a + '][' + $b + ']')";
        var info = new ProcessStartInfo(host) { UseShellExecute = false };
        foreach (var argument in hostArguments) info.ArgumentList.Add(argument);
        foreach (var argument in new[] { "powershell.exe", "-NoProfile", "-NoLogo", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
        {
            info.ArgumentList.Add(argument);
        }
        var window = IntPtr.Zero;
        try
        {
            using var started = Process.Start(info);
            var deadline = Environment.TickCount64 + 25000;
            while (window == IntPtr.Zero && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(250);
                window = FindWindowW(null, title);
            }
            if (window == IntPtr.Zero || !EnsureForeground(window))
            {
                Check(label + ": its window is in front", false, window == IntPtr.Zero ? "window-not-found" : "not-foreground");
                return;
            }
            Thread.Sleep(1500);
            Check(label + ": recognised as a terminal window", TerminalWindows.ForegroundIsTerminal(), $"class={ForegroundWindow.ClassName()}");
            // What the app does: ask for the focused field of the window in front.
            Check(label + ": the app's focus lookup offers no field", new FocusProvider { Paster = new ClipboardPaster() }.FocusedField() is null);
            // And looked at directly, past that first refusal, with the paste option on:
            // whatever control has the focus inside is not an editable field.
            var inner = new FocusProvider(window) { Paster = new ClipboardPaster() }.FocusedField();
            Check(label + ": the control inside is not accepted as an editable field either", inner is null || !inner.IsEditableText,
                $"control={inner?.GetType().Name ?? "none"}");

            void Type(params Keys[] keys)
            {
                foreach (var key in keys)
                {
                    InputSender.PressHotKey(new HotKey(default, key));
                    Thread.Sleep(80);
                }
            }
            Type(Keys.I, Keys.G, Keys.M, Keys.Enter);
            Thread.Sleep(500);
            Type(Keys.I, Keys.G, Keys.M);
            Thread.Sleep(400);
            InputSender.PressHotKey(hotKey);
            Thread.Sleep(1000);
            InputSender.PressHotKey(hotKey);
            Thread.Sleep(120);
            InputSender.PressHotKey(hotKey);
            Thread.Sleep(1500);
            var stillInFront = GetForegroundWindow() == window;
            Type(Keys.Enter);
            deadline = Environment.TickCount64 + 8000;
            while (!File.Exists(output) && Environment.TickCount64 < deadline) Thread.Sleep(200);
            Thread.Sleep(300);
            var lines = File.Exists(output) ? File.ReadAllText(output) : string.Empty;
            var parts = lines.Length >= 4 ? lines.Substring(1, lines.Length - 2).Split("][") : Array.Empty<string>();
            var untouched = parts.Length == 2 && parts[0].Length == 3 && parts[0] == parts[1];
            Check(
                label + ": one press and a double press leave the typed command line exactly as it was",
                untouched && stillInFront,
                $"linesRead={parts.Length} typedLength={(parts.Length > 0 ? parts[0].Length : -1)} afterShortcutLength={(parts.Length > 1 ? parts[1].Length : -1)} stillInFront={stillInFront}");
        }
        catch (Exception exception)
        {
            Check(label + ": the shortcut changes nothing", false, exception.GetType().Name);
        }
        finally
        {
            // WM_CLOSE to the window this check opened; harmless if it has closed itself.
            if (window != IntPtr.Zero) PostMessageW(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(500);
            try
            {
                Directory.Delete(directory, true);
            }
            catch (Exception)
            {
            }
        }
    }

    // Clipboard history -----------------------------------------------------------

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr data);

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr window, StringBuilder name, int length);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int length);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, string text);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private const uint WM_SETTEXT = 0x000C, BM_CLICK = 0x00F5, BM_GETCHECK = 0x00F0, LVM_GETITEMCOUNT = 0x1004;

    private static List<(IntPtr Handle, string Class, string Text)> Children(IntPtr parent)
    {
        var found = new List<(IntPtr, string, string)>();
        EnumChildWindows(parent, (child, _) =>
        {
            var name = new StringBuilder(256);
            var text = new StringBuilder(1024);
            GetClassNameW(child, name, name.Capacity);
            GetWindowTextW(child, text, text.Capacity);
            found.Add((child, name.ToString(), text.ToString()));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static IntPtr WaitForWindow(string title, int milliseconds = 8000)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            var window = FindWindowW(null, title);
            if (window != IntPtr.Zero && IsWindowVisible(window)) return window;
            Thread.Sleep(100);
        }
        return IntPtr.Zero;
    }

    /// <summary>Waits until the condition holds. A condition that throws (a file on the clipboard that is gone, say) is not met yet.</summary>
    private static bool WaitUntil(Func<bool> condition, int milliseconds = 6000)
    {
        bool Attempt()
        {
            try
            {
                return condition();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ExternalException)
            {
                return false;
            }
        }
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (Attempt()) return true;
            Thread.Sleep(100);
        }
        return Attempt();
    }

    /// <summary>Puts synthetic content on the clipboard the way a program does, keeping it after this process moves on.</summary>
    private static void PutOnClipboard(DataObject data)
    {
        Clipboard.SetDataObject(data, copy: true, retryTimes: 10, retryDelay: 50);
        Thread.Sleep(700);
    }

    private static DataObject TextData(string text)
    {
        var data = new DataObject();
        data.SetText(text, TextDataFormat.UnicodeText);
        return data;
    }

    private static byte[] SyntheticPng()
    {
        using var bitmap = new Bitmap(320, 200);
        var random = new Random(7);
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++) bitmap.SetPixel(x, y, Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)));
        }
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return stream.ToArray();
    }

    /// <summary>
    /// Clipboard history in the packaged app, in this desktop session, with throwaway
    /// settings and a throwaway history folder. Synthetic text, images and files only.
    /// The window is operated with ordinary window messages; dialogs are answered the same way.
    /// </summary>
    private static void ClipboardChecks(string appPath)
    {
        Log("-- clipboard history in the packaged app --");
        var root = Path.Combine(Path.GetTempPath(), "baddel-clipboard-check-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        var settingsDirectory = Path.Combine(root, "settings");
        var historyDirectory = Path.Combine(root, "history");
        var files = Path.Combine(root, "files");
        Directory.CreateDirectory(settingsDirectory);
        Directory.CreateDirectory(files);
        var settingsFile = Path.Combine(settingsDirectory, "settings.json");
        var store = new ClipboardStore(historyDirectory);
        Process? app = null;
        void Start()
        {
            var info = new ProcessStartInfo(appPath) { UseShellExecute = false };
            info.Environment["BADDEL_SETTINGS_DIR"] = settingsDirectory;
            info.Environment["BADDEL_CLIPBOARD_DIR"] = historyDirectory;
            info.Environment.Remove("DOTNET_ROOT");
            app = Process.Start(info)!;
            Thread.Sleep(3000);
        }
        void Stop()
        {
            if (app is null) return;
            try
            {
                if (!app.HasExited) app.Kill();
                app.WaitForExit(5000);
            }
            catch (Exception)
            {
            }
            app.Dispose();
            app = null;
        }
        IntPtr OpenHistory()
        {
            var existing = FindWindowW(null, "Clipboard History");
            if (existing != IntPtr.Zero && IsWindowVisible(existing)) return existing;
            InputSender.PressHotKey(new HotKey(HotKeyModifiers.Alt | HotKeyModifiers.Shift, Keys.V));
            return WaitForWindow("Clipboard History");
        }
        (IntPtr Handle, string Class, string Text) Control(IntPtr window, Func<(IntPtr Handle, string Class, string Text), bool> match) =>
            Children(window).FirstOrDefault(match);
        int Rows(IntPtr window) => (int)SendMessageW(Control(window, c => c.Class.Contains("SysListView32")).Handle, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero);
        void Search(IntPtr window, string text)
        {
            var box = Control(window, c => c.Class.Contains(".EDIT.", StringComparison.OrdinalIgnoreCase) || c.Class.Contains("EDIT"));
            SendMessageW(box.Handle, WM_SETTEXT, IntPtr.Zero, text);
            Thread.Sleep(500);
        }
        void Press(IntPtr window, string label) => PostMessageW(Control(window, c => c.Text == label).Handle, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
        string Answer(string title, string button)
        {
            var dialog = WaitForWindow(title, 5000);
            if (dialog == IntPtr.Zero) return "no dialog";
            var text = string.Join(" ", Children(dialog).Where(c => c.Class == "Static").Select(c => c.Text));
            PostMessageW(Control(dialog, c => c.Text == button).Handle, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(600);
            return text;
        }

        try
        {
            // Off by default: nothing is recorded.
            File.WriteAllText(settingsFile, new AppSettings().Serialize());
            Start();
            PutOnClipboard(TextData("synthetic copy while history is off"));
            Check("off by default: nothing is recorded", store.Load().Count == 0 && !Directory.Exists(historyDirectory));
            var window = OpenHistory();
            Check("Alt+Shift+V opens Clipboard History", window != IntPtr.Zero);
            if (window == IntPtr.Zero) return;
            var record = Control(window, c => c.Text == "&Keep clipboard history on this computer");
            Check("the opt-in box is off", SendMessageW(record.Handle, BM_GETCHECK, IntPtr.Zero, IntPtr.Zero) == IntPtr.Zero);
            PostMessageW(record.Handle, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            Check("ticking it turns history on and saves the choice",
                WaitUntil(() => AppSettings.Parse(File.ReadAllText(settingsFile)).ClipboardHistory));
            Check("the copy made before it was turned on is not recorded", store.Load().Count == 0);
            PostMessageW(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(500);

            var english = "hello from Baddel";
            var arabic = "مرحبا بالعالم – Baddel ١٢٣ 😀\r\nسطر ثانٍ";
            PutOnClipboard(TextData(english));
            Check("English text is recorded", WaitUntil(() => store.Load().FirstOrDefault()?.Text == english));
            PutOnClipboard(TextData(arabic));
            Check("Arabic and mixed text is recorded exactly", WaitUntil(() => store.Load().FirstOrDefault()?.Text == arabic));
            var png = SyntheticPng();
            var image = new DataObject();
            image.SetData("PNG", false, new MemoryStream(png));
            using (var bitmap = new Bitmap(new MemoryStream(png))) image.SetImage(new Bitmap(bitmap));
            PutOnClipboard(image);
            Check($"an image of {png.Length / 1024} KB is recorded byte for byte",
                WaitUntil(() => store.Load().FirstOrDefault() is { Kind: ClipKind.Image } entry && File.ReadAllBytes(store.ImagePath(entry)).SequenceEqual(png)));
            var first = Path.Combine(files, "first file.txt");
            var second = Path.Combine(files, "ملف ثانٍ.txt");
            File.WriteAllText(first, "synthetic one");
            File.WriteAllText(second, "synthetic two");
            var fileData = new DataObject();
            fileData.SetFileDropList(new System.Collections.Specialized.StringCollection { first, second });
            PutOnClipboard(fileData);
            Check("a copy of two files is recorded as their paths",
                WaitUntil(() => store.Load().FirstOrDefault()?.Originals is { } paths && paths.SequenceEqual(new[] { first, second })));

            var count = store.Load().Count;
            foreach (var (format, value, label) in new (string, byte[], string)[]
            {
                (WindowsClipboard.ExcludeFormat, new byte[] { 0 }, "ExcludeClipboardContentFromMonitorProcessing"),
                (WindowsClipboard.HistoryFormat, new byte[4], "CanIncludeInClipboardHistory = 0"),
                (WindowsClipboard.ViewerIgnoreFormat, new byte[] { 0 }, "Clipboard Viewer Ignore"),
            })
            {
                var secret = TextData("synthetic secret " + label);
                secret.SetData(format, false, new MemoryStream(value));
                PutOnClipboard(secret);
                Check($"a copy marked {label} is not recorded", store.Load().Count == count && store.Load().All(entry => entry.Text?.StartsWith("synthetic secret", StringComparison.Ordinal) != true));
            }
            var allowed = TextData("synthetic copy allowed in history");
            allowed.SetData(WindowsClipboard.HistoryFormat, false, new MemoryStream(BitConverter.GetBytes(1)));
            PutOnClipboard(allowed);
            Check("CanIncludeInClipboardHistory = 1 is recorded", WaitUntil(() => store.Load().FirstOrDefault()?.Text == "synthetic copy allowed in history"));
            PutOnClipboard(TextData(english));
            Check("copying the same text again moves it to the top, without a duplicate",
                WaitUntil(() => store.Load().FirstOrDefault()?.Text == english && store.Load().Count(entry => entry.Text == english) == 1));
            PutOnClipboard(TextData(new string('x', ClipboardStore.MaxTextBytes + 1)));
            Check("text over 256 KB is not recorded", store.Load().All(entry => (entry.Text?.Length ?? 0) <= ClipboardStore.MaxTextBytes));
            Check("the history folder is readable by this user only (protected access list)", ClipboardStore.IsOwnerOnlyFolder(historyDirectory));

            // The window: search, Copy and restore.
            window = OpenHistory();
            Check("the window lists every entry", Rows(window) == store.Load().Count, $"rows={Rows(window)} entries={store.Load().Count}");
            Search(window, "مرحبا");
            Check("search finds the Arabic entry", WaitUntil(() => Rows(window) == 1));
            Press(window, "&Copy");
            Check("Copy puts the Arabic text back exactly", WaitUntil(() => Clipboard.GetText(TextDataFormat.UnicodeText) == arabic));
            window = OpenHistory();
            Search(window, "Image");
            Press(window, "&Copy");
            Check("Copy puts the image back byte for byte (PNG)",
                WaitUntil(() => Clipboard.GetData("PNG") is MemoryStream stream && stream.ToArray().SequenceEqual(png)));
            window = OpenHistory();
            Search(window, "first file.txt, ملف");
            Press(window, "&Copy");
            Check("Copy puts the files back for Explorer to paste",
                WaitUntil(() => Clipboard.GetFileDropList().Cast<string>().SequenceEqual(new[] { first, second })));

            // A missing file, and Keep File Copy.
            File.Delete(second);
            window = OpenHistory();
            Search(window, "first file.txt, ملف");
            Press(window, "&Copy");
            Check("Copy of an entry whose file is gone says so", Answer("This item cannot be copied.", "OK").Contains("missing", StringComparison.Ordinal));
            var kept = Path.Combine(files, "kept.txt");
            File.WriteAllText(kept, "synthetic kept");
            var keptData = new DataObject();
            keptData.SetFileDropList(new System.Collections.Specialized.StringCollection { kept });
            PutOnClipboard(keptData);
            WaitUntil(() => store.Load().FirstOrDefault()?.Originals?.SingleOrDefault() == kept);
            window = OpenHistory();
            Search(window, "kept.txt");
            Press(window, "Keep &File Copy…");
            Answer("Keep a copy of these files?", "OK");
            Check("Keep File Copy keeps the files", WaitUntil(() => store.Load().Any(entry => entry.IsKept)));
            File.Delete(kept);
            Search(window, "kept.txt");
            Press(window, "&Copy");
            Check("a kept entry still copies after its original is deleted",
                WaitUntil(() => Clipboard.GetFileDropList().Cast<string>().SingleOrDefault() is { } path && File.ReadAllText(path) == "synthetic kept"));

            // Delete, Clear Recent, restart, limits, off.
            window = OpenHistory();
            Search(window, english);
            Press(window, "&Delete…");
            Answer("Delete this item?", "OK");
            Check("Delete removes the entry", WaitUntil(() => store.Load().All(entry => entry.Text != english)));
            Search(window, string.Empty);
            Press(window, "C&lear Recent…");
            Answer("Clear recent clipboard history?", "OK");
            Check("Clear Recent keeps only kept file copies", WaitUntil(() => store.Load().Count > 0 && store.Load().All(entry => entry.IsKept)));
            var remaining = store.Load().Count;
            Stop();
            PutOnClipboard(TextData("synthetic copy while Baddel was not running"));
            Start();
            Check("the history survives a restart, and a copy made while Baddel was not running is not recorded",
                store.Load().Count == remaining && store.Load().All(entry => entry.Text != "synthetic copy while Baddel was not running"));
            for (var number = 0; number < 102; number++)
            {
                PutOnClipboard(TextData($"synthetic copy {number:000}"));
            }
            WaitUntil(() => store.Load().FirstOrDefault()?.Text == "synthetic copy 101", 10000);
            var recent = store.Load().Where(entry => !entry.IsKept).ToList();
            Check("at most 100 recent entries are kept, newest first; the kept entry stays",
                recent.Count == 100 && recent[0].Text == "synthetic copy 101" && store.Load().Any(entry => entry.IsKept), $"recent={recent.Count}");
            window = OpenHistory();
            record = Control(window, c => c.Text == "&Keep clipboard history on this computer");
            PostMessageW(record.Handle, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            Check("unticking turns history off", WaitUntil(() => !AppSettings.Parse(File.ReadAllText(settingsFile)).ClipboardHistory));
            count = store.Load().Count;
            PutOnClipboard(TextData("synthetic copy after turning it off"));
            Check("nothing is recorded after turning it off", store.Load().Count == count);
        }
        finally
        {
            Stop();
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception)
            {
            }
        }
    }

    private static string? SafeText(IEditableField? field)
    {
        try
        {
            return field?.ReadText();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
