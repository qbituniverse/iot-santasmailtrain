# Santa's Mail Train

A Christmas build for families: a LEGO train carries each child's letter to the North Pole, and Santa writes back.

A child scans their own QR card, printed or **built from LEGO tiles**, and a wish page opens on a phone. They write today's wish, and can add a photo of a drawing. While a LEGO City train carries the letter from a mailbox to the North Pole station, Claude reads it as Santa. When the train arrives, Santa's reply is spoken from a speaker at the station and appears on the phone. Grown-ups get a PIN-protected dashboard with every letter, a shopping list that builds itself, and a gentle heads-up if a letter sounds worried or sad. Between letters, the station can keep itself busy with idle surprises: a carol, a joke, the weather at the North Pole, or the train out for a spin.

**The project's page:** [santasmailtrain.qbituniverse.com](https://santasmailtrain.qbituniverse.com/), the story in pictures, without the code.

<table>
  <tr>
    <th>The wish page</th>
    <th>Santa's answer</th>
  </tr>
  <tr>
    <td align="center"><img src="docs/kid-compose.png" width="280" alt="The wish page on a phone: a child writing today's wish to Santa, with Add a drawing and Send to the North Pole"></td>
    <td align="center"><img src="docs/kid-answered.png" width="280" alt="Santa's answer on a phone: the letter's journey from the mailbox to the North Pole, then Santa's reply"></td>
  </tr>
  <tr>
    <th>Letters &amp; shopping list</th>
    <th>The workshop</th>
  </tr>
  <tr>
    <td><img src="docs/elves-letters.png" alt="The grown-ups' Letters &amp; shopping list: this December's wishes per child, each letter with Santa's reply, and the shopping list"></td>
    <td><img src="docs/elves-workshop.png" alt="The grown-ups' dashboard, the elves' workshop: the train, sleep, surprises, Santa's voice and ears, the day's costs and the Pi at a glance"></td>
  </tr>
</table>

*Screenshots from the laptop simulation, with the offline Santa and the sample family.*

## How it works

```
 phone ──Wi-Fi──▶ Raspberry Pi 5
                  ├─ HQ ──────────── MQTT on localhost ──▶ signal box ──Bluetooth──▶ LEGO hub in the train
                  │  web pages, QR + LEGO plans            │  station sensors, mailbox-flag servo,
                  │  Claude (Santa's brain)                │  red/green signal, 16x2 station board,
                  │  Piper (Santa's voice) ──▶ speaker     │  safety interlock
                  │  embedded MQTT broker                  └──GPIO──▶ the track
                  └─ ears ◀── microphone: "Hello Santa", Whisper speech to text (only the words go to HQ)
```

One Raspberry Pi 5 beside the track runs two services that talk MQTT to each other. **HQ** serves the pages, asks Claude to write Santa's reply, speaks it with [Piper](https://github.com/rhasspy/piper), and runs the MQTT broker. The **signal box** drives the train over Bluetooth, reads the station sensors, and works the mailbox flag, the signal lights and the station board. Keeping them apart puts the train's safety rules in a process of their own: if HQ stops, the train brakes. They can also [run on two Pis](docs/extras.md#splitting-across-two-pis).

| Project | Runs on | Does |
|---|---|---|
| `NorthPole.Contracts` | Pi 5 | MQTT topics and message records. No dependencies, so other clients (a Unity twin, say) can reuse the files. |
| `NorthPole.Messaging` | Pi 5 | A small MQTTnet wrapper: typed publish/subscribe, auto-reconnect, and an optional embedded broker. |
| `NorthPole.Hq` | Pi 5 | ASP.NET Core: the children's pages, the parents' dashboard, QR cards and LEGO plans, Claude, Piper, JSON storage. |
| `NorthPole.SignalBox` | Pi 5 | A worker service: drives the train, reads the sensors, moves the servo, shows each run on the station board, and enforces speed limits and timeouts. |
| `deploy/` | your computer, then the Pi | `publish.sh` (or `publish.ps1` on Windows) builds both apps and copies them over SSH; `pi/setup.sh` and the systemd units set up the Pi; `backup.ps1`, `restore.ps1` and `pi/backup.sh` keep the Pi's own data safe. |
| `deploy/pi/ears/` | Pi 5 | Santa's ears for [Ask Santa](docs/features.md#ask-santa), in Python: the "Hello Santa" wake word ([openWakeWord](https://github.com/dscripka/openWakeWord)) and speech to text ([faster-whisper](https://github.com/SYSTRAN/faster-whisper)), as the `northpole-ears` service. |

## Try it on your computer first

No hardware and no API key needed:

```bash
dotnet run --project src/NorthPole.Hq          # opens http://localhost:8080/elves (PIN 1225)
dotnet run --project src/NorthPole.SignalBox   # in a second terminal: a simulated train and track
```

Both run in simulation: the offline Santa, no voice, and a pretend train that takes 6 seconds between stations. In the dashboard, open **QR cards** and type the address printed on a child's card into your browser.

To try [Ask Santa](docs/features.md#ask-santa) without a microphone, run Santa's ears in a third terminal, where you type instead of speaking. They need Python with `paho-mqtt` (`pip install paho-mqtt`):

```bash
python deploy/pi/ears/ears.py --keyboard     # type "wake" to say Hello Santa, or a question while Santa listens
```

To try the real Claude, give HQ your key and run the "Laptop with real Claude" launch profile:

```bash
dotnet user-secrets set "NorthPole:Santa:ApiKey" "sk-ant-…" --project src/NorthPole.Hq
dotnet run --project src/NorthPole.Hq --launch-profile "Laptop with real Claude"
```

User secrets live in your user profile, outside the repo. Setting `ANTHROPIC_API_KEY` in your environment works too.

## <a id="wiring-the-track"></a>Build your own, step by step

1. Try it on your computer, with no hardware: [Try it on your computer first](#try-it-on-your-computer-first).
2. Get the parts, the tools and the accounts: [What you need](docs/build.md#what-you-need).
3. Flash the Pi's card and reach the Pi over SSH: [Deploying to the Raspberry Pi](docs/install.md), steps 1 and 2.
4. Wire the track a part at a time, with bench mode: [Wiring the track](docs/build.md#wiring-the-track) and [Testing one part at a time](docs/build.md#testing-one-part-at-a-time).
5. Publish the apps and run the setup, with your secrets and your family: [Deploying](docs/install.md), steps 3 and 5, and [Configuration](docs/configuration.md).
6. Connect the speakers, wake the train and print the cards: [Deploying](docs/install.md), steps 6 to 8, and [Santa's speakers](docs/install.md#santas-speakers).
7. Send the first letter: [For the children](docs/using.md#for-the-children).
8. Set up the backups: [Backups](docs/backups.md).
9. Add extras if you like, such as Santa's voice from the cloud or IKEA smart lights: [Extras](docs/extras.md).

## The rest of the guide

| Page | What's there |
|---|---|
| [Building the track](docs/build.md) | The parts, the wiring, the sensors, the station board, and testing one part at a time |
| [Deploying to the Raspberry Pi](docs/install.md) | Setting up the Pi, updating it, Santa's speakers and Bluetooth |
| [Using it](docs/using.md) | For the children, for grown-ups with the dashboard's drawers, and a day and a night |
| [What it does](docs/features.md) | The journey of one wish, Santa's rules, LEGO QR codes, the Elf Cipher, the idle surprises, Ask Santa, Santa's quiz, the house joining in, and sleep mode |
| [Extras](docs/extras.md) | Two Pis, Santa's voice from the cloud, IKEA smart lights, Santa's recorded lines, and Santa in another language |
| [Configuration](docs/configuration.md) | Where each file lives, and every HQ and signal box setting |
| [Backups](docs/backups.md) | Nightly snapshots on the Pi, copies on your PC, and restoring them |
| [Safety](docs/safety.md) | What the signal box enforces, the MQTT broker, the logs, and plain HTTP at home |
| [Troubleshooting](docs/troubleshooting.md) | Symptoms, likely causes and what to do |

## Making it your own

- **Your family's world.** `Santa:FamilyLore` is the easiest way to make Santa feel real: elf names, pets, traditions.
- **Another train or layout.** Set the hub ports and speeds in the signal box settings, and move the sensors to your stations.
- **Different sensors.** Each station takes a magnetic contact, an IR module or an HC-SR04, or none at the mailbox.
- **Santa's personality.** Edit the prompt in `src/NorthPole.Hq/Santa/SantaPrompt.cs`.
- **The cipher's puzzles.** The head elf's brief for Claude, and the kinds of card, are in `src/NorthPole.Hq/Cipher/CipherWriter.cs`.
- **A digital twin.** Subscribe to `northpole/#` on port 1883 and mirror the train, in Unity or anything else; `NorthPole.Contracts` has no dependencies, so its files copy straight in. From another machine, switch the broker to [LAN mode](docs/safety.md#the-mqtt-broker) and connect with its username and password.
- **Your own music.** WAV files in `data/music/` take turns with the music-box carols in the idle surprises.
- **A keepsake.** Every letter is in `data/wishes.json`, ready to print after Christmas.

## Project status

Santa's Mail Train runs on its real hardware, and has since November 2026: a Raspberry Pi 5 driving a LEGO City train over Bluetooth, with the station sensors, the mailbox flag, the signal lights, the station board, the speakers and the microphone. The whole system also runs end to end in simulation on a computer, as in [Try it on your computer first](#try-it-on-your-computer-first).

It was built for one layout and one set of parts, so expect some tuning on yours, and please open an issue if something doesn't work.

## Contributing

Issues and pull requests are welcome: a fix for your setup, a better LEGO build, Santa in another language, or a question about any of it.

The code arrives here as releases, each one a single commit and a tag. A pull request merged here is carried into the next release, so nothing is lost when one comes. There's no contributor licence agreement: by opening a pull request, you agree that your work is shared under the project's MIT licence.

## License

Everything here is [MIT](LICENSE), except the wake-word model `deploy/pi/ears/models/hello_santa.onnx`, which is [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/) because its training data carries that licence. Use it only in non-commercial projects, or train your own (see [Ask Santa](docs/features.md#ask-santa)). The stamp icon, `src/NorthPole.Hq/icons/stamp.png`, was generated for this project with [Scenario](https://www.scenario.com/) and is shared under the project's MIT licence, like the rest.

LEGO® is a trademark of the LEGO Group, which does not sponsor, authorise or endorse this project. Claude is a trademark of Anthropic. Santa's voice comes from [Piper](https://github.com/rhasspy/piper) and its voice models, which have their own licences.
