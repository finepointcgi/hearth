# Backup, restore and moving machines

![Settings → Backup and restore](images/backup.png)

**Settings → Backup and restore**.

## What's in a backup

One zip file with your bots, chats, memory, skills, settings and connected accounts. It **includes the key that
unlocks your saved secrets** (`vault.key`), so anyone with the file can read your API keys and saved logins. Store
backups somewhere private.

Left out:

- downloaded models (e.g. the built-in embedding model) and tools, which download again when needed;
- sign-ins in each bot's own browser (the shared browser's are included);
- the index of Outlook on this PC, and meeting audio (notes and transcripts are included);
- earlier copies in the default `backups` folder.

With [separate accounts](Admin-Security-and-Permissions.md#separate-accounts-households), the owner's backup includes
everyone's data. For everyone but the owner, none of the above is left out: bots' browser sign-ins and any Outlook index
are in the zip too, so guard it accordingly.

## Back up now

- **Download a backup** — the zip downloads to your browser.
- **Save a copy to the backup folder** — writes it to the folder set below.

## Daily copies

1. **Make a copy every day** is on by default.
2. **Folder** — point it at iCloud Drive, Dropbox or a NAS folder for copies off this computer. Empty = the default
   `backups` folder inside the data folder.
3. **Keep the last** 3, 7 (the default), 14 or 30 copies; older ones are deleted.

The list shows each copy with its date and size. If the last attempt failed, the error is shown here.

## Restore

Restore everything from a Hearth backup file, for example on a new computer:

1. Install Hearth on the new machine and open **Settings → Backup and restore**.
2. Under **Restore**, click **Choose a backup file…** and pick the zip (up to 500 MB; for a larger one, see
   [Manual backups](#manual-backups-admins)).
3. Click **Restart Hearth now**. Where that button isn't shown, restart it yourself:
   - Desktop app: quit and reopen it (on Windows, quit by right-clicking the flame by the clock).
   - Windows logon task: `Stop-ScheduledTask -TaskName Hearth`, then `Start-ScheduledTask -TaskName Hearth`.

Your current data is **kept aside, not deleted**, in a `hearth-before-restore-…` folder inside the data folder.
**Cancel restore** backs out before restarting. With separate accounts, only the owner can restore.

## Moving to a new computer: checklist

1. On the old machine: **Download a backup**.
2. On the new machine: install Hearth (service or Docker), restore, restart.
3. Check **Settings → Models**: addresses like `http://localhost:11434` must be right for the new machine.
4. Sign in to sites again in the bots' own browsers, and in the shared one if sites ask.
5. Reconnect Google/Microsoft if they report expired sign-ins.
6. Re-pair chat apps only if they stop answering. Tokens move with the backup.
7. Update Tailscale / phone links if the machine's name changed.

## Manual backups (admins)

With Hearth stopped, copying the whole [data folder](Admin-Installation-and-Hosting.md#the-data-folder) is also a
complete backup. To restore it, put the copy back while Hearth is stopped. For Docker, next to `docker-compose.yml`:

```bash
docker compose stop hearth
docker run --rm --volumes-from hearth -v "$PWD":/out alpine tar czf /out/hearth-data.tgz -C /data .
docker compose start hearth
```
