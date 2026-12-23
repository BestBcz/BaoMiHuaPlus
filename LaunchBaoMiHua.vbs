Option Explicit
Dim fso, sh, scriptDir, ps1, args, i, arg, cmd
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh = CreateObject("WScript.Shell")
scriptDir = fso.GetParentFolderName(WScript.ScriptFullName)
ps1 = scriptDir & "\LaunchBaoMiHua.ps1"

args = ""
For i = 0 To WScript.Arguments.Count - 1
    arg = WScript.Arguments(i)
    If i = 0 And LCase(fso.GetFileName(arg)) = "baomihua.exe" Then
        args = args & " -ExePath """ & arg & """"
    Else
        args = args & " """ & arg & """"
    End If
Next

cmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & ps1 & """" & args
sh.Run cmd, 0, False
