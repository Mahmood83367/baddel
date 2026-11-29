using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Baddel.Linux.Clipboard;

namespace Baddel.Linux;

/// <summary>
/// Baddel Settings: <c>baddel --settings</c>, opened from the "Baddel Settings" menu entry.
/// A GTK 3 window, one at a time, for what a Linux user otherwise needs a terminal for:
/// starting Baddel at sign-in, clipboard history and its shortcut, and whether Baddel is
/// running. Every change is made at once through the same code as the matching command
/// (<c>--autostart</c>, <c>--clipboard</c>), and the running Baddel is told about it.
/// The correction settings stay in <c>settings.json</c>; this window shows them.
/// </summary>
public static unsafe class SettingsWindow
{
    private const string Gtk = "libgtk-3.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GioLib = "libgio-2.0.so.0";

    private static IntPtr window, signIn, signInNote, history, shortcutEntry, shortcutNote, runningNote, startButton;
    private static bool updating;

    public static int Run()
    {
        IntPtr application;
        try
        {
            g_set_prgname("app.baddel.Settings");
            application = gtk_application_new("app.baddel.Settings", 0);
        }
        catch (DllNotFoundException)
        {
            Console.Error.WriteLine("The settings window needs GTK 3 (on Debian and Ubuntu: the libgtk-3-0 package). "
                + "The same settings are available as commands: baddel --autostart, baddel --clipboard.");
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
            Refresh();
            gtk_window_present(window);
            return;
        }
        window = gtk_application_window_new(app);
        gtk_window_set_title(window, "Baddel Settings");
        gtk_window_set_icon_name(window, "baddel");
        gtk_window_set_default_size(window, 520, -1);
        var box = gtk_box_new(1, 8);
        gtk_container_set_border_width(box, 14);
        gtk_container_add(window, box);

        Heading(box, "Start");
        signIn = Check(box, "_Start Baddel when you sign in", 1);
        signInNote = Note(box);
        runningNote = Note(box);
        startButton = gtk_button_new_with_mnemonic("Start _Baddel now");
        Connect(startButton, "clicked", 4);
        gtk_box_pack_start(box, startButton, 0, 0, 0);

        Heading(box, "Clipboard history");
        history = Check(box, "_Keep clipboard history on this computer", 2);
        var row = gtk_box_new(0, 6);
        gtk_box_pack_start(row, Label("Shortcut to open Clipboard History:"), 0, 0, 0);
        shortcutEntry = gtk_entry_new();
        gtk_entry_set_width_chars(shortcutEntry, 18);
        gtk_box_pack_start(row, shortcutEntry, 0, 0, 0);
        var apply = gtk_button_new_with_mnemonic("_Apply");
        Connect(apply, "clicked", 3);
        gtk_box_pack_start(row, apply, 0, 0, 0);
        gtk_box_pack_start(box, row, 0, 0, 0);
        shortcutNote = Note(box);
        var open = gtk_button_new_with_mnemonic("_Open Clipboard History");
        Connect(open, "clicked", 5);
        gtk_box_pack_start(box, open, 0, 0, 0);

        Heading(box, "Correction");
        var correction = LinuxSettings.Load();
        Note(box, $"Shortcut: {correction.Shortcut}. Layouts: {correction.LatinXkbLayout} and {correction.ArabicXkbLayout}. "
            + $"These are set in {System.IO.Path.Combine(LinuxSettings.Directory, "settings.json")}; see the Linux guide.");

        g_timeout_add(1500, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&OnTick, IntPtr.Zero);
        Refresh();
        gtk_widget_show_all(window);
        gtk_window_present(window);
    }

    private static void Heading(IntPtr box, string text)
    {
        var label = gtk_label_new(null);
        gtk_label_set_markup(label, "<b>" + System.Security.SecurityElement.Escape(text) + "</b>");
        gtk_label_set_xalign(label, 0);
        gtk_box_pack_start(box, label, 0, 0, 4);
    }

    private static IntPtr Label(string text)
    {
        var label = gtk_label_new(text);
        gtk_label_set_xalign(label, 0);
        return label;
    }

    private static IntPtr Note(IntPtr box, string text = "")
    {
        var label = Label(text);
        gtk_label_set_line_wrap(label, 1);
        gtk_label_set_max_width_chars(label, 64);
        gtk_box_pack_start(box, label, 0, 0, 0);
        return label;
    }

    private static IntPtr Check(IntPtr box, string text, int action)
    {
        var check = gtk_check_button_new_with_mnemonic(text);
        g_signal_connect_data(check, "toggled", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnToggled, (IntPtr)action, IntPtr.Zero, 0);
        gtk_box_pack_start(box, check, 0, 0, 0);
        return check;
    }

    private static void Connect(IntPtr button, string signal, int action) =>
        g_signal_connect_data(button, signal, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnClicked, (IntPtr)action, IntPtr.Zero, 0);

    private static void Refresh()
    {
        updating = true;
        var autostart = Autostart.Read();
        gtk_toggle_button_set_active(signIn, autostart == Autostart.State.On ? 1 : 0);
        gtk_widget_set_sensitive(signIn, autostart == Autostart.State.Foreign ? 0 : 1);
        gtk_label_set_text(signInNote, autostart switch
        {
            Autostart.State.Foreign => $"{Autostart.FilePath} was not written by Baddel, so Baddel leaves it alone.",
            Autostart.State.Stale => "The sign-in entry points at a Baddel that is no longer there. Untick and tick again to repair it.",
            _ => Session.IsWayland
                ? "Uses your desktop's standard autostart folder. On Wayland, also bind a shortcut to “baddel --trigger” in your desktop's keyboard settings."
                : "Uses your desktop's standard autostart folder (~/.config/autostart).",
        });
        gtk_toggle_button_set_active(history, ClipboardSettings.Recording ? 1 : 0);
        if (gtk_widget_has_focus(shortcutEntry) == 0) gtk_entry_set_text(shortcutEntry, ClipboardSettings.Shortcut);
        var running = TriggerChannel.Send("ping");
        gtk_label_set_text(runningNote, running ? "Baddel is running." : "Baddel is not running now: no correction shortcut and no clipboard history until it starts.");
        gtk_widget_set_sensitive(startButton, running ? 0 : 1);
        ShowShortcutNote(null);
        updating = false;
    }

    private static void ShowShortcutNote(string? problem)
    {
        string text;
        if (problem is not null) text = problem;
        else if (Session.IsWayland)
        {
            text = "On Wayland a program cannot hold a shortcut of its own. Bind one in your desktop's keyboard settings to the command: baddel --clipboard-history";
        }
        else if (string.IsNullOrWhiteSpace(ClipboardSettings.Shortcut)) text = "No shortcut. Open Clipboard History from the applications menu.";
        else text = "Press it anywhere while Baddel is running. Empty the box to have none.";
        gtk_label_set_text(shortcutNote, text);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnTick(IntPtr data)
    {
        if (window != IntPtr.Zero && gtk_widget_get_visible(window) != 0) Refresh();
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnToggled(IntPtr check, IntPtr data)
    {
        if (updating) return;
        var on = gtk_toggle_button_get_active(check) != 0;
        if ((int)data == 1)
        {
            var problem = on ? Autostart.Enable(Autostart.ProgramPath()) : Autostart.Disable();
            if (problem is not null) gtk_label_set_text(signInNote, "Not changed: " + problem);
        }
        else
        {
            ClipboardSettings.SetRecording(on);
            TriggerChannel.Send("clipboard");
        }
        Refresh();
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnClicked(IntPtr button, IntPtr data)
    {
        switch ((int)data)
        {
            case 3:
                var text = (Marshal.PtrToStringUTF8(gtk_entry_get_text(shortcutEntry)) ?? string.Empty).Trim();
                if (text.Length > 0 && Session.ParseCombination(text) is null)
                {
                    ShowShortcutNote("Not a shortcut Baddel can use: write it like Alt+Shift+v, with Ctrl, Alt or Super and one key.");
                    return;
                }
                if (text.Length > 0 && Session.ParseCombination(text) is { } combination && Session.ParseCombination(LinuxSettings.Load().Shortcut) is { } correction
                    && string.Equals(combination.Key, correction.Key, StringComparison.OrdinalIgnoreCase) && combination.Modifiers == correction.Modifiers)
                {
                    ShowShortcutNote("That is the correction shortcut. Choose another one.");
                    return;
                }
                ClipboardSettings.SetShortcut(text);
                TriggerChannel.Send("clipboard");
                gtk_widget_grab_focus(window);
                Refresh();
                break;
            case 4:
                Launch(null);
                Refresh();
                break;
            case 5:
                Launch("--clipboard-history");
                break;
        }
    }

    private static void Launch(string? argument)
    {
        if (Environment.ProcessPath is not { } program) return;
        try
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = false };
            if (argument is not null) info.ArgumentList.Add(argument);
            Process.Start(info)?.Dispose();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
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
    [DllImport(Gtk)] private static extern void gtk_container_add(IntPtr container, IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_container_set_border_width(IntPtr container, uint width);
    [DllImport(Gtk)] private static extern IntPtr gtk_check_button_new_with_mnemonic(string label);
    [DllImport(Gtk)] private static extern int gtk_toggle_button_get_active(IntPtr button);
    [DllImport(Gtk)] private static extern void gtk_toggle_button_set_active(IntPtr button, int active);
    [DllImport(Gtk)] private static extern IntPtr gtk_label_new(string? text);
    [DllImport(Gtk)] private static extern void gtk_label_set_text(IntPtr label, string text);
    [DllImport(Gtk)] private static extern void gtk_label_set_markup(IntPtr label, string markup);
    [DllImport(Gtk)] private static extern void gtk_label_set_xalign(IntPtr label, float xalign);
    [DllImport(Gtk)] private static extern void gtk_label_set_line_wrap(IntPtr label, int wrap);
    [DllImport(Gtk)] private static extern void gtk_label_set_max_width_chars(IntPtr label, int chars);
    [DllImport(Gtk)] private static extern IntPtr gtk_entry_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_entry_get_text(IntPtr entry);
    [DllImport(Gtk)] private static extern void gtk_entry_set_text(IntPtr entry, string text);
    [DllImport(Gtk)] private static extern void gtk_entry_set_width_chars(IntPtr entry, int chars);
    [DllImport(Gtk)] private static extern IntPtr gtk_button_new_with_mnemonic(string label);
    [DllImport(Gtk)] private static extern void gtk_widget_show_all(IntPtr widget);
    [DllImport(Gtk)] private static extern int gtk_widget_get_visible(IntPtr widget);
    [DllImport(Gtk)] private static extern int gtk_widget_has_focus(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_set_sensitive(IntPtr widget, int sensitive);
    [DllImport(Gtk)] private static extern void gtk_widget_grab_focus(IntPtr widget);
}
