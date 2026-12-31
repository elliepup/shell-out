# Sequences

A sequence runs several steps in order on each PC. Choose **Add sequence**, then **Add step**. You deploy and schedule it like
a package.

![A sequence that copies Office, installs it, installs Chrome, and restarts if needed](images/sequence.png)

| Step | Good to know |
| --- | --- |
| **Run PowerShell** | Runs as SYSTEM, with nobody there to answer a prompt. Stops at the first error. |
| **Install a package** | Uses the package as it is when the sequence runs. |
| **Copy a folder** | For installers that need other files. See below. |
| **Wait** | Up to an hour. |
| **Restart the PC** | Warns people who are signed in, then closes their apps. The next step starts once the PC is back. |

If a step fails, the rest are skipped, except those set to **Run even if an earlier step fails**.

## Install something that needs other files

1. Add **Copy a folder** and choose the folder. It goes to a temporary folder that only administrators can open, and it's
   removed at the end.
2. Add **Run PowerShell**. It starts in that folder. Choose **Insert example > Run an installer and wait for it**:

   ```powershell
   $setup = Start-Process '.\setup.exe' '/quiet' -Wait -PassThru
   exit $setup.ExitCode
   ```

Typing only `.\setup.exe` usually doesn't wait for it to finish, or notice if it fails.

To keep the files on the PC, enter a folder under **Copy to**, such as `C:\Tools`. Don't run anything from a folder that other
people can change.

## Restart only when it's needed

Choose **Only if an earlier step needs it**, especially on a repeating schedule. Otherwise, the PC restarts every time.
