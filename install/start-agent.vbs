' Starter for the elevated agent (task cua-kraft-agent). Lives in the admin folder bin.
' Removes runtime variables a non-elevated process could use via HKCU\Environment to load code into the .NET runtime
' (profilers, diagnostic ports, startup hooks), then starts kraftw.exe without a window.
Option Explicit
Dim sh, env, item, name, p, prefixes, fso, dir, toRemove, i
Set sh = CreateObject("WScript.Shell")
Set fso = CreateObject("Scripting.FileSystemObject")
Set env = sh.Environment("Process")
prefixes = Array("CORECLR_", "COR_", "COMPLUS_", "DOTNET_")
toRemove = ""
For Each item In env
  i = InStr(item, "=")
  If i > 1 Then
    name = Left(item, i - 1)
    For Each p In prefixes
      If UCase(Left(name, Len(p))) = p Then toRemove = toRemove & name & vbLf
    Next
  End If
Next
For Each name In Split(toRemove, vbLf)
  If name <> "" Then env.Remove name
Next
env("DOTNET_EnableDiagnostics") = "0"
dir = fso.GetParentFolderName(WScript.ScriptFullName)
' Working directory NOT bin: launched programs (launch) inherit it and would otherwise block updating bin
sh.CurrentDirectory = sh.ExpandEnvironmentStrings("%SystemRoot%") & "\System32"
sh.Run """" & dir & "\kraftw.exe"" serve", 0, True
