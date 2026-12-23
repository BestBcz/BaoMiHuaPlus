Option Explicit
Dim fso, sh, scriptDir, ps1, vbs, execObj, line, exePath, desktop, lnkPath, sc
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh = CreateObject("WScript.Shell")
scriptDir = fso.GetParentFolderName(WScript.ScriptFullName)
ps1 = scriptDir & "\LaunchBaoMiHua.ps1"
vbs = scriptDir & "\LaunchBaoMiHua.vbs"

exePath = ""
Set execObj = sh.Exec("powershell.exe -NoProfile -ExecutionPolicy Bypass -File """ & ps1 & """ -ResolveOnly")
Do While Not execObj.StdOut.AtEndOfStream
    line = Trim(execObj.StdOut.ReadLine)
    If Left(line, 4) = "EXE=" Then
        exePath = Mid(line, 5)
    End If
Loop

desktop = sh.SpecialFolders("Desktop")
lnkPath = desktop & "\BaoMiHua+.lnk"
Set sc = sh.CreateShortcut(lnkPath)
sc.TargetPath = "wscript.exe"
sc.Arguments = """" & vbs & """"
sc.WorkingDirectory = scriptDir
sc.Description = "NetEase BaoMiHua (BaoMiHua+)"
If exePath <> "" And fso.FileExists(exePath) Then
    sc.IconLocation = exePath & ",0"
End If
sc.Save

MsgBox "Desktop shortcut created: " & lnkPath, 64, "BaoMiHua+"
