# WinForms test window for tests/live/winforms_context_menu.py: a list whose rows are wider than the window, with a ContextMenuStrip
# (no #32768 window; "Properties..." opens a dialog one second later), a table with its own context menu and a menu bar (MenuStrip). The label shows the chosen entry. Nothing is written to disk; closing the window ends the process.
# -Modern: accessibility of programs built for .NET Framework 4.8 (there UI Automation adds a row to the selection instead of replacing it)
param([switch]$Modern)
if ($Modern) { foreach ($s in '', '.2', '.3', '.4') { [AppContext]::SetSwitch("Switch.UseLegacyAccessibilityFeatures$s", $false) } }
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$f = New-Object Windows.Forms.Form -Property @{ Text = 'kraft WinForms test'; Width = 420; Height = 440; StartPosition = 'Manual'; Left = 60; Top = 60 }
$lv = New-Object Windows.Forms.ListView -Property @{ Name = 'files'; View = 'Details'; FullRowSelect = $true; Width = 380; Height = 190; Left = 10; Top = 30 }
foreach ($c in 'Name', 'Path', 'Size') { [void]$lv.Columns.Add($c, 700) }
foreach ($n in 'one.wav', 'two.wav', 'three.wav') { [void]$lv.Items.Add((New-Object Windows.Forms.ListViewItem(, [string[]]@($n, "C:\data\$n", '1 KB')))) }
$label = New-Object Windows.Forms.Label -Property @{ Name = 'react'; Text = 'ready'; Left = 10; Top = 375; Width = 270 }
$m = New-Object Windows.Forms.ContextMenuStrip
$react = { $s = if ($lv.SelectedItems.Count) { @($lv.SelectedItems | ForEach-Object Text) -join '+' } else { '-' }; $label.Text = 'ctx ' + $this.Text + ' ' + $s }
foreach ($t in 'Delete file', 'Rename') { $i = $m.Items.Add($t); $i.add_Click($react) }
$late = $m.Items.Add('Properties...')
$late.add_Click({ $t = New-Object Windows.Forms.Timer -Property @{ Interval = 1000 }; $t.add_Tick({ $this.Dispose(); (New-Object Windows.Forms.Form -Property @{ Text = 'kraft late dialog'; Width = 260; Height = 120 }).Show() }); $t.Start() })
$more = New-Object Windows.Forms.ToolStripMenuItem 'More'
$info = $more.DropDownItems.Add('Info'); $info.add_Click($react)
[void]$m.Items.Add($more)
$lv.ContextMenuStrip = $m
$g = New-Object Windows.Forms.DataGridView -Property @{ Name = 'table'; Width = 380; Height = 120; Left = 10; Top = 235; SelectionMode = 'FullRowSelect'; AllowUserToAddRows = $false; ReadOnly = $true }
[void]$g.Columns.Add('n', 'Name'); foreach ($n in 'r1', 'r2', 'r3') { [void]$g.Rows.Add($n) }
$gm = New-Object Windows.Forms.ContextMenuStrip
$gi = $gm.Items.Add('Drop row'); $gi.add_Click({ $label.Text = 'grid ' + (@($g.SelectedRows | ForEach-Object { $_.Cells[0].Value }) -join '+') })
$g.ContextMenuStrip = $gm
$bar = New-Object Windows.Forms.MenuStrip
$file = New-Object Windows.Forms.ToolStripMenuItem 'File'; [void]$bar.Items.Add($file)
$open = $file.DropDownItems.Add('Open'); $open.add_Click($react)
$recent = New-Object Windows.Forms.ToolStripMenuItem 'Recent'; [void]$file.DropDownItems.Add($recent)
$ra = $recent.DropDownItems.Add('Report'); $ra.add_Click($react)
# two rows selected at the start; "Select two" does it again
$two = { $lv.SelectedItems.Clear(); $lv.Items[0].Selected = $true; $lv.Items[1].Selected = $true }
$b = New-Object Windows.Forms.Button -Property @{ Name = 'two'; Text = 'Select two'; Left = 290; Top = 372 }; $b.add_Click($two)
$f.add_Shown($two)
$f.Controls.AddRange(@($lv, $g, $b, $label, $bar))
$f.MainMenuStrip = $bar
[Windows.Forms.Application]::Run($f)
