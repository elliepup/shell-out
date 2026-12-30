# Shell Out

Deploys MSI and EXE installers to Windows PCs, and keeps packages up to date using winget or an app's own web page.

- **ShellOut.Server** does the work, as a Windows service. Deployments keep running when nobody is signed in.
- **shell-out** is the app, which connects to the server on the same PC.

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

To try it without installing anything, run `ShellOut.Server.exe` by itself.
