# The server

The server is a Windows service, so deployments keep running when the app is closed. Its control panel is **Shell Out Server** in
the Start menu.

![The server's control panel](images/control-panel.png)

## Use it from other PCs

1. In the control panel, next to **Connections from other PCs**, choose **Turn on**.
2. In the app on your PC, choose the server at the bottom left and enter its name.

Both PCs have to be in the same domain. Connections use Windows file sharing (TCP 445) and Kerberos.

## Update it

Run the newer installers, for the server and the app. Everything is kept, but deployments that are running are cancelled.

## Back it up or move it

Everything is in `C:\ProgramData\ShellOut`. Stop the server before you copy it.

To move to another PC, uninstall the old server first, so schedules don't run twice. That keeps the folder. Then, **before**
installing on the new PC, copy it from a terminal opened with **Run as administrator**:

```powershell
robocopy \\OLD-PC\C$\ProgramData\ShellOut C:\ProgramData\ShellOut /E
```

## Clean up

Under **Settings > Cleanup** in the app, choose how long to keep things.

| | By default |
| --- | --- |
| Installers and copied folders that nothing uses | 30 days |
| History and logs | Forever |
| Temporary folders left on PCs by interrupted deployments | 7 days |

## Use the command line

In a terminal opened with **Run as administrator**, in `C:\Program Files\Shell Out Server`:

```powershell
.\ShellOut.Server.exe account "DOMAIN\svc-shellout"        # Asks for the password
.\ShellOut.Server.exe allow "DOMAIN\Help Desk" Operator
.\ShellOut.Server.exe remote on --require-signing
.\ShellOut.Server.exe restart
```

To install without any windows:

```powershell
msiexec /i ShellOut-Server-1.0.0.msi /qn ALLOW="DOMAIN\Shell Out Admins"
```

`ALLOW` gives that account or group the Admin role.
