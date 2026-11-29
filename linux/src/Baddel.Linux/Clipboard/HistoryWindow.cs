using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Baddel.Core;

namespace Baddel.Linux.Clipboard;

/// <summary>
/// The Clipboard History window: <c>baddel --clipboard-history</c>, opened from the
/// "Baddel Clipboard History" menu entry. GTK 3, so it is a normal window on X11 and on every
/// Wayland desktop. One instance at a time (a second start brings the first one forward).
///
/// Copy puts the entry back on the clipboard and hides the window. A Linux clipboard is served
/// by the program that set it, so this process stays in the background, without a window,
/// until something else is copied; then it exits. On Wayland with the data-control interface
/// that is done through data-control; otherwise GTK sets the clipboard for this focused window.
/// </summary>
public static unsafe class HistoryWindow
{
    private const string Gtk = "libgtk-3.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GioLib = "libgio-2.0.so.0";
    private const string Pixbuf = "libgdk_pixbuf-2.0.so.0";
    private const string Gdk = "libgdk-3.so.0";

    private const uint InfoText = 1, InfoImage = 2, InfoUris = 3, InfoGnomeFiles = 4, InfoImageRaw = 5;

    private static ClipboardStore store = null!;
    private static IntPtr application, window, recordCheck, status, search, list, copyButton, keepButton, deleteButton, clearButton;
    private static List<ClipEntry> shown = new();
    private static DateTime loadedAt = DateTime.MinValue;
    private static string lastStatus = string.Empty;
    private static bool updatingCheck;

    // What this process currently serves on the clipboard.
    private static ClipRestore? serving;
    private static byte[]? servingImage;
    private static IntPtr servingPixbuf;
    private static bool holding;
    // Each Copy gets a number, so that the end of an earlier one cannot end the current one.
    private static int generation;
    private static Thread? dataControlThread;
    private static volatile bool dataControlStop;

    public static int Run(string[] args)
    {
        store = new ClipboardStore(ClipboardStore.DefaultRoot);
        try
        {
            g_set_prgname("app.baddel.ClipboardHistory");
            application = gtk_application_new("app.baddel.ClipboardHistory", 0);
        }
        catch (DllNotFoundException)
        {
            Console.Error.WriteLine("The clipboard history window needs GTK 3 (on Debian and Ubuntu: the libgtk-3-0 package).");
            return 1;
        }
        Connect(application, "activate", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnActivate);
        var status = g_application_run(application, 0, IntPtr.Zero);
        g_object_unref(application);
        return status;
    }

    // Building the window ---------------------------------------------------------

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnActivate(IntPtr app, IntPtr data)
    {
        if (window != IntPtr.Zero)
        {
            Reload(force: true);
            gtk_widget_show_all(window);
            gtk_window_present(window);
            return;
        }
        window = gtk_application_window_new(app);
        gtk_window_set_title(window, "Clipboard History");
        gtk_window_set_icon_name(window, "app.baddel.Baddel");
        gtk_window_set_default_size(window, 560, 520);
        Connect(window, "delete-event", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnDelete);

        var box = gtk_box_new(1, 8);
        gtk_container_set_border_width(box, 12);
        gtk_container_add(window, box);

        recordCheck = gtk_check_button_new_with_mnemonic("_Keep clipboard history on this computer");
        Connect(recordCheck, "toggled", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnRecordToggled);
        gtk_box_pack_start(box, recordCheck, 0, 0, 0);

        status = gtk_label_new(string.Empty);
        gtk_label_set_xalign(status, 0);
        gtk_label_set_line_wrap(status, 1);
        gtk_box_pack_start(box, status, 0, 0, 0);

        search = gtk_search_entry_new();
        gtk_entry_set_placeholder_text(search, "Search copied text and file names");
        Connect(search, "search-changed", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnSearchChanged);
        gtk_box_pack_start(box, search, 0, 0, 0);

        var scroll = gtk_scrolled_window_new(IntPtr.Zero, IntPtr.Zero);
        gtk_scrolled_window_set_policy(scroll, 2, 1);
        list = gtk_list_box_new();
        Connect(list, "row-selected", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnRowSelected);
        Connect(list, "row-activated", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&OnRowActivated);
        gtk_container_add(scroll, list);
        gtk_box_pack_start(box, scroll, 1, 1, 0);

        var buttons = gtk_box_new(0, 6);
        copyButton = Button(buttons, "_Copy", 1);
        keepButton = Button(buttons, "_Keep File Copy…", 2);
        deleteButton = Button(buttons, "_Delete…", 3);
        clearButton = Button(buttons, "C_lear Recent…", 4);
        gtk_box_pack_start(box, buttons, 0, 0, 0);

        g_timeout_add(1000, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&OnTick, IntPtr.Zero);
        Reload(force: true);
        gtk_widget_show_all(window);
        gtk_widget_grab_focus(search);
        gtk_window_present(window);
    }

    private static IntPtr Button(IntPtr box, string label, int action)
    {
        var button = gtk_button_new_with_mnemonic(label);
        g_signal_connect_data(button, "clicked", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnButton, (IntPtr)action, IntPtr.Zero, 0);
        gtk_box_pack_start(box, button, 0, 0, 0);
        return button;
    }

    private static void Connect(IntPtr instance, string signal, IntPtr handler) => g_signal_connect_data(instance, signal, handler, IntPtr.Zero, IntPtr.Zero, 0);

    // Contents ----------------------------------------------------------------------

    private static void Reload(bool force)
    {
        var changed = store.LastWrite;
        var text = StatusText();
        if (text != lastStatus)
        {
            lastStatus = text;
            gtk_label_set_text(status, text);
        }
        updatingCheck = true;
        gtk_toggle_button_set_active(recordCheck, ClipboardSettings.Recording ? 1 : 0);
        updatingCheck = false;
        if (!force && changed == loadedAt) return;
        loadedAt = changed;

        var selectedId = Selected()?.Id;
        var query = (Marshal.PtrToStringUTF8(gtk_entry_get_text(search)) ?? string.Empty).Trim();
        shown = store.Load()
            .Where(entry => query.Length == 0 || entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var children = gtk_container_get_children(list);
        for (var item = children; item != IntPtr.Zero; item = ((GList*)item)->next) gtk_widget_destroy(((GList*)item)->data);
        g_list_free(children);

        foreach (var entry in shown)
        {
            var row = gtk_box_new(0, 8);
            if (entry.Kind == ClipKind.Image)
            {
                var pixbuf = gdk_pixbuf_new_from_file_at_scale(store.ImagePath(entry), 96, 64, 1, IntPtr.Zero);
                if (pixbuf != IntPtr.Zero)
                {
                    gtk_box_pack_start(row, gtk_image_new_from_pixbuf(pixbuf), 0, 0, 0);
                    g_object_unref(pixbuf);
                }
            }
            var title = entry.Title.Length > 160 ? entry.Title[..160] : entry.Title;
            var label = gtk_label_new(entry.IsKept ? "Kept · " + title : title);
            gtk_label_set_xalign(label, 0);
            gtk_label_set_ellipsize(label, 3);
            gtk_box_pack_start(row, label, 1, 1, 0);
            gtk_container_add(list, row);
        }
        gtk_widget_show_all(list);
        var index = selectedId is { } id ? shown.FindIndex(entry => entry.Id == id) : -1;
        if (index < 0 && shown.Count > 0) index = 0;
        if (index >= 0) gtk_list_box_select_row(list, gtk_list_box_get_row_at_index(list, index));
        RefreshButtons();
    }

    private static string StatusText()
    {
        if (!ClipboardSettings.Recording) return "Off. Nothing you copy is recorded.";
        var monitor = ClipboardStatus.Read(store);
        if (monitor is { State: ClipboardStatus.Recording } && monitor.IsLive)
        {
            return monitor.Backend.StartsWith("wayland:", StringComparison.Ordinal)
                ? "Recording new copies (Wayland, through the desktop's clipboard-manager interface)."
                : "Recording new copies (X11).";
        }
        if (monitor is { State: ClipboardStatus.Unavailable } && monitor.IsLive)
        {
            return monitor.Reason switch
            {
                "no-data-control" =>
                    $"Not recording: this Wayland desktop ({monitor.Desktop}) does not let a program without a window read the clipboard. "
                    + "It offers no data-control interface, so Baddel records nothing here. GNOME on Wayland is one such desktop; "
                    + "in an X11 session of the same desktop, history works.",
                _ => $"Not recording: the clipboard cannot be read in this session ({monitor.Reason}).",
            };
        }
        return TriggerChannel.Send("ping")
            ? "Starting to record…"
            : "Baddel is not running, so nothing is recorded. Start Baddel from your applications menu; history records while it runs.";
    }

    private static ClipEntry? Selected()
    {
        if (list == IntPtr.Zero) return null;
        var row = gtk_list_box_get_selected_row(list);
        if (row == IntPtr.Zero) return null;
        var index = gtk_list_box_row_get_index(row);
        return index >= 0 && index < shown.Count ? shown[index] : null;
    }

    private static void RefreshButtons()
    {
        var entry = Selected();
        gtk_widget_set_sensitive(copyButton, entry is null ? 0 : 1);
        gtk_widget_set_sensitive(deleteButton, entry is null ? 0 : 1);
        gtk_widget_set_sensitive(keepButton, entry is { Kind: ClipKind.Files, IsKept: false } ? 1 : 0);
        gtk_widget_set_sensitive(clearButton, store.Load().Any(item => !item.IsKept) ? 1 : 0);
    }

    // Signals -----------------------------------------------------------------------

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnTick(IntPtr data)
    {
        if (window != IntPtr.Zero) Reload(force: false);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnDelete(IntPtr widget, IntPtr gdkEvent, IntPtr data)
    {
        if (!holding) return 0;
        // Still serving a copy: keep running without a window until something else is copied.
        gtk_widget_hide(window);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnRecordToggled(IntPtr button, IntPtr data)
    {
        if (updatingCheck) return;
        var on = gtk_toggle_button_get_active(recordCheck) != 0;
        if (!ClipboardSettings.SetRecording(on))
        {
            Message("The setting could not be saved.", "Baddel could not write its settings folder.");
            return;
        }
        // The running Baddel starts the recorder; the recorder stops by itself when this is off.
        TriggerChannel.Send("clipboard");
        Reload(force: true);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSearchChanged(IntPtr entry, IntPtr data) => Reload(force: true);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnRowSelected(IntPtr box, IntPtr row, IntPtr data) => RefreshButtons();

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnRowActivated(IntPtr box, IntPtr row, IntPtr data) => CopySelected();

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnButton(IntPtr button, IntPtr data)
    {
        switch ((int)data)
        {
            case 1:
                CopySelected();
                break;
            case 2:
                KeepSelected();
                break;
            case 3:
                DeleteSelected();
                break;
            case 4:
                ClearRecent();
                break;
        }
    }

    // Actions -----------------------------------------------------------------------

    private static void CopySelected()
    {
        if (Selected() is not { } entry) return;
        ClipRestore restore;
        try
        {
            restore = store.Resolve(entry.Id);
        }
        catch (ClipboardException exception)
        {
            Message("This item cannot be copied.", exception.Message);
            return;
        }
        if (!SetClipboard(restore))
        {
            Message("This item cannot be copied.", "The clipboard could not be updated.");
            return;
        }
        gtk_widget_hide(window);
    }

    private static void KeepSelected()
    {
        if (Selected() is not { Kind: ClipKind.Files, IsKept: false } entry) return;
        Ask("Keep a copy of these files?", "Baddel will save a separate copy on this computer, in its own folder.", "Keep Copy", Pending.Keep, entry.Id);
    }

    private static void DeleteSelected()
    {
        if (Selected() is not { } entry) return;
        Ask("Delete this item?", "Baddel will remove this item from its clipboard history.", "Delete", Pending.Delete, entry.Id);
    }

    private static void ClearRecent() =>
        Ask("Clear recent clipboard history?", "This deletes the recent copies stored by Baddel. Kept file copies stay.", "Clear Recent", Pending.Clear, Guid.Empty);

    /// <summary>Carries out a confirmed action.</summary>
    private static void Confirmed(Pending action, Guid id)
    {
        try
        {
            switch (action)
            {
                case Pending.Keep:
                    store.Keep(id);
                    break;
                case Pending.Delete:
                    store.Remove(id);
                    break;
                case Pending.Clear:
                    store.ClearRecent();
                    break;
            }
        }
        catch (ClipboardException exception)
        {
            Reload(force: true);
            Message(action switch
            {
                Pending.Keep => "The files could not be kept.",
                Pending.Delete => "The item could not be deleted.",
                _ => "The history could not be cleared.",
            }, exception.Message);
            return;
        }
        Reload(force: true);
    }

    // Putting an entry back on the clipboard ------------------------------------------

    private static bool SetClipboard(ClipRestore restore)
    {
        StopServing();
        var current = ++generation;
        servingImage = restore.Kind == ClipKind.Image && restore.ImagePath is { } path ? System.IO.File.ReadAllBytes(path) : null;
        if (restore.Kind == ClipKind.Image && servingImage is null) return false;
        serving = restore;

        // Wayland with data-control: set and serve it through the clipboard-manager interface.
        if (Session.IsWayland && WaylandDataControl.Open(out _) is { } control)
        {
            var types = Types(restore);
            var ready = new ManualResetEventSlim();
            dataControlStop = false;
            Hold();
            dataControlThread = new Thread(() =>
            {
                using (control)
                {
                    try
                    {
                        control.Serve(types, Bytes, () => !dataControlStop, ready.Set);
                    }
                    catch (System.IO.IOException)
                    {
                    }
                }
                ready.Set();
                g_idle_add((IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&OnServingEnded, (IntPtr)current);
            }) { IsBackground = true, Name = "Baddel clipboard source" };
            dataControlThread.Start();
            ready.Wait(3000);
            return true;
        }

        // Otherwise GTK sets the clipboard for this window, which has the focus.
        var targets = gtk_target_list_new(IntPtr.Zero, 0);
        switch (restore.Kind)
        {
            case ClipKind.Text:
                gtk_target_list_add_text_targets(targets, InfoText);
                break;
            case ClipKind.Image:
                gtk_target_list_add(targets, gdk_atom_intern(restore.ImageType ?? "image/png", 0), 0, InfoImageRaw);
                servingPixbuf = PixbufFrom(servingImage!);
                if (servingPixbuf != IntPtr.Zero) gtk_target_list_add_image_targets(targets, InfoImage, 1);
                break;
            default:
                gtk_target_list_add(targets, gdk_atom_intern("x-special/gnome-copied-files", 0), 0, InfoGnomeFiles);
                gtk_target_list_add_uri_targets(targets, InfoUris);
                gtk_target_list_add_text_targets(targets, InfoText);
                break;
        }
        var table = gtk_target_table_new_from_list(targets, out var count);
        var clipboard = gtk_clipboard_get((IntPtr)69); // GDK_SELECTION_CLIPBOARD
        var set = gtk_clipboard_set_with_data(clipboard, table, (uint)count,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, IntPtr, void>)&OnGet,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnClear, (IntPtr)current) != 0;
        gtk_target_table_free(table, count);
        gtk_target_list_unref(targets);
        if (set) Hold();
        return set;
    }

    /// <summary>The types offered for an entry, best first.</summary>
    private static List<string> Types(ClipRestore restore) => restore.Kind switch
    {
        ClipKind.Text => new List<string> { "text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING", "TEXT" },
        ClipKind.Image => new List<string> { restore.ImageType ?? "image/png" },
        _ => new List<string> { "x-special/gnome-copied-files", "text/uri-list", "text/plain;charset=utf-8", "UTF8_STRING", "text/plain" },
    };

    /// <summary>The bytes for one type; used by the data-control source.</summary>
    private static byte[]? Bytes(string type)
    {
        if (serving is not { } restore) return null;
        switch (restore.Kind)
        {
            case ClipKind.Text:
                return type == "STRING" ? Encoding.Latin1.GetBytes(restore.Text ?? string.Empty) : Encoding.UTF8.GetBytes(restore.Text ?? string.Empty);
            case ClipKind.Image:
                return servingImage;
            default:
                var uris = restore.Paths!.Select(ClipboardOffer.FileUri).ToList();
                return type switch
                {
                    "x-special/gnome-copied-files" => Encoding.UTF8.GetBytes("copy\n" + string.Join("\n", uris)),
                    "text/uri-list" => Encoding.UTF8.GetBytes(string.Join("\r\n", uris) + "\r\n"),
                    _ => Encoding.UTF8.GetBytes(string.Join("\n", restore.Paths!)),
                };
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnGet(IntPtr clipboard, IntPtr selection, uint info, IntPtr data)
    {
        if (serving is not { } restore) return;
        switch (info)
        {
            case InfoText:
                var text = Encoding.UTF8.GetBytes(restore.Kind == ClipKind.Files ? string.Join("\n", restore.Paths!) : restore.Text ?? string.Empty);
                gtk_selection_data_set_text(selection, text, text.Length);
                break;
            case InfoImage:
                if (servingPixbuf != IntPtr.Zero) gtk_selection_data_set_pixbuf(selection, servingPixbuf);
                break;
            case InfoImageRaw:
                Set(selection, restore.ImageType ?? "image/png", servingImage!);
                break;
            case InfoGnomeFiles:
                Set(selection, "x-special/gnome-copied-files", Bytes("x-special/gnome-copied-files")!);
                break;
            case InfoUris:
                Set(selection, "text/uri-list", Bytes("text/uri-list")!);
                break;
        }
    }

    private static void Set(IntPtr selection, string type, byte[] bytes)
    {
        fixed (byte* pointer = bytes) gtk_selection_data_set(selection, gdk_atom_intern(type, 0), 8, pointer, bytes.Length);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnClear(IntPtr clipboard, IntPtr data)
    {
        if ((int)data == generation) ServingEnded();
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnServingEnded(IntPtr data)
    {
        if ((int)data == generation) ServingEnded();
        return 0;
    }

    /// <summary>Something else was copied: this process no longer needs to stay.</summary>
    private static void ServingEnded()
    {
        serving = null;
        servingImage = null;
        if (servingPixbuf != IntPtr.Zero)
        {
            g_object_unref(servingPixbuf);
            servingPixbuf = IntPtr.Zero;
        }
        if (!holding) return;
        holding = false;
        g_application_release(application);
        // No window shown and nothing served: let the application end.
        if (window != IntPtr.Zero && gtk_widget_get_visible(window) == 0) gtk_widget_destroy(window);
    }

    private static void StopServing()
    {
        if (dataControlThread is { IsAlive: true } thread)
        {
            dataControlStop = true;
            thread.Join(2000);
        }
        dataControlThread = null;
        ServingEnded();
    }

    private static void Hold()
    {
        if (holding) return;
        holding = true;
        g_application_hold(application);
    }

    private static IntPtr PixbufFrom(byte[] bytes)
    {
        var loader = gdk_pixbuf_loader_new();
        fixed (byte* pointer = bytes)
        {
            if (gdk_pixbuf_loader_write(loader, pointer, (UIntPtr)bytes.Length, IntPtr.Zero) == 0)
            {
                gdk_pixbuf_loader_close(loader, IntPtr.Zero);
                g_object_unref(loader);
                return IntPtr.Zero;
            }
        }
        gdk_pixbuf_loader_close(loader, IntPtr.Zero);
        var pixbuf = gdk_pixbuf_loader_get_pixbuf(loader);
        if (pixbuf != IntPtr.Zero) g_object_ref(pixbuf);
        g_object_unref(loader);
        return pixbuf;
    }

    // Dialogs -----------------------------------------------------------------------
    //
    // Dialogs do not block: a blocking dialog run from a button that a screen reader
    // pressed would leave the window unable to answer the screen reader until it closed.
    // The answer arrives through the dialog's "response" signal.

    private enum Pending
    {
        None,
        Keep,
        Delete,
        Clear,
    }

    private static (Pending Action, Guid Id) pending;
    private static IntPtr openDialog;

    private static void Ask(string title, string description, string action, Pending what, Guid id)
    {
        pending = (what, id);
        Dialog(title, description, action);
    }

    private static void Message(string title, string description)
    {
        pending = (Pending.None, Guid.Empty);
        Dialog(title, description, null);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnDialogResponse(IntPtr dialog, int response, IntPtr data)
    {
        gtk_widget_destroy(dialog);
        if (dialog == openDialog) openDialog = IntPtr.Zero;
        var (action, id) = pending;
        pending = (Pending.None, Guid.Empty);
        if (response == -5 && action != Pending.None) Confirmed(action, id);
    }

    private static void Dialog(string title, string description, string? action)
    {
        if (openDialog != IntPtr.Zero) gtk_widget_destroy(openDialog);
        var dialog = gtk_dialog_new();
        gtk_window_set_title(dialog, title);
        gtk_window_set_transient_for(dialog, window);
        gtk_window_set_modal(dialog, 1);
        var content = gtk_dialog_get_content_area(dialog);
        gtk_container_set_border_width(content, 12);
        var heading = gtk_label_new(title);
        gtk_label_set_xalign(heading, 0);
        var body = gtk_label_new(description);
        gtk_label_set_xalign(body, 0);
        gtk_label_set_line_wrap(body, 1);
        gtk_box_pack_start(content, heading, 0, 0, 6);
        gtk_box_pack_start(content, body, 0, 0, 6);
        if (action is null)
        {
            gtk_dialog_add_button(dialog, "_OK", -5);
        }
        else
        {
            gtk_dialog_add_button(dialog, "_Cancel", -6);
            gtk_dialog_add_button(dialog, action, -5);
        }
        openDialog = dialog;
        g_signal_connect_data(dialog, "response", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)&OnDialogResponse, IntPtr.Zero, IntPtr.Zero, 0);
        gtk_widget_show_all(dialog);
        gtk_window_present(dialog);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GList
    {
        public IntPtr data;
        public IntPtr next;
        public IntPtr prev;
    }

    [DllImport(GLib)] private static extern void g_set_prgname(string name);
    [DllImport(GLib)] private static extern uint g_timeout_add(uint interval, IntPtr function, IntPtr data);
    [DllImport(GLib)] private static extern uint g_idle_add(IntPtr function, IntPtr data);
    [DllImport(GLib)] private static extern void g_list_free(IntPtr list);
    [DllImport(GObject)] private static extern ulong g_signal_connect_data(IntPtr instance, string signal, IntPtr handler, IntPtr data, IntPtr destroy, int flags);
    [DllImport(GObject)] private static extern void g_object_unref(IntPtr instance);
    [DllImport(GObject)] private static extern IntPtr g_object_ref(IntPtr instance);
    [DllImport(GioLib)] private static extern int g_application_run(IntPtr application, int argc, IntPtr argv);
    [DllImport(GioLib)] private static extern void g_application_hold(IntPtr application);
    [DllImport(GioLib)] private static extern void g_application_release(IntPtr application);
    [DllImport(Gtk)] private static extern IntPtr gtk_application_new(string id, int flags);
    [DllImport(Gtk)] private static extern IntPtr gtk_application_window_new(IntPtr application);
    [DllImport(Gtk)] private static extern void gtk_window_set_title(IntPtr window, string title);
    [DllImport(Gtk)] private static extern void gtk_window_set_icon_name(IntPtr window, string name);
    [DllImport(Gtk)] private static extern void gtk_window_set_default_size(IntPtr window, int width, int height);
    [DllImport(Gtk)] private static extern void gtk_window_present(IntPtr window);
    [DllImport(Gtk)] private static extern void gtk_window_set_transient_for(IntPtr window, IntPtr parent);
    [DllImport(Gtk)] private static extern void gtk_window_set_modal(IntPtr window, int modal);
    [DllImport(Gtk)] private static extern IntPtr gtk_box_new(int orientation, int spacing);
    [DllImport(Gtk)] private static extern void gtk_box_pack_start(IntPtr box, IntPtr child, int expand, int fill, uint padding);
    [DllImport(Gtk)] private static extern void gtk_container_add(IntPtr container, IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_container_set_border_width(IntPtr container, uint width);
    [DllImport(Gtk)] private static extern IntPtr gtk_container_get_children(IntPtr container);
    [DllImport(Gtk)] private static extern IntPtr gtk_check_button_new_with_mnemonic(string label);
    [DllImport(Gtk)] private static extern int gtk_toggle_button_get_active(IntPtr button);
    [DllImport(Gtk)] private static extern void gtk_toggle_button_set_active(IntPtr button, int active);
    [DllImport(Gtk)] private static extern IntPtr gtk_label_new(string text);
    [DllImport(Gtk)] private static extern void gtk_label_set_text(IntPtr label, string text);
    [DllImport(Gtk)] private static extern void gtk_label_set_xalign(IntPtr label, float xalign);
    [DllImport(Gtk)] private static extern void gtk_label_set_line_wrap(IntPtr label, int wrap);
    [DllImport(Gtk)] private static extern void gtk_label_set_ellipsize(IntPtr label, int mode);
    [DllImport(Gtk)] private static extern IntPtr gtk_search_entry_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_entry_get_text(IntPtr entry);
    [DllImport(Gtk)] private static extern void gtk_entry_set_placeholder_text(IntPtr entry, string text);
    [DllImport(Gtk)] private static extern IntPtr gtk_scrolled_window_new(IntPtr horizontal, IntPtr vertical);
    [DllImport(Gtk)] private static extern void gtk_scrolled_window_set_policy(IntPtr window, int horizontal, int vertical);
    [DllImport(Gtk)] private static extern IntPtr gtk_list_box_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_list_box_get_selected_row(IntPtr box);
    [DllImport(Gtk)] private static extern IntPtr gtk_list_box_get_row_at_index(IntPtr box, int index);
    [DllImport(Gtk)] private static extern void gtk_list_box_select_row(IntPtr box, IntPtr row);
    [DllImport(Gtk)] private static extern int gtk_list_box_row_get_index(IntPtr row);
    [DllImport(Gtk)] private static extern IntPtr gtk_button_new_with_mnemonic(string label);
    [DllImport(Gtk)] private static extern IntPtr gtk_image_new_from_pixbuf(IntPtr pixbuf);
    [DllImport(Gtk)] private static extern void gtk_widget_show_all(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_hide(IntPtr widget);
    [DllImport(Gtk)] private static extern int gtk_widget_get_visible(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_destroy(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_set_sensitive(IntPtr widget, int sensitive);
    [DllImport(Gtk)] private static extern void gtk_widget_grab_focus(IntPtr widget);
    [DllImport(Gtk)] private static extern IntPtr gtk_dialog_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_dialog_get_content_area(IntPtr dialog);
    [DllImport(Gtk)] private static extern IntPtr gtk_dialog_add_button(IntPtr dialog, string text, int response);
    [DllImport(Gtk)] private static extern IntPtr gtk_clipboard_get(IntPtr selection);
    [DllImport(Gtk)] private static extern int gtk_clipboard_set_with_data(IntPtr clipboard, IntPtr targets, uint count, IntPtr get, IntPtr clear, IntPtr data);
    [DllImport(Gtk)] private static extern IntPtr gtk_target_list_new(IntPtr targets, uint count);
    [DllImport(Gtk)] private static extern void gtk_target_list_add(IntPtr list, IntPtr target, uint flags, uint info);
    [DllImport(Gtk)] private static extern void gtk_target_list_add_text_targets(IntPtr list, uint info);
    [DllImport(Gtk)] private static extern void gtk_target_list_add_image_targets(IntPtr list, uint info, int writable);
    [DllImport(Gtk)] private static extern void gtk_target_list_add_uri_targets(IntPtr list, uint info);
    [DllImport(Gtk)] private static extern void gtk_target_list_unref(IntPtr list);
    [DllImport(Gtk)] private static extern IntPtr gtk_target_table_new_from_list(IntPtr list, out int count);
    [DllImport(Gtk)] private static extern void gtk_target_table_free(IntPtr table, int count);
    [DllImport(Gtk)] private static extern int gtk_selection_data_set_text(IntPtr selection, byte[] text, int length);
    [DllImport(Gtk)] private static extern int gtk_selection_data_set_pixbuf(IntPtr selection, IntPtr pixbuf);
    [DllImport(Gtk)] private static extern void gtk_selection_data_set(IntPtr selection, IntPtr type, int format, byte* data, int length);
    [DllImport(Gdk)] private static extern IntPtr gdk_atom_intern(string name, int onlyIfExists);
    [DllImport(Pixbuf)] private static extern IntPtr gdk_pixbuf_new_from_file_at_scale(string file, int width, int height, int preserveAspect, IntPtr error);
    [DllImport(Pixbuf)] private static extern IntPtr gdk_pixbuf_loader_new();
    [DllImport(Pixbuf)] private static extern int gdk_pixbuf_loader_write(IntPtr loader, byte* data, UIntPtr count, IntPtr error);
    [DllImport(Pixbuf)] private static extern int gdk_pixbuf_loader_close(IntPtr loader, IntPtr error);
    [DllImport(Pixbuf)] private static extern IntPtr gdk_pixbuf_loader_get_pixbuf(IntPtr loader);
}
