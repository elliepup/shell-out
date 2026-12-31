# Schedules and groups

## Deploy later, or on a repeat

Choose **Schedule** instead of **Deploy**. For a repeat, pick the days and how often, from once a day to every 30 minutes.

![A schedule that updates Firefox every two hours on weekdays](images/schedule.png)

- **PCs that are off** are tried every 10 minutes, for as long as you choose.
- **Each start uses the package as it is then.** Put an app on a repeat, and PCs get each update after you approve it.
- **To change a schedule**, choose the pencil on the **Scheduled** page. What has already started isn't affected.
- **A few times a day is usually plenty.** Every start connects to every PC and adds a line to History for each.

The server has to be on. If it wasn't, a deployment can start up to 15 minutes late, or later if there's still time left to try
PCs that are off.

## Deploy to a group of PCs

On the **Computers** page, add a group: type a list, or choose a group or organizational unit from Active Directory. Then
choose it under **Groups** when you deploy.

- When you deploy now, you see which PCs are in it before anything starts.
- When you schedule, the group is looked up at each start, so new PCs are included.

**Anyone who can change the group in Active Directory can change which PCs are deployed to.**
