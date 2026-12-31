# Shell Out

Deploy software to Windows PCs, and keep it up to date.

![The Deploy page in light and dark, installing Google Chrome on six PCs](docs/images/deploy.png)

- **Deploy** MSI and EXE installers to many PCs at once, and see the result for each.
- **Update** packages from winget or an app's own web page. Nothing changes until you approve it.
- **Run several steps** in order: scripts, packages, files, and restarts.
- **Schedule** deployments, once or on a repeat. PCs that are off are tried again.
- **Give people roles**, so the help desk can deploy without changing what gets deployed.

There's nothing to set up on the PCs you deploy to. They need Windows 10, Windows 11, or Windows Server 2019 or later.

## Get started

You need a domain, and an account with local admin rights on the PCs you deploy to.

1. Download both installers from the latest [release](../../releases).
2. Install **ShellOut-Server** on the PC that will deploy. Your own is fine to start with.
3. Open **Shell Out Server** from the Start menu. Next to **Account**, choose **Change** and enter the account. Then, under
   **Access**, give yourself the Admin role.
4. Install **ShellOut-App**, open **Shell Out**, and choose **Add package**.

Try it on a test PC first.

## Guides

| | |
| --- | --- |
| [Packages](docs/packages.md) | Add installers, check that they worked, and update them |
| [Sequences](docs/sequences.md) | Run scripts, copy files, and restart PCs |
| [Schedules and groups](docs/schedules.md) | Deploy later, on a repeat, or to a group of PCs |
| [Access](docs/access.md) | Choose who can do what |
| [The server](docs/server.md) | Use it from other PCs, move it, back it up, and update it |
| [Troubleshooting](docs/troubleshooting.md) | What common errors mean |

## Keep it safe

Shell Out runs software as SYSTEM on other PCs, so treat its server like a domain admin's PC.

- Give the server's account local admin rights only on the PCs it deploys to. Don't use a domain admin.
- Only give people the role they need. See [Access](docs/access.md).
- Don't put passwords in scripts. Everyone who can use the server can read them.

## Build it

You need the .NET 10 SDK and PowerShell 7.

```powershell
dotnet test ShellOut.Tests
.\Installer\Build.ps1 -Version 1.0.0   # Puts both installers in artifacts
```

To release a version, push a tag such as `v1.0.0` from main. GitHub tests it, builds the installers, and publishes them.

[MIT license](LICENSE.txt)
