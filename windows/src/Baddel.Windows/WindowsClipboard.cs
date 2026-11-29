using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Baddel.Core;

namespace Baddel.Windows;

/// <summary>
/// Reading a copy for the clipboard history, and putting an entry back, on Windows.
///
/// A copy is never read when its source marks it as not for clipboard monitors or history,
/// the formats Windows documents for that purpose:
/// <c>ExcludeClipboardContentFromMonitorProcessing</c> (any value),
/// <c>CanIncludeInClipboardHistory</c> with the value 0, and the older
/// <c>Clipboard Viewer Ignore</c>. Password managers set them; so does Baddel's own paste
/// fallback. Applications that set none are recorded.
/// </summary>
public static class WindowsClipboard
{
    public const string ExcludeFormat = "ExcludeClipboardContentFromMonitorProcessing";
    public const string HistoryFormat = "CanIncludeInClipboardHistory";
    public const string ViewerIgnoreFormat = "Clipboard Viewer Ignore";
    private const string PngFormat = "PNG";
    private const string DropEffectFormat = "Preferred DropEffect";

    /// <summary>Whether the source asked monitors and histories to leave this copy alone.</summary>
    public static bool IsExcluded(IDataObject data)
    {
        var formats = data.GetFormats(autoConvert: false);
        if (formats.Contains(ExcludeFormat) || formats.Contains(ViewerIgnoreFormat)) return true;
        if (!formats.Contains(HistoryFormat)) return false;
        // A DWORD: 0 means "not in history".
        return data.GetData(HistoryFormat) is MemoryStream { Length: >= 4 } stream && BitConverter.ToInt32(stream.ToArray(), 0) == 0;
    }

    /// <summary>
    /// The one form kept: files; else an image the source offers as PNG; else text; else
    /// a bitmap (stored as PNG). Text comes before a plain bitmap because programs such as
    /// office suites add a bitmap rendering to copied text.
    /// </summary>
    public static ClipCapture? Read(IDataObject data)
    {
        if (IsExcluded(data)) return null;
        var formats = data.GetFormats(autoConvert: false);
        if (formats.Contains(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            var paths = files.Where(path => Path.IsPathFullyQualified(path)).ToList();
            if (paths.Count == files.Length) return ClipCapture.ForFiles(paths);
        }
        if (formats.Contains(PngFormat) && data.GetData(PngFormat) is MemoryStream { Length: > 0 } png && png.Length <= ClipboardStore.MaxImageBytes)
        {
            return ClipCapture.ForImage(png.ToArray(), "image/png");
        }
        if (formats.Contains(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
        {
            return ClipCapture.ForText(text.TrimEnd('\0'));
        }
        if ((formats.Contains(DataFormats.Bitmap) || formats.Contains(DataFormats.Dib)) && data.GetData(DataFormats.Bitmap) is Bitmap bitmap)
        {
            using (bitmap)
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                if (stream.Length is > 0 and <= ClipboardStore.MaxImageBytes) return ClipCapture.ForImage(stream.ToArray(), "image/png");
            }
        }
        return null;
    }

    /// <summary>
    /// What Copy puts on the clipboard for an entry. The data stays available after
    /// Baddel exits (it is copied to the system).
    /// </summary>
    public static DataObject Build(ClipRestore restore)
    {
        var data = new DataObject();
        switch (restore.Kind)
        {
            case ClipKind.Text:
                data.SetText(restore.Text ?? string.Empty, TextDataFormat.UnicodeText);
                break;
            case ClipKind.Image:
                var bytes = File.ReadAllBytes(restore.ImagePath!);
                using (var source = new MemoryStream(bytes))
                using (var image = Image.FromStream(source))
                {
                    data.SetImage(new Bitmap(image));
                }
                if (restore.ImageType == "image/png") data.SetData(PngFormat, false, new MemoryStream(bytes));
                break;
            default:
                var list = new StringCollection();
                list.AddRange(restore.Paths!.ToArray());
                data.SetFileDropList(list);
                // DROPEFFECT_COPY: pasting copies the files, it never moves them.
                data.SetData(DropEffectFormat, false, new MemoryStream(BitConverter.GetBytes(1)));
                break;
        }
        return data;
    }

    public static void Put(ClipRestore restore) => Clipboard.SetDataObject(Build(restore), copy: true, retryTimes: 10, retryDelay: 50);
}

/// <summary>
/// A message-only window that Windows tells about every change of the clipboard
/// (<c>AddClipboardFormatListener</c>). It only exists while history is on, so a copy made
/// before history was turned on, or while it was off, is never seen.
/// </summary>
public sealed class ClipboardListener : NativeWindow, IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    public event Action? Changed;

    public ClipboardListener()
    {
        CreateHandle(new CreateParams { Parent = HWND_MESSAGE });
        if (!AddClipboardFormatListener(Handle)) throw new InvalidOperationException("The clipboard listener was refused.");
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE) Changed?.Invoke();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            RemoveClipboardFormatListener(Handle);
            DestroyHandle();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr window);
}
