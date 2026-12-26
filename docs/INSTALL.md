# Installing GameHitch

GameHitch runs on 64-bit Windows 10 (version 1809 or later) or Windows 11. It is self-contained: you do not need to
install .NET.

## Install

1. From the [latest release](https://github.com/gsnaeem/gamehitch/releases/latest), download `GameHitch-Setup-<version>.exe` and `SHA256SUMS.txt`.
2. Check the download (see [Checking the download](#checking-the-download)).
3. Double-click the installer. Windows asks for administrator approval **once**. The installer needs it to put
   GameHitch in `C:\Program Files\GameHitch`, where only administrators can change it.
4. On the options page, choose:
   - **Create a desktop shortcut**: off by default.
   - **Start GameHitch with Windows**: on by default. GameHitch then starts in the background, with no window,
     each time you sign in. Turn it off here, later in GameHitch's Settings (**Start with Windows**), or in Windows
     Task Manager (Startup tab).
5. Finish. GameHitch opens as you, not as an administrator. Find it in the Start menu.

The installer also adds GameHitch to **Settings > Apps > Installed apps**, and it adds your account to the Windows
group **Performance Log Users** (see [Recording without an admin prompt](#recording-without-an-admin-prompt)).

### Windows SmartScreen warning

This build is not code-signed yet, so Windows may show **"Windows protected your PC"** the first time you run the
installer. Select **More info**, then **Run anyway**, but only after you have checked the download against
`SHA256SUMS.txt`. If the checksum does not match, delete the file and download it again.

## Recording without an admin prompt

Recording frame timing needs the Windows permission that lets a program read performance trace data. The installer
gives your account that permission by adding it to the local group **Performance Log Users**. This lets GameHitch read
frame timing without asking every time. It takes effect after you sign out and back in.

- Only the account that started the installer is added, not an administrator account whose password you typed at
  the prompt.
- If the installer cannot tell which account started it, it does not add anyone. GameHitch then asks for
  administrator approval when it records, as it did before.
- The uninstaller removes the membership, but only if the installer added it.

## Coming from a GameBench development build

Uninstall GameBench first (keep your recordings and settings when asked), then install GameHitch. Its first start moves them across. If you connected an AI agent, remove the `gamebench` entry from the agent and connect it again from **Settings > AI agents**.

## Upgrade

Run the newer `GameHitch-Setup-<version>.exe`. It replaces the program files in place. Quit GameHitch first
(right-click its tray icon); Setup asks you to if it is still running. Recordings and settings are kept.

If you installed an older per-user copy (from `%LOCALAPPDATA%\Programs\GameHitch`), the installer removes that copy,
its shortcuts and its old uninstall entry. It leaves `%LOCALAPPDATA%\GameHitch` alone, so your recordings and
settings carry over.

## Uninstall

Open **Settings > Apps > Installed apps**, choose **GameHitch**, then **Uninstall**. The uninstaller removes the
program, the shortcuts, the autostart entry and the recording permission it added.

When it can find your profile, it asks: **Also delete your GameHitch recordings and settings?** The default is **No**,
which keeps them in `%LOCALAPPDATA%\GameHitch`. Choose **Yes** only if you no longer need them. A silent uninstall
always keeps them.

## Portable (no installer)

Use this if you cannot install programs, or want to try GameHitch without changing the PC.

1. Download `GameHitch-portable-<version>.zip` and unzip it into a folder.
2. Run `GameHitch.exe` from that folder.

The portable copy has no Start menu entry and no autostart. Its recording permission is not set up, so GameHitch asks
for administrator approval when it records. Its settings and recordings are kept in `%LOCALAPPDATA%\GameHitch`, as
with the installed copy.

Do not use the portable copy in a folder that other people can write to. When it records, GameHitch runs the bundled
`PresentMon.exe`. If your account is not in **Performance Log Users**, it runs PresentMon through a helper that Windows
starts with administrator rights after you approve the prompt. Anyone who can replace files in the portable folder
could change what runs. The installed copy in `C:\Program Files\GameHitch` does not have this problem.

## Checking the download

Each release lists a SHA-256 checksum for each file in `SHA256SUMS.txt`. In PowerShell, in the folder with the
download:

```powershell
Get-FileHash .\GameHitch-Setup-<version>.exe -Algorithm SHA256
```

Compare the `Hash` value (ignore upper and lower case) with the matching line in `SHA256SUMS.txt`. If they differ, do
not run the file.

## Where things are

| What | Where |
|---|---|
| The program (installed) | `C:\Program Files\GameHitch` |
| Recordings, settings, logs | `%LOCALAPPDATA%\GameHitch` (for example `C:\Users\<you>\AppData\Local\GameHitch`) |
| Log of the recording-permission step (if something went wrong) | `%ProgramData%\GameHitch\installer.log` |

If recording still asks for administrator approval after you sign out and back in, see
[If something goes wrong](GUIDE.md#if-something-goes-wrong) in the user guide.
