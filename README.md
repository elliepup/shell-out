# Shell Out

Deploys MSI and EXE installers to Windows PCs, and keeps packages up to date using winget or an app's own web page.

- **ShellOut.Server** does the work, as a Windows service. Deployments keep running when nobody is signed in.
- **shell-out** is the app, which connects to a server on the same PC or another one.

## Install

Download both installers from the latest [release](../../releases):

- **ShellOut-Server** goes on the PC that deploys. That can be your own PC, or a server that's always on.
- **ShellOut-App** goes on each PC you want to use it from.

They don't need .NET. To update, run the newer installers. Update both, because an older app can't use a newer server.
Updating stops deployments that are running, and keeps the service's account, settings, packages, and history.

On a new server, open **Shell Out Server** from the Start menu. That's the server's control panel, and it needs an
administrator.

1. Next to **Account**, choose **Change** and enter an account with local admin rights on the PCs you deploy to. Give it only
   that, and don't use a domain admin.
2. On the **Access** page, give people or groups a role.

You can also start and stop the server there, and let other PCs connect. An icon in the notification area shows administrators
of that PC whether the server is running.

Both can be installed silently: `msiexec /i ShellOut-Server-1.0.0.msi /qn ALLOW="DOMAIN\Shell Out Admins"`. If setup
fails, add `/l*v install.log` to see why.

## Choose who can do what

On the **Access** page, in the app or in the server's control panel, give people or Active Directory groups a role. Changes
apply right away, but someone you add to a group has to sign out and in again first.

- **Viewer** can see everything, including scripts and logs, but not change anything.
- **Operator** can also deploy, schedule, and manage groups of PCs, using the packages and sequences that are there.
- **Admin** can do everything.
- To make your own, choose **Add role** and pick what it allows.

**Someone who can edit packages or sequences, or choose who has access, is close to having full control.** What they change can
run as SYSTEM on every PC the server can manage, even if they can't deploy it themselves.

Administrators of the server's PC can always do everything, so you can't be locked out. Use the server's control panel, or run
the app with **Run as administrator**.
If someone loses access, what they scheduled keeps running until someone removes it.

## Run several steps

Choose **Add sequence** to do more than install one package, such as stopping a service, installing an app, creating a
shortcut, waiting a minute, and starting the service again. Steps can run PowerShell, install a package, copy a folder,
wait, or restart the PC. Deploy and schedule a sequence like a package.

- If a step fails, the rest are skipped, except those set to **run even if an earlier step fails**. Retrying starts
  again from the first step.
- Scripts run in Windows PowerShell as SYSTEM, so there's no signed-in user, mapped drives, or anyone to answer a prompt.
  They stop at the first error, and a script that ends with `exit` and a number other than 0 counts as failed.
- **Copy a folder** is for installers that need other files next to them. PowerShell steps after it start in that folder,
  even after a restart. It's a temporary folder that only administrators can open, and it's removed when the sequence ends.
- PowerShell doesn't wait for most installers if you only type `.\setup.exe`. To wait, and to notice if one fails, choose
  **Insert example > Run an installer and wait for it**.
- You can copy to a folder that stays instead, such as `C:\Tools`. If Shell Out makes it, only administrators can change what's
  in it. **Don't run anything from a folder that other people can change**, because scripts run as SYSTEM.
- After a restart, the next step starts once the PC is back. If it isn't back within the time limit for installers in
  Settings, the sequence fails. That can happen if the PC asks for a BitLocker PIN when it starts.
- Restarting closes the apps of people who are signed in, without saving, once the warning time is up. A sequence can't
  restart the PC that the server runs on.
- What a script writes is saved in its log. Everyone who can use the server can read scripts and logs, so **don't put
  passwords in them**.
- If the server stops partway through, the remaining steps don't run. History shows which step each PC was on.

## Deploy to groups of PCs

On the **Computers** page, save PCs you often deploy to together as a group. Type a list, or use a group or
organizational unit from Active Directory. Then choose it under **Groups** on the Deploy page.

- When you deploy to a group, you see exactly which PCs are in it and confirm before anything starts.
- A scheduled deployment looks up its groups when it starts, so it includes PCs added since you scheduled it. **Anyone who
  can change a group in Active Directory can change which PCs it deploys to.**
- Groups inside a group are included, and disabled PCs are left out. The server looks in its own domain.

## Deploy on a repeating schedule

Choose **Schedule**, then **Repeat**, and pick the days. It can start once on each of them, or as often as every 30 minutes,
such as every 2 hours from 9:00 AM to 5:00 PM. Each time, it uses the package as it is then and skips PCs
that already have it, unless you chose to reinstall. That keeps PCs up to date with the versions you approve. Scripts in a
sequence run every time.

- To change the days, time, or PCs, choose the pencil on the **Scheduled** page. Changes count from the next start. One that
  has already started, or is still waiting for PCs, carries on as it was. History then names whoever changed it last.
- Every start connects to each PC to check it, and adds a line for it to History. A few times a day is usually plenty.
- Be careful with sequences that restart the PC. Set the restart to **only if an earlier step needs it**, or it restarts
  every time.
- If a deployment is still running when it's time for the next one, that time is skipped.
- It starts at the same time by the clock when daylight saving time begins or ends.
- PCs that are off are retried until the time runs out or the next one starts, whichever is first.
- If the server was off for several weeks, it doesn't make up for all of them.

## Find things

Give packages and sequences a **group** to list them together. Right-click one to move it, or a group's heading to
rename it. Everyone who uses the server sees the same groups. Press **Ctrl+F** to search on any page with a search box.
History and Changes search everything the server has recorded, not only what's listed.

## Use a server on another PC

Both PCs need to be in the same domain. Install the server there as above. In its control panel, next to **Connections from
other PCs**, choose **Turn on**. Then, in the app on your PC, choose the server at the bottom left and enter the server's name.

### Move from your own PC

To bring your packages and history along, remove **Shell Out Server** from your PC first, so scheduled deployments don't run
twice. That keeps its data. Then copy the data to the server **before** installing there, in a terminal opened with **Run as
administrator**:

```
robocopy \\YOUR-PC\C$\ProgramData\ShellOut C:\ProgramData\ShellOut /E
```

Connections use Windows file sharing (TCP 445) and Kerberos, and the server refuses NTLM. They're signed, so they can't
be changed on the way, but only encrypted if file sharing on the server is set to encrypt.

## Clean up

Under **Settings > Cleanup**, choose how long the server keeps things. It checks once a day.

- **Unused files** are installers and copied folders. They're deleted 30 days after the last package or sequence stopped using
  them. This only covers what Shell Out saved itself, in `C:\ProgramData\ShellOut`. Don't keep your own files there.
- **History** and logs are kept forever, unless you choose otherwise. The Changes page is always kept.
- **Leftover folders** are what an interrupted deployment can leave on a PC, named `C:\Windows\ShellOut-` and a long code. The
  next deployment to that PC removes them if they're more than 7 days old and nothing is using them.

## Use the command line

`ShellOut.Server.exe`, in `C:\Program Files\Shell Out Server`, does everything the control panel does. Run it in a terminal opened
with **Run as administrator**:

```
.\ShellOut.Server.exe account "DOMAIN\svc-shellout"
.\ShellOut.Server.exe allow "DOMAIN\Help Desk" Operator
.\ShellOut.Server.exe remote on --require-signing
.\ShellOut.Server.exe restart
```

The first one asks for the password. In a script, send it through the pipeline, so it doesn't show up in a list of running programs.

## Build it

`dotnet test ShellOut.Tests` runs the tests, and `Installer\Build.ps1 -Version 1.0.0` builds the installers into `artifacts`.
To try the server without installing it, run `ShellOut.Server.exe` by itself. It works just for you, until you close it.

To release a version, tag main. GitHub tests it, builds the installers, and publishes them:

```
git switch main
git pull
git tag v1.0.0
git push origin v1.0.0
```
