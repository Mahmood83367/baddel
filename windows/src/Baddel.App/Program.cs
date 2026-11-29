using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Baddel.Core;
using Baddel.Windows;

namespace Baddel.App;

internal static class Program
{
    internal const string Copyright = "Copyright (c) 2026 Mahmood";
    internal const string ProjectUrl = "https://github.com/Mahmood83367/baddel";

    internal static string Version =>
        typeof(Program).Assembly.GetName().Version is { } version ? $"{version.Major}.{version.Minor}.{version.Build}" : "0.0.0";

    [STAThread]
    private static int Main(string[] args)
    {
        // `Baddel.exe --fix-text …` and `Baddel.exe --fix-draft FILE` correct text for
        // PSReadLine or for Claude Code's external editor, then exit. They start no
        // tray icon and do not touch the running instance. See docs/TERMINAL.md.
        if (TextFixCommand.Handles(args))
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            return TextFixCommand.Run(
                args,
                () =>
                {
                    var settings = AppSettings.Load();
                    return EmbeddedLayouts.Pair(
                        EmbeddedLayouts.LoadWithCustom(AppSettings.CustomLayoutsDirectory), settings.ArabicLayout, settings.EnglishLayout);
                },
                () => new InputLanguageSwitcher().CurrentScript(),
                input, output, Console.Error);
        }

        // `Baddel.exe --terminal-key pwsh|claude|status` says how the shortcut in
        // Settings reaches a terminal; the PowerShell integration asks once on load.
        var terminalIndex = Array.IndexOf(args, "--terminal-key");
        if (terminalIndex >= 0)
        {
            var current = AppSettings.Load();
            using var output = new System.IO.StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false));
            var code = TerminalSharing.RunCommand(
                terminalIndex + 1 < args.Length ? args[terminalIndex + 1] : null, current.HotKey.ToString(), TerminalPlatform.Windows,
                current.TerminalSharing, AppSettings.Directory, "PowerShell", output, Console.Error);
            output.Flush();
            return code;
        }

        // `Baddel.exe --start-at-sign-in on|off|status` is the same switch as the one in
        // Settings; the installer uses it for its option and when it removes Baddel.
        var signInIndex = Array.IndexOf(args, "--start-at-sign-in");
        if (signInIndex >= 0)
        {
            var executable = Environment.ProcessPath!;
            switch (signInIndex + 1 < args.Length ? args[signInIndex + 1] : "status")
            {
                case "on":
                    StartAtSignIn.Enable(executable);
                    break;
                case "off":
                    StartAtSignIn.Disable();
                    break;
                case "off-if-this-copy":
                    StartAtSignIn.DisableIfThisCopy(executable);
                    break;
                case "status":
                    break;
                default:
                    return 2;
            }
            var state = StartAtSignIn.Read(executable);
            var line = $"startAtSignIn={StartAtSignIn.Describe(state)} copy={(WindowsInstall.IsInstalledCopy(Path.GetDirectoryName(executable)!) ? "installed" : "portable")}";
            var shortcuts = StartAtSignIn.StartupFolderShortcuts();
            if (shortcuts.Length > 0) line += $" startupFolderShortcuts={shortcuts.Length}";
            Console.Out.WriteLine(line);
            var outIndex = Array.IndexOf(args, "--out");
            if (outIndex >= 0 && outIndex + 1 < args.Length) System.IO.File.WriteAllText(args[outIndex + 1], line + Environment.NewLine);
            return 0;
        }

        // `Baddel.exe --self-check` verifies what needs no user interaction and exits:
        // the layout data loads and Windows accepts the configured shortcut.
        if (Array.IndexOf(args, "--self-check") >= 0)
        {
            var layouts = EmbeddedLayouts.Load().Layouts.Count;
            using var listener = new HotKeyListener();
            var accepted = listener.Register(AppSettings.Load().HotKey);
            return layouts >= 4 && accepted ? 0 : 1;
        }

        // `Baddel.exe --check-updates [stable|preview] [--out file]` performs the same
        // check as the menu item and writes the result.
        var updateIndex = Array.IndexOf(args, "--check-updates");
        if (updateIndex >= 0)
        {
            var channel = UpdateCheck.ParseChannel(updateIndex + 1 < args.Length ? args[updateIndex + 1] : null) ?? UpdateChannel.Stable;
            var result = UpdateChecker.CheckAsync(Version, channel).GetAwaiter().GetResult();
            var line = result is null
                ? "updateCheck=failed"
                : $"channel={result.Channel} current={result.Current} latest={result.Latest ?? "none"} updateAvailable={result.UpdateAvailable} page={result.ReleasePage ?? "-"}";
            line += $" automaticInstallationPossible={UpdateManifest.AutomaticInstallationPossible} testBuild={UpdateTrust.IsTestBuild}";
            using var transport = new HttpUpdateTransport(Version);
            var offer = WindowsUpdater.Flow(transport).OfferAsync(channel, WindowsUpdater.Kind).GetAwaiter().GetResult();
            line += offer is null
                ? " offer=failed"
                : $" offer={offer.Kind} reason={offer.Reason ?? "-"} install={(WindowsUpdater.WhyCannotInstall() is null ? "possible" : "no")}"
                    + $" updateWith={(WindowsUpdater.Kind == UpdatePackageKind.WindowsSetup ? "setup" : "zip")} inPlace={(WindowsUpdater.ReplacesOwnFiles ? "yes" : "no")}";
            var outIndex = Array.IndexOf(args, "--out");
            if (outIndex >= 0 && outIndex + 1 < args.Length) System.IO.File.WriteAllText(args[outIndex + 1], line + Environment.NewLine);
            return result is null ? 1 : 0;
        }

        // `Baddel.exe --update-probe VERSION` is how the version being replaced asks a
        // freshly installed one whether it starts and is the expected version.
        var probeIndex = Array.IndexOf(args, "--update-probe");
        if (probeIndex >= 0)
        {
            return probeIndex + 1 < args.Length && args[probeIndex + 1] == Version && EmbeddedLayouts.Load().Layouts.Count >= 4 ? 0 : 3;
        }

        // `Baddel.exe --check-for-updates-now` asks the running Baddel to check for updates,
        // exactly as its menu item does (used by the update checks; a person uses the menu).
        if (Array.IndexOf(args, "--check-for-updates-now") >= 0) return CommandWindow.Send() ? 0 : 1;

        using var mutex = new Mutex(true, @"Local\Baddel.SingleInstance", out var first);
        if (!first && Array.IndexOf(args, "--after-update") >= 0)
        {
            // Started by the version it replaces, which is on its way out.
            try
            {
                first = mutex.WaitOne(TimeSpan.FromSeconds(20));
            }
            catch (AbandonedMutexException)
            {
                first = true;
            }
        }
        if (!first) return 0;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var context = new TrayContext();
        Application.Run(context);
        return 0;
    }
}
