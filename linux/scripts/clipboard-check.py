#!/usr/bin/env python3
"""Clipboard history checks in a real, disposable desktop session.

    linux/scripts/clipboard-check.py --bin <baddel> --session x11|wayland
    linux/scripts/clipboard-check.py --bin <baddel> --session wayland --expect-unavailable

Run it inside a throwaway session that has a session D-Bus and the accessibility bus:
X11 under Xvfb with a window manager, or a headless Wayland compositor (sway for the
supported case; GNOME's Mutter or Weston for the "not offered" case). See
linux/scripts/clipboard-check.sh, which starts those sessions.

Everything is synthetic: the text below, images generated here, and files created in a
temporary folder. The home folder, settings and clipboard history are temporary too, and
removed at the end. Copies are made with the session's own tools (xclip, wl-copy) or, where
a copy must offer several types at once, by a small owner written here (X11) or by
`baddel --clipboard-offer` (Wayland). The history window is operated through the
accessibility bus, as a screen reader would. Nothing from the device's own clipboard is read
before the checks start, and only the fixture bytes are compared.
"""
import argparse
import json
import os
import random
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import time
import zlib

failures = 0


def check(name, ok, detail=""):
    global failures
    if not ok:
        failures += 1
    print(f"{'PASS' if ok else 'FAIL'}  {name}" + (f" [{detail}]" if detail and not ok else ""), flush=True)
    return ok


def wait(condition, seconds=8.0, step=0.1):
    """Waits until condition() is true. An accessibility object that vanishes while it
    is being read (another program on the bus exiting, say) counts as "not yet"."""
    def attempt():
        try:
            return condition()
        except Exception:
            return None
    deadline = time.time() + seconds
    while time.time() < deadline:
        value = attempt()
        if value:
            return value
        time.sleep(step)
    return attempt()


def png(width, height, seed):
    """A synthetic PNG: noise, so that it does not compress (large data uses INCR on X11)."""
    rng = random.Random(seed)
    raw = b"".join(b"\x00" + rng.randbytes(width * 3) for _ in range(height))
    chunk = lambda kind, data: struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 1)) + chunk(b"IEND", b""))


def file_uri(path):
    out = "file://"
    for byte in path.encode():
        c = chr(byte)
        out += c if (c.isascii() and (c.isalnum() or c in "-._~/")) else f"%{byte:02X}"
    return out


# The session's clipboard ----------------------------------------------------------------

class Clipboard:
    def __init__(self, session, baddel, work):
        self.session, self.baddel, self.work = session, baddel, work
        self.owners = []

    def copy(self, types):
        """Puts {type: bytes} on the clipboard and leaves a process serving it."""
        files = []
        for index, (kind, data) in enumerate(types.items()):
            path = os.path.join(self.work, f"source-{time.time_ns()}-{index}")
            with open(path, "wb") as handle:
                handle.write(data)
            files.append((kind, path))
        if len(files) == 1 and self.session == "x11":
            subprocess.run(["xclip", "-selection", "clipboard", "-t", files[0][0], "-i", files[0][1]], check=True)
        elif len(files) == 1:
            with open(files[0][1], "rb") as source:
                subprocess.run(["wl-copy", "--type", files[0][0]], stdin=source, check=True)
        elif self.session == "x11":
            spec = os.path.join(self.work, f"owner-{time.time_ns()}.json")
            with open(spec, "w") as handle:
                json.dump(files, handle)
            owner = subprocess.Popen([sys.executable, __file__, "--x11-owner", spec], stdout=subprocess.PIPE, text=True)
            owner.stdout.readline()
            self.owners.append(owner)
        else:
            owner = subprocess.Popen([self.baddel, "--clipboard-offer", *[part for pair in files for part in pair]], stdout=subprocess.PIPE, text=True)
            owner.stdout.readline()
            self.owners.append(owner)

    def read(self, kind):
        command = (["xclip", "-o", "-selection", "clipboard", "-t", kind] if self.session == "x11"
                   else ["wl-paste", "--no-newline", "--type", kind])
        result = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=10)
        return result.stdout if result.returncode == 0 else None

    def types(self):
        command = (["xclip", "-o", "-selection", "clipboard", "-t", "TARGETS"] if self.session == "x11"
                   else ["wl-paste", "--list-types"])
        result = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=10, text=True)
        return set(result.stdout.split()) if result.returncode == 0 else set()

    def close(self):
        for owner in self.owners:
            owner.kill()


def x11_owner(spec_path):
    """Owns the X11 CLIPBOARD with several types until another program takes it."""
    from Xlib import X, Xatom, display
    from Xlib.protocol import event
    with open(spec_path) as handle:
        files = json.load(handle)
    screen = display.Display()
    window = screen.screen().root.create_window(0, 0, 1, 1, 0, X.CopyFromParent)
    clipboard, targets = screen.intern_atom("CLIPBOARD"), screen.intern_atom("TARGETS")
    data = {}
    for kind, path in files:
        with open(path, "rb") as handle:
            data[screen.intern_atom(kind)] = handle.read()
    window.set_selection_owner(clipboard, X.CurrentTime)
    screen.flush()
    print("owner=set", flush=True)
    while True:
        request = screen.next_event()
        if request.type == X.SelectionClear:
            return
        if request.type != X.SelectionRequest:
            continue
        prop = request.property
        if request.target == targets:
            request.requestor.change_property(prop, Xatom.ATOM, 32, [targets, *data.keys()])
        elif request.target in data:
            request.requestor.change_property(prop, request.target, 8, data[request.target])
        else:
            prop = X.NONE
        request.requestor.send_event(event.SelectionNotify(time=request.time, requestor=request.requestor,
                                                           selection=request.selection, target=request.target, property=prop))
        screen.flush()


# The history window, through the accessibility bus ---------------------------------------

class Window:
    def __init__(self):
        import gi
        gi.require_version("Atspi", "2.0")
        from gi.repository import Atspi
        self.Atspi = Atspi

    def app(self):
        desktop = self.Atspi.get_desktop(0)
        for index in range(desktop.get_child_count()):
            try:
                child = desktop.get_child_at_index(index)
                if child is not None and (child.get_name() or "") == "app.baddel.ClipboardHistory":
                    return child
            except Exception:
                # Another application left the bus while the list was being read.
                continue
        return None

    def find(self, root, role=None, name=None, contains=None, showing=True):
        if root is None:
            return None
        stack = [root]
        while stack:
            node = stack.pop()
            try:
                node_role = node.get_role_name()
                node_name = node.get_name() or ""
                states = node.get_state_set()
                visible = states.contains(self.Atspi.StateType.SHOWING)
                if ((role is None or node_role == role) and (name is None or node_name == name)
                        and (contains is None or contains in node_name) and (not showing or visible)):
                    return node
                for index in range(node.get_child_count()):
                    stack.append(node.get_child_at_index(index))
            except Exception:
                continue
        return None

    def all(self, root, role):
        found, stack = [], [root]
        while stack:
            node = stack.pop()
            try:
                if node.get_role_name() == role and node.get_state_set().contains(self.Atspi.StateType.SHOWING):
                    found.append(node)
                for index in range(node.get_child_count()):
                    stack.append(node.get_child_at_index(index))
            except Exception:
                continue
        return found

    def frame(self):
        app = self.app()
        return self.find(app, role="frame", name="Clipboard History") if app else None

    def rows(self):
        frame = self.frame()
        listbox = self.find(frame, role="list box")
        if listbox is None:
            return []
        items = []
        for index in range(listbox.get_child_count()):
            row = listbox.get_child_at_index(index)
            labels = self.all(row, "label")
            items.append(" ".join((label.get_name() or "") for label in labels))
        return items

    def select(self, index):
        listbox = self.find(self.frame(), role="list box")
        return listbox is not None and listbox.get_selection_iface().select_child(index)

    def click(self, name, root=None):
        button = self.find(root or self.frame(), role="push button", name=name)
        if button is None:
            return False
        return button.get_action_iface().do_action(0)

    def search(self, text):
        entry = self.find(self.frame(), role="entry") or self.find(self.frame(), role="text")
        if entry is None:
            return False
        editable = entry.get_editable_text_iface()
        return editable.set_text_contents(text)

    def pick(self, query, expect):
        """Searches, waits until the list shows exactly the expected entry (the search box
        filters after a short delay), and selects it."""
        self.search(query)
        found = wait(lambda: len(self.rows()) == 1 and expect in self.rows()[0], 6)
        if found:
            self.select(0)
            time.sleep(0.3)
        return found

    def status(self):
        frame = self.frame()
        for label in self.all(frame, "label") if frame else []:
            text = label.get_name() or ""
            if text.startswith(("Recording", "Not recording", "Off.", "Baddel is not running", "Starting")):
                return text
        return ""

    def checkbox(self):
        box = self.find(self.frame(), role="check box")
        return None if box is None else box.get_state_set().contains(self.Atspi.StateType.CHECKED)

    def dialog(self):
        app = self.app()
        return self.find(app, role="dialog") if app else None

    def dialog_text(self):
        dialog = self.dialog()
        return " ".join(label.get_name() or "" for label in self.all(dialog, "label")) if dialog else ""

    def answer(self, button):
        dialog = wait(self.dialog, 6)
        return dialog is not None and self.click(button, dialog)


# The checks ----------------------------------------------------------------------------

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--bin")
    parser.add_argument("--session", choices=["x11", "wayland"])
    parser.add_argument("--expect-unavailable", action="store_true")
    parser.add_argument("--x11-owner")
    args = parser.parse_args()
    if args.x11_owner:
        return x11_owner(args.x11_owner)
    if not args.bin or not args.session:
        parser.error("--bin and --session are required")

    baddel = os.path.abspath(args.bin)
    work = tempfile.mkdtemp(prefix="baddel-clipboard-check-")
    home = os.path.join(work, "home")
    fixtures = os.path.join(work, "fixtures")
    os.makedirs(home)
    os.makedirs(fixtures)
    env = dict(os.environ, HOME=home)
    for name in ("XDG_CONFIG_HOME", "XDG_DATA_HOME", "BADDEL_SETTINGS_DIR", "BADDEL_CLIPBOARD_DIR"):
        env.pop(name, None)
    os.environ.update(env)
    for name in ("XDG_CONFIG_HOME", "XDG_DATA_HOME", "BADDEL_SETTINGS_DIR", "BADDEL_CLIPBOARD_DIR"):
        os.environ.pop(name, None)
    store = os.path.join(home, ".local", "share", "baddel", "clipboard")
    clip = Clipboard(args.session, baddel, work)
    processes = []

    def run(*arguments):
        return subprocess.run([baddel, *arguments], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=30).stdout

    def history():
        try:
            with open(os.path.join(store, "history.json")) as handle:
                return json.load(handle)
        except (OSError, ValueError):
            return []

    def recorder_running():
        return subprocess.run(["pgrep", "-f", "--", "--clipboard-monitor"], stdout=subprocess.DEVNULL).returncode == 0

    def start_baddel():
        log = open(os.path.join(work, f"baddel-{len(processes)}.log"), "w")
        process = subprocess.Popen([baddel], stdout=log, stderr=subprocess.STDOUT)
        processes.append(process)
        return process

    def open_window():
        processes.append(subprocess.Popen([baddel, "--clipboard-history"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
        return wait(lambda: ui.frame() is not None and ui.rows() is not None, 15)

    ui = Window()
    try:
        print(f"session={args.session} desktop={os.environ.get('XDG_CURRENT_DESKTOP', '-')}", flush=True)

        if args.expect_unavailable:
            run("--clipboard", "on")
            monitor = subprocess.Popen([baddel, "--clipboard-monitor"], stdout=subprocess.PIPE, text=True)
            first = monitor.stdout.readline().strip()
            check("the recorder reports that this compositor offers no data-control", "clipboard=unavailable" in first and "reason=no-data-control" in first, first)
            check("the status names the limitation", "recorder=unavailable" in run("--clipboard", "status"))
            display = os.environ.get("DISPLAY")
            check(f"it did not fall back to an X display{' (one was available: ' + display + ')' if display else ''}", "backend=wayland " in first, first)
            if open_window():
                check("the window explains the limitation", "does not let a program without a window read the clipboard" in (wait(ui.status, 5) or ""), ui.status())
            else:
                check("the window opens on this compositor", False, "no window on the accessibility bus")
            run("--clipboard", "off")
            monitor.wait(5)
            check("the recorder stops when history is turned off", monitor.poll() is not None)
            check("nothing was recorded", history() == [])
            return

        # Off by default. ------------------------------------------------------------------
        check("history is off until turned on", "clipboardHistory=off" in run("--clipboard", "status"))
        check("the recorder refuses to run while it is off", run("--clipboard-monitor").strip() == "clipboard=off")
        clip.copy({"text/plain;charset=utf-8": "copied before opt-in".encode()})
        baddel_process = start_baddel()
        time.sleep(2)
        check("a running Baddel starts no recorder while history is off", not recorder_running())

        # Opt in. ----------------------------------------------------------------------------
        check("turning it on reaches the running Baddel", "baddelRunning=true" in run("--clipboard", "on"))
        check("the running Baddel starts the recorder", wait(recorder_running, 6))
        status = wait(lambda: "recorder=recording" in run("--clipboard", "status"), 8)
        check("the recorder reports recording", status, run("--clipboard", "status"))
        backend = run("--clipboard", "status")
        check(f"the backend is the session's own ({args.session})",
              ("backend=x11" in backend) if args.session == "x11" else ("backend=wayland:" in backend), backend)
        time.sleep(0.5)
        check("the copy made before opting in is not recorded", history() == [])
        mode = stat.S_IMODE(os.stat(store).st_mode)
        check("the history folder is private (0700)", mode == 0o700, oct(mode))

        # New copies. -------------------------------------------------------------------------
        english = "hello from Baddel"
        arabic = "مرحبا بالعالم – Baddel ١٢٣ 😀\nسطر ثانٍ"
        clip.copy({"text/plain;charset=utf-8": english.encode()})
        check("English text is recorded", wait(lambda: history() and history()[0].get("Text") == english))
        clip.copy({"text/plain;charset=utf-8": arabic.encode()})
        check("Arabic and mixed text is recorded exactly", wait(lambda: history() and history()[0].get("Text") == arabic))
        image = png(700, 600, 7)
        clip.copy({"image/png": image})
        check(f"an image of {len(image) // 1024} KB is recorded", wait(lambda: history() and history()[0]["Kind"] == "Image", 12))
        entry = history()[0]
        with open(os.path.join(store, "images", entry["ImageFile"]), "rb") as handle:
            check("the recorded image is byte for byte the copied one", handle.read() == image)
        check("image data is private (0600)", stat.S_IMODE(os.stat(os.path.join(store, "images", entry["ImageFile"])).st_mode) == 0o600)

        first = os.path.join(fixtures, "first file.txt")
        second = os.path.join(fixtures, "ملف ثانٍ.txt")
        for path, text in ((first, "synthetic one\n"), (second, "synthetic two\n")):
            with open(path, "w") as handle:
                handle.write(text)
        uris = f"{file_uri(first)}\r\n{file_uri(second)}\r\n"
        clip.copy({"text/uri-list": uris.encode()})
        check("a copy of two files is recorded as their paths", wait(lambda: history() and history()[0].get("Originals") == [first, second]))
        clip.copy({"x-special/gnome-copied-files": f"copy\n{file_uri(first)}".encode(), "text/uri-list": file_uri(first).encode()})
        check("the GNOME-format copy is really on the clipboard", wait(lambda: "x-special/gnome-copied-files" in clip.types(), 5), str(clip.types()))
        check("GNOME's file-copy format is understood", wait(lambda: history() and history()[0].get("Originals") == [first]))

        count = len(history())
        clip.copy({"text/plain;charset=utf-8": "a synthetic secret".encode(), "x-kde-passwordManagerHint": b"secret"})
        check("the secret copy is really on the clipboard, with the password manager's marker",
              wait(lambda: "x-kde-passwordManagerHint" in clip.types() and clip.read("text/plain;charset=utf-8") == b"a synthetic secret", 5),
              str(clip.types()))
        time.sleep(1.5)
        check("a copy marked secret by a password manager is not recorded", len(history()) == count
              and all(item.get("Text") != "a synthetic secret" for item in history()))
        clip.copy({"text/plain;charset=utf-8": english.encode()})
        check("copying the same text again moves it to the top, without a duplicate",
              wait(lambda: history()[0].get("Text") == english and sum(1 for item in history() if item.get("Text") == english) == 1))
        clip.copy({"text/plain;charset=utf-8": ("x" * (256 * 1024 + 1)).encode()})
        time.sleep(1.5)
        check("text over 256 KB is not recorded", all(len(item.get("Text") or "") <= 256 * 1024 for item in history()))
        check("the history file is private (0600)", stat.S_IMODE(os.stat(os.path.join(store, "history.json")).st_mode) == 0o600)
        with open(os.path.join(store, "history.json"), "rb") as handle:
            raw = handle.read()
        check("neither the pre-opt-in copy nor the secret is anywhere in the history",
              b"copied before opt-in" not in raw and b"a synthetic secret" not in raw)

        # The window. -------------------------------------------------------------------------
        if not check("the history window opens", open_window()):
            return
        check("the window shows the opt-in as on", ui.checkbox() is True)
        check("the window says it is recording", (wait(ui.status, 5) or "").startswith("Recording new copies"), ui.status())
        check("the window lists every entry", len(ui.rows()) == len(history()), f"{len(ui.rows())} rows, {len(history())} entries")

        check("search finds the Arabic entry", ui.pick("مرحبا", "مرحبا"), str(ui.rows()))
        ui.click("Copy")
        check("Copy puts the Arabic text back exactly", wait(lambda: clip.read("text/plain;charset=utf-8") == arabic.encode() or clip.read("UTF8_STRING") == arabic.encode(), 6))

        subprocess.Popen([baddel, "--clipboard-history"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        wait(lambda: ui.frame() is not None, 8)
        ui.pick("Image", "Image")
        ui.click("Copy")
        check("Copy puts the image back byte for byte", wait(lambda: clip.read("image/png") == image, 8))

        subprocess.Popen([baddel, "--clipboard-history"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        wait(lambda: ui.frame() is not None, 8)
        ui.pick("first file.txt, ملف", "first file.txt")
        ui.click("Copy")
        expected = f"{file_uri(first)}\r\n{file_uri(second)}\r\n".encode()
        check("Copy puts the files back as a URI list", wait(lambda: clip.read("text/uri-list") == expected, 6), repr(clip.read("text/uri-list")))
        check("and in GNOME's file-copy format", clip.read("x-special/gnome-copied-files") == f"copy\n{file_uri(first)}\n{file_uri(second)}".encode())

        # Missing files, and Keep File Copy. --------------------------------------------------------
        os.remove(second)
        subprocess.Popen([baddel, "--clipboard-history"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        wait(lambda: ui.frame() is not None, 8)
        ui.pick("first file.txt, ملف", "first file.txt")
        before = clip.read("text/uri-list")
        ui.click("Copy")
        dialog = wait(ui.dialog, 6)
        check("Copy of an entry whose file is gone says so", dialog is not None and "missing" in ui.dialog_text(), ui.dialog_text())
        ui.answer("OK")
        check("and leaves the clipboard as it was", clip.read("text/uri-list") == before)
        ui.click("Keep File Copy…")
        dialog = wait(ui.dialog, 6)
        if dialog is not None and "Keep a copy" in ui.dialog_text():
            ui.answer("Keep Copy")
            check("Keep File Copy with a missing original fails with a message", wait(lambda: "missing" in ui.dialog_text(), 6), ui.dialog_text())
            ui.answer("OK")
        else:
            check("Keep File Copy asks first", False, ui.dialog_text())

        kept_source = os.path.join(fixtures, "kept.txt")
        with open(kept_source, "w") as handle:
            handle.write("synthetic kept\n")
        clip.copy({"text/uri-list": (file_uri(kept_source) + "\r\n").encode()})
        wait(lambda: history()[0].get("Originals") == [kept_source])
        ui.pick("kept.txt", "kept.txt")
        ui.click("Keep File Copy…")
        check("Keep File Copy asks first", wait(lambda: "Keep a copy" in ui.dialog_text(), 6), ui.dialog_text())
        ui.answer("Keep Copy")
        kept = wait(lambda: next((item for item in history() if item.get("Copies")), None), 6)
        check("the entry is kept as a file copy", kept is not None)
        os.remove(kept_source)
        wait(lambda: ui.rows() and ui.rows()[0].startswith("Kept · "), 5)
        ui.select(0)
        ui.click("Copy")
        kept_path = os.path.join(store, "kept", kept["Copies"][0]) if kept else ""
        check("a kept entry still copies after its original is deleted",
              wait(lambda: clip.read("text/uri-list") == (file_uri(kept_path) + "\r\n").encode(), 6), repr(clip.read("text/uri-list")))
        if kept:
            with open(kept_path) as handle:
                check("the kept copy holds the file's content", handle.read() == "synthetic kept\n")
            check("kept copies are private", stat.S_IMODE(os.stat(os.path.join(store, "kept")).st_mode) == 0o700
                  and stat.S_IMODE(os.stat(kept_path).st_mode) == 0o600)

        # Delete and Clear Recent. ------------------------------------------------------------------
        subprocess.Popen([baddel, "--clipboard-history"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        wait(lambda: ui.frame() is not None, 8)
        ui.pick(english, english)
        ui.click("Delete…")
        check("Delete asks first", wait(lambda: "Delete this item" in ui.dialog_text(), 6))
        ui.answer("Delete")
        check("Delete removes the entry", wait(lambda: all(item.get("Text") != english for item in history())))
        ui.search("")
        wait(lambda: len(ui.rows()) == len(history()), 6)
        image_files = os.listdir(os.path.join(store, "images"))
        ui.click("Clear Recent…")
        check("Clear Recent asks first", wait(lambda: "Clear recent" in ui.dialog_text(), 6))
        ui.answer("Clear Recent")
        check("Clear Recent keeps only kept file copies", wait(lambda: history() and all(item.get("Copies") for item in history())), str(len(history())))
        check("and deletes the image data", wait(lambda: os.listdir(os.path.join(store, "images")) == [], 3), str(image_files))

        # Restart, persistence, limits. -------------------------------------------------------------
        remaining = len(history())
        run("--quit")
        baddel_process.wait(10)
        check("quitting Baddel stops the recorder", wait(lambda: not recorder_running(), 6))
        clip.copy({"text/plain;charset=utf-8": "copied while Baddel was not running".encode()})
        baddel_process = start_baddel()
        check("starting Baddel again starts the recorder", wait(recorder_running, 8))
        time.sleep(1)
        check("the history survived the restart", len(history()) == remaining)
        check("a copy made while Baddel was not running is not recorded",
              all(item.get("Text") != "copied while Baddel was not running" for item in history()))
        for number in range(102):
            clip.copy({"text/plain;charset=utf-8": f"synthetic copy {number:03}".encode()})
            wait(lambda: history() and history()[0].get("Text") == f"synthetic copy {number:03}", 3, 0.05)
        items = history()
        recent = [item for item in items if not item.get("Copies")]
        check("at most 100 recent entries are kept, newest first", len(recent) == 100 and recent[0]["Text"] == "synthetic copy 101"
              and recent[-1]["Text"] == "synthetic copy 002", f"{len(recent)} recent")
        check("kept file copies are not counted or dropped", any(item.get("Copies") for item in items))

        # Turning it off. ------------------------------------------------------------------------------
        run("--clipboard", "off")
        check("turning history off stops the recorder", wait(lambda: not recorder_running(), 6))
        count = len(history())
        clip.copy({"text/plain;charset=utf-8": "copied after turning it off".encode()})
        time.sleep(1.5)
        check("nothing is recorded after turning it off", len(history()) == count)
    finally:
        clip.close()
        subprocess.run([baddel, "--quit"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for process in processes:
            if process.poll() is None:
                process.kill()
        subprocess.run(["pkill", "-f", "--", "--clipboard-history"], stdout=subprocess.DEVNULL)
        subprocess.run(["pkill", "-f", "--", "--clipboard-monitor"], stdout=subprocess.DEVNULL)
        shutil.rmtree(work, ignore_errors=True)
        print("RESULT pass" if failures == 0 else f"RESULT fail ({failures})", flush=True)


if __name__ == "__main__":
    main()
    sys.exit(1 if failures else 0)
