<#
One-time setup. Run it once from an elevated PowerShell; afterwards you only press Win+L.

What then happens at Win+L (the genuine Windows lock, not intercepted):
  1. Windows locks. Its own "workstation locked" event starts Switch-LastScreen.exe -take (elevated), which takes one
     screen off the desktop, using the switch behind Settings > "Remove display from desktop".
  2. LockMonitor-Agent.exe (not elevated, running since sign-in) redraws on that screen, live, the windows that were on
     it. The other screens show the normal lock screen; keyboard and mouse work there as always.
  3. While you sign in, that screen's windows wait out of sight (so they do not show on the other screens). At unlock
     the agent lets go, and Windows' "unlocked" event starts Switch-LastScreen.exe -give: the screen is a normal desktop
     screen again, with its windows back in their places. A screen saver with "On resume, display logon screen" is
     turned into this lock after its grace period.

Which screen: the highest-numbered one, and from then on only that very monitor. If it is switched off or unplugged
when you lock, nothing stays on: the next screen in line never takes its place. After changing monitors, run this again.

The setup puts the two programs into "%ProgramFiles%\LockMonitor" (only administrators can change files there): the
ready-built ones next to it (a release's -bin.zip), or, run from the source code, built from Agent.cs and
Switch-LastScreen.cs by Build.ps1. It registers three scheduled tasks for the signed-in user, who must be an
administrator (the usual kind with UAC prompts is fine):
  LockMonitor-Agent  at sign-in, unlock  LockMonitor-Agent.exe         normal rights (one instance; an unlock starts it only if it is not running)
  LockMonitor-Take   at lock             Switch-LastScreen.exe -take   elevated
  LockMonitor-Give   at unlock, sign-in  Switch-LastScreen.exe -give   elevated
Then it tests the whole thing once, live: that screen goes dark for a few seconds and shows a test picture. If the test
fails, everything is removed again and the reason is shown. The usual reason is the edition of Windows: only
Enterprise, Pro for Workstations and IoT Enterprise hand a screen to a program; Home and Pro refuse.

Two settings are changed so that whatever is on that screen keeps drawing with nothing to configure per app. Both are
remembered and put back by -Remove:
  * Windows 11, for that user: "Minimize windows when a monitor is disconnected" off (Settings > System > Display >
    Multiple displays). With it on, Windows minimizes the windows of the screen that leaves the desktop and there is
    nothing left to show. Windows reads it at sign-in: sign out and back in once after the first setup. Windows 10 has
    no such setting and does not minimize them.
  * Chrome and Edge: their policy WindowOcclusionEnabled = 0. These browsers stop drawing windows they believe hidden,
    and they treat a locked PC that way. This policy is their own switch for that; they then say "managed by your
    organization". Restart them once. Apps built on the same engine (Electron) have no such switch and may freeze.

  .\Install-Auto.ps1                 set up, test, start (run it again to update, or after changing monitors)
  .\Install-Auto.ps1 -LeaveBrowsers  same, but do not touch the Chrome and Edge policy
  .\Install-Auto.ps1 -Remove         undo everything
  .\Install-Auto.ps1 -TestFrames <folder>   test machines only: the agent writes its pictures to PNG files in that folder
                                     instead of the screen (a virtual machine's display adapter cannot give a screen to a program)
#>
param([switch]$Remove, [switch]$LeaveBrowsers, [string]$TestFrames, [string]$User = (Get-CimInstance Win32_ComputerSystem).UserName)
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this from an elevated PowerShell (right-click > Run as administrator).' }
if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) { throw 'Run this from the normal PowerShell, not the "(x86)" one.' }
if (-not $User) { throw 'No user is logged on at the console; pass -User DOMAIN\name.' }
$dst = [Environment]::GetFolderPath('ProgramFiles') + '\LockMonitor'
$helper = "$dst\Switch-LastScreen.exe"; $agent = "$dst\LockMonitor-Agent.exe"
$tasks = 'LockMonitor-Agent', 'LockMonitor-Take', 'LockMonitor-Give'
$own = 'HKLM:\SOFTWARE\LockMonitor'
# that user's own settings and files, reachable whichever administrator account approved the elevation
$sid = (New-Object Security.Principal.NTAccount($User)).Translate([Security.Principal.SecurityIdentifier]).Value
$desk = "Registry::HKEY_USERS\$sid\Control Panel\Desktop"
$userDir = (Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$sid").ProfileImagePath + '\AppData\Local\LockMonitor'   # the agent's log: only read from here, never written or deleted
# every setting this setup changes: where it lives, its name, the value needed, and the name its old value is remembered under
$settings = @(
    @{ Key = $desk; Name = 'MonitorRemovalRecalcBehavior'; Want = 1; Memo = 'PrevMonitorRemoval' },
    @{ Key = 'HKLM:\SOFTWARE\Policies\Google\Chrome'; Name = 'WindowOcclusionEnabled'; Want = 0; Memo = 'PrevChromeOcclusion'; Exe = 'chrome'; Browser = 'Chrome (type chrome://restart in its address bar)' },
    @{ Key = 'HKLM:\SOFTWARE\Policies\Microsoft\Edge'; Name = 'WindowOcclusionEnabled'; Want = 0; Memo = 'PrevEdgeOcclusion'; Exe = 'msedge'; Browser = 'Edge (edge://restart)' }
)
function Mine($name) { (Get-ItemProperty $own -Name $name -ErrorAction SilentlyContinue).$name }
function Current($s) { (Get-ItemProperty $s.Key -Name $s.Name -ErrorAction SilentlyContinue).($s.Name) }
function Stop-Agent {
    Stop-ScheduledTask 'LockMonitor-Agent' -ErrorAction SilentlyContinue
    Get-Process LockMonitor-Agent -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    # up to version 0.1.3 the agent was a PowerShell script behind a console host, which a stopped task leaves running
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -like "*$dst\Show-Dashboard.ps1*-Auto*" } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}
# A screen held off the desktop that was disconnected meanwhile (unplugged during a lock, say) cannot be put back now,
# and once its note is gone nothing puts it back when it is connected again (found in review): say how to do it by hand.
function GiveBack {
    if ((Mine 'Taken') -and (Test-Path $helper)) { Start-Process $helper -ArgumentList '-give' -Wait }
    $held = Mine 'Taken'
    if ($held) { "Note: $(($held -split '\|')[3]) was disconnected while it was off the desktop and could not be put back. If it stays dark once it is connected again: Settings > System > Display > Advanced display > Remove display from desktop = Off." }
}
function Uninstall {
    Stop-Agent
    foreach ($t in $tasks) { Stop-ScheduledTask $t -ErrorAction SilentlyContinue; Unregister-ScheduledTask $t -Confirm:$false -ErrorAction SilentlyContinue }
    GiveBack   # never leave a screen off the desktop
    Remove-Item $dst -Recurse -Force -ErrorAction SilentlyContinue
    foreach ($s in $settings) {   # each setting goes back to what it was before the setup; settings the setup never changed are left alone
        $was = Mine $s.Memo
        try {   # one that cannot be put back (another user's, whose settings are not loaded now) must not stop the others
            if ($was -eq 'unset') { Remove-ItemProperty $s.Key -Name $s.Name -ErrorAction SilentlyContinue }
            elseif ($null -ne $was) { Set-ItemProperty $s.Key -Name $s.Name -Value ([int]$was) -Type DWord }
        } catch { "Could not put $($s.Name) back to $was in $($s.Key): $($_.Exception.Message)" }
    }
    Remove-Item $own -Recurse -Force -ErrorAction SilentlyContinue
}

if ($Remove) {
    Uninstall
    # The agent's log is left alone. This script runs elevated, and that folder is the user's to change: an elevated
    # delete there follows a junction the user may have put in its place, into folders the user cannot touch (measured
    # in the test VM with version 0.2.2, which deleted it here).
    'Removed. Sign out and back in for the Windows setting, and restart Chrome and Edge, to be exactly as before.'
    "The log stays in $userDir; delete it if you like."
    return
}

if (-not (Test-Path $own)) { $null = New-Item $own }
GiveBack   # an update: a screen the old version still holds goes back first (the test below would forget it)
Remove-ItemProperty $own -Name Keep -ErrorAction SilentlyContinue   # which monitor to keep is settled afresh, by the test below or the next lock
$null = New-Item -ItemType Directory -Force $dst
Stop-Agent   # a second run is an update: the running agent must not go on with the old files
Remove-Item "$dst\Show-Dashboard.ps1" -ErrorAction SilentlyContinue   # the agent of versions up to 0.1.3

# The two programs: the ready-built ones next to this script (a release's -bin.zip), or else built here from the
# sources next to it (the source code), by Build.ps1.
$ready = (Test-Path "$PSScriptRoot\LockMonitor-Agent.exe") -and (Test-Path "$PSScriptRoot\Switch-LastScreen.exe")
if ($ready) { Copy-Item "$PSScriptRoot\LockMonitor-Agent.exe", "$PSScriptRoot\Switch-LastScreen.exe" $dst -Force }
else { $null = & "$PSScriptRoot\Build.ps1" -Out $dst }
$version = (Get-Item $agent).VersionInfo.FileVersion

$cls = Get-CimClass -Namespace Root/Microsoft/Windows/TaskScheduler -ClassName MSFT_TaskSessionStateChangeTrigger
function OnState($s) { New-CimInstance -CimClass $cls -ClientOnly -Property @{ StateChange = $s; UserId = $User } }   # 7 = lock, 8 = unlock
$logon = New-ScheduledTaskTrigger -AtLogOn -User $User
function Reg($name, $exe, $arg, $triggers, $level, $set) {
    $act = if ($arg) { New-ScheduledTaskAction -Execute "`"$exe`"" -Argument $arg } else { New-ScheduledTaskAction -Execute "`"$exe`"" }
    $who = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel $level   # Interactive: inside the user's own session
    Register-ScheduledTask -TaskName $name -Force -Action $act -Trigger $triggers -Principal $who -Settings $set | Out-Null
}
# priority 4 = a normal one: a task's default (7) gives way to every busy app, and the take and the pictures should not
# wait. Not 5 or 6: just as normal for the processor, but Windows takes such a program's memory away before that of others
$short = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 2) -MultipleInstances Queue -Priority 4
$long = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -Priority 4
# At every unlock too: Windows does not restart an agent that died (measured), so each unlock starts it if it is not
# running; while it is running, the extra start is ignored.
Reg 'LockMonitor-Agent' $agent $(if ($TestFrames) { "-frames `"$TestFrames`"" }) @($logon, (OnState 8)) 'Limited' $long
Reg 'LockMonitor-Take' $helper '-take' (OnState 7) 'Highest' $short
Reg 'LockMonitor-Give' $helper '-give' @((OnState 8), $logon) 'Highest' $short   # sign-in too: a restart while locked must not leave the screen off the desktop

# The tasks run as $User, not as the administrator who runs this setup, and the helper needs administrator rights (it
# writes where only administrators can); the live test below starts the helper itself and would pass for a user who is
# no administrator. So a throwaway task with the same user and rights has Windows' reg.exe leave a note where only an
# administrator can write. (Task Scheduler's own record of a run is no proof: measured, a task registered again keeps
# its old run time, and started at once it did not get a new one.)
Remove-ItemProperty $own -Name Probe -ErrorAction SilentlyContinue
$probe = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\reg.exe" -Argument 'add HKLM\SOFTWARE\LockMonitor /v Probe /t REG_SZ /d 1 /f'
Register-ScheduledTask -TaskName 'LockMonitor-Probe' -Force -Action $probe -Principal (New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Highest) -Settings $short | Out-Null
Start-ScheduledTask 'LockMonitor-Probe'
for ($i = 0; $i -lt 40 -and -not (Mine 'Probe'); $i++) { Start-Sleep -Milliseconds 250 }
$rights = [bool](Mine 'Probe')
Unregister-ScheduledTask 'LockMonitor-Probe' -Confirm:$false
Remove-ItemProperty $own -Name Probe -ErrorAction SilentlyContinue
if (-not $rights) {
    Uninstall
    "Setup FAILED: Windows did not run a task as $User with administrator rights. The tasks LockMonitor needs run as $User, so $User must be signed in and be an administrator (the usual kind with UAC prompts is fine)."
    'Nothing is left installed.'
    return
}

$os = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$changed = @()
foreach ($s in $settings) {
    if ($s.Browser -and $LeaveBrowsers) { continue }
    if ($s.Memo -eq 'PrevMonitorRemoval' -and [int]$os.CurrentBuild -lt 22000) { continue }   # Windows 10 has no such setting and moves the windows without minimizing them (measured on 19045)
    $now = Current $s
    if ($now -eq $s.Want) { continue }
    if ($null -eq (Mine $s.Memo)) { Set-ItemProperty $own -Name $s.Memo -Value $(if ($null -eq $now) { 'unset' } else { "$now" }) }   # remembered once, so a second setup run cannot overwrite the real old value
    if (-not (Test-Path $s.Key)) { $null = New-Item $s.Key -Force }
    Set-ItemProperty $s.Key -Name $s.Name -Value $s.Want -Type DWord
    $changed += $s.Memo
}
$start = (Get-Date).ToString('s')   # both logs start every line with this kind of time stamp
# robust against the logs being trimmed meanwhile; the programs write UTF-8, which PowerShell 5.1 does not assume
function Since($file) { if (Test-Path $file) { @(Get-Content $file -Encoding UTF8 | Where-Object { $_.Length -ge 19 -and $_.Substring(0, 19) -ge $start }) } }
Start-ScheduledTask 'LockMonitor-Agent'

# The live test: the helper takes the screen as it will at Win+L, the agent shows a text on it for a few seconds (it
# does so because of the note "Check", which only administrators can leave), and the helper puts the screen back.
"Windows: $((Get-CimInstance Win32_OperatingSystem).Caption), edition $($os.EditionID), build $($os.CurrentBuild)"
'Testing: the highest-numbered screen goes dark for a few seconds and shows a test picture. Its windows move away and come back.'
# the agent has to be up and to have noted the screen's windows (so that they can be put back after the test): it
# notes them every 0.7 s from its start, and a freshly copied program may take a while to start (a virus scan, say)
for ($i = 0; $i -lt 40 -and -not (Since "$userDir\log.txt" | Where-Object { $_ -match ' started' }); $i++) { Start-Sleep -Milliseconds 250 }
Start-Sleep -Milliseconds 1500
Set-ItemProperty $own -Name Check -Value 1 -Type DWord
$taken = $false; $verdict = $null
try {
    Start-Process $helper -ArgumentList '-take -force' -Wait
    $taken = [bool](Mine 'Taken')
    for ($i = 0; $taken -and -not $verdict -and $i -lt 80; $i++) {   # the agent gives up after 12 s; allow 20
        Start-Sleep -Milliseconds 250
        $verdict = Since "$userDir\log.txt" | Where-Object { $_ -match ' check: ' } | Select-Object -Last 1
    }
    if ($verdict -match 'is on the screen') { Start-Sleep 4 }   # leave it there long enough to be seen
} finally {
    Start-Process $helper -ArgumentList '-give' -Wait
    Remove-ItemProperty $own -Name Check -ErrorAction SilentlyContinue
}
$why = if ($verdict) { $verdict -replace '^.* check: ' } elseif ($taken) { 'the agent did not answer' }
       else { (Since "$dst\switch.log" | Select-Object -Last 1) -replace '^\S+ (take: )?' }
if (-not $why) { $why = 'the helper did not take the screen, and its log does not say why' }
if ($verdict -match 'is on the screen') { "Test passed: $why. That screen is the one kept at Win+L." }
elseif (-not $taken -and $why -match 'nothing to keep') {
    "Not tested: $why. It stays set up; run this again when all screens are connected, to have it tested."
} else {
    if ($taken) { Start-Sleep 5 }   # the agent is still putting the screen's windows back, for up to 4 s: stopped at once, it left them a little too small (found in review)
    Uninstall
    "Test FAILED: $($why.TrimEnd('.'))."
    if ($why -match 'TargetAccessDenied') { 'Windows refuses to hand the screen to a program. Windows Home and Pro do that; it takes the Enterprise, Pro for Workstations or IoT Enterprise edition.' }
    if ($why -match 'this monitor no') { 'Windows says this monitor cannot be handed to a program. A likely reason is that Windows does not know the monitor: a converter or adapter (VGA ones especially) often hides the identity the monitor reports (its EDID). Settings > System > Display > Advanced display then shows no name for it, or "Generic Non-PnP Monitor". Connecting it so that Windows sees its name, for example by HDMI or DisplayPort straight from the PC, should help.' }
    if ($why -match 'this Windows no') { 'Windows says this PC cannot hand any monitor to a program. It takes Windows 10 version 2004 or later in the Enterprise, Pro for Workstations or IoT Enterprise edition, and a current graphics driver.' }
    if ($why -match 'refused.*this monitor yes, this Windows yes') { 'Windows says this monitor and this PC allow it, and still refused the request, in its documented form and in the form Windows'' own Settings uses. Please report this line on the project''s GitHub page.' }
    if ($why -match 'refused.*Windows 10 report') { 'Windows 10 refused the request its own Settings sends for "Remove display from desktop". If Settings > System > Display > Advanced display settings does not offer that switch for this monitor either, Windows 10 will not hand it to a program; otherwise please report this line on the project''s GitHub page.' }
    'Nothing is left installed.'
    return
}
"Set up LockMonitor $version for $User ($(if ($ready) { 'the ready-built programs' } else { 'built here from the sources' })). Logs: %LOCALAPPDATA%\LockMonitor\log.txt and $dst\switch.log. Undo: .\Install-Auto.ps1 -Remove"
$todo = @()
if ($changed -contains 'PrevMonitorRemoval') { $todo += 'sign out and back in once (Windows reads its "Minimize windows when a monitor is disconnected" setting, now off, only at sign-in)' }
# a browser that runs now takes its new setting only when it starts again (measured: until then it freezes at a lock)
$open = @($settings | Where-Object { $_.Exe -and $changed -contains $_.Memo -and (Get-Process $_.Exe -ErrorAction SilentlyContinue) } | ForEach-Object { $_.Browser })
if ($open) { $todo += "restart $($open -join ' and ') once: until then it stops drawing while the PC is locked. Afterwards it says ""managed by your organization""" }
if ($todo) { 'Before the first use: ' + ($todo -join '; and ') + '. After that, just press Win+L.' } else { 'Press Win+L to use it.' }
