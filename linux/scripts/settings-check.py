#!/usr/bin/env python3
"""Baddel Settings, start at sign-in and the Clipboard History shortcut, in real sessions.

    linux/scripts/settings-check.py --bin <baddel> --phase configure|login|wayland

Run by linux/scripts/settings-check.sh, which starts each phase in its own throwaway
session (X11 under Xvfb with Openbox, or headless sway) with the same temporary home
folder, so that "login" really is a new session that finds what "configure" left.
The windows are operated through the accessibility bus; keys are sent with xdotool.
Nothing is copied or typed into any field; no personal file is touched.
"""
import argparse
import json
import os
import subprocess
import sys
import time

failures = 0


def check(name, ok, detail=""):
    global failures
    if not ok:
        failures += 1
    print(f"{'PASS' if ok else 'FAIL'}  {name}" + (f" [{detail}]" if detail and not ok else ""), flush=True)
    return ok


def wait(condition, seconds=8.0):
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
        time.sleep(0.15)
    return attempt()


class Bus:
    def __init__(self):
        import gi
        gi.require_version("Atspi", "2.0")
        from gi.repository import Atspi
        self.Atspi = Atspi

    def app(self, name):
        desktop = self.Atspi.get_desktop(0)
        for index in range(desktop.get_child_count()):
            try:
                child = desktop.get_child_at_index(index)
                if child is not None and child.get_name() == name:
                    return child
            except Exception:
                continue
        return None

    def find(self, root, role=None, name=None, contains=None):
        stack = [root] if root is not None else []
        while stack:
            node = stack.pop()
            try:
                if ((role is None or node.get_role_name() == role) and (name is None or node.get_name() == name)
                        and (contains is None or contains in (node.get_name() or ""))
                        and node.get_state_set().contains(self.Atspi.StateType.SHOWING)):
                    return node
                for index in range(node.get_child_count()):
                    stack.append(node.get_child_at_index(index))
            except Exception:
                continue
        return None

    def labels(self, root):
        found, stack = [], [root] if root is not None else []
        while stack:
            node = stack.pop()
            try:
                if node.get_role_name() == "label":
                    found.append(node.get_name() or "")
                for index in range(node.get_child_count()):
                    stack.append(node.get_child_at_index(index))
            except Exception:
                continue
        return " | ".join(found)

    def checked(self, node):
        return node.get_state_set().contains(self.Atspi.StateType.CHECKED)

    def press(self, node):
        return node.get_action_iface().do_action(0)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--bin", required=True)
    parser.add_argument("--phase", choices=["configure", "login", "wayland"], required=True)
    args = parser.parse_args()
    baddel = os.path.abspath(args.bin)
    home = os.environ["HOME"]
    autostart = os.path.join(os.environ.get("XDG_CONFIG_HOME", os.path.join(home, ".config")), "autostart", "app.baddel.Baddel.desktop")
    clipboard_json = os.path.join(home, ".config", "baddel", "clipboard.json")
    bus = Bus()
    started = []

    def run(*arguments):
        return subprocess.run([baddel, *arguments], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=30).stdout

    def settings_window():
        started.append(subprocess.Popen([baddel, "--settings"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
        return wait(lambda: bus.find(bus.app("app.baddel.Settings"), role="frame", name="Baddel Settings"), 15)

    def clipboard_settings():
        try:
            with open(clipboard_json) as handle:
                return json.load(handle)
        except (OSError, ValueError):
            return {}

    def baddel_running():
        return subprocess.run([baddel, "--socket-path"], stdout=subprocess.DEVNULL).returncode == 0 and \
            subprocess.run(["pgrep", "-f", f"^{baddel}$"], stdout=subprocess.DEVNULL).returncode == 0

    try:
        print(f"phase={args.phase} session={os.environ.get('XDG_SESSION_TYPE')} desktop={os.environ.get('XDG_CURRENT_DESKTOP')}", flush=True)
        if args.phase in ("configure", "wayland"):
            frame = settings_window()
            if not check("Baddel Settings opens", frame is not None):
                return
            sign_in = bus.find(frame, role="check box", name="Start Baddel when you sign in")
            history = bus.find(frame, role="check box", name="Keep clipboard history on this computer")
            check("start at sign-in is off on a new account", sign_in is not None and not bus.checked(sign_in) and not os.path.exists(autostart))
            bus.press(sign_in)
            check("ticking it writes the standard autostart entry", wait(lambda: os.path.exists(autostart), 5)
                  and "startAtLogin=on" in run("--autostart", "status"))
            bus.press(sign_in)
            check("unticking removes it", wait(lambda: not os.path.exists(autostart), 5) and "startAtLogin=off" in run("--autostart", "status"))
            bus.press(sign_in)
            wait(lambda: os.path.exists(autostart), 5)
            check("history is off until ticked", history is not None and not bus.checked(history))
            bus.press(history)
            check("ticking history turns it on", wait(lambda: clipboard_settings().get("Record") is True, 5))
            entry = bus.find(frame, role="text")
            apply = bus.find(frame, role="push button", name="Apply")
            labels = bus.labels(frame)
            if args.phase == "wayland":
                check("on Wayland the window says to bind the command in the desktop's settings",
                      "Bind one in your desktop's keyboard settings" in labels and "baddel --clipboard-history" in labels, labels)
                check("and that sign-in also needs the trigger binding there", "baddel --trigger" in labels, labels)
            else:
                check("the default history shortcut is shown", entry is not None and bus.Atspi.Text.get_text(entry, 0, -1) == "Alt+Shift+v")
                entry.get_editable_text_iface().set_text_contents("v")
                bus.press(apply)
                check("a key without Ctrl, Alt or Super is refused", wait(lambda: "Not a shortcut" in bus.labels(frame), 4)
                      and clipboard_settings().get("Shortcut") in (None, "Alt+Shift+v"))
                entry.get_editable_text_iface().set_text_contents("Ctrl+Alt+space")
                bus.press(apply)
                check("the correction shortcut is refused for history", wait(lambda: "That is the correction shortcut" in bus.labels(frame), 4))
                entry.get_editable_text_iface().set_text_contents("Ctrl+Alt+h")
                bus.press(apply)
                check("another shortcut is stored", wait(lambda: clipboard_settings().get("Shortcut") == "Ctrl+Alt+h", 4))
                entry.get_editable_text_iface().set_text_contents("Alt+Shift+v")
                bus.press(apply)
                wait(lambda: clipboard_settings().get("Shortcut") == "Alt+Shift+v", 4)
            check("settings.json was not written", not os.path.exists(os.path.join(home, ".config", "baddel", "settings.json")))
            check("the window says Baddel is not running", "Baddel is not running now" in bus.labels(frame), bus.labels(frame))
            bus.press(bus.find(frame, role="push button", name="Start Baddel now"))
            check("Start Baddel now starts it", wait(baddel_running, 10))
            check("and the window notices", wait(lambda: "Baddel is running." in bus.labels(frame), 6))
            check("history starts recording with it", wait(lambda: "recorder=recording" in run("--clipboard", "status"), 10), run("--clipboard", "status"))
            run("--quit")
            check("it stops when asked", wait(lambda: not baddel_running(), 6))

        if args.phase == "login":
            # What a desktop does at sign-in: run the entries in the user's autostart folder.
            log = open(os.path.join(home, "login.log"), "w")
            started.append(subprocess.Popen(["dex", "--autostart", "--environment", "Openbox"], stdout=log, stderr=subprocess.STDOUT))
            check("a new session starts Baddel from the autostart entry", wait(baddel_running, 15))
            ready = wait(lambda: next((line for line in open(os.path.join(home, "login.log")) if line.startswith("status=ready")), None), 10)
            check("it holds the correction shortcut and the history shortcut separately",
                  ready is not None and "shortcut=x11-grab" in ready and "historyShortcut=x11-grab" in ready, (ready or "").strip())
            check("history records in the new session", wait(lambda: "recorder=recording" in run("--clipboard", "status"), 10))
            subprocess.run(["xdotool", "key", "--clearmodifiers", "alt+shift+v"])
            frame = wait(lambda: bus.find(bus.app("app.baddel.ClipboardHistory"), role="frame", name="Clipboard History"), 10)
            check("pressing the history shortcut opens Clipboard History", frame is not None)
            with open(os.path.join(home, "login.log")) as handle:
                text = handle.read()
            check("the press was not taken for a correction", "historyShortcut=pressed" in text and "event=" not in text, text[-300:])
            subprocess.run(["xdotool", "key", "--clearmodifiers", "alt+shift+v"])
            time.sleep(1.5)
            check("pressing it again does not open a second window",
                  subprocess.run(["pgrep", "-fc", "--", "--clipboard-history"], stdout=subprocess.PIPE, text=True).stdout.strip() == "1")
            run("--quit")
    except Exception as exception:
        check("no unexpected error", False, f"{type(exception).__name__}: {exception}")
    finally:
        for process in started:
            if process.poll() is None:
                process.kill()
        subprocess.run(["pkill", "-f", "--", "--clipboard-history"], stdout=subprocess.DEVNULL)
        subprocess.run(["pkill", "-f", "--", "--settings"], stdout=subprocess.DEVNULL)
        subprocess.run(["pkill", "-f", "--", "--clipboard-monitor"], stdout=subprocess.DEVNULL)
        print("RESULT pass" if failures == 0 else f"RESULT fail ({failures})", flush=True)


if __name__ == "__main__":
    main()
    sys.exit(1 if failures else 0)
