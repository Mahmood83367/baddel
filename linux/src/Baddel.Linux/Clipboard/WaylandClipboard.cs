using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Baddel.Core;

namespace Baddel.Linux.Clipboard;

/// <summary>
/// A minimal Wayland client for the data-control protocol, the interface compositors provide
/// for clipboard managers: <c>ext_data_control_manager_v1</c> (the standard one) or
/// <c>zwlr_data_control_manager_v1</c> (wlroots, KDE). With it a client that has no window
/// can learn about new copies, read them, and put something on the clipboard.
///
/// Where the compositor offers neither (GNOME's Mutter, Weston, for example), there is no
/// supported way to read the clipboard in the background, and this client says so instead of
/// trying another way: it does not go through XWayland and does not open a window to borrow
/// keyboard focus.
///
/// It speaks the wire protocol directly over the compositor's socket: 32-bit words, a header
/// of object id, size and opcode, and file descriptors passed alongside with SCM_RIGHTS.
/// </summary>
public sealed class WaylandDataControl : IDisposable
{
    public const string ExtManager = "ext_data_control_manager_v1";
    public const string WlrManager = "zwlr_data_control_manager_v1";

    private enum Kind
    {
        Display,
        Registry,
        Callback,
        Seat,
        Manager,
        Device,
        Offer,
        Source,
    }

    private readonly Socket socket;
    private readonly Dictionary<uint, Kind> objects = new() { [1] = Kind.Display };
    private readonly Dictionary<uint, List<string>> offerTypes = new();
    private readonly Queue<int> receivedFds = new();
    private readonly List<(uint Name, string Interface, uint Version)> globals = new();
    private readonly byte[] buffer = new byte[64 * 1024];
    private int buffered;
    private uint nextId = 2;
    private uint manager;
    private uint device;
    private bool syncDone;
    private uint? pendingSelection;
    private bool baselineSeen;
    private string? failure;

    // For a source this client offers.
    private uint source;
    private Func<string, byte[]?>? provide;
    private bool sourceCancelled;

    private WaylandDataControl(Socket socket)
    {
        this.socket = socket;
    }

    public string Protocol { get; private set; } = string.Empty;

    /// <summary>The compositor's globals, for status reports (names only).</summary>
    public IReadOnlyList<string> GlobalNames => globals.Select(g => g.Interface).ToList();

    /// <summary>
    /// Connects to the compositor and binds data-control for the first seat. Returns
    /// <c>null</c> with a reason: <c>no-wayland-display</c>, <c>no-data-control</c> (the
    /// compositor does not offer it to this client), <c>no-seat</c> or <c>protocol-error</c>.
    /// </summary>
    public static WaylandDataControl? Open(out string? reason)
    {
        reason = null;
        var name = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 } display ? display : "wayland-0";
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var path = name.StartsWith('/') ? name : runtime is { Length: > 0 } ? Path.Combine(runtime, name) : null;
        if (path is null || !File.Exists(path))
        {
            reason = "no-wayland-display";
            return null;
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(path));
        }
        catch (SocketException)
        {
            socket.Dispose();
            reason = "no-wayland-display";
            return null;
        }
        var client = new WaylandDataControl(socket);
        try
        {
            var registry = client.Create(Kind.Registry);
            client.Send(1, 1, w => w.Uint(registry));
            client.Roundtrip();
            var chosen = client.globals.FirstOrDefault(g => g.Interface == ExtManager);
            if (chosen.Interface is null) chosen = client.globals.FirstOrDefault(g => g.Interface == WlrManager);
            var seat = client.globals.FirstOrDefault(g => g.Interface == "wl_seat");
            if (chosen.Interface is null)
            {
                reason = "no-data-control";
                client.Dispose();
                return null;
            }
            if (seat.Interface is null)
            {
                reason = "no-seat";
                client.Dispose();
                return null;
            }
            client.Protocol = chosen.Interface;
            client.manager = client.Bind(registry, chosen, Kind.Manager);
            var seatId = client.Bind(registry, seat, Kind.Seat);
            client.device = client.Create(Kind.Device);
            client.Send(client.manager, 1, w => w.Uint(client.device).Uint(seatId));
            // The device reports the current clipboard straight away. That copy was made
            // before recording started, so it is noted and never read.
            client.Roundtrip();
            client.baselineSeen = true;
            client.pendingSelection = null;
            if (client.failure is not null) throw new IOException(client.failure);
            return client;
        }
        catch (Exception exception) when (exception is IOException or SocketException or InvalidDataException)
        {
            client.Dispose();
            reason = "protocol-error";
            return null;
        }
    }

    /// <summary>
    /// Waits for the next new copy (up to <paramref name="timeoutMs"/>) and reads it, like
    /// <see cref="X11ClipboardWatcher.Next"/>. Throws <see cref="IOException"/> if the
    /// connection ends.
    /// </summary>
    public bool Next(int timeoutMs, out ClipCapture? capture, out bool concealed)
    {
        capture = null;
        concealed = false;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (pendingSelection is null)
        {
            var left = (int)(deadline - Environment.TickCount64);
            if (left <= 0) return false;
            if (!ReadEvents(left)) continue;
            if (failure is not null) throw new IOException(failure);
        }
        var offer = pendingSelection.Value;
        pendingSelection = null;
        if (offer == 0 || !offerTypes.TryGetValue(offer, out var types)) return true;
        concealed = ClipboardOffer.IsConcealed(types);
        capture = ClipboardOffer.Read(types, (type, max) => Receive(offer, type, max));
        Destroy(offer);
        return true;
    }

    /// <summary>
    /// Puts content on the clipboard through data-control and serves it until another copy
    /// replaces it, <paramref name="keepRunning"/> returns false, or the connection ends.
    /// <paramref name="data"/> returns the bytes for a type it was given in <paramref name="types"/>.
    /// </summary>
    public bool Serve(IReadOnlyList<string> types, Func<string, byte[]?> data, Func<bool> keepRunning, Action? onSet = null)
    {
        source = Create(Kind.Source);
        provide = data;
        Send(manager, 0, w => w.Uint(source));
        foreach (var type in types) Send(source, 0, w => w.String(type));
        Send(device, 0, w => w.Uint(source));
        Roundtrip();
        if (failure is not null) return false;
        onSet?.Invoke();
        while (!sourceCancelled && keepRunning())
        {
            ReadEvents(500);
            if (failure is not null) return false;
        }
        return true;
    }

    /// <summary>Asks the source for one type through a pipe and reads at most <paramref name="max"/> bytes.</summary>
    private byte[]? Receive(uint offer, string type, int max)
    {
        var fds = new int[2];
        if (Native.pipe2(fds, Native.O_CLOEXEC) != 0) return null;
        try
        {
            Send(offer, 0, w => w.String(type), fd: fds[1]);
        }
        finally
        {
            Native.close(fds[1]);
        }
        try
        {
            using var collected = new MemoryStream();
            var chunk = new byte[64 * 1024];
            var deadline = Environment.TickCount64 + 3000;
            while (true)
            {
                var left = (int)(deadline - Environment.TickCount64);
                if (left <= 0) return null;
                var poll = new Native.PollFd { fd = fds[0], events = Native.POLLIN };
                if (Native.poll(ref poll, 1, left) <= 0) return null;
                var read = Native.read(fds[0], chunk, chunk.Length);
                if (read < 0) return null;
                if (read == 0) return collected.ToArray();
                if (collected.Length + read > max) return null;
                collected.Write(chunk, 0, (int)read);
            }
        }
        finally
        {
            Native.close(fds[0]);
        }
    }

    private uint Create(Kind kind)
    {
        var id = nextId++;
        objects[id] = kind;
        return id;
    }

    private uint Bind(uint registry, (uint Name, string Interface, uint Version) global, Kind kind)
    {
        var id = Create(kind);
        Send(registry, 0, w => w.Uint(global.Name).String(global.Interface).Uint(1).Uint(id));
        return id;
    }

    private void Destroy(uint offer)
    {
        if (!objects.ContainsKey(offer)) return;
        Send(offer, 1, _ => { });
        objects.Remove(offer);
        offerTypes.Remove(offer);
    }

    private void Roundtrip()
    {
        var callback = Create(Kind.Callback);
        syncDone = false;
        Send(1, 0, w => w.Uint(callback));
        var deadline = Environment.TickCount64 + 5000;
        while (!syncDone)
        {
            var left = (int)(deadline - Environment.TickCount64);
            if (left <= 0) throw new IOException("roundtrip timed out");
            ReadEvents(left);
            if (failure is not null) throw new IOException(failure);
        }
        objects.Remove(callback);
    }

    // Wire format ----------------------------------------------------------------

    private sealed class Writer
    {
        private readonly List<byte> bytes = new();

        public Writer Uint(uint value)
        {
            bytes.AddRange(BitConverter.GetBytes(value));
            return this;
        }

        /// <summary>Length including the NUL, the UTF-8 bytes, the NUL, then padding to a multiple of four.</summary>
        public Writer String(string value)
        {
            var text = Encoding.UTF8.GetBytes(value);
            Uint((uint)text.Length + 1);
            bytes.AddRange(text);
            bytes.Add(0);
            while (bytes.Count % 4 != 0) bytes.Add(0);
            return this;
        }

        public byte[] Message(uint target, ushort opcode)
        {
            var size = 8 + bytes.Count;
            var message = new byte[size];
            BitConverter.GetBytes(target).CopyTo(message, 0);
            BitConverter.GetBytes(((uint)size << 16) | opcode).CopyTo(message, 4);
            bytes.CopyTo(message, 8);
            return message;
        }
    }

    /// <summary>Encodes one request; exposed for the tests of the wire format.</summary>
    public static byte[] Encode(uint target, ushort opcode, params object[] arguments)
    {
        var writer = new Writer();
        foreach (var argument in arguments)
        {
            if (argument is string text) writer.String(text);
            else writer.Uint(Convert.ToUInt32(argument, System.Globalization.CultureInfo.InvariantCulture));
        }
        return writer.Message(target, opcode);
    }

    private void Send(uint target, ushort opcode, Action<Writer> arguments, int fd = -1)
    {
        var writer = new Writer();
        arguments(writer);
        var message = writer.Message(target, opcode);
        if (fd < 0)
        {
            var sent = 0;
            while (sent < message.Length) sent += socket.Send(message, sent, message.Length - sent, SocketFlags.None);
            return;
        }
        if (Native.SendWithFd(socket.Handle, message, fd) != message.Length) throw new IOException("could not send a file descriptor");
    }

    /// <summary>Reads what has arrived (waiting up to <paramref name="timeoutMs"/>) and handles every complete event.</summary>
    private bool ReadEvents(int timeoutMs)
    {
        if (!socket.Poll(Math.Max(0, timeoutMs) * 1000, SelectMode.SelectRead)) return false;
        var read = Native.ReceiveWithFds(socket.Handle, buffer, buffered, buffer.Length - buffered, receivedFds);
        if (read <= 0) throw new IOException("the compositor closed the connection");
        buffered += read;
        var offset = 0;
        while (buffered - offset >= 8)
        {
            var target = BitConverter.ToUInt32(buffer, offset);
            var word = BitConverter.ToUInt32(buffer, offset + 4);
            var size = (int)(word >> 16);
            var opcode = (int)(word & 0xffff);
            if (size < 8 || size % 4 != 0) throw new InvalidDataException("malformed event");
            if (buffered - offset < size) break;
            Handle(target, opcode, new ReadOnlySpan<byte>(buffer, offset + 8, size - 8));
            offset += size;
        }
        Buffer.BlockCopy(buffer, offset, buffer, 0, buffered - offset);
        buffered -= offset;
        return true;
    }

    private void Handle(uint target, int opcode, ReadOnlySpan<byte> body)
    {
        if (!objects.TryGetValue(target, out var kind)) return;
        var position = 0;
        uint Uint(ReadOnlySpan<byte> span)
        {
            var value = BitConverter.ToUInt32(span.Slice(position, 4));
            position += 4;
            return value;
        }
        string String(ReadOnlySpan<byte> span)
        {
            var length = (int)Uint(span);
            if (length == 0) return string.Empty;
            var text = Encoding.UTF8.GetString(span.Slice(position, length - 1));
            position += (length + 3) & ~3;
            return text;
        }

        switch (kind, opcode)
        {
            case (Kind.Display, 0):
                // error: object, code, message. Only the code is kept.
                Uint(body);
                failure = "protocol error " + Uint(body);
                break;
            case (Kind.Display, 1):
                // delete_id: the id may be reused; nothing else to do.
                objects.Remove(Uint(body));
                break;
            case (Kind.Registry, 0):
                globals.Add((Uint(body), String(body), Uint(body)));
                break;
            case (Kind.Callback, 0):
                syncDone = true;
                break;
            case (Kind.Device, 0):
                // data_offer: a new offer object, created by the compositor.
                var offer = Uint(body);
                objects[offer] = Kind.Offer;
                offerTypes[offer] = new List<string>();
                break;
            case (Kind.Device, 1):
                // selection: the clipboard now holds this offer (0: nothing).
                var selected = Uint(body);
                if (pendingSelection is { } replaced && replaced != selected && replaced != 0) Destroy(replaced);
                if (!baselineSeen)
                {
                    if (selected != 0) Destroy(selected);
                    break;
                }
                pendingSelection = selected;
                break;
            case (Kind.Device, 2):
                failure = "the data device was withdrawn";
                break;
            case (Kind.Device, 3):
                // primary_selection (the middle-click selection) is not recorded.
                var primary = Uint(body);
                if (primary != 0) Destroy(primary);
                break;
            case (Kind.Offer, 0):
                if (offerTypes.TryGetValue(target, out var list)) list.Add(String(body));
                break;
            case (Kind.Source, 0):
                var type = String(body);
                var fd = receivedFds.Count > 0 ? receivedFds.Dequeue() : -1;
                if (fd >= 0)
                {
                    try
                    {
                        if (provide?.Invoke(type) is { } bytes) Native.WriteAll(fd, bytes);
                    }
                    finally
                    {
                        Native.close(fd);
                    }
                }
                break;
            case (Kind.Source, 1):
                sourceCancelled = true;
                break;
        }
    }

    public void Dispose()
    {
        while (receivedFds.Count > 0) Native.close(receivedFds.Dequeue());
        socket.Dispose();
    }

    private static class Native
    {
        internal const int O_CLOEXEC = 0x80000;
        internal const short POLLIN = 1;
        private const int SOL_SOCKET = 1;
        private const int SCM_RIGHTS = 1;
        private const int MSG_CMSG_CLOEXEC = 0x40000000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct PollFd
        {
            public int fd;
            public short events;
            public short revents;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoVec
        {
            public IntPtr Base;
            public UIntPtr Length;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MsgHdr
        {
            public IntPtr Name;
            public uint NameLength;
            public IntPtr Iov;
            public UIntPtr IovLength;
            public IntPtr Control;
            public UIntPtr ControlLength;
            public int Flags;
        }

        [DllImport("libc", SetLastError = true)] internal static extern int pipe2(int[] fds, int flags);
        [DllImport("libc", SetLastError = true)] internal static extern int close(int fd);
        [DllImport("libc", SetLastError = true)] internal static extern int poll(ref PollFd fds, ulong count, int timeout);
        [DllImport("libc", SetLastError = true)] internal static extern long read(int fd, byte[] buffer, long count);
        [DllImport("libc", SetLastError = true)] private static extern long write(int fd, byte[] buffer, long count);
        [DllImport("libc", SetLastError = true)] private static extern long sendmsg(IntPtr socket, ref MsgHdr message, int flags);
        [DllImport("libc", SetLastError = true)] private static extern long recvmsg(IntPtr socket, ref MsgHdr message, int flags);

        internal static void WriteAll(int fd, byte[] bytes)
        {
            var offset = 0;
            var chunk = new byte[64 * 1024];
            while (offset < bytes.Length)
            {
                var length = Math.Min(chunk.Length, bytes.Length - offset);
                Buffer.BlockCopy(bytes, offset, chunk, 0, length);
                var written = write(fd, chunk, length);
                // The reader may close early (EPIPE); .NET ignores SIGPIPE, so that is just an error here.
                if (written <= 0) return;
                offset += (int)written;
            }
        }

        /// <summary>sendmsg with one file descriptor in an SCM_RIGHTS control message.</summary>
        internal static unsafe long SendWithFd(IntPtr socket, byte[] data, int fd)
        {
            var control = stackalloc byte[24];
            new Span<byte>(control, 24).Clear();
            *(ulong*)control = 20; // cmsg_len: header (16) + one int
            *(int*)(control + 8) = SOL_SOCKET;
            *(int*)(control + 12) = SCM_RIGHTS;
            *(int*)(control + 16) = fd;
            fixed (byte* pointer = data)
            {
                var iov = new IoVec { Base = (IntPtr)pointer, Length = (UIntPtr)data.Length };
                var message = new MsgHdr { Iov = (IntPtr)(&iov), IovLength = (UIntPtr)1, Control = (IntPtr)control, ControlLength = (UIntPtr)24 };
                return sendmsg(socket, ref message, 0);
            }
        }

        /// <summary>recvmsg into the buffer; file descriptors that come with the data are queued in order.</summary>
        internal static unsafe int ReceiveWithFds(IntPtr socket, byte[] buffer, int offset, int count, Queue<int> fds)
        {
            var control = stackalloc byte[256];
            fixed (byte* pointer = buffer)
            {
                var iov = new IoVec { Base = (IntPtr)(pointer + offset), Length = (UIntPtr)count };
                var message = new MsgHdr { Iov = (IntPtr)(&iov), IovLength = (UIntPtr)1, Control = (IntPtr)control, ControlLength = (UIntPtr)256 };
                var received = recvmsg(socket, ref message, MSG_CMSG_CLOEXEC);
                if (received < 0) return -1;
                var position = 0UL;
                var total = (ulong)message.ControlLength;
                while (position + 16 <= total)
                {
                    var length = *(ulong*)(control + position);
                    if (length < 16 || position + length > total) break;
                    var level = *(int*)(control + position + 8);
                    var type = *(int*)(control + position + 12);
                    if (level == SOL_SOCKET && type == SCM_RIGHTS)
                    {
                        for (var item = 16UL; item + 4 <= length; item += 4) fds.Enqueue(*(int*)(control + position + item));
                    }
                    position += (length + 7) & ~7UL;
                }
                return (int)received;
            }
        }
    }
}
