# Baddel on macOS

Requires macOS 13 or later, on Apple silicon or Intel.

## Installing

There is one place for Baddel: `/Applications/Baddel.app`. Keep a single copy
there.

**Installer (`.pkg`).** The download from 0.2.2 on: signed with the Developer
ID of HEALTH 360 AI LTD and notarized by Apple. An installer is only ever
offered when both are true. Open it and follow the steps. It:

- copies `Baddel.app` to the Applications folder of the startup disk, and
  nowhere else, even if another copy of Baddel exists on the disk;
- asks you to quit Baddel if it is open, so it can be replaced. Quit it
  yourself first, including a copy from an earlier preview;
- runs no scripts: nothing in the package executes with administrator rights;
- installs no background service, launch agent or daemon;
- does not turn on opening at login and changes no permission.

**ZIP.** Versions up to 0.2.1 came as a ZIP with an app that was not signed
with a developer identity: unzip it and move `Baddel.app` to Applications
yourself.

A package that is not signed and notarized is never published as the
installer. If a file named `…-TEST-ONLY-…​.pkg` reaches you, it is a
validation build; macOS will refuse to open it normally, and it should not be
installed.

## First open

1. Open Baddel from Applications. It is a menu bar app: a keyboard icon near
   the clock, and no Dock icon.
2. Baddel shows a window explaining why it needs **Accessibility** access and
   opens **System Settings → Privacy & Security → Accessibility**. Turn Baddel
   on there. Baddel never changes that setting itself.
3. Press `⌥⇧Space` in a text field to try it.

## Upgrading from an earlier preview

Versions before the signed installer were signed "ad hoc", without a developer
identity. macOS identifies such an app by the exact build, so every preview
counts as a different app as far as Accessibility is concerned. After
upgrading you may see Baddel listed and switched on under Accessibility while
Baddel itself says access is not granted. That entry belongs to the old build.

To fix it in Baddel 0.2.1 or later, click **Remove Old Entry…** in Baddel's
access window and confirm, then turn Baddel on in the list again. This removes
only Baddel's own entry. In 0.2.0 and 0.1.0 that button does not exist: select
Baddel in the Accessibility list, press **–**, and add it again. From Terminal
the equivalent, for any version, is:

```bash
tccutil reset Accessibility app.baddel.Baddel
```

Also delete old copies of Baddel that you kept outside Applications
(Downloads, the Desktop), so that only one remains.

From the first release signed with a Developer ID onwards, macOS recognises
Baddel by that identity and keeps the approval across updates. If the signing
team ever changes, one more approval will be needed.

## Updates

From 0.3.0, **Check for Updates…** in the menu can install a new version:
it downloads the installer package, verifies that it is signed by HEALTH 360
AI LTD and notarized by Apple, and opens it in the macOS Installer, which asks
for an administrator password. Baddel quits for the installation and opens
again afterwards. Details, and what happens when an update is interrupted, are
in the [updates guide](UPDATES.md).

Version 0.2.2 and earlier cannot do this. Upgrade from them once by hand with
the installer package from the releases page; settings, clipboard history, the
Accessibility approval and Open at Login are kept.

## Open at login

Available from 0.2.1. Off by default. To turn it on: menu bar icon → **Settings…** → **Open Baddel
at login**.

- It uses the standard macOS login-item mechanism for an app
  (`SMAppService`), the one shown in **System Settings → General → Login
  Items**. No helper, launch agent or administrator right is involved.
- It is offered only when Baddel runs from `/Applications/Baddel.app`.
- macOS may ask you to allow it; Settings then says it is waiting for your
  approval and opens Login Items for you.

To stop Baddel opening at login, untick the same checkbox, or remove Baddel
under **System Settings → General → Login Items**. Either way takes effect at
the next login and nothing is left behind.

## Uninstalling

1. Untick **Open Baddel at login** if you had turned it on.
2. Quit Baddel from its menu bar icon.
3. Move `Baddel.app` from Applications to the Trash.

Optional, to remove what Baddel stored:

```bash
rm -rf ~/Library/Application\ Support/Baddel      # clipboard history and custom layouts
```

```bash
defaults delete app.baddel.Baddel                   # settings
```

```bash
tccutil reset Accessibility app.baddel.Baddel       # its Accessibility entry
```

If you used the installer, this forgets its receipt (it removes no files):

```bash
sudo pkgutil --forget app.baddel.Baddel.pkg
```

## Claude, ChatGPT and other web-based apps

Apps built on Chromium (Electron apps such as Claude, the ChatGPT app,
browsers) do not describe their text fields to other apps until one asks. On
the first press in such an app Baddel asks, waits up to about a second for the
app to answer, and then corrects as usual; later presses are immediate. Before
this, Baddel reported "This field isn't supported" there whenever nothing else
on the Mac had already asked, which is typically the case after a restart.

Asking uses the two switches Chromium provides for it. One of them
(`AXEnhancedUserInterface`, needed by the ChatGPT app) can make some window
management tools behave differently, so Baddel only sets it on apps it has
identified as Chromium-based and clears it again after ten minutes without
use. Nothing is read or changed in the app by asking.

When a press is refused, the message now says which case it was: no text
field is focused, the focused item is not a text field, the field cannot be
edited by other apps, or the window belongs to a terminal. The same codes go
to the system log, without any text:

```bash
log show --last 10m --predicate 'subsystem == "app.baddel"'
```

## The paste option

**Paste fallback** in Settings (off by default) is a last resort for a field
that says it accepts a direct edit and then ignores it. Baddel then selects
exactly the text to replace, checks the selection, pastes the correction, and
restores your clipboard.

From 0.2.3 it is not a way into a field that Accessibility cannot write to at
all. Version 0.2.2 accepted any text element whose text could be read and
whose selection could be set, and that description fits text that is only
shown just as well as a text box: a terminal's scrollback, a log, the
terminal pane of a code editor. From outside, an editable box that only takes
pasted text and such a display cannot be told apart, and pasting into the
wrong one puts text on a command line. So a field must accept writes through
Accessibility to be corrected; if it does not, Baddel says the field cannot be
edited by other apps and changes nothing.

The message boxes of the Claude and ChatGPT apps accept direct writes and are
corrected without pasting, with the option on or off.

## What was tested

See [TESTING.md](TESTING.md). In short: installing, upgrading over the 0.1.0
and 0.2.0 previews, the Open at Login switch and uninstalling are run on a
throwaway macOS machine in CI with an unsigned test package. A real logout and
login has not been performed, and the signed, notarized installer has not been
installed on a Mac as part of testing; its signature, notarization ticket and
Gatekeeper assessment are checked for each release.
