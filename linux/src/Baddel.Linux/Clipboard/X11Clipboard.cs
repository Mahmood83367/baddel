using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Baddel.Core;

namespace Baddel.Linux.Clipboard;

/// <summary>
/// Watches the X11 CLIPBOARD selection. XFixes reports each new owner; the content is then
/// asked for through the ordinary selection protocol (TARGETS, then one type), the way any
/// clipboard manager on X11 does. Large data arrives in INCR steps. Ownership that existed
/// before the watch started is not read: only changes reported afterwards are.
///
/// This connection is the recorder's own. It never owns a selection and never sends input.
/// </summary>
public sealed class X11ClipboardWatcher : IDisposable
{
    private const string Lib = "libX11.so.6";
    private const string FixesLib = "libXfixes.so.3";
    private const int SelectionNotify = 31;
    private const int PropertyNotify = 28;
    private const long PropertyChangeMask = 1L << 22;
    private const ulong SetSelectionOwnerNotifyMask = 1;
    private const int PropertyNewValue = 0;

    private readonly IntPtr display;
    private readonly IntPtr window;
    private readonly int fixesEventBase;
    private readonly IntPtr clipboard;
    private readonly IntPtr targets;
    private readonly IntPtr incr;
    private readonly IntPtr property;
    private bool changedDuringRead;
    private static ErrorHandler? errorHandler;

    private X11ClipboardWatcher(IntPtr display, IntPtr window, int fixesEventBase)
    {
        this.display = display;
        this.window = window;
        this.fixesEventBase = fixesEventBase;
        clipboard = XInternAtom(display, "CLIPBOARD", 0);
        targets = XInternAtom(display, "TARGETS", 0);
        incr = XInternAtom(display, "INCR", 0);
        property = XInternAtom(display, "BADDEL_CLIPBOARD", 0);
    }

    /// <summary>Opens the display named by <c>DISPLAY</c> and starts watching, or says why it cannot.</summary>
    public static X11ClipboardWatcher? Open(out string? reason)
    {
        reason = null;
        IntPtr display;
        try
        {
            display = XOpenDisplay(null);
        }
        catch (DllNotFoundException)
        {
            reason = "libx11-missing";
            return null;
        }
        if (display == IntPtr.Zero)
        {
            reason = "no-x11-display";
            return null;
        }
        // A selection owner that goes away mid-transfer causes BadWindow; that is not fatal here.
        errorHandler = (_, _) => 0;
        XSetErrorHandler(errorHandler);
        try
        {
            if (XFixesQueryExtension(display, out var eventBase, out _) == 0)
            {
                XCloseDisplay(display);
                reason = "xfixes-missing";
                return null;
            }
            var root = XDefaultRootWindow(display);
            var window = XCreateSimpleWindow(display, root, -10, -10, 1, 1, 0, 0, 0);
            XSelectInput(display, window, PropertyChangeMask);
            var watcher = new X11ClipboardWatcher(display, window, eventBase);
            XFixesSelectSelectionInput(display, window, watcher.clipboard, SetSelectionOwnerNotifyMask);
            XFlush(display);
            return watcher;
        }
        catch (DllNotFoundException)
        {
            XCloseDisplay(display);
            reason = "libxfixes-missing";
            return null;
        }
    }

    /// <summary>
    /// Waits for the next change of the clipboard's owner (up to <paramref name="timeoutMs"/>)
    /// and reads it. Returns true if a change was seen; <paramref name="capture"/> is what to
    /// keep, or null when the copy was concealed, empty or unusable.
    /// </summary>
    public bool Next(int timeoutMs, out ClipCapture? capture, out bool concealed)
    {
        capture = null;
        concealed = false;
        var deadline = Environment.TickCount64 + timeoutMs;
        var changed = changedDuringRead;
        changedDuringRead = false;
        while (!changed && Environment.TickCount64 < deadline)
        {
            if (XPending(display) == 0)
            {
                Thread.Sleep(25);
                continue;
            }
            XNextEvent(display, out var xevent);
            if (xevent.Type == fixesEventBase && xevent.Long(56) == clipboard)
            {
                changed = true;
                // The owner is None when the clipboard was cleared, or its owner exited.
                if (xevent.Long(48) == IntPtr.Zero) return true;
            }
        }
        if (!changed) return false;

        var offered = Targets();
        if (offered is null) return true;
        concealed = ClipboardOffer.IsConcealed(offered);
        capture = ClipboardOffer.Read(offered, (type, max) => Convert(XInternAtom(display, type, 0), max));
        return true;
    }

    private IReadOnlyCollection<string>? Targets()
    {
        var data = Convert(targets, 64 * 1024, atoms: true);
        if (data is null) return null;
        var names = new List<string>();
        for (var offset = 0; offset + IntPtr.Size <= data.Length; offset += IntPtr.Size)
        {
            var atom = (IntPtr)BitConverter.ToInt64(data, offset);
            if (atom == IntPtr.Zero) continue;
            var name = XGetAtomName(display, atom);
            if (name == IntPtr.Zero) continue;
            names.Add(Marshal.PtrToStringUTF8(name) ?? string.Empty);
            XFree(name);
        }
        return names;
    }

    /// <summary>
    /// Asks the owner for one type and returns its bytes; <c>null</c> if it refuses, does not
    /// answer within two seconds, or sends more than <paramref name="max"/> bytes.
    /// </summary>
    private byte[]? Convert(IntPtr target, int max, bool atoms = false)
    {
        XDeleteProperty(display, window, property);
        XConvertSelection(display, clipboard, target, property, window, IntPtr.Zero);
        XFlush(display);
        if (!WaitFor(SelectionNotify, out var notify) || notify.Long(56) == IntPtr.Zero) return null;
        var (type, bytes) = ReadProperty(max, atoms);
        if (type != incr) return bytes;

        // Incremental transfer: each new value of the property is the next piece, and an
        // empty one ends it. Deleting the property asks for the next piece.
        using var collected = new MemoryStream();
        while (true)
        {
            if (!WaitFor(PropertyNotify, out var change, e => e.Long(40) == property && e.Int(56) == PropertyNewValue)) return null;
            var (_, piece) = ReadProperty(max, atoms);
            if (piece is null) return null;
            if (piece.Length == 0) return collected.ToArray();
            if (collected.Length + piece.Length > max) return null;
            collected.Write(piece);
        }
    }

    private (IntPtr Type, byte[]? Bytes) ReadProperty(int max, bool atoms)
    {
        var status = XGetWindowProperty(display, window, property, IntPtr.Zero, (IntPtr)(max / 4 + 2), 1, IntPtr.Zero,
            out var type, out var format, out var items, out var after, out var data);
        if (status != 0) return (IntPtr.Zero, null);
        try
        {
            if (type == incr) return (type, Array.Empty<byte>());
            if ((long)after > 0) return (type, null);
            var count = (long)items;
            // Xlib hands out 32-bit items as C longs.
            var size = format switch { 8 => count, 16 => count * 2, 32 => count * IntPtr.Size, _ => 0 };
            if (size > max || (format == 32 && !atoms)) return (type, null);
            var bytes = new byte[size];
            if (size > 0) Marshal.Copy(data, bytes, 0, (int)size);
            return (type, bytes);
        }
        finally
        {
            if (data != IntPtr.Zero) XFree(data);
        }
    }

    private bool WaitFor(int type, out XEvent found, Func<XEvent, bool>? match = null)
    {
        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline)
        {
            if (XPending(display) == 0)
            {
                Thread.Sleep(5);
                continue;
            }
            XNextEvent(display, out var xevent);
            if (xevent.Type == fixesEventBase)
            {
                // A newer copy arrived while this one was being read; it is read next.
                changedDuringRead = true;
                continue;
            }
            if (xevent.Type == type && xevent.Long(32) == window && (match is null || match(xevent)))
            {
                found = xevent;
                return true;
            }
        }
        found = default;
        return false;
    }

    public void Dispose()
    {
        XDestroyWindow(display, window);
        XCloseDisplay(display);
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct XEvent
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(0)] private unsafe fixed byte raw[192];

        public unsafe IntPtr Long(int offset)
        {
            fixed (byte* pointer = raw) return *(IntPtr*)(pointer + offset);
        }

        public unsafe int Int(int offset)
        {
            fixed (byte* pointer = raw) return *(int*)(pointer + offset);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ErrorHandler(IntPtr display, IntPtr errorEvent);

    [DllImport(Lib)] private static extern IntPtr XOpenDisplay(string? name);
    [DllImport(Lib)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(Lib)] private static extern IntPtr XSetErrorHandler(ErrorHandler handler);
    [DllImport(Lib)] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport(Lib)] private static extern IntPtr XCreateSimpleWindow(IntPtr display, IntPtr parent, int x, int y, uint width, uint height, uint borderWidth, ulong border, ulong background);
    [DllImport(Lib)] private static extern int XDestroyWindow(IntPtr display, IntPtr window);
    [DllImport(Lib)] private static extern int XSelectInput(IntPtr display, IntPtr window, long mask);
    [DllImport(Lib)] private static extern IntPtr XInternAtom(IntPtr display, string name, int onlyIfExists);
    [DllImport(Lib)] private static extern IntPtr XGetAtomName(IntPtr display, IntPtr atom);
    [DllImport(Lib)] private static extern int XConvertSelection(IntPtr display, IntPtr selection, IntPtr target, IntPtr property, IntPtr requestor, IntPtr time);
    [DllImport(Lib)] private static extern int XDeleteProperty(IntPtr display, IntPtr window, IntPtr property);
    [DllImport(Lib)]
    private static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr offset, IntPtr length, int delete, IntPtr requestedType,
        out IntPtr actualType, out int actualFormat, out UIntPtr items, out UIntPtr bytesAfter, out IntPtr data);
    [DllImport(Lib)] private static extern int XPending(IntPtr display);
    [DllImport(Lib)] private static extern int XNextEvent(IntPtr display, out XEvent xevent);
    [DllImport(Lib)] private static extern int XFlush(IntPtr display);
    [DllImport(Lib)] private static extern int XFree(IntPtr data);
    [DllImport(FixesLib)] private static extern int XFixesQueryExtension(IntPtr display, out int eventBase, out int errorBase);
    [DllImport(FixesLib)] private static extern void XFixesSelectSelectionInput(IntPtr display, IntPtr window, IntPtr selection, ulong mask);
}
