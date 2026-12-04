[← Santa's Mail Train](../README.md)

# Deploying to the Raspberry Pi

The Pi's default hostname is `np`, which keeps the QR address short. Replace `you` below with the username you choose.

1. **Flash the card** with Raspberry Pi Imager: Raspberry Pi OS Lite (64-bit). In its OS customisation, set the hostname to `np`, your username and password, and your Wi-Fi, and turn on SSH. Name it now: the next steps copy to `np.local`.
2. **Check you can reach it**, and set up an SSH key so you aren't asked for a password on every copy:
   ```bash
   ssh-keygen -t ed25519
   ssh-copy-id you@np.local
   ```
   If `.local` names don't resolve (common in WSL and on some routers), use the Pi's IP address instead.
3. **Publish** from the repo. This builds both apps for `linux-arm64` and copies them, with the setup files, to the Pi:
   ```bash
   PI_HOST=you@np.local bash deploy/publish.sh
   ```
   On Windows, without WSL, the PowerShell twin does the same with the `ssh`, `scp` and `tar` that come with Windows:
   ```powershell
   .\deploy\publish.ps1 -PiHost you@np.local
   ```
4. **Wire the track** with the Pi switched off, as described in [Wiring the track](build.md#wiring-the-track).
5. **Run the setup.** It names the Pi `np`, whatever Imager set, and installs the .NET 10 runtime, Piper with a British voice, Santa's ears (openWakeWord and Whisper, for [Ask Santa](features.md#ask-santa)), libgpiod (the Pi 5 reaches its GPIO through it), BlueZ, the servo's PWM overlay, the four services, the nightly [backup](backups.md)'s service and timer, and the sudo rule behind the dashboard's **Reboot** and **Shut down**. Then add your secrets and your family, and reboot:
   ```bash
   ssh you@np.local
   cd ~/northpole-setup && bash setup.sh
   sudo nano /etc/northpole/hq.env            # ANTHROPIC_API_KEY and NorthPole__Elves__Pin
   nano /opt/northpole/hq/appsettings.json    # Family and Santa:FamilyLore
   sudo reboot
   ```
   Optionally drop a jingle at `/opt/northpole/hq/data/sounds/arrival.wav`.
6. **Connect the speakers.** Plug their USB sound card into a black USB port and set `Voice:SoundCard` to its id (see [Santa's speakers](#santas-speakers)). The dashboard's **Test Santa's voice** then has Santa say a line on them.
7. **Wake the train.** Put it at the mailbox and press the green button on the hub. The signal box keeps scanning until it finds it, and the dashboard then shows it Connected.
8. **Print the cards.** Open `http://np.local/elves`, enter your PIN, open **QR cards**, and press **Print the cards**.

Logs: `journalctl -u northpole-hq -u northpole-signalbox -u northpole-ears -f`.

## Updating

Run `publish.sh` (or `publish.ps1`) again, then on the Pi copy the new builds in and restart. The `--exclude` keeps your settings:

```bash
sudo rsync -a --exclude 'appsettings*.json' ~/northpole-hq/ /opt/northpole/hq/ && sudo systemctl restart northpole-hq
sudo rsync -a --exclude 'appsettings*.json' ~/northpole-signalbox/ /opt/northpole/signalbox/ && sudo systemctl restart northpole-signalbox
```

For a new version of Santa's ears, or to add them to a Pi set up before they existed, run `bash setup.sh ears` in `~/northpole-setup`.

Running `setup.sh` again also keeps your settings files, and never touches `data/`. It makes `hq.env` only when there's none, and `setup.sh hq` adds the broker's [LAN mode](safety.md#the-mqtt-broker) settings to it when they're missing. A setting that's new in an update uses its default until you add it. The dashboard's **Reboot** and **Shut down** need the sudo rule that `setup.sh` adds: if **Reboot** says HQ isn't allowed, run `setup.sh` once more.

## Santa's speakers

Small speakers on a USB sound card are the station speakers. Plug the card into one of the Pi's black USB 2.0 ports (a sound card gains nothing from the blue USB 3.0 ones), and the speakers' USB power into the other. Find the card's id, the name in brackets, and try it:

```bash
cat /proc/asound/cards      # for example:  2 [Audio          ]: USB-Audio - USB Audio
speaker-test -D plughw:CARD=Audio,DEV=0 -t wav -c 2 -l 1
```

Then set `"SoundCard": "Audio"` under `Voice` in `/opt/northpole/hq/appsettings.json`, with your card's id, and restart HQ (`sudo systemctl restart northpole-hq`).

The **Speakers** part of the dashboard's **Santa's voice and ears** drawer shows whether the card is plugged in and for how long, its name, what Santa is saying while he speaks, when he last spoke, and why the last try failed, if it did. Its volume slider sets the card's volume for letters, the train and the speaker test, which HQ keeps in `data/speaker.json` and sets again whenever the card is plugged back in. The idle surprises have a volume slider of their own. HQ can't see the speakers' own power or knob: if a test plays but nothing is heard, check those. A hiss or whine usually goes away with the speakers powered from a separate USB charger.

## Bluetooth on one Pi

The Pi 5's one radio carries the Wi-Fi and the link to the train's hub; Santa's voice goes over USB, so it never shares the radio. If the train drops its link or the hub is out of range, plug in a standard USB Bluetooth adapter and give it the train: set `Train:BluetoothAdapter` to `hci1`.

Next: [Using it](using.md)
