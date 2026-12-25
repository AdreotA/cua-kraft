# Live tests (real Windows machine)

`web_installer_dialog.py` checks three cases from real use against an installed kraft instance:

| Part | Scenario | Checks |
|---|---|---|
| `edge` | Edge with a throw-away profile on `https://self-signed.badssl.com/` (NET::ERR_CERT_AUTHORITY_INVALID) | first `find` sees the page, "Advanced" (`details-button`) is invoked, `set_value` into a web field without foreground change, `type` refuses web content |
| `msi` | Small WiX test MSI (`msi/`, built once on the target with `build-msi.ps1`, needs the .NET SDK and downloads WiX 5 as local tool) started elevated in the user's session | without installer profile: `hidden_matches`/`not_allowed` name `msiexec.exe`; with it: license, Install, Finish, product installed and uninstalled again |
| `netdrive` | "Map Network Drive" via `launch` | `set_value` enables "Finish" (`reacted`), same value again is `already`, `""` disables it, `notify:false` as negative control (`unchanged`, `value_set`), `type` into the combo box; always cancelled, nothing is mapped |

```
tests/live/web_installer_dialog.py <kraft-host> --ssh admin@target --key ~/.ssh/key [--only edge,msi,netdrive]
```

Prerequisites in the instance's configuration: `allow` `msedge.exe`, `rundll32.exe`; `launch`
`"netdrive": ["C:\\Windows\\System32\\rundll32.exe", "shell32.dll,SHHelpShortcuts_RunDLL", "Connect"]`; for the wizard part
`examples/config.d/60-installer.json` (restart the agent after config changes). Programs are opened by a one-off scheduled
task in the interactive session of the SSH user (`open-user.ps1`); all input goes through kraft in the background.
Targets are addressed by automation id, role and position, so the tests do not depend on the Windows display language
(the folder box of the network drive dialog is the second combo box, after the drive letter).

## Lists, combo box, menu (`lists_combo_menu.py`)

`win32_testwindow.ps1` opens a window with real Win32 controls as in older MFC programs: list view #1000 with 120 rows
(row "2001" selected), a second list view #1001, drop-down list #1007 whose `CBN_SELCHANGE` writes the choice into
static #1180, an edit field whose UIA name is the help text to its right, and a menu bar ("Actions": Trigger... with a
Yes/No question, Configure... starting a second process, Help > Info with a modal box). Start it with the 32-bit
PowerShell in the user's session (e.g. through `open-user.ps1`), allow `powershell.exe` in the instance, then:

```
C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File win32_testwindow.ps1
tests/live/lists_combo_menu.py <kraft-host>
```

16 checks: `within` (complete native row search, `ambiguous_within`, `not_found` with scope and selection, missing
scope), drop-down list (`set_value` notifies the program, same entry again is `already`, no prefix match), `label`,
`menu` (entries of one menu, child process window, `blocked` by a modal box, question answered with "No").
Nothing is written; the question box is always answered with "No".

## Findings of 0.6.2 (`findings_062.py`)

The same `win32_testwindow.ps1` (now 1024x740 at 0,0, so that it fits a 1024x768 screen) has further controls on the
right; every reaction of the program is written into static #1190 ("react") and read back from there; #1191 shows the
notification codes list view #1600 sent (diagnostics). Controls: date/time pickers #1300/#1301, tab control #1400 (plain
child), editable combo box #1500, minute list #1501 (60 entries), list view #1600 that reacts to user input only (a
selection after `LVN_KEYDOWN`, `NM_CLICK`; context menu on `NM_RCLICK`, `WM_CONTEXTMENU`/Shift+F10 deliberately not
handled), list box #1700 (2000 entries), buttons "Start" #1800 / "Delayed OK" #1801 (enabled 2.5 s after Start) /
"Late window" #1802 (second process, window after 4 s), menu "Extras" > "Slow dialog..." (box after 4.3 s). Start the
window as above (the script takes `-Late` for the late process), then:

```
tests/live/findings_062.py <kraft-host>
```

17 checks: `set_value` on date/time pickers (the program receives `DTN_DATETIMECHANGE`) and `bad_args`, tab selection,
editable combo (`in_list`), minute list (`not_found` with all 60 entries, `items_count`), list view selection that the
program sees as a key press, list box row 1950 of 2000 in under 5 s, wait for a disabled button (`disabled` before Start,
success after), `window_opened` for a late window, a dialog that appears 4.3 s after the menu command, five `menu` calls
in a row after a closed dialog. The context menu of list view #1600 is reported as INFO when it does not open: this list
does not receive posted right clicks (measured 27.11.2026, also from a separate process), while the alarm list of a real
MFC program opened its context menu that way. Exit code = number of failed checks; child and late windows are closed.

## Window border in screenshots (`window_border.py`)

Before 0.6.3, PrintWindow images of classic windows had black lines at the left, right and bottom edge (the border DWM
draws is not part of PrintWindow's image). For each window given, the test takes `printwindow` and, if the window is
unobstructed and the screen unlocked, `screen` captures (PNG) and checks: image size equals `rect`; no edge line (1 to 3
lines deep) is more than 80 % black (channels <= 40) and stands out from the line inside it; the printwindow rect lies
inside the screen rect and is at most 3 px smaller per side; both images show the same pixels on their common area.
Use one classic Win32 window (e.g. `win32_testwindow.ps1`, MMC) and one modern window (Edge, Chromium-based programs):

```
tests/live/window_border.py <kraft-host> '{"process":"powershell.exe"}' '{"process":"msedge.exe"}' [--save <folder>]
```

Exit code = number of failed checks; reads only. Measured 30.11.2026: test window, MMC and Edge each 0 failed.


## Findings of 0.7.0 (`findings_070.py`, `web_dialog.py`)

`findings_070.py <kraft-host>` uses the test window above (new: button "Copy" #1803, button "Busy" #1804, rich edit #1805):
list view rows beyond `max_children` (`rows_total`), native row search without `within`, `clipboard_changed`, waiting for a
busy window instead of `app_hung`, `set_value` into a rich edit, `blocked` while a modal box is open, `active_tab` on
`not_found`. `web_dialog.py <kraft-host>` needs `web_dialog.html` open in a Chromium browser that renders in the background
(`--disable-features=CalculateNativeWinOcclusion`) and checks `dialog_opened` for a switch and a button; every dialog is
cancelled.

## WinForms context menu (`winforms_context_menu.py`)

`winforms_testwindow.ps1` shows a list with a ContextMenuStrip and rows wider than the window. Start it like the windows above, allow
`powershell.exe`, then run `tests/live/winforms_context_menu.py <kraft-host>`: entry on a text cell, on a wide row and in a submenu (each
must reach the right row), one row out of two selected ones, entries of a submenu, a table row (the right one or nothing), the menu bar,
`available` for a missing entry, no menu left open, a dialog that opens one second after the command.
Run it a second time with the window started with `-Modern` (accessibility of .NET Framework 4.8).
