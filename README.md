# LockMonitor

Press **Win+L** and one monitor keeps showing its windows, live, while Windows is locked. The other monitors show the normal Windows lock screen.

The lock is the genuine Windows lock. No Windows file is patched, Win+L is not intercepted, there is no imitation lock screen, and signing in works exactly as before. The kept monitor shows pictures only: it has no pointer, no keyboard focus and takes no input.

**Status: pre-release.** It works on real hardware: version 0.2.6 on a desktop PC with Windows 10 Enterprise and a TV on a VGA-to-HDMI converter (Intel UHD 770), and version 0.1.2 on a laptop with a TV on HDMI (Intel Iris Xe, Windows 11 Enterprise). It has been through all the tests below in virtual machines, and the setup tests it live on your PC.

## Requirements

- Windows 10 version 2004 or later, or Windows 11, in the **Enterprise, Pro for Workstations or IoT Enterprise** edition. Only these hand a screen to a program. Measured on one laptop: refused on Pro, fine after changing to Enterprise. Windows 10 needs version 0.2.6 or later.
- At least two monitors on the PC's own graphics outputs (not a USB display adapter), and a current display driver.
- An administrator account for the one-time setup. The usual kind with UAC prompts is fine.

Nothing else is installed: the setup adds two small programs and three scheduled tasks.

## Setup

Download `LockMonitor-<version>-bin.zip` from the newest release (it has both programs ready-built) and extract it. From an elevated PowerShell, in the extracted folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\Install-Auto.ps1
```

The same command in the source code (the repository, or a release's "Source code (zip)") first builds the two programs, as described under [Build](#build).

The setup checks that the scheduled tasks get administrator rights for your account, and ends with a live test: the screen that will be kept goes dark for a few seconds and shows a test picture. If either fails, the setup says why and removes everything again.

Then do what the setup lists at its end, once: on Windows 11 sign out and back in, and restart Chrome and Edge if they are running (`chrome://restart` or `edge://restart` in the address bar brings the tabs back). After that, just press Win+L.

To update, or after changing monitors, run the same command again. To undo everything, including the two settings it changed:

```powershell
powershell -ExecutionPolicy Bypass -File .\Install-Auto.ps1 -Remove
```

## Which monitor

The highest-numbered screen (`\\.\DISPLAYn`), and from then on only that very monitor: the one that showed the test picture. If it is switched off or unplugged when you lock, nothing stays on; the next screen in line never takes its place.

## What happens at Win+L

1. Windows locks. Its own "workstation locked" event starts `Switch-LastScreen.exe -take` (elevated), which takes the monitor off the Windows desktop with the switch behind Settings > System > Display > Advanced display > "Remove display from desktop". Windows 10 does not know the documented form of that request, so there it sends the one Windows' own Settings sends.
2. `LockMonitor-Agent.exe` (not elevated, waiting since sign-in) redraws on that monitor, live, the windows that were on it.
3. While you sign in, the monitor keeps showing its windows; they wait out of sight of the other screens, so they do not show there behind Windows' "Welcome". At unlock, Windows' "unlocked" event starts `Switch-LastScreen.exe -give`: the monitor is a desktop screen again, and its windows are back in their places, maximized again if they were and stacked as before, without taking the focus. About two seconds later, when the desktop has settled, every window has drawn all of itself anew.

## What the setup changes

- Two programs in `%ProgramFiles%\LockMonitor`: `LockMonitor-Agent.exe` and `Switch-LastScreen.exe`.
- Three scheduled tasks for your account: `LockMonitor-Agent`, `LockMonitor-Take`, `LockMonitor-Give`.
- Windows 11 only: the setting "Minimize windows when a monitor is disconnected" is turned off for your account. With it on, Windows minimizes the windows of the monitor that leaves the desktop and there is nothing left to show.
- The Chrome and Edge policy `WindowOcclusionEnabled` is set to 0. These browsers stop drawing when the PC is locked, and this policy is their own switch for that. They will then say "managed by your organization". `-LeaveBrowsers` skips this.

`-Remove` puts both settings back to what they were. It leaves the log in `%LOCALAPPDATA%\LockMonitor` for you to delete: the setup runs as administrator and does not delete in your own folders.

## Good to know

- **How faithful the picture is.** While the monitor is off the desktop, Windows keeps its windows on another screen, and that is where their picture comes from.
  - Windows shrinks or un-maximizes them there, so the agent gives each window back the size it had. A maximized window is shown full size. While you sign in they are moved out of sight (classic apps stop drawing out there, so not for the whole lock), and at unlock every window goes back to where it was, maximized again if it was, without taking the focus. One exception: when the app it belongs to is in front on another screen (two Chrome windows, say), Windows would hand that window the keyboard focus on maximizing it, so it stays in its place and size, not maximized.
  - After the unlock, PowerPoint and some other apps showed with parts of their interface missing. The likely reason: what an app draws while its window is on no screen, or while the graphics card refuses its picture, is lost, and many apps do not draw it a second time by themselves. So each window comes back 8 pixels smaller, gets its full size (or is maximized) about two seconds after the unlock, and is asked to draw all of itself again. The change of size is what makes an app lay out and draw everything. Nothing else is ever done to a window.
  - If the other screens together are smaller than the kept one, a window cannot get its full size and its picture is enlarged to fit.
  - If the other screens use a different scaling (Settings > System > Display > Scale), apps draw their windows for that scaling and everything looks larger or smaller. The same scaling on all screens gives an identical picture. The log says so when this applies.
- The kept monitor goes blank for a moment at Win+L and after the unlock, and a TV has to find its signal again.
- If the kept monitor is switched off or unplugged during a lock, it shows its windows again soon after it is back. If it is back only after the unlock, it returns to the desktop by itself, also a moment later. If that takes longer than about ten seconds, LockMonitor leaves its windows on the other screens (Windows 11 may move them back by itself).
- The other monitors: whenever the kept monitor leaves or rejoins the desktop, Windows takes the taskbar's room away from them for a moment, so their maximized windows change size. At Win+L that happens behind the lock screen; right after the unlock, when the kept monitor rejoins the desktop, they change size a few times within a second (measured; versions 0.2.11 and 0.2.12 hid that behind the sign-in screen by giving the monitor back there, which left it black while signing in). About two seconds after the unlock they are made 4 pixels smaller for a quarter of a second, and all windows are asked to draw themselves again, so that nothing stays missing in them either.
- While locked, the PC is kept awake and the displays are kept on. Windows has one display-power switch for all monitors, so the other monitors stay lit, showing the lock screen. If the PC locks by itself after the displays went dark, or the kept monitor is switched on again during a lock, they are switched on again. Not once the PC has slept during that lock: it may have woken up by itself then (for updates at night, say).
- A screen saver that asks for the password when it ends ("On resume, display logon screen", also when set by your organization) does not lock the PC until then, and it covers the kept monitor too. Once it has run past its grace period (5 s unless set otherwise), when only the password leads back to the desktop, the agent locks the PC with Windows' own lock, as the screen saver would at its end: the other monitors show the lock screen instead of the screen saver, and the kept monitor shows its windows.
- Windows hands the monitor to the agent only while the lock screen's picture is up, not while a screen saver or the password box has the screen (measured). So with the policy "Do not display the lock screen", where Win+L goes straight to the password box, nothing stays on.
- If the PC sleeps anyway (put to sleep while locked, or gone to sleep while unlocked and locked on waking), the monitor shows its windows again about a second after the PC wakes up. Should the screen not have been freed after a lock or a wake-up although the monitor is there, the agent has the helper run again.
- Apps must keep drawing while the PC is locked. Classic apps do. Chrome and Edge do with the policy above, from their next start: one that has run since before the setup freezes at a lock, its page dark (the log then says so). Apps built on Electron may freeze; there is no switch for them from outside.
- The picture is refreshed up to four times a second while it changes, and once a second while it is still. Next to a window that keeps changing, one that has been still for about three seconds is captured only once or twice a second. Only the rows that changed go to the graphics card, and windows completely hidden behind others are not captured.
- If none of the monitor's windows can be drawn, the monitor says why instead of staying black.
- Logs: `%LOCALAPPDATA%\LockMonitor\log.txt` has two lines per lock (what is shown, how long after the lock and after the screen was freed, and where that time went; how long the lock lasted and how many pictures), often a third (how many windows were put back), a line when a screen saver was turned into a lock or when the kept monitor is not connected any more during a lock, a hint when Chrome or Edge may need its one restart, plus anything that went wrong. `%ProgramFiles%\LockMonitor\switch.log` has only what was out of the ordinary. Nothing about how you signed in is recorded.
- `"%ProgramFiles%\LockMonitor\LockMonitor-Agent.exe" -selftest | more` checks the PC's graphics and window capture. Nothing stays changed; for a moment maximized windows get a little smaller and all windows draw themselves again, as after an unlock.

## Connecting from another PC (Remote Desktop)

A normal Remote Desktop connection (`mstsc /v:<your PC>`) moves your session off the PC's own monitors: Windows 10 and 11 show one interactive session at a time, so while you are connected the PC's monitors show Windows' sign-in screen and the kept monitor has nothing to show. After you disconnect, your session stays off the monitors until someone signs in at the PC. Putting it back by itself (`tscon`) is not an option: a session that was locked came back unlocked, with no password asked (measured, in a Windows 10 test machine), so LockMonitor never does that.

To keep the session where it is, connect to it as a shadow session instead:

```
mstsc /v:<your PC> /shadow:<session number> /control /noConsentPrompt
```

You then see and use the PC's own screen. Press Win+L before you close the window, and the kept monitor shows its windows again, as after any Win+L at the PC.

What goes where:

- `/v:<your PC>` is the PC's name or IP address, as you would type it in a normal Remote Desktop connection: `/v:OFFICE-PC` or `/v:192.168.1.20`.
- `/shadow:<session number>` is the number of the session to join: the one of the user who is signed in at the PC. Run `qwinsta` on the PC and take the number from the ID column, in the row with your user name. It is often `1`, but it changes after a sign-out and sign-in, so look it up. A number, not a name: `/shadow:1`.
- `/control` lets you type and click in it. Without it you can only watch.
- `/noConsentPrompt` does not ask the person at the PC for permission. Without it, a question appears on the PC and the connection waits until someone there accepts, so with nobody there it does not connect. It works only with the policy below set to "Full Control without user's permission".

Set up once on the PC, as administrator:

1. Switch Remote Desktop on (Settings > System > Remote Desktop), and check that the firewall rule "Remote Desktop - Shadow (TCP-In)" is enabled (Windows Defender Firewall with Advanced Security > Inbound Rules); switching Remote Desktop on normally enables it.
2. Allow shadowing without a prompt. In the Local Group Policy Editor (`gpedit.msc`), under Computer Configuration > Administrative Templates > Windows Components > Remote Desktop Services > Remote Desktop Session Host > Connections, set "Set rules for remote control of Remote Desktop Services user sessions" to Enabled, with the option "Full Control without user's permission". The same from an elevated Command Prompt: `reg add "HKLM\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services" /v Shadow /t REG_DWORD /d 2 /f`. (With the option "Full Control with user's permission", value 1, someone at the PC has to accept: leave `/noConsentPrompt` out then.)
3. Connect with an account that is an administrator on the PC.

Mind that while you work like this, the PC's own monitors show your unlocked desktop to anyone in the room, and that with this policy every administrator of the PC can watch and control its screen without a prompt.

## Tested and not tested

Tested in a VMware guest (Windows 11 Enterprise LTSC 2024), with real key presses and the real password:

- lock, live redraw at the screen's own resolution, unlock, windows back exactly as they were; maximized and normal windows
- two and three screens, and the kept screen being the primary display
- mouse and keyboard on the lock screen while the monitor is kept
- three lock and unlock cycles as fast as the keys can be typed
- the kept monitor unplugged during a lock, and a restart while locked: the monitor returns to the desktop by itself
- the kept monitor missing at Win+L: nothing stays on
- screens with different scaling
- update and uninstall while it is running; the agent killed and started again at the next unlock; uninstall restores every setting
- the setup's live test, passing and failing, from the ready-built zip marked as downloaded from the internet
- Windows refusing the request (made to happen with a deliberately wrong request): the setup shows Windows' own answer and explains it

Tested in a VMware guest with Windows 10 Enterprise 22H2 (build 19045), from version 0.2.6: the setup and its live test, lock and unlock with a normal and a maximized window on the kept screen (both back in place afterwards, the focus left where it was), the kept monitor unplugged during a lock, a restart while locked, also with the kept monitor unplugged until after the restart, a window hidden by its app during a lock, Chrome started before the setup, and the setup for an account the tasks cannot get administrator rights for.
From version 0.2.9, on Windows 10 and 11: no window of the kept monitor shows on another screen at unlock (screenshots of the "Welcome" and right after it), the focus stays with the window that had it, windows stacked as before; a sign-in screen left to time out (the windows come back and keep drawing); sleep (standby) while locked and while unlocked with sign-in on waking; a lock at which the helper did not run; the kept monitor unplugged during a lock and still unplugged at unlock (its windows stay visible on the other screen).
From version 0.2.11, on Windows 10 and 11: a screen saver with "On resume, display logon screen" (locked after its grace period, the monitor showing its windows); on Windows 10 also a lock while the displays were dark (they came on again) and sleep while locked.
From version 0.2.12, on Windows 10 and 11: the bottom-most window drawn straight into the picture (a maximized browser, also at 125% scaling, with other windows above it), five locks in a row without growing memory, handles or GDI objects.

Tested on real hardware, by the first user: the edition requirement and the picture with version 0.1.2 (laptop with a TV, Windows 11); the picture with version 0.2.6 (desktop PC with Windows 10, Grafana in Chrome on a TV).

Version 0.2.14 has not run on Windows yet. It was written without a Windows PC at hand and tested with the agent's own code in stand-ins for Windows: locks and unlocks with windows that lose what they draw while off screen (under Wine, and in a model of the desktop for the less usual cases), the picture against thousands of random window layouts, the graphics card's part on one made of software. Its self-test has new lines for the unlock and for still windows.

Not tested:

- whether drawing everything anew (from version 0.2.14) brings back every missing part in PowerPoint and other apps that draw with the graphics card
- a PC with two graphics adapters, Electron apps
- sleep on real hardware: the virtual machines offer standby S1 only, not S3 or Modern Standby, and their display adapter cannot show the picture itself
- a kept monitor that is turned to portrait: the picture is not turned with it
- whether the number Windows Settings shows for a monitor equals its `\\.\DISPLAYn` number on your PC (the test picture shows which monitor it is)
- the `mstsc /shadow` connection above: the test machines have no network, so only the disconnect and the return to the console were measured (and the names of the policy, its registry value and the firewall rule were checked against Windows' own policy files)

## Build

Building needs nothing but Windows 10 or 11 (64-bit): the C# compiler of .NET Framework 4.8, which is part of Windows, and Windows' own description of its display interface in `System32\WinMetadata`. No Visual Studio, SDK or download.

In the source code, from a normal (not elevated) PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File .\Build.ps1
```

This writes `bin\LockMonitor-Agent.exe` and `bin\Switch-LastScreen.exe` and prints the version, size and SHA256 of each; `-Out <folder>` writes them elsewhere. Both are optimized release builds (`/optimize+`) for any CPU, which run as 64-bit programs, without a console window and with high-entropy ASLR (`/highentropyva+`). The agent is built with `/unsafe`: it reads its own picture's memory directly to find the rows that changed.

The same by hand, in a Command Prompt in the source folder:

```bat
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set MD=%WINDIR%\System32\WinMetadata
mkdir bin
%FW%\csc.exe /nologo /target:winexe /optimize+ /highentropyva+ /out:bin\Switch-LastScreen.exe Switch-LastScreen.cs Common.cs
%FW%\csc.exe /nologo /target:winexe /optimize+ /highentropyva+ /unsafe /out:bin\LockMonitor-Agent.exe /r:%MD%\Windows.Devices.winmd /r:%MD%\Windows.Graphics.winmd /r:%MD%\Windows.Foundation.winmd /r:%FW%\System.Runtime.dll /r:%FW%\System.Runtime.WindowsRuntime.dll /r:%FW%\System.Runtime.InteropServices.WindowsRuntime.dll Agent.cs Common.cs
```

To check a build (nothing stays changed): `bin\LockMonitor-Agent.exe -selftest | more`.

To install your own build, run `Install-Auto.ps1` in the source folder, which builds and installs in one go, or put the two programs next to `Install-Auto.ps1`, which then installs them as they are. That is how the release's `-bin.zip` is made: `Build.ps1`, then `Install-Auto.ps1`, `README.md` and the two programs in one zip.

## Files

- `Install-Auto.ps1`: setup, update, removal.
- `Build.ps1`: builds the two programs.
- `Agent.cs`: the agent, `LockMonitor-Agent.exe`.
- `Switch-LastScreen.cs`: the elevated helper, `Switch-LastScreen.exe`.
- `Common.cs`: what both programs share, compiled into each, the version number included.
- `vmtest\`: the harness used for the tests above. Its paths are those of the original test machine.

Earlier versions also had a mode for a permanently dedicated monitor and a fallback that switched a monitor's input; both were removed in 0.2.0 and remain in the repository history (tag `v0.1.2`).
