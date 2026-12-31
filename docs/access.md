# Access

Give people or Active Directory groups a role on the **Access** page, in the app or in the server's control panel. Changes
apply right away.

![The Access page, with three groups and the ready-made roles](images/access.png)

| | Viewer | Operator | Admin |
| --- | :---: | :---: | :---: |
| See everything, including scripts and logs | ✓ | ✓ | ✓ |
| Deploy, retry, and cancel | | ✓ | ✓ |
| Schedule, and manage groups of PCs | | ✓ | ✓ |
| Edit packages and sequences | | | ✓ |
| Change settings and who has access | | | ✓ |

For anything else, choose **Add role** and pick what it allows.

- **Editing packages or sequences is close to full control.** What someone changes can run as SYSTEM on every PC, even if they
  can't deploy it themselves.
- **You can't be locked out.** Administrators of the server's PC can always do everything from the control panel.
- **New group members** have to sign out and in again.
- **Schedules keep running** after the person who made them loses access.

The **Changes** page lists who changed what.
