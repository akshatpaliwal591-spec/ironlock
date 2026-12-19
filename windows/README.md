# IronLock for Windows

The Windows version of IronLock: block websites in every browser and block apps, on a schedule or 24/7, behind the same no-way-back vault lock as the Android app.

## Features

| Android IronLock | IronLock for Windows |
|---|---|
| VPN DNS filter for websites | Hosts-file filter for every browser, re-checked every 10 seconds |
| Encrypted DNS so the filter can't be skipped | Turns off "secure DNS" in Chrome, Edge, Brave, Opera, Vivaldi and Firefox by policy, so browsers can't skip the filter |
| Accessibility app guard | Background service closes blocked apps within about a second and shows a tray notice saying when they unlock |
| Always / Morning Focus 6–9 AM / custom daily window, overnight windows included | Same |
| Seal Forever / Lock with unreachable 32-character key (PBKDF2-SHA256, 100k rounds) | Same |
| Device-admin uninstall lock | While locked, Administrators can't stop, reconfigure or delete the service, edit its registry key, change its files, or uninstall it. If the service is killed it restarts within 2 seconds |

While the vault is locked, you can still **add** websites and apps, and you can change an app's schedule to **Always**. You can never remove a rule or loosen a schedule.

## Install

1. Right-click `install.ps1` and choose **Run with PowerShell**, then approve the Administrator prompt.
   It builds IronLock if needed, using the C# compiler built into Windows. No downloads are needed.
2. IronLock opens and from then on starts in the tray at every sign-in. You'll also find it in the Start menu.

The window itself needs no admin rights. All enforcement happens in the **IronLock Blocking Service**.

## Use

- **Block Website:** type `youtube.com` or paste any link. `www.`, `m.`, `mobile.`, `web.` and `app.` versions are blocked too.
  Other subdomains (for example `music.youtube.com`) need their own entry.
- **Choose an App to Block:** pick an open app or browse for any `.exe`, then choose a schedule.
- **Test first**, then lock the vault.

Browsers may keep an already-open site working for about a minute because of their own DNS cache. Restarting the browser applies the block immediately.
After the first website is blocked, Chrome and Edge show "Managed by your organization". That's the policy that turns off secure DNS.

## Uninstall

Run `uninstall.ps1`. It only works while the vault is **unlocked**. It removes the service, the hosts entries, the browser policies and all files.

## Honest limits

IronLock is a commitment device, not unbreakable security. A Windows Administrator with enough time and determination can still get around it, for example through Safe Mode, by booting another OS, or by reinstalling Windows. It also blocks apps by program name, so a renamed copy of a program isn't caught. Windows Defender may occasionally flag hosts-file changes for some big sites. If it does, allow the change.

## Build and test

```powershell
.\build.ps1                          # -> bin\IronLock.exe, bin\IronLockService.exe
.\bin\IronLockService.exe --selftest # logic checks
```

`IronLockService.exe --console` with `IRONLOCK_TEST_DIR` set runs the engine in a sandbox: config and a fake hosts file in that folder, no system changes.
