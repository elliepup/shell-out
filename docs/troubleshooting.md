# Troubleshooting

Start with **Log**, next to the PC on the Deploy page or in History.

## Deploying

| What it says | What to do |
| --- | --- |
| **Didn't respond** | Check that the PC is on, and that its firewall allows file sharing (TCP 445) from the server. |
| **Access denied** | Give the server's account local admin rights on that PC. Local System usually can't reach other PCs. |
| **Reported success, but nothing changed** | It may have been installed already. Add an **After installing** check to be sure. |
| **Stopped without a result** | Security software may have blocked it. Look there for `ShellOut.Runner.exe` on the PC. |
| **No result after 30 minutes** | An EXE may be waiting for a click, so check its silent option. For slow installers, raise the time limit in Settings. |
| **Didn't come back** after a restart | The PC may be asking for a BitLocker PIN, or still installing Windows updates. |

## Connecting

| What it says | What to do |
| --- | --- |
| **The server isn't running** | Open **Shell Out Server** on its PC and choose **Start**. |
| **Isn't allowed**, or **doesn't have access** | Ask for a role on the **Access** page. If you were just added to a group, sign out and in again. |
| **Only accepts Kerberos** | Enter the server's name instead of its IP address, and use an account in the same domain. |
| **A different version from this app** | Install the same version of both. |

If the server doesn't start, choose **Event Viewer** in its control panel. If an installer fails, run it with
`msiexec /i <file> /l*v install.log` to see why.
