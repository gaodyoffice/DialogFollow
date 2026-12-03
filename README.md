# DialogFollow

A tiny Windows tray-less helper that makes **Open / Save As** dialogs jump to the folder you were last in
in Explorer — including dialogs that programs draw themselves (Qt, e.g. WPS).

- Single `.exe`, ~15 KB, built with the .NET Framework 4.8 compiler shipped with Windows 10/11.
- No installer, no service, no network access, no telemetry.
- Listens for foreground changes, remembers the Explorer folder, and pastes it into the dialog's file-name box.

## How it behaves

```text
1. A dialog opens where the program last remembered.
2. You switch to Explorer and go to the folder you want (or already had it open).
3. You switch back to the dialog — it is already sitting in that folder.
4. You open or save the file.
```

If you have not used Explorer since the dialog appeared, DialogFollow leaves the dialog alone.

## Install

```powershell
scoop bucket add mybucket https://github.com/gaodyoffice/mybucket   # if not added yet
scoop install dialogfollow
```

Then start it once (`dialogfollow`), or add it to your startup:

```powershell
Set-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name DialogFollow `
  -Value "`"$env:USERPROFILE\scoop\apps\dialogfollow\current\DialogFollow.exe`""
```

## Build from source

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Uses `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` and the UIAutomation assemblies already in the GAC.
No NuGet, no SDK.

## Limits

- Standard `#32770` dialogs and Qt-drawn dialogs (WPS) work; "Select Folder" style dialogs are not handled.
- Only local drive-letter folders; network paths are ignored.
- The log is written next to the exe (`dialogfollow.log`).

## License

No license file yet — treat as all rights reserved for now, ask before redistributing.
