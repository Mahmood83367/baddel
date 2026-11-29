using System;
using System.Drawing;
using System.Windows.Forms;
using Baddel.Core;
using Baddel.Windows;

namespace Baddel.App;

/// <summary>The notification-area icon, its menu, and the correction workflow.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly LayoutStore store = EmbeddedLayouts.LoadWithCustom(AppSettings.CustomLayoutsDirectory);
    private readonly ToolStripMenuItem updateItem = new("Check for updates…");
    private readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 60 * 60 * 1000 };
    // After an update, the version that was replaced may still be closing; its files
    // can be removed only once it has gone. Tried again every second for a while.
    private readonly System.Windows.Forms.Timer leftoversTimer = new() { Interval = 1000 };
    private int leftoversAttempts;
    private bool updateBusy;
    private readonly HotKeyListener hotKeys = new();
    // Clipboard history: its own shortcut, store, listener and window. None of it is
    // used by the correction, and the correction never reads the clipboard for it.
    private readonly HotKeyListener historyKeys = new();
    private readonly ClipboardStore clipboardStore = new(ClipboardStore.DefaultRoot);
    private readonly System.Windows.Forms.Timer clipboardDelay = new() { Interval = 150 };
    private ClipboardListener? clipboardListener;
    private ClipboardHistoryForm? historyForm;
    private CommandWindow? commands;
    private readonly StaWorker worker = new();
    private readonly FocusProvider focus = new();
    private readonly InputLanguageSwitcher switcher = new();
    private readonly NotifyIcon icon;
    private readonly ToolStripMenuItem shortcutItem = new() { Enabled = false };
    private readonly ToolStripMenuItem undoItem = new("Undo last correction") { Enabled = false };
    private readonly System.Windows.Forms.Timer timer = new();
    private readonly Control dispatcher = new();

    private AppSettings settings = AppSettings.Load();
    private DoublePressDetector detector;
    private int timerGeneration;
    private volatile IEditableField? capturedField;
    private (CorrectionEngine Engine, UndoRecord Record)? lastUndo;
    private UndoPopup? popup;
    private SettingsForm? settingsForm;

    public TrayContext()
    {
        dispatcher.CreateControl();
        _ = dispatcher.Handle;
        detector = new DoublePressDetector(settings.ClampedDoublePressMs);

        var menu = new ContextMenuStrip();
        menu.Items.Add(shortcutItem);
        menu.Items.Add(new ToolStripSeparator());
        undoItem.Click += (_, _) => UndoLast();
        menu.Items.Add(undoItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Clipboard History…", null, (_, _) => ShowClipboardHistory());
        menu.Items.Add("Settings…", null, (_, _) => ShowSettings());
        updateItem.Click += (_, _) => CheckForUpdates();
        menu.Items.Add(updateItem);
        menu.Items.Add("About Baddel", null, (_, _) => AboutForm.ShowSingle());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        icon = new NotifyIcon
        {
            Icon = TrayIcon.Create(),
            Text = UpdateTrust.IsTestBuild ? "Baddel (TEST build: trusts a disposable update key)" : "Baddel",
            ContextMenuStrip = menu,
            Visible = true,
        };
        icon.DoubleClick += (_, _) => ShowSettings();

        // "Check for updates" asked by Baddel.exe --check-for-updates-now, as from the menu.
        commands = new CommandWindow(() => CheckForUpdates());
        timer.Tick += (_, _) => TimerFired();
        hotKeys.Pressed += HotKeyPressed;
        hotKeys.Register(settings.HotKey);
        historyKeys.Pressed += ShowClipboardHistory;
        RegisterHistoryKey();
        clipboardDelay.Tick += (_, _) => CaptureClipboard();
        ApplyClipboardRecording();
        sharingTimer.Tick += (_, _) => ShareShortcutWithTerminals();
        sharingTimer.Start();
        RefreshMenu();
        updateTimer.Tick += (_, _) => CheckAutomaticallyIfDue();
        updateTimer.Start();
        ResolvePendingUpdate();
        CheckAutomaticallyIfDue();
        if (!hotKeys.IsRegistered)
        {
            icon.ShowBalloonTip(
                6000, "Baddel", $"The shortcut {settings.HotKey} is not available. Choose another in Settings.", ToolTipIcon.Warning);
        }
    }

    // Clipboard history ----------------------------------------------------------

    private void RegisterHistoryKey()
    {
        historyKeys.Unregister();
        if (settings.ClipboardHotKey is { } key && !historyKeys.Register(key))
        {
            icon?.ShowBalloonTip(5000, "Baddel", $"The Clipboard History shortcut {key} is taken by another program. Choose another in Settings.", ToolTipIcon.Warning);
        }
    }

    /// <summary>Listens to clipboard changes only while history is on.</summary>
    private void ApplyClipboardRecording()
    {
        if (settings.ClipboardHistory && clipboardListener is null)
        {
            try
            {
                clipboardListener = new ClipboardListener();
                clipboardListener.Changed += () =>
                {
                    // The program that copied may still be adding formats; read shortly after.
                    clipboardDelay.Stop();
                    clipboardDelay.Start();
                };
            }
            catch (InvalidOperationException)
            {
                clipboardListener = null;
            }
        }
        else if (!settings.ClipboardHistory && clipboardListener is not null)
        {
            clipboardDelay.Stop();
            clipboardListener.Dispose();
            clipboardListener = null;
        }
    }

    private void SetClipboardRecording(bool on)
    {
        settings.ClipboardHistory = on;
        settings.Save();
        ApplyClipboardRecording();
    }

    private void CaptureClipboard()
    {
        clipboardDelay.Stop();
        if (!settings.ClipboardHistory) return;
        IDataObject? data = null;
        for (var attempt = 0; attempt < 6 && data is null; attempt++)
        {
            try
            {
                data = Clipboard.GetDataObject();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // Another program has the clipboard open; it is released within moments.
                System.Threading.Thread.Sleep(40);
            }
        }
        if (data is null) return;
        try
        {
            if (WindowsClipboard.Read(data) is { } capture) clipboardStore.Add(capture);
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.ExternalException or System.IO.IOException or ArgumentException)
        {
        }
    }

    private void ShowClipboardHistory()
    {
        if (historyForm is null || historyForm.IsDisposed)
        {
            historyForm = new ClipboardHistoryForm(clipboardStore, () => settings.ClipboardHistory, SetClipboardRecording,
                settings.ClipboardHotKey?.ToString() ?? string.Empty);
        }
        historyForm.Present();
    }

    private void RefreshMenu()
    {
        shortcutItem.Text = hotKeys.IsRegistered
            ? $"Fix text: {settings.HotKey}  (press twice for the whole field)"
            : passedToTerminal
                ? $"Fix text: {settings.HotKey}  (handled by the terminal in front)"
                : $"Shortcut {settings.HotKey} is unavailable";
    }

    // Sharing the shortcut with terminals --------------------------------------

    /// <summary>
    /// Window classes of terminal hosts: Windows Terminal and the classic console.
    /// A registered hot key never reaches the window in front, so while one of
    /// these is in front and sharing is active the hot key is released and
    /// PSReadLine receives the combination. Only the class name is looked at.
    /// </summary>
    private long terminalNoticeAt;

    private readonly System.Windows.Forms.Timer sharingTimer = new() { Interval = 200 };
    private bool passedToTerminal;

    private void ShareShortcutWithTerminals()
    {
        if (settingsForm is { IsDisposed: false }) return;
        var key = TerminalKey.Parse(settings.HotKey.ToString()) is { } combination ? TerminalKey.Resolve(combination, TerminalPlatform.Windows) : null;
        var pass = TerminalSharing.IsActive(settings.TerminalSharing, TerminalSharing.IntegrationSeen(AppSettings.Directory), key)
            && TerminalWindows.ForegroundIsTerminal();
        if (pass == passedToTerminal) return;
        passedToTerminal = pass;
        if (pass) hotKeys.Unregister();
        else hotKeys.Register(settings.HotKey);
        RefreshMenu();
    }

    // Hot key ----------------------------------------------------------------

    private void HotKeyPressed()
    {
        // In a terminal window the shortcut does nothing here, on any press and in
        // any mode: nothing is read from the window, nothing is written or pasted,
        // nothing is armed. The PowerShell integration is the only way in.
        if (TerminalWindows.ForegroundIsTerminal())
        {
            timer.Stop();
            capturedField = null;
            detector = new DoublePressDetector(settings.ClampedDoublePressMs);
            if (Environment.TickCount64 - terminalNoticeAt > 1500)
            {
                terminalNoticeAt = Environment.TickCount64;
                DiagnosticsLog.Record(new DiagnosticEvent(DiagnosticKind.Rejected, Rejection: Rejection.UnsupportedField), "terminal");
                ShowPopup(Messages.Terminal, null, 4000, withUndo: false);
            }
            return;
        }
        var now = unchecked((int)Environment.TickCount64);
        // RegisterHotKey with MOD_NOREPEAT reports each physical press once, so
        // every notification is a distinct press.
        var action = detector.Press(now, isRepeat: false);
        detector.Release();
        switch (action)
        {
            case PressAction.Armed:
                Arm();
                break;
            case PressAction.Double:
                // Second press inside the window: nothing has been changed yet, so
                // the whole field is fixed in one operation.
                timer.Stop();
                Run(CorrectionMode.WholeField);
                break;
            case PressAction.SingleThenArmed:
                timer.Stop();
                Run(CorrectionMode.SelectionOrLastWord);
                Arm();
                break;
        }
    }

    /// <summary>Remembers which field had focus and waits for a possible second press.</summary>
    private void Arm()
    {
        worker.Post(() => capturedField = focus.FocusedField());
        timerGeneration = detector.Generation;
        timer.Stop();
        timer.Interval = detector.WindowMs;
        timer.Start();
    }

    private void TimerFired()
    {
        timer.Stop();
        if (detector.Timeout(timerGeneration) == PressAction.Single) Run(CorrectionMode.SelectionOrLastWord);
    }

    // Correction -------------------------------------------------------------

    private void Run(CorrectionMode mode)
    {
        HidePopup();
        ForgetUndo();
        var current = settings;
        worker.Post(() =>
        {
            var captured = capturedField;
            capturedField = null;
            focus.Paster = current.PasteFallback ? new ClipboardPaster() : null;
            var pair = EmbeddedLayouts.Pair(store, current.ArabicLayout, current.EnglishLayout);
            // Switch only to the exact layouts the conversion uses.
            switcher.LatinKlid = EmbeddedLayouts.Klid(pair.Latin) ?? InputLanguageSwitcher.NoSystemLayout;
            switcher.ArabicKlid = EmbeddedLayouts.Klid(pair.Arabic) ?? InputLanguageSwitcher.NoSystemLayout;
            var engine = new CorrectionEngine(new CorrectionPlanner(pair), focus, switcher) { SwitchesLayout = current.SwitchLayout };
            var result = engine.Correct(mode, captured);
            var anchored = captured as IAnchoredField;

            if (result.Success is { } success)
            {
                // The engine re-reads the focused field; that object performed the write.
                anchored = success.Undo.Field as IAnchoredField;
                DiagnosticsLog.Record(
                    new DiagnosticEvent(DiagnosticKind.Corrected, mode, null, success.Undo.ReplacedRange.Length, success.LayoutSwitched),
                    $"strategy={anchored?.LastWriteStrategy}");
                var anchor = anchored?.TextAnchor() ?? anchored?.FieldBounds();
                OnUi(() =>
                {
                    lastUndo = (engine, success.Undo);
                    undoItem.Enabled = true;
                    ShowPopup(mode == CorrectionMode.WholeField ? "Field fixed" : "Fixed", anchor, 6000, withUndo: true);
                });
            }
            else
            {
                var rejection = result.Rejection ?? Rejection.WriteFailed;
                DiagnosticsLog.Record(new DiagnosticEvent(DiagnosticKind.Rejected, mode, rejection));
                var anchor = anchored?.FieldBounds();
                OnUi(() => ShowPopup(Messages.For(rejection), anchor, 2200, withUndo: false));
            }
        });
    }

    private void UndoLast()
    {
        if (lastUndo is not { } pending) return;
        HidePopup();
        ForgetUndo();
        worker.Post(() =>
        {
            var rejection = pending.Engine.Undo(pending.Record);
            var anchor = (pending.Record.Field as IAnchoredField)?.FieldBounds();
            DiagnosticsLog.Record(rejection is null
                ? new DiagnosticEvent(DiagnosticKind.Undone, Utf16Length: pending.Record.ReplacedRange.Length)
                : new DiagnosticEvent(DiagnosticKind.UndoRejected, Rejection: rejection));
            OnUi(() => ShowPopup(
                rejection is null ? "Restored" : "Can't undo: the text has changed", anchor, 2000, withUndo: false));
        });
    }

    /// <summary>The original text is kept only while Undo is on offer.</summary>
    private void ForgetUndo()
    {
        lastUndo = null;
        undoItem.Enabled = false;
    }

    private void OnUi(Action action)
    {
        if (dispatcher.IsHandleCreated && !dispatcher.IsDisposed) dispatcher.BeginInvoke(action);
    }

    // Popup ------------------------------------------------------------------

    private void ShowPopup(string message, Rectangle? anchor, int durationMs, bool withUndo)
    {
        HidePopup();
        var screen = anchor is { } rect ? Screen.FromRectangle(rect) : Screen.FromPoint(Cursor.Position);
        popup = new UndoPopup(message, withUndo ? UndoLast : null, durationMs);
        popup.Expired += (_, _) =>
        {
            if (withUndo) ForgetUndo();
        };
        popup.Location = PopupPlacement.Compute(popup.Size, anchor, screen.WorkingArea);
        popup.ShowWithoutActivating();
    }

    private void HidePopup()
    {
        var old = popup;
        popup = null;
        if (old is not null && !old.IsDisposed) old.Close();
    }

    // Updates ----------------------------------------------------------------

    /// <summary>
    /// Finishes or undoes an update that was in progress when Baddel last closed,
    /// and says so. See <see cref="PortableUpdate.AtStart"/>.
    /// </summary>
    private void ResolvePendingUpdate()
    {
        if (WindowsUpdater.InstallFolder is not { } folder) return;
        var waiting = UpdateState.Load(WindowsUpdater.Directory)?.Version;
        switch (PortableUpdate.AtStart(folder, WindowsUpdater.Directory, Program.Version, settings.Channel, WindowsUpdater.Kind))
        {
            case PortableStart.Finished:
                icon.ShowBalloonTip(6000, "Baddel", $"Baddel was updated to {Program.Version}.", ToolTipIcon.Info);
                if (PortableUpdate.OwnedWorkFolder(folder, WindowsUpdater.Directory) is not null) RemoveLeftoversSoon(folder);
                break;
            case PortableStart.RolledBack:
                icon.ShowBalloonTip(
                    8000, "Baddel", "An update was interrupted. The previous version was put back; nothing else changed.", ToolTipIcon.Warning);
                break;
            case PortableStart.ReadyToInstall when waiting is not null:
                updateItem.Text = $"Install Baddel {waiting}…";
                break;
        }
    }

    /// <summary>
    /// Removes the old files of an update that has finished, once the version that
    /// was replaced has gone. Only a work folder this updater can prove is its own,
    /// and marked finished, is touched (<see cref="PortableUpdate.RemoveFinishedLeftovers"/>);
    /// after 30 tries the next start finishes it.
    /// </summary>
    private void RemoveLeftoversSoon(string folder)
    {
        leftoversTimer.Tick += (_, _) =>
        {
            leftoversAttempts++;
            if (PortableUpdate.RemoveFinishedLeftovers(folder, WindowsUpdater.Directory) || leftoversAttempts >= 30) leftoversTimer.Stop();
        };
        leftoversTimer.Start();
    }

    /// <summary>
    /// The menu item: looks for a newer release and, if this installation can take
    /// it, offers to download and install it. Each step asks first.
    /// </summary>
    private async void CheckForUpdates()
    {
        if (updateBusy) return;
        updateBusy = true;
        try
        {
            await RunUpdate();
        }
        catch (Exception)
        {
            MessageBox.Show("The update could not be completed. Nothing was changed.", "Baddel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            updateBusy = false;
        }
    }

    private async System.Threading.Tasks.Task RunUpdate()
    {
        var channel = settings.Channel;
        using var transport = new HttpUpdateTransport(Program.Version);
        var flow = WindowsUpdater.Flow(transport);
        var offer = await flow.OfferAsync(channel, WindowsUpdater.Kind);
        if (offer is null)
        {
            MessageBox.Show("The release list could not be read. Check your connection and try again.", "Baddel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        NoteOffer(offer);
        var kind = channel == UpdateChannel.Stable ? "stable release" : "release";
        if (offer.Kind == UpdateOfferKind.UpToDate)
        {
            MessageBox.Show(
                offer.Latest is not null
                    ? $"Baddel is up to date. You have {Program.Version}; the newest {kind} is {offer.Latest}."
                    : $"There is no {kind} yet. You have {Program.Version}.\n\nTo hear about previews, choose \"Stable releases and previews\" in Settings.",
                "Baddel");
            return;
        }

        var obstacle = offer.Kind == UpdateOfferKind.ManualOnly ? UpdateOffer.Describe(offer.Reason) : WindowsUpdater.WhyCannotInstall();
        if (obstacle is not null || offer.Package is not { } package)
        {
            var open = MessageBox.Show(
                $"Baddel {offer.Latest} is available. You have {Program.Version}.\n\n{obstacle}\n\n"
                + "Open the release page to download it and check its SHA-256?",
                "Baddel", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (open == DialogResult.Yes && offer.ReleasePage is not null) OpenPage(offer.ReleasePage);
            return;
        }

        var download = MessageBox.Show(
            $"Baddel {package.Version} is available. You have {Program.Version}.\n\n"
            + "Download it now? Baddel checks the download against the signed update manifest and asks again before installing.\n\n"
            + "Yes: download it.   No: open the release page instead.",
            "Baddel", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
        if (download == DialogResult.No) OpenPage(package.ReleasePage);
        if (download != DialogResult.Yes) return;

        PreparedUpdate prepared;
        using (var progress = new UpdateProgressForm(package.Version))
        {
            progress.Show();
            prepared = await flow.PrepareAsync(package, channel, WindowsUpdater.Arch, WindowsUpdater.OsVersion, progress.Reporter, progress.Cancellation);
            progress.Finish();
        }
        if (prepared.Failure is { } failure)
        {
            if (failure != UpdateFailure.Cancelled)
            {
                MessageBox.Show(WindowsUpdater.Describe(prepared) + "\n\nNothing was installed.", "Baddel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return;
        }
        updateItem.Text = $"Install Baddel {package.Version}…";

        var install = MessageBox.Show(
            package.Kind == UpdatePackageKind.WindowsSetup
                ? $"Baddel {package.Version} is downloaded and verified.\n\nInstall it now? Baddel closes, the Baddel installer updates it for your "
                  + "account (no administrator rights are needed) and opens it again. Your settings and start at sign-in are kept."
                : $"Baddel {package.Version} is downloaded and verified.\n\nInstall it now? Baddel closes, replaces its files in\n"
                  + $"{WindowsUpdater.InstallFolder}\nand opens again. Your settings are kept, and the current version is kept until the new one has started.",
            "Baddel", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (install != DialogResult.Yes) return;

        var error = await System.Threading.Tasks.Task.Run(() => WindowsUpdater.Install(prepared.File!, package, channel));
        if (error is null)
        {
            // The new version is starting and waits for this one to leave.
            ExitThread();
            return;
        }
        MessageBox.Show(error, "Baddel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void NoteOffer(UpdateOfferResult offer)
    {
        updateItem.Text = offer.Kind switch
        {
            UpdateOfferKind.Installable => $"Install Baddel {offer.Latest}…",
            UpdateOfferKind.ManualOnly => $"Baddel {offer.Latest} is available…",
            _ => "Check for updates…",
        };
    }

    /// <summary>
    /// The opt-in daily check. It shows no window. With the second opt-in it also
    /// downloads and verifies an update this installation can take; installing
    /// still waits for the menu item.
    /// </summary>
    private async void CheckAutomaticallyIfDue()
    {
        if (!settings.CheckForUpdatesAutomatically || updateBusy) return;
        if (settings.LastAutomaticUpdateCheckUtc is { } last && DateTime.UtcNow - last < TimeSpan.FromHours(24)) return;
        settings.LastAutomaticUpdateCheckUtc = DateTime.UtcNow;
        try
        {
            settings.Save();
        }
        catch (Exception)
        {
        }
        updateBusy = true;
        try
        {
            using var transport = new HttpUpdateTransport(Program.Version);
            var flow = WindowsUpdater.Flow(transport);
            if (await flow.OfferAsync(settings.Channel, WindowsUpdater.Kind) is not { } offer) return;
            NoteOffer(offer);
            if (offer.Package is not { } package || !settings.DownloadUpdatesAutomatically || WindowsUpdater.WhyCannotInstall() is not null) return;
            var prepared = await flow.PrepareAsync(package, settings.Channel, WindowsUpdater.Arch, WindowsUpdater.OsVersion);
            if (prepared.Failure is null)
            {
                icon.ShowBalloonTip(
                    6000, "Baddel", $"Baddel {package.Version} is downloaded and verified. Choose \"Install Baddel {package.Version}…\" in the menu to install it.",
                    ToolTipIcon.Info);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            updateBusy = false;
        }
    }

    /// <summary>Opens an official release page in the default browser; anything else is ignored.</summary>
    private static void OpenPage(string page)
    {
        if (!page.StartsWith(UpdateCheck.OfficialReleasePrefix, StringComparison.Ordinal)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page) { UseShellExecute = true });
        }
        catch (Exception)
        {
        }
    }

    // Settings ---------------------------------------------------------------

    private void ShowSettings()
    {
        if (settingsForm is { IsDisposed: false })
        {
            settingsForm.Activate();
            return;
        }
        settingsForm = new SettingsForm(settings, hotKeys, store);
        settingsForm.Applied += updated =>
        {
            updated.LastAutomaticUpdateCheckUtc = settings.LastAutomaticUpdateCheckUtc;
            // History is switched on and off in its own window; Settings never overrides that.
            updated.ClipboardHistory = settings.ClipboardHistory;
            var historyKeyChanged = updated.ClipboardShortcut != settings.ClipboardShortcut || updated.Shortcut != settings.Shortcut;
            var channelChanged = updated.Channel != settings.Channel;
            settings = updated;
            settings.Save();
            if (historyKeyChanged)
            {
                RegisterHistoryKey();
                historyForm?.Dispose();
                historyForm = null;
            }
            if (channelChanged && !updateBusy)
            {
                // A package downloaded for one channel is not offered on another.
                UpdateState.Resolve(WindowsUpdater.Directory, Program.Version, settings.Channel, WindowsUpdater.Kind, (_, _) => true);
                updateItem.Text = "Check for updates…";
            }
            CheckAutomaticallyIfDue();
            detector = new DoublePressDetector(settings.ClampedDoublePressMs);
            timer.Stop();
            capturedField = null;
            RefreshMenu();
        };
        settingsForm.FormClosed += (_, _) =>
        {
            // Leave the working shortcut registered whatever happened in the dialog.
            if (!hotKeys.IsRegistered) hotKeys.Register(settings.HotKey);
            RefreshMenu();
        };
        settingsForm.Show();
        settingsForm.Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            icon.Visible = false;
            icon.Dispose();
            timer.Dispose();
            updateTimer.Dispose();
            leftoversTimer.Dispose();
            hotKeys.Dispose();
            historyKeys.Dispose();
            clipboardDelay.Dispose();
            clipboardListener?.Dispose();
            historyForm?.Dispose();
            commands?.Dispose();
            worker.Dispose();
            dispatcher.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class Messages
{
    public const string Terminal = "Baddel doesn't edit terminal windows directly. Set up the PowerShell integration (terminal guide) to use it here.";

    public static string For(Rejection rejection) => rejection switch
    {
        Rejection.SecureField => "Secure field — skipped",
        Rejection.NoFocusedField or Rejection.UnsupportedField or Rejection.ReadFailed => "This field isn't supported",
        Rejection.FocusChanged => "Focus changed — nothing was modified",
        Rejection.FieldChanged => "The text changed — nothing was modified",
        Rejection.FieldTooLarge => "Field too large — skipped",
        Rejection.EmptyField or Rejection.NoWord or Rejection.NothingToConvert => "Nothing to fix",
        Rejection.AmbiguousDirection => "Can't tell which layout was meant",
        Rejection.InvalidRange => "Couldn't locate the text",
        Rejection.WriteFailed => "This app didn't accept the change",
        Rejection.VerificationFailed => "Couldn't verify the change",
        _ => "Can't undo: the text has changed",
    };
}

internal static class TrayIcon
{
    /// <summary>
    /// The application's own icon (the logo compiled into Baddel.exe). If Windows
    /// cannot provide it, a simple icon is drawn instead.
    /// </summary>
    public static Icon Create()
    {
        try
        {
            if (Environment.ProcessPath is { } path && Icon.ExtractAssociatedIcon(path) is { } icon) return icon;
        }
        catch (Exception)
        {
        }
        return Draw();
    }

    private static Icon Draw()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var background = new SolidBrush(Color.FromArgb(0x0E, 0x10, 0x16));
            graphics.FillEllipse(background, 1, 1, 30, 30);
            using var font = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var ivory = new SolidBrush(Color.FromArgb(0xF3, 0xF1, 0xEC));
            graphics.DrawString("ب", font, ivory, new RectangleF(0, 0, 32, 30), format);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }
}

/// <summary>
/// A message-only window named "Baddel.Commands" through which another process of the same
/// user asks the running Baddel to do what its menu does: check for updates. Only a
/// registered message is understood, and it carries nothing.
/// </summary>
internal sealed class CommandWindow : NativeWindow, IDisposable
{
    public const string Title = "Baddel.Commands";
    public static readonly uint CheckForUpdatesMessage = RegisterWindowMessageW("Baddel.CheckForUpdates");
    private readonly Action checkForUpdates;

    public CommandWindow(Action checkForUpdates)
    {
        this.checkForUpdates = checkForUpdates;
        CreateHandle(new CreateParams { Caption = Title, Parent = new IntPtr(-3) });
    }

    protected override void WndProc(ref Message m)
    {
        if ((uint)m.Msg == CheckForUpdatesMessage)
        {
            checkForUpdates();
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
    }

    /// <summary>Asks the running Baddel to check for updates; false if none is running.</summary>
    public static bool Send()
    {
        var window = FindWindowExW(new IntPtr(-3), IntPtr.Zero, null, Title);
        return window != IntPtr.Zero && PostMessageW(window, CheckForUpdatesMessage, IntPtr.Zero, IntPtr.Zero);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? title);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}

