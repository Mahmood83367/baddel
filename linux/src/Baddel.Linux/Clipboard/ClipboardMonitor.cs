using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Baddel.Core;

namespace Baddel.Linux.Clipboard;

/// <summary>What the recorder last reported, in <c>status.json</c> in the store. No clipboard content.</summary>
public sealed record ClipboardStatus(string State, string Backend, string? Reason, string Desktop, int Pid)
{
    public const string Recording = "recording";
    public const string Unavailable = "unavailable";
    public const string Stopped = "stopped";

    private static string FilePath(ClipboardStore store) => Path.Combine(store.Root, "status.json");

    public static ClipboardStatus? Read(ClipboardStore store)
    {
        try
        {
            return File.Exists(FilePath(store)) ? JsonSerializer.Deserialize<ClipboardStatus>(File.ReadAllText(FilePath(store))) : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(ClipboardStore store)
    {
        try
        {
            if (!ClipboardStore.IsOwnerOnlyFolder(store.Root)) return;
            var temporary = FilePath(store) + ".tmp";
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(this));
            }
            File.Move(temporary, FilePath(store), overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Whether the process that wrote this is still running.</summary>
    public bool IsLive => Pid > 0 && kill(Pid, 0) == 0;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}

/// <summary>
/// The recorder: <c>baddel --clipboard-monitor</c>, a process of its own that the running
/// Baddel starts when clipboard history is on. It is separate from the text correction: it
/// shares no state with it, never reads keyboard input, and the correction never reads the
/// clipboard.
///
/// It records only copies made after it started, stops by itself within a second when
/// history is turned off or Baddel exits, and prints what it does without any content.
/// </summary>
public static class ClipboardMonitor
{
    public static string Desktop =>
        Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") is { Length: > 0 } desktop ? desktop : "unknown";

    public static int Run(string[] args)
    {
        var parent = Array.IndexOf(args, "--parent") is var index and >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var pid) ? pid : 0;
        if (!ClipboardSettings.Recording)
        {
            Say("clipboard=off");
            return 0;
        }
        var store = new ClipboardStore(ClipboardStore.DefaultRoot);
        if (!EnsureStore(store))
        {
            Say("clipboard=unavailable reason=store-not-private");
            return 1;
        }

        FileStream single;
        try
        {
            single = new FileStream(Path.Combine(store.Root, "monitor.lock"), new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }
        catch (IOException)
        {
            Say("clipboard=already-recording");
            return 0;
        }

        using (single)
        {
            var self = Environment.ProcessId;
            // On Wayland only the compositor's clipboard-manager interface is used. XWayland's
            // copy of the clipboard is never watched: that would get around the compositor's rule.
            string backend;
            string? reason;
            Func<int, (bool Changed, ClipCapture? Capture, bool Concealed)>? next = null;
            IDisposable? connection = null;
            if (Session.IsWayland)
            {
                var wayland = WaylandDataControl.Open(out reason);
                backend = wayland is null ? "wayland" : "wayland:" + wayland.Protocol;
                if (wayland is not null)
                {
                    connection = wayland;
                    next = timeout => (wayland.Next(timeout, out var capture, out var concealed), capture, concealed);
                }
            }
            else
            {
                var x11 = X11ClipboardWatcher.Open(out reason);
                backend = "x11";
                if (x11 is not null)
                {
                    connection = x11;
                    next = timeout => (x11.Next(timeout, out var capture, out var concealed), capture, concealed);
                }
            }
            if (next is null)
            {
                new ClipboardStatus(ClipboardStatus.Unavailable, backend, reason, Desktop, self).Write(store);
                Say($"clipboard=unavailable backend={backend} reason={reason} desktop={Desktop}");
                // Stay until history is turned off or Baddel exits, so the status stays current.
                while (ClipboardSettings.Recording && ParentAlive(parent)) System.Threading.Thread.Sleep(1000);
                return 2;
            }

            new ClipboardStatus(ClipboardStatus.Recording, backend, null, Desktop, self).Write(store);
            Say($"clipboard=recording backend={backend}");
            try
            {
                using (connection)
                {
                    while (ClipboardSettings.Recording && ParentAlive(parent))
                    {
                        var (changed, capture, concealed) = next(1000);
                        if (!changed) continue;
                        // Recording may have been turned off while waiting; that copy is not kept.
                        if (!ClipboardSettings.Recording) break;
                        if (concealed) Say("skipped reason=marked-secret");
                        else if (capture is not null) Say($"captured kind={capture.Kind.ToString().ToLowerInvariant()} outcome={store.Add(capture).ToString().ToLowerInvariant()}");
                    }
                }
            }
            catch (IOException)
            {
                new ClipboardStatus(ClipboardStatus.Unavailable, backend, "connection-lost", Desktop, self).Write(store);
                Say($"clipboard=stopped backend={backend} reason=connection-lost");
                return 3;
            }
            new ClipboardStatus(ClipboardStatus.Stopped, backend, null, Desktop, self).Write(store);
            Say("clipboard=stopped");
            return 0;
        }
    }

    private static bool EnsureStore(ClipboardStore store)
    {
        try
        {
            if (!Directory.Exists(store.Root))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(store.Root)!);
                Directory.CreateDirectory(store.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return ClipboardStore.IsOwnerOnlyFolder(store.Root);
    }

    private static bool ParentAlive(int parent) => parent <= 0 || kill(parent, 0) == 0;

    private static void Say(string line)
    {
        Console.Out.WriteLine(line);
        Console.Out.Flush();
    }

    /// <summary>Starts the recorder for a running Baddel, if history is on and none is running.</summary>
    public static Process? StartFor(int parent)
    {
        if (!ClipboardSettings.Recording || Environment.ProcessPath is not { } program) return null;
        try
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = false };
            info.ArgumentList.Add("--clipboard-monitor");
            info.ArgumentList.Add("--parent");
            info.ArgumentList.Add(parent.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Process.Start(info);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}
