# Benchmarks: cua-kraft vs. Cua Driver

Screenshot-based computer use looks at pixels and clicks coordinates, and needs an image (and a vision model) for every
step. kraft reads the window's UI Automation tree, addresses controls by name or ID and acts in the background (no
mouse, no focus change), then reports what changed (`window_opened`, `changed`, `unchanged`, ...). Screenshots stay
available (`screenshot`) and still win where no accessibility tree exists (games, canvas UIs).

We have not benchmarked kraft against a vision-model agent. What we did measure (2026-12-03, kraft 0.6.7 and 0.6.8
against Cua Driver 0.73.0, in a Windows 11 VM: Hyper-V, 4 vCPU, 8 GB, 1024x768 at 100 %, English UI; both as local stdio MCP
servers, kraft through the SSH bridge from the quick start, Cua Driver through `cua-driver mcp` to its daemon; one
script per tool and task, written against each tool's own tools, the result checked outside the tool). Neither tool
wins everywhere.

## Microsoft Management Console snap-ins

What kraft was built for; wall time per run including program start, Cua Driver reading its accessibility tree with
screenshots off, the Application log filled to 24 400 entries (kraft 0.6.8 gave the same results in a recheck of the
certificates, wizard and context menu tasks):

| Task | Cua Driver 0.73.0 (tree, no screenshots) | kraft 0.6.7 |
|---|---|---|
| Event Viewer, System log: read the first 10 events | 5 of 5, median 9.7 s | 5 of 5, median 5.2 s |
| Event Viewer, Application log (24 400 rows): first 10 events | 0 of 3: reads ran into the 5 s limit without the list, then Event Viewer crashed (every run) | 3 of 3, median 5.3 s |
| Certificates snap-in: open "Personal → Certificates", read the list | 5 of 5, median 14.3 s | 5 of 5, median 0.9 s |
| Read the Application log 20 times in a row | 0 of 20: the first four reads ran into the 5 s limit without the list, then Event Viewer crashed | 20 of 20 (and 60 of 60), no crash |
| Certificate export wizard to its last page, then Cancel | 5 of 5, median 5.8 s for the steps | 5 of 5, median 4.4 s for the steps |
| Win32 context menu: All Tasks → Export... on a certificate | right-click sent, menu entries not addressable; `invoke_menu` does not find the MMC menu bar | 3 of 3, 0.7 s (`menu` with the whole path) |

Cua Driver reads ran with `timeout_ms` 5000, as in our earlier measurement; 13 of its 14 s in the certificates task are
three tree reads of 4 to 5 s each. The wizard was opened the same way for both (kraft's context menu) and only its steps
were timed, without pauses.

## Everyday Windows 11 apps

5 runs per tool and task, all succeeded; median time from the open window to the checked result, program start listed
separately below:

| Task | Cua Driver 0.73.0 | kraft 0.6.8 |
|---|---|---|
| Calculator: 12 × 34 =, read the display | 2.5 s | 5.5 s (each button press waits about 0.9 s for its check) |
| Notepad: type a line, File → Save as, file name, Save | 3.7 s | 2.8 s |
| Settings: System → About, read the Windows edition | 2.3 s | 2.6 s |
| File Explorer: rename a file (value of the Name cell) | 0.2 s | 3.6 s |
| Edge, web form: name, drop-down, checkbox, submit, read the result | 2.9 s (tree); 31.8 s with Cua's browser tools, about 6 s per action | 3.0 s |
| Task Manager, Details: filter for Notepad, read its PID | 4.9 s (one read of the filtered list took 3 s) | 1.2 s |
| Edge, canvas without accessibility tree: find the red square in a screenshot, click it | 0.6 s | no click by coordinates of its own; Cua Driver's `get_window_state` and `click` forwarded through kraft: 0.4 s |
| Program start (the window above, until it is reported) | 0.6 to 1.3 s, Edge and Settings 4 to 5 s | 0.4 to 1.1 s |

What each tool needed on the way (kraft 0.6.7 is the version measured first; 0.6.8 fixes its gaps):
- kraft 0.6.7 `launch` did not see the window when the program hands it to another process (Notepad and Calculator
  from the Store, Settings, File Explorer, Edge): it waited until its time limit (default 30 s) and returned without a
  window. 0.6.8 takes the single new window of an allowed process and marks it `handed_off`.
- kraft 0.6.7 `menu` did not open WinUI menus (Notepad's menu bar, the Windows 11 context menu in File Explorer), and
  `act toggle` on a web checkbox reported `unchanged`; both work in 0.6.8 (`menu` with the whole path, `set_toggle`).
- Cua Driver did not select the drop-down entry with a background click or `set_value`; a `foreground` click did (it
  brings Edge to the front for a moment). Its browser tools need the daemon started with `--grant existing-profile`.
- kraft checks the effect of every action and reports it (`changed`, `window_opened`, ...); Cua Driver mostly answers
  "sent, effect not verified". That check is most of kraft's extra time: about 0.8 s per Calculator button and 3 s in
  File Explorer, where the Name cell does not read back the new name (0.6.7 reported `unchanged` there although the
  file had been renamed; 0.6.8 reports `changed` with a `value_check` note).

## Web sites and more desktop programs

kraft 0.6.8, 3 runs per tool and task; median wall time per successful run including the program start, which took kraft
0.4 to 1 s and Cua Driver about 5 s for Edge and 0.5 s for FileZilla:

| Task | Cua Driver 0.73.0 | kraft 0.6.8 |
|---|---|---|
| Google: search, read the result links, open the first one | 3 of 3, 7.9 s | 3 of 3, 4.2 s |
| YouTube: search, read the video titles | 0 of 3: the search was not submitted (background and foreground click on Search, Enter in the field, typing the query) | 3 of 3, 4.8 s |
| Wikipedia: search, open the article from the results, read a sentence | 3 of 3, 8.8 s | 3 of 3, 5.7 s |
| X: open a profile, read the newest posts | 3 of 3, 5.6 s | 3 of 3, 2.3 s |
| GitHub: download a release asset (checked: file content) | 3 of 3, 11.5 s (scroll and click only in the foreground) | 3 of 3, 2.2 s |
| Reddit: read the post titles of a subreddit | blocked: "Prove your humanity" page | blocked: same page |
| FileZilla 3.72.1, Site Manager: new SFTP site with host and user, OK (checked in `sitemanager.xml`) | 3 of 3, 10.9 s (the Win32 menu is not reachable; Ctrl+S in the foreground) | 3 of 3, 6.4 s (`menu` with the whole path) |
| FileZilla, local pane: go to a folder, list its files | 3 of 3, 5.2 s (Enter only in the foreground) | 3 of 3, 3.9 s |
| LibreOffice 26.8 Writer and Calc: read a paragraph, read a cell | not possible: the text is not in the accessibility tree (paragraphs are unnamed elements, cells are not exposed) | not possible: same; a screenshot would show it |

Notes:
- We did not solve the CAPTCHA on Reddit. Microsoft Word, Excel and Outlook were not tested (no license in the VM).
- GitHub loads the asset list only when it scrolls into view: kraft did that with `act scroll_into_view` on the
  "Assets" button; Cua Driver's `scroll` and its click on the link worked only with `delivery_mode: foreground`.
- Every Cua Driver foreground action brings the window to the front for a moment; kraft did all of these tasks in the
  background.
- kraft's 6.4 s in the Site Manager are mostly four field actions of about 1.2 s each (search plus effect check).
- Writing into LibreOffice did not work for kraft (no writable value, VCL menus not opened); Cua Driver's `type_text`
  answered "sent, not verified" and we could not read the result back with either tool.

One VM, our own tasks, one script per tool; another agent may find faster paths in either tool. Any Cua Driver tool
that kraft does not have is forwarded to Cua Driver if it runs in the same session (see [`TOOLS.md`](TOOLS.md)), so with
both installed an agent can use either. The earlier measurement (2026-10-28, kraft 0.1.0 against Cua Driver 0.34.0 on a
laptop) is in the git history of `README.md`.
