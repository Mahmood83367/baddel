using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Baddel.Core;
using Baddel.Windows;

namespace Baddel.App;

/// <summary>
/// The Clipboard History window, as on macOS and Linux: the opt-in, search, and Copy,
/// Keep File Copy, Delete and Clear Recent. Copy puts the entry back on the clipboard and
/// hides the window; paste it with Ctrl+V where you were.
/// </summary>
internal sealed class ClipboardHistoryForm : Form
{
    private readonly ClipboardStore store;
    private readonly Func<bool> recording;
    private readonly Action<bool> setRecording;
    private readonly CheckBox recordBox = new() { Text = "&Keep clipboard history on this computer", AutoSize = true };
    private readonly Label status = new() { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(560, 0) };
    private readonly TextBox search = new() { PlaceholderText = "Search copied text and file names", Width = 540, AccessibleName = "Search" };
    private readonly ListView list = new()
    {
        View = View.Details, FullRowSelect = true, MultiSelect = false, HeaderStyle = ColumnHeaderStyle.None,
        Width = 540, Height = 320, HideSelection = false, AccessibleName = "Clipboard history",
    };
    private readonly ImageList thumbnails = new() { ImageSize = new Size(48, 32), ColorDepth = ColorDepth.Depth32Bit };
    private readonly Button copyButton = new() { Text = "&Copy", AutoSize = true };
    private readonly Button keepButton = new() { Text = "Keep &File Copy…", AutoSize = true };
    private readonly Button deleteButton = new() { Text = "&Delete…", AutoSize = true };
    private readonly Button clearButton = new() { Text = "C&lear Recent…", AutoSize = true };
    private readonly Timer refresh = new() { Interval = 1000 };
    private List<ClipEntry> shown = new();
    private DateTime loadedAt = DateTime.MinValue;
    private bool updating;

    public ClipboardHistoryForm(ClipboardStore store, Func<bool> recording, Action<bool> setRecording, string shortcut)
    {
        this.store = store;
        this.recording = recording;
        this.setRecording = setRecording;
        Text = "Clipboard History";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        Padding = new Padding(14);
        KeyPreview = true;

        list.Columns.Add("Entry", 520);
        list.SmallImageList = thumbnails;
        list.SelectedIndexChanged += (_, _) => RefreshButtons();
        list.DoubleClick += (_, _) => CopySelected();
        search.TextChanged += (_, _) => Reload(force: true);
        recordBox.CheckedChanged += (_, _) =>
        {
            if (updating) return;
            setRecording(recordBox.Checked);
            Reload(force: true);
        };
        copyButton.Click += (_, _) => CopySelected();
        keepButton.Click += (_, _) => KeepSelected();
        deleteButton.Click += (_, _) => DeleteSelected();
        clearButton.Click += (_, _) => ClearRecent();
        AcceptButton = copyButton;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) Hide();
        };
        refresh.Tick += (_, _) => Reload(force: false);

        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 6, 0, 0) };
        buttons.Controls.AddRange(new Control[] { copyButton, keepButton, deleteButton, clearButton });
        var layout = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill };
        var hint = new Label
        {
            AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(560, 0),
            Text = string.IsNullOrEmpty(shortcut) ? "Open this window from Baddel's icon by the clock." : $"Open this window with {shortcut}, or from Baddel's icon by the clock.",
        };
        layout.Controls.AddRange(new Control[] { recordBox, status, search, list, buttons, hint });
        Controls.Add(layout);
    }

    public void Present()
    {
        Reload(force: true);
        refresh.Start();
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        search.Focus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing hides the window; it is opened again from the shortcut or the menu.
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        refresh.Stop();
        base.OnFormClosing(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible) refresh.Stop();
        base.OnVisibleChanged(e);
    }

    private void Reload(bool force)
    {
        updating = true;
        recordBox.Checked = recording();
        updating = false;
        status.Text = recording() ? "Recording new copies. They stay on this computer." : "Off. Nothing you copy is recorded.";
        var changed = store.LastWrite;
        if (!force && changed == loadedAt) return;
        loadedAt = changed;

        var selectedId = Selected()?.Id;
        var query = search.Text.Trim();
        shown = store.Load().Where(entry => query.Length == 0 || entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var image in thumbnails.Images.Cast<Image>().ToList()) image.Dispose();
        thumbnails.Images.Clear();
        foreach (var entry in shown)
        {
            var title = entry.Title.Length > 160 ? entry.Title[..160] : entry.Title;
            var item = new ListViewItem(entry.IsKept ? "Kept · " + title : title) { Tag = entry.Id };
            if (entry.Kind == ClipKind.Image && Thumbnail(entry) is { } thumbnail)
            {
                thumbnails.Images.Add(entry.Id.ToString("N"), thumbnail);
                item.ImageKey = entry.Id.ToString("N");
            }
            list.Items.Add(item);
        }
        list.EndUpdate();
        var index = selectedId is { } id ? shown.FindIndex(entry => entry.Id == id) : -1;
        if (index < 0 && shown.Count > 0) index = 0;
        if (index >= 0)
        {
            list.Items[index].Selected = true;
            list.Items[index].Focused = true;
        }
        RefreshButtons();
    }

    private Image? Thumbnail(ClipEntry entry)
    {
        try
        {
            using var source = Image.FromStream(new MemoryStream(File.ReadAllBytes(store.ImagePath(entry))));
            return source.GetThumbnailImage(48, 32, () => false, IntPtr.Zero);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private ClipEntry? Selected()
    {
        if (list.SelectedIndices.Count == 0) return null;
        var index = list.SelectedIndices[0];
        return index >= 0 && index < shown.Count ? shown[index] : null;
    }

    private void RefreshButtons()
    {
        var entry = Selected();
        copyButton.Enabled = entry is not null;
        deleteButton.Enabled = entry is not null;
        keepButton.Enabled = entry is { Kind: ClipKind.Files, IsKept: false };
        clearButton.Enabled = store.Load().Any(item => !item.IsKept);
    }

    private void CopySelected()
    {
        if (Selected() is not { } entry) return;
        try
        {
            WindowsClipboard.Put(store.Resolve(entry.Id));
            Hide();
        }
        catch (ClipboardException exception)
        {
            Warn("This item cannot be copied.", exception.Message);
        }
        catch (Exception exception) when (exception is ExternalException or IOException or ArgumentException)
        {
            Warn("This item cannot be copied.", "The clipboard could not be updated.");
        }
    }

    private void KeepSelected()
    {
        if (Selected() is not { Kind: ClipKind.Files, IsKept: false } entry) return;
        if (!Confirm("Keep a copy of these files?", "Baddel will save a separate copy on this computer, in its own folder.", "Keep Copy")) return;
        Act(() => store.Keep(entry.Id), "The files could not be kept.");
    }

    private void DeleteSelected()
    {
        if (Selected() is not { } entry) return;
        if (!Confirm("Delete this item?", "Baddel will remove this item from its clipboard history.", "Delete")) return;
        Act(() => store.Remove(entry.Id), "The item could not be deleted.");
    }

    private void ClearRecent()
    {
        if (!Confirm("Clear recent clipboard history?", "This deletes the recent copies stored by Baddel. Kept file copies stay.", "Clear Recent")) return;
        Act(store.ClearRecent, "The history could not be cleared.");
    }

    private void Act(Action action, string failure)
    {
        try
        {
            action();
        }
        catch (ClipboardException exception)
        {
            Warn(failure, exception.Message);
        }
        Reload(force: true);
    }

    private bool Confirm(string title, string description, string action) =>
        MessageBox.Show(this, description + "\n\nChoose OK to " + action.ToLowerInvariant() + ".", title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) == DialogResult.OK;

    private void Warn(string title, string description) =>
        MessageBox.Show(this, description, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
