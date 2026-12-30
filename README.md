# Shell Out

Deploys MSI and EXE installers to Windows PCs, and keeps packages up to date using winget or an app's own web page.

- **ShellOut.Server** does the work, as a Windows service. Deployments keep running when nobody is signed in.
- **shell-out** is the app, which connects to a server on the same PC or another one.

## Set up the server

In a terminal opened with **Run as administrator**:

```
dotnet build ShellOut.Server -c Release
ShellOut.Server\bin\Release\net10.0-windows\ShellOut.Server.exe install
```

This also copies over any packages and history from before there was a server. Run the same commands to update it.

Then choose the account that deployments use. In **Services**, open **Shell Out Server > Properties > Log On**, enter
an account with local admin rights on the PCs you deploy to, and restart the service.

The account that ran `install` can use the app. To let someone else use it, run `ShellOut.Server.exe allow DOMAIN\name`
and restart the service. **Anyone you allow can run software as SYSTEM on every PC the server can manage.**

## Run several steps

Choose **Add sequence** to do more than install one package, such as stopping a service, installing an app, creating a
shortcut, waiting a minute, and starting the service again. Steps can run PowerShell, install a package, or wait. Deploy
and schedule a sequence like a package.

- If a step fails, the rest are skipped, except those set to **run even if an earlier step fails**. Retrying starts
  again from the first step.
- Scripts run in Windows PowerShell as SYSTEM, so there's no signed-in user, mapped drives, or anyone to answer a prompt.
  They stop at the first error, and a script that ends with `exit` and a number other than 0 counts as failed.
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

## Deploy every week

Choose **Schedule**, then **Every week**, and pick the days. Each time, it uses the package as it is then and skips PCs
that already have it, unless you chose to reinstall. That keeps PCs up to date with the versions you approve. Scripts in a
sequence run every time.

- It starts at the same time by the clock when daylight saving time begins or ends.
- PCs that are off are retried until the time runs out or the next one starts, whichever is first.
- If the server was off for several weeks, it doesn't make up for all of them.

## Find things

Give packages and sequences a **group** to list them together. Right-click one to move it, or a group's heading to
rename it. Everyone who uses the server sees the same groups. Press **Ctrl+F** to search on any page with a search box.
History and Changes search everything the server has recorded, not only what's listed.

## Use a server on another PC

Both PCs need to be in the same domain. On your PC, make a copy of the server that doesn't need .NET installed:

```
dotnet publish ShellOut.Server -c Release -r win-x64 --self-contained -o publish
```

Copy the `publish` folder to the server. If you already use Shell Out on your own PC, run `ShellOut.Server.exe uninstall`
there first, so scheduled deployments don't run twice. That keeps its data. Then, on the server, in a terminal opened
with **Run as administrator**:

```
ShellOut.Server.exe install --from \\YOUR-PC\C$\ProgramData\ShellOut
ShellOut.Server.exe allow "DOMAIN\Shell Out Admins"
ShellOut.Server.exe remote on
```

Leave out `--from` to start fresh. Choose the service's account as above, then restart the service. In the app, choose
the server at the bottom left and enter the server's name.

Connections use Windows file sharing (TCP 445) and Kerberos, and the server refuses NTLM. They're signed, so they can't
be changed on the way, but only encrypted if file sharing on the server is set to encrypt.

## Try it without installing

Run `ShellOut.Server.exe` by itself. It works just for you, until you close it.
