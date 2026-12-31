# Packages

A package is one installer and how to run it.

## Add one

Choose **Add package**, then either:

- **Get from winget**, which downloads the installer and fills in the rest, or
- **Browse** to an MSI or EXE. A file on your PC is copied to the server. One on a network share is used from there.

MSI files install silently by themselves. An EXE needs a silent option, such as `/S` or `/quiet`. Shell Out fills it in if it
recognizes the installer. Without one, the installer waits for a click that nobody can make.

## Deploy it

Choose the package, enter PCs, and choose **Deploy**. PCs that already have that version of an MSI, or a newer one, are left alone.

**Retry failed** tries again only on the PCs that failed.

## Check that it worked

Checks look at a file or the registry on each PC:

| When | What it does |
| --- | --- |
| Before installing | Skips the PC if it isn't true |
| After installing | Reports a failure if it isn't true |
| Already installed | Leaves the PC alone if it's true |

Add an **After installing** check to EXE packages. Some report success even when nothing was installed.

## Update it

Enter a **Winget ID**, or use a **Web page** for apps that aren't in winget. The server then looks for new versions every few
hours. When there's one, choose **Update** to download it and see who signed it before you approve it.

This updates the package, not the PCs. Deploy it again, or let a [schedule](schedules.md) do it.
