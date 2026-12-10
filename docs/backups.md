[← Santa's Mail Train](../README.md)

# Backups

Some of what matters lives only on the Pi's card: the QR card codes (a new code means a new card and a new LEGO mosaic), every letter with its gift ideas and what's been bought, the drawings and Santa's voice files, and the settings that hold your family. A fresh card starts without them, so keep snapshots off the Pi.

- **On the Pi, every night:** `setup.sh` installs `northpole-backup` and a timer that snapshots HQ's `data/` folder and the settings files into `~/northpole-backups` at 03:15, keeping the newest 14 (or as many as the `NORTHPOLE_KEEP` environment variable says), with `latest.tar.gz` beside them always pointing at the newest. Those protect against mistakes, but not against losing the card. `northpole-backup check` says how old the newest one is, and fails when it's over two days old. `bash setup.sh backup` adds just this to a Pi that's already set up.
- **On your PC, daily:** `.\deploy\backup.ps1 -PiHost you@np.local` copies the Pi's snapshots that the PC doesn't have yet into the backup folder, and tidies it: it keeps the last 7 days, the Sundays of the last 4 weeks, the 1st of each of the last 6 months, and always the newest 7, so a train packed away for the summer keeps its last week. `-Schedule` adds a Windows task that runs it at 08:00 and at each sign-in, catching up if the PC was off; if Windows wants administrator rights for the sign-in trigger, the task runs at 08:00 only. The task opens no window, not even a flash: `wscript.exe` starts the backup through `deploy/run-hidden.js`, which passes its exit code on to Task Scheduler. Before you reflash the card, run it by hand with `-Now`, which makes a fresh snapshot first, and stops with exit code 1 if the Pi can't make one. The folder is `Documents\NorthPole backups` unless the `NORTHPOLE_BACKUPS` environment variable names another (`-To` overrides both); a cloud-synced folder gives a copy away from the house as well.
- **Checking on it:** each run adds a few lines to `fetch.log` in the backup folder, and warns there when the newest snapshot is over 48 hours old. The task's Last Run Result in Task Scheduler says the same: 0 is fine, 0x2 means a copy failed, 0x3 means there's no recent snapshot. While the train is packed away, switch the task off in Task Scheduler, or it warns every day.
- **The secrets stay out:** snapshots never hold the Claude key or the PIN from `/etc/northpole/hq.env`. Keep those in your password manager, and keep the family's settings in `appsettings.json` rather than `hq.env`, so snapshots carry them.

To restore, after a fresh card or on a new Pi: publish and run `setup.sh` as usual, then

```powershell
.\deploy\restore.ps1 -PiHost you@np.local    # copies the newest snapshot over and prints the line below
```

`-Snapshot` names another snapshot file to copy instead, and `-From` another backup folder to look in.

```bash
sudo bash ~/northpole-setup/restore.sh ~/northpole-np-20261215-210000.tar.gz
```

`restore.sh` stops HQ and the signal box, sets aside what's there in `/var/backups`, unpacks the snapshot and starts them again. Put the key and the PIN back in `hq.env`, and every card works as before.
