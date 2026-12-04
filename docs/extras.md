[← Santa's Mail Train](../README.md)

# Extras

## Splitting across two Pis

If Santa should speak far from the track, the signal box can run on a second Pi beside the track (a Pi 4 works), with HQ's Pi 5 at the North Pole:

1. Flash the second Pi as above, named, for example, `signalbox`.
2. Publish to both: `PI_HOST=you@np.local SIGNAL_HOST=you@signalbox.local bash deploy/publish.sh`. `HQ_HOST` works in place of `PI_HOST`.
3. Run `bash setup.sh hq` on the Pi 5, and `bash setup.sh signalbox` on the second Pi. That sets the signal box's broker address to `np.local`, in its `appsettings.Pi.json`; use HQ's IP address there if `np.local` doesn't resolve.
4. **The broker's password.** `setup.sh hq` opens HQ's broker to the network in [LAN mode](safety.md#the-mqtt-broker), with a username and a long random password it makes once and keeps in `/etc/northpole/hq.env` (and gives Santa's ears, in `ears.env`). Copy it to the signal box: read it on the Pi 5 with `sudo grep Mqtt__Password /etc/northpole/hq.env`, put it in `/etc/northpole/signalbox.env` on the second Pi as `SignalBox__Mqtt__Password`, and `sudo systemctl restart northpole-signalbox`.

The safety rules work the same: if the signal box loses HQ, the train brakes.

## Santa's voice from the cloud

Piper is free and works offline. For a livelier Santa, HQ can have each reply spoken by a voice-cloning model on [Scenario](https://www.scenario.com/), in the voice of a clip you give it:

1. Upload a clip of the voice to your Scenario project: one speaker, clean, with no music or echo, under three minutes. Note its asset id.
2. Make a project API key in Scenario. A custom role with **Run** on Models and **Write** on Assets is enough; it needs no Delete. Add its key and secret to `/etc/northpole/hq.env` as `NorthPole__Voice__Scenario__ApiKey` and `NorthPole__Voice__Scenario__ApiSecret`.
3. In HQ's `appsettings.json`, set `Voice:Mode` to `Scenario` and `Voice:Scenario:ReferenceAsset` to the clip's id, then restart HQ.

Each reply is a paid job: HeyGen Voice Turbo, the default model, costs about one Scenario credit and takes about half a minute, while the train travels. Santa's words, with the child's name, go to Scenario and the model's maker. Whenever the cloud fails or takes too long, Piper speaks instead, and the elves' greetings at the mailbox always use Piper. The dashboard's speaker test speaks the way Santa does, so each test costs a credit too.

The dashboard's **Costs** drawer counts his calls to Scenario and the credits Scenario charged for them, in `data/scenario-calls.json`, which keeps no words.

## IKEA smart lights

For [the house joins in](features.md#the-house-joins-in), HQ needs the IKEA DIRIGERA hub's address, a token and the hub's certificate fingerprint:

1. Give the hub a fixed address in your router (a DHCP reservation), say `192.168.1.20`.
2. On the Pi, pair with the hub: run `python3 /opt/northpole/hq/House/pair.py 192.168.1.20`, and press the action button on the bottom of the hub when it asks. It waits up to 10 minutes. It prints the certificate's fingerprint, saves the token to `~/northpole-dirigera/token` without printing it, and lists the hub's lamps and plugs, into `~/northpole-dirigera/devices.json` too. Run again, it skips the pairing and lists them afresh; with `--check` after the address, it only prints the fingerprint.
3. Add the three settings to `/etc/northpole/hq.env`, the token straight from its file:

   ```bash
   { echo NorthPole__House__Hub=192.168.1.20
     echo NorthPole__House__CertificateSha256=<the fingerprint pair.py printed>
     printf 'NorthPole__House__Token=%s\n' "$(cat ~/northpole-dirigera/token)"
   } | sudo tee -a /etc/northpole/hq.env >/dev/null
   sudo systemctl restart northpole-hq
   ```

4. In the dashboard's **House lights** drawer, switch **Allowed** on for the lamps and plugs to use, and choose what each does on a run.

HQ only talks to the hub whose certificate matches the fingerprint. If the hub's certificate ever changes, the drawer says so and shows the new fingerprint. The API is the hub's local one, which IKEA doesn't document, so a hub update could change it.

## Santa's recorded lines

Some of Santa's lines are the same every time, so they can be recorded once, in any voice you like, even one the Pi can't make, while Piper keeps speaking his replies. Put them in `data/lines/` as WAV files with these names; each one there plays in its place, and one that isn't is simply left out:

| File | When it plays |
|---|---|
| `greeting*.wav` (one or more) | At the mailbox as the train takes a letter, one a day in turn, for everyone. Instead of the elves' greeting, which then isn't written or spoken. |
| `arrival.wav` | At the North Pole when the train arrives, just before Santa's reply. Instead of `Voice:ArrivalSound`. |
| `arrival-rudolph.wav` | The same, when Rudolph brings the letter because the train is asleep or snowed in. |
| `home.wav` | Back at the mailbox, after the train's stopping sound, when it brought a letter. |
| `speaker-test.wav` | The dashboard's **Test Santa's voice** with the box left empty. Typed words still go to Piper. |
| `<id>.wav`, listed in `lines.json` | Every other line Santa says word for word the same each time: the quiet-reply lines at the station, Ask Santa's goodbyes and apologies, the quiz's fixed lines, and the idle surprises' lines. |

The lines in the last row, with their ids and exact words, are in [`FixedLines.cs`](../src/NorthPole.Hq/Santa/FixedLines.cs). `lines.json`, next to the WAVs, maps each id to the words its recording was made from:

```json
{ "quiz-welcome": "Ho ho ho! Welcome to Santa's quiz! ...", "surprise-spin": "All aboard! The mail train is off for a little spin." }
```

A recording plays only while those words are still the line's words in the code, matched whole, so a sentence never changes voice halfway. A line with no recording, or one whose words have changed since, is spoken by Piper as before, and the log names its id once a run. At start-up the log says how many fixed lines play from recordings. Anything with a name, a number from a long list, a hint, an answer or Claude's words in it stays with Piper.

To replace a recording, or to record a line that has changed, save the new take over `<id>.wav` and put the words it was made from in `lines.json`. It plays from then on, without a restart.

Keep them mono WAV at the loudness of Piper's speech, so the speakers' volume suits both. Recordings are never deleted after playing. The backup takes `data/` with them.

## Santa in another language

Set `Santa:Language` (for example, "Polish"), download a matching [Piper voice](https://github.com/rhasspy/piper/blob/master/VOICES.md), and change the voice name in `piper.service`.
