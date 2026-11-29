using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Baddel.Core;

namespace Baddel.Linux;

/// <summary>
/// Baddel Updates: <c>baddel --update-window</c>, the "Check for Updates" action of Baddel's
/// menu entry. The same steps as <c>baddel --update</c>, in a GTK 3 window: check, then
/// Download and Install with progress and Cancel, then the install that belongs to this
/// copy (a per-user installation is replaced and Baddel restarted; a .deb is handed to the
/// package manager, which asks for an administrator's approval). Each step waits for the
/// user's click. Nothing is installed from a download that did not pass its checks.
/// </summary>
public static unsafe class UpdateWindow
{
    private const string Gtk = "libgtk-3.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GioLib = "libgio-2.0.so.0";

    private static readonly ConcurrentQueue<Action> uiWork = new();
    private static IntPtr window, message, bar, primary, cancel;
    private static string version = "0.0.0";
    private static LinuxUpdater.Situation here = null!;
    private static UpdateChannel channel = UpdateChannel.Stable;
    private static UpdateOfferResult? offer;
    private static PreparedUpdate? prepared;
    private static CancellationTokenSource? downloading;
    private static int stage; // 0 checking, 1 offer, 2 downloading, 3 ready, 4 installing, 5 done

    public static int Run(string currentVersion, string? channelName)
    {
        version = currentVersion;
        here = LinuxUpdater.Here();
        channel = UpdateCheck.ParseChannel(channelName) ?? UpdateChannel.Stable;
        IntPtr application;
        try
        {
            g_set_prgname("app.baddel.Updates");
            application = gtk_application_new("app.baddel.Updates", 0);
        }
        catch (DllNotFoundException)
        {
            Console.Error.WriteLine("The updates window needs GTK 3 (libgtk-3-0). In a terminal: baddel --update");
            return 1;
        }
        g_signal_connect_data(application, "activate", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnActivate, IntPtr.Zero, IntPtr.Zero, 0);
        var status = g_application_run(application, 0, IntPtr.Zero);
        g_object_unref(application);
        return status;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnActivate(IntPtr app, IntPtr data)
    {
        if (window != IntPtr.Zero)
        {
            gtk_window_present(window);
            return;
        }
        window = gtk_application_window_new(app);
        gtk_window_set_title(window, "Baddel Updates");
        gtk_window_set_icon_name(window, "baddel");
        gtk_window_set_default_size(window, 480, -1);
        var box = gtk_box_new(1, 10);
        gtk_container_set_border_width(box, 16);
        gtk_container_add(window, box);
        message = gtk_label_new("Checking for updates…");
        gtk_label_set_xalign(message, 0);
        gtk_label_set_line_wrap(message, 1);
        gtk_label_set_selectable(message, 1);
        gtk_label_set_max_width_chars(message, 60);
        gtk_box_pack_start(box, message, 0, 0, 0);
        bar = gtk_progress_bar_new();
        gtk_box_pack_start(box, bar, 0, 0, 0);
        var buttons = gtk_box_new(0, 6);
        cancel = gtk_button_new_with_mnemonic("_Cancel");
        primary = gtk_button_new_with_mnemonic("_Download and Install");
        g_signal_connect_data(cancel, "clicked", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnCancel, IntPtr.Zero, IntPtr.Zero, 0);
        g_signal_connect_data(primary, "clicked", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnPrimary, IntPtr.Zero, IntPtr.Zero, 0);
        gtk_box_pack_end(buttons, primary, 0, 0, 0);
        gtk_box_pack_end(buttons, cancel, 0, 0, 0);
        gtk_box_pack_start(box, buttons, 0, 0, 0);
        g_timeout_add(100, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&OnTick, IntPtr.Zero);
        gtk_widget_show_all(window);
        gtk_widget_hide(bar);
        gtk_widget_set_sensitive(primary, 0);
        gtk_window_present(window);
        Task.Run(Check);
    }

    private static void Ui(Action action) => uiWork.Enqueue(action);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnTick(IntPtr data)
    {
        while (uiWork.TryDequeue(out var action)) action();
        return 1;
    }

    private static void Show(string text, string? button, bool cancelable)
    {
        gtk_label_set_text(message, text);
        if (button is null)
        {
            gtk_widget_hide(primary);
        }
        else
        {
            gtk_button_set_label(primary, button);
            gtk_widget_show(primary);
            gtk_widget_set_sensitive(primary, 1);
        }
        gtk_button_set_label(cancel, cancelable ? "_Cancel" : "_Close");
    }

    private static void Check()
    {
        if (here.Kind == LinuxInstallKind.UserInstall)
        {
            // An update that was cut off earlier is dealt with first.
            var (recovery, recovered) = LinuxUpdater.Recover(here.Home, LinuxUpdater.Directory);
            if (recovery == LinuxUpdater.Recovery.Failed)
            {
                Ui(() => { stage = 5; Show(recovered ?? "An earlier update could not be undone.", null, false); });
                return;
            }
        }
        using var transport = new HttpUpdateTransport(version);
        var result = new UpdateFlow(transport, UpdateTrust.Keys, version, LinuxUpdater.Directory).OfferAsync(channel, here.PackageKind).GetAwaiter().GetResult();
        Ui(() =>
        {
            offer = result;
            if (result is null)
            {
                stage = 5;
                Show("The release list could not be read. Check your connection and try again.", null, false);
            }
            else if (result.Kind == UpdateOfferKind.UpToDate)
            {
                stage = 5;
                Show($"Baddel is up to date. You have {version}" + (result.Latest is null ? "." : $"; the newest is {result.Latest}."), null, false);
            }
            else if (LinuxUpdater.Obstacle(result, here) is { } obstacle || result.Package is null)
            {
                stage = 5;
                Show($"Baddel {result.Latest} is available. You have {version}.\n\n{LinuxUpdater.Obstacle(result, here)}\n\nDownload it from {result.ReleasePage}", null, false);
            }
            else
            {
                stage = 1;
                Show($"Baddel {result.Latest} is available. You have {version}.\n\nDownload it now? It is checked against the signed update manifest, and you are asked again before anything is installed.",
                    "_Download", true);
            }
        });
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnPrimary(IntPtr button, IntPtr data)
    {
        if (stage == 1 && offer?.Package is { } package)
        {
            stage = 2;
            downloading = new CancellationTokenSource();
            gtk_widget_set_sensitive(primary, 0);
            gtk_widget_show(bar);
            gtk_label_set_text(message, $"Downloading Baddel {package.Version}…");
            var token = downloading.Token;
            var progress = new Progress<(long Received, long Total)>(value =>
                Ui(() => gtk_progress_bar_set_fraction(bar, value.Total > 0 ? Math.Min(1.0, (double)value.Received / value.Total) : 0)));
            Task.Run(() =>
            {
                using var transport = new HttpUpdateTransport(version);
                var result = new UpdateFlow(transport, UpdateTrust.Keys, version, LinuxUpdater.Directory)
                    .PrepareAsync(package, channel, "x64", Environment.OSVersion.Version.ToString(2), progress, token).GetAwaiter().GetResult();
                Ui(() =>
                {
                    prepared = result;
                    gtk_widget_hide(bar);
                    if (result.Failure is not null)
                    {
                        stage = 5;
                        Show(LinuxUpdater.Describe(result), null, false);
                        return;
                    }
                    stage = 3;
                    Show(here.Kind == LinuxInstallKind.Deb
                            ? LinuxUpdater.PackageKit() is null
                                ? $"Baddel {package.Version} is downloaded and verified. Your package manager installs it:\n\nsudo apt install {result.File}"
                                : $"Baddel {package.Version} is downloaded and verified.\n\nInstall it with your package manager? Your system asks for an administrator's approval."
                            : $"Baddel {package.Version} is downloaded and verified.\n\nInstall it now? A running Baddel is restarted. Your settings are kept.",
                        here.Kind == LinuxInstallKind.Deb && LinuxUpdater.PackageKit() is null ? null : "_Install", true);
                });
            });
            return;
        }
        if (stage == 3 && offer?.Package is { } verified && prepared is { File: not null } file)
        {
            stage = 4;
            gtk_widget_set_sensitive(primary, 0);
            gtk_widget_set_sensitive(cancel, 0);
            gtk_label_set_text(message, $"Installing Baddel {verified.Version}…");
            Task.Run(() =>
            {
                var (_, text) = LinuxUpdater.InstallPrepared(file, verified, here, channel, version);
                Ui(() =>
                {
                    stage = 5;
                    gtk_widget_set_sensitive(cancel, 1);
                    Show(text, null, false);
                });
            });
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnCancel(IntPtr button, IntPtr data)
    {
        if (stage == 2)
        {
            downloading?.Cancel();
            return;
        }
        gtk_widget_destroy(window);
    }

    [DllImport(GLib)] private static extern void g_set_prgname(string name);
    [DllImport(GLib)] private static extern uint g_timeout_add(uint interval, IntPtr function, IntPtr data);
    [DllImport(GObject)] private static extern ulong g_signal_connect_data(IntPtr instance, string signal, IntPtr handler, IntPtr data, IntPtr destroy, int flags);
    [DllImport(GObject)] private static extern void g_object_unref(IntPtr instance);
    [DllImport(GioLib)] private static extern int g_application_run(IntPtr application, int argc, IntPtr argv);
    [DllImport(Gtk)] private static extern IntPtr gtk_application_new(string id, int flags);
    [DllImport(Gtk)] private static extern IntPtr gtk_application_window_new(IntPtr application);
    [DllImport(Gtk)] private static extern void gtk_window_set_title(IntPtr window, string title);
    [DllImport(Gtk)] private static extern void gtk_window_set_icon_name(IntPtr window, string name);
    [DllImport(Gtk)] private static extern void gtk_window_set_default_size(IntPtr window, int width, int height);
    [DllImport(Gtk)] private static extern void gtk_window_present(IntPtr window);
    [DllImport(Gtk)] private static extern IntPtr gtk_box_new(int orientation, int spacing);
    [DllImport(Gtk)] private static extern void gtk_box_pack_start(IntPtr box, IntPtr child, int expand, int fill, uint padding);
    [DllImport(Gtk)] private static extern void gtk_box_pack_end(IntPtr box, IntPtr child, int expand, int fill, uint padding);
    [DllImport(Gtk)] private static extern void gtk_container_add(IntPtr container, IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_container_set_border_width(IntPtr container, uint width);
    [DllImport(Gtk)] private static extern IntPtr gtk_label_new(string? text);
    [DllImport(Gtk)] private static extern void gtk_label_set_text(IntPtr label, string text);
    [DllImport(Gtk)] private static extern void gtk_label_set_xalign(IntPtr label, float xalign);
    [DllImport(Gtk)] private static extern void gtk_label_set_line_wrap(IntPtr label, int wrap);
    [DllImport(Gtk)] private static extern void gtk_label_set_selectable(IntPtr label, int selectable);
    [DllImport(Gtk)] private static extern void gtk_label_set_max_width_chars(IntPtr label, int chars);
    [DllImport(Gtk)] private static extern IntPtr gtk_progress_bar_new();
    [DllImport(Gtk)] private static extern void gtk_progress_bar_set_fraction(IntPtr bar, double fraction);
    [DllImport(Gtk)] private static extern IntPtr gtk_button_new_with_mnemonic(string label);
    [DllImport(Gtk)] private static extern void gtk_button_set_label(IntPtr button, string label);
    [DllImport(Gtk)] private static extern void gtk_widget_show_all(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_show(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_hide(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_destroy(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_set_sensitive(IntPtr widget, int sensitive);
}
