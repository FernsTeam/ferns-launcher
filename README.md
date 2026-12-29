# Ferns launcher and setup

The source of the two programs players download from [ferns.club](https://ferns.club):

- `launcher/` is **FernsLauncher.exe**. It keeps the game up to date and starts it.
- `installer/` is **Ferns_Installer.exe**. It puts the launcher on your PC.

You can build both yourself and get exactly the same files, byte for byte.

## Check that the download is this source

```
powershell -ExecutionPolicy Bypass -File verify.ps1
```

This builds the source, downloads the live launcher and installer without running them, and compares them. To check a file you already have:

```
powershell -ExecutionPolicy Bypass -File verify.ps1 -File "C:\path\to\FernsLauncher.exe"
```

You need Windows 10 or 11, nothing else. The script fetches one exact version of Microsoft's C# compiler from nuget.org and checks its hash first. The hashes of each version are on the Releases page. Use the version you want to check: the source of an older release is under its tag.

## What the setup does

- Copies the launcher to `%LOCALAPPDATA%\Ferns\Player`, together with an uninstaller
- Registers `ferns2026://` links, so the Play button on the website works
- Makes a desktop and a Start menu shortcut, and an entry in Windows' list of installed apps

It never asks for administrator rights. Uninstall it from Windows Settings like any other app.

## What the launcher does

1. Looks for a newer launcher. It installs one only if it is signed with our key and newer.
2. Registers the `ferns2026://` link again, in case the folder was moved.
3. Closes a Ferns game that is still running. A normal Roblox is left alone.
4. Downloads new game files. Every file is checked against a signed list.
5. Starts the game, gives its window the Ferns name and icon, and waits for it to end.

If Windows is set to run the game as administrator, the launcher removes that setting, because the game cannot start with it. If the launcher's folder is not writable, Windows asks for permission to update it.

It does not read or change the memory of the game or of any other program, does not start with Windows, and does not run in the background after you close the game.

## What it sends

- **Each start and end of the game:** whether it worked, the exit code, the launcher version and the number of seconds. No name, account or computer id. Set the environment variable `FERNS_NO_TELEMETRY=1` to turn this off.
- **When something crashes or does not start:** the end of the launcher's own log, with your Windows user name removed. The logs are in `%LOCALAPPDATA%\Ferns\launcher_logs`, so you can read what is in them.

As with any website, our server sees the IP address a request comes from.

## What this source does not cover

The game the launcher downloads is a modified Roblox client. It is not built from this source. Ferns is not made or endorsed by Roblox.

## Why Windows may warn you

The programs have no paid publisher certificate, so Windows shows "Unknown publisher" and may show "Windows protected your PC". That is why the source is here: you can check the files instead of trusting us.

## Licence

The code is under the [MIT licence](LICENSE). The Ferns name, icon and artwork (`ferns.ico`, `lips.png`) are not.
