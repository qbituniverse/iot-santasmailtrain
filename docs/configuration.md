[← Santa's Mail Train](../README.md)

# Configuration

Each app reads JSON settings files next to it, then environment variables, and **the later source wins**:

1. `appsettings.json`
2. `appsettings.{Environment}.json`: `appsettings.Pi.json` on the signal box (its service sets `DOTNET_ENVIRONMENT=Pi`), `appsettings.Development.json` on your computer
3. user secrets (HQ, on your computer only)
4. environment variables, which on HQ include everything in `/etc/northpole/hq.env`

In an environment variable, each `:` becomes `__`: `NorthPole:Elves:Pin` is `NorthPole__Elves__Pin`.

Every value is one of three kinds:

- **Secret**: the Claude API key, the Scenario key and secret, the dashboard PIN, and the MQTT broker's username and password in [LAN mode](safety.md#the-mqtt-broker). They go in `/etc/northpole/hq.env`, which only root can read; in LAN mode the broker's are also in `ears.env` beside it and, on a second Pi, in its `signalbox.env`. Never commit them.
- **Private**: the children's names, ages and notes, the family lore, and HQ's `data/` folder (letters, drawings, voice files, card codes). Edit these on the Pi, not in your fork; `.gitignore` keeps `data/` out of git.
- **Plain**: everything else.

## Where each file lives

| File | Where | Holds | Kind |
|---|---|---|---|
| `hq.env` | `/etc/northpole/` | `ANTHROPIC_API_KEY`, `NorthPole__Elves__Pin`, for a cloud voice `NorthPole__Voice__Scenario__ApiKey` and `NorthPole__Voice__Scenario__ApiSecret`, for [IKEA smart lights](extras.md#ikea-smart-lights) the `NorthPole__House__…` settings, and in the broker's [LAN mode](safety.md#the-mqtt-broker) `NorthPole__Mqtt__Lan`, `NorthPole__Mqtt__Username` and `NorthPole__Mqtt__Password` | Secret |
| `ears.env` | `/etc/northpole/` | In LAN mode only: `NORTHPOLE_MQTT_USERNAME` and `NORTHPOLE_MQTT_PASSWORD`, the same as HQ's, for Santa's ears. `setup.sh hq` makes it; without it the ears connect with none | Secret |
| `signalbox.env` | `/etc/northpole/` on the signal box's Pi | Split across two Pis: `SignalBox__Mqtt__Username` and `SignalBox__Mqtt__Password`, the same as HQ's. `setup.sh signalbox` makes it | Secret |
| `appsettings.json` | `/opt/northpole/hq/` | The family, Santa, voice and speaker, the QR address | Private |
| `data/` | `/opt/northpole/hq/data/` | Every letter with Santa's reply and its gift ideas (`wishes.json`), the card codes (`family.json`), the drawings (`photos/`), Santa's voice files (`voice/`), his [recorded lines](extras.md#santas-recorded-lines) (`lines/`), your own music (`music/`), an arrival jingle (`sounds/arrival.wav`), the Elf Cipher's password and cards (`cipher.json`), the day's mailbox greetings (`greetings.json`) and its jokes, facts and riddles (`trivia.json`), the next quiz and the quizzes played (`quiz.json`), the calls to Scenario (`scenario-calls.json`), and the dashboard's choices: the volumes and the **Speakers** switch (`speaker.json`), the standby, low power, **Listen for the train** and the speed dials (`standby.json`), the idle surprises' switch, hours and town (`surprises.json`), sleep mode (`sleep.json`), the house lights (`house.json`) and the microphone (`ask-santa.json`), with the questions asked of Santa and his answers (`ask-santa-log.json`); and the secret behind the [child tags](safety.md#the-logs) in the logs (`log-tags.key`). Back it up; updates never touch it | Private |
| `/opt/northpole/ears/` | the Pi | Santa's ears: `ears.py`, its own Python in `venv/`, and its models (`hello_santa.onnx`, openWakeWord's two feature models, and Whisper's). Setup installs it | Plain |
| `appsettings.json` | `/opt/northpole/signalbox/` | Speeds, battery limit, sensors, pins, the station board, timings | Plain |
| `data/position.json` | `/opt/northpole/signalbox/` | Where the signal box last left the train: at the mailbox, at the North Pole, or somewhere on the line | Plain |
| `appsettings.Pi.json` | `/opt/northpole/signalbox/` | The broker address, `Train:Mode`, `Trackside:Mode`. It wins over `appsettings.json`, so change these three here | Plain |
| `*.service`, `*.timer` | `/etc/systemd/system/` | How systemd runs HQ, Piper, the signal box and Santa's ears, and the nightly [backup](backups.md) (`northpole-backup.service` and `.timer`). Setup installs them | Plain |
| `northpole-power` | `/etc/sudoers.d/` | Lets HQ, running as your user, run `systemctl reboot` and `systemctl poweroff`, and nothing else, for the dashboard's **Reboot** and **Shut down**. Setup installs it | Plain |

## `/etc/northpole/hq.env`

```bash
ANTHROPIC_API_KEY=put-your-key-here
NorthPole__Elves__Pin=pick-a-pin
```

One `KEY=value` per line, with no spaces around `=` and no `export`; `#` starts a comment. Setup creates the file with these placeholders, the PIN line behind a `#`. Put your Claude key in place of the first, take the `#` off the PIN line and pick a PIN of digits, up to 12: the dashboard's PIN box shows a number pad and takes 12 characters. After a change, run `sudo systemctl restart northpole-hq`.

## HQ settings (`appsettings.json`, under `NorthPole`)

| Key | Default | What it does | Kind |
|---|---|---|---|
| `Family` | Limelight and Quibble, and an Elf, as examples | **Must change.** One entry per child: `Id`, `Name`, `Age`, `AboutMe`. Use a lower-case `Id`, and don't change it after printing the cards: it ties the child to their card and their letters. `"UnlimitedWishes": true` makes a card for a grown-up's demos and tests, like the example Elf's: it works like a child's card, with as many wishes a day as you like. `"GrownUp": true` is for a grown-up who plays along with their own card: Santa knows they're a grown-up, and the Elf Cipher's puzzles aren't pitched at them. | Private |
| `Santa:FamilyLore` | an example | **Should change.** Your elves' names, pets and traditions, for Santa to mention. | Private |
| `Elves:Pin` | `1225` | **Must change.** The dashboard PIN; set it in `hq.env` instead. | Secret |
| `Elves:CountFrom` | `11-01` | The day (month-day) the letters page starts counting wishes and drawing its wish graph, so tries before the cards went out don't count. | Plain |
| `Santa:ApiKey` | empty | Leave empty on the Pi; the key goes in `hq.env`. | Secret |
| `Santa:Brain` | `Claude` | `Offline` for the template Santa, with no key. | Plain |
| `Santa:Model` | `claude-sonnet-5-5` | The Claude model. | Plain |
| `Santa:RememberWishes` | `5` | How many earlier letters Santa sees. | Plain |
| `Santa:Language` | `British English` | Santa's language; pick a matching Piper voice. | Plain |
| `WishesPerDay` | `1` | Wishes per child per day; the dashboard can grant extras. | Plain |
| `PresentsOn` | `ChristmasDay` | When your family opens its presents. `ChristmasEve` if the 24th is your big day, as it is for many families: the wish page, the station board and Santa then count down to Christmas Eve, and Santa never talks of presents on Christmas morning. | Plain |
| `Voice:Mode` | `Piper` | `Scenario` for [Santa's voice from the cloud](extras.md#santas-voice-from-the-cloud), with Piper as his fallback; `None` for text only. | Plain |
| `Voice:PiperUrl`, `Voice:PiperVoice` | `http://localhost:5000`, empty | Where Piper listens; must match `piper.service`. | Plain |
| `Voice:LengthScale` | `1.15` | Above 1 speaks more slowly. | Plain |
| `Voice:PlayOnStation`, `Voice:PlayCommand` | `true`, `aplay -q` | Whether and how Santa plays at the station. With `aplay` and a `SoundCard`, HQ adds the card itself. | Plain |
| `Voice:SoundCard` | empty | The USB sound card Santa's speakers hang on, by its ALSA id: the name in brackets in `/proc/asound/cards`, such as `Audio`. HQ plays Santa on it, watches that it's plugged in, and sets its volume from the dashboard. Empty plays on the Pi's default output, which is HDMI on a Pi 5. | Plain |
| `Voice:VolumeControl` | `PCM` | The card's volume control, as `amixer -c CARD scontrols` lists it. The dashboard's volume slider sets it, and HQ keeps the level in `data/speaker.json`. | Plain |
| `Voice:ArrivalSound` | `sounds/arrival.wav` | A jingle before Santa speaks, inside `data/`. A recorded arrival line plays instead, when there is one. | Plain |
| `Voice:Lines` | `lines` | The folder inside `data/` for [Santa's recorded lines](extras.md#santas-recorded-lines); empty for none. | Plain |
| `Voice:TrainLeadInSeconds` | `1` | How far into the train's sound its wheels turn, at every station. | Plain |
| `Voice:Scenario:ApiKey`, `Voice:Scenario:ApiSecret` | empty | Leave empty on the Pi; they go in `hq.env`. | Secret |
| `Voice:Scenario:ApiUrl` | `https://api.cloud.scenario.com/v1` | Scenario's API. | Plain |
| `Voice:Scenario:Model` | `model_heygen-voice-turbo` | The Scenario model Santa speaks with. It must take `text`, `audio` and `language`, and make WAV. | Plain |
| `Voice:Scenario:ReferenceAsset` | empty | The Scenario asset id of the clip whose voice Santa takes. Empty: the model's own voice. | Plain |
| `Voice:Scenario:ProjectId` | empty | The Scenario project the clip is in, if your key needs telling. | Plain |
| `Voice:Scenario:Language`, `Voice:Scenario:TimeoutSeconds` | `en`, `75` | The language code of Santa's words, and how long he waits for the cloud before Piper speaks instead. | Plain |
| `Voice:Scenario:Name` | `HeyGen` | What the dashboard calls the cloud voice, beside Piper. | Plain |
| `Voice:TrainSounds` | `sounds` | The folder, beside HQ, of the train's sounds on Santa's speakers during every run: `train-start.wav` as it sets off, `train-rolling.wav` until it reaches the station, then `train-stop.wav`. They also play for a pretend run and when the train comes to the mailbox for a letter. They're synthesised by `make-train-sounds.py`; empty switches them off. | Plain |
| `Surprises:From`, `Surprises:To` | `08:00`, `20:00` | The hours of the [idle surprises](features.md#idle-surprises), until they're set on the dashboard. | Plain |
| `Surprises:BoardMinMinutes`, `Surprises:BoardMaxMinutes` | `4`, `7` | How often a line comes up on the station board on its own, picked at random between the two. | Plain |
| `Surprises:SpeakMinMinutes`, `Surprises:SpeakMaxMinutes` | `20`, `40` | How often something plays on Santa's speakers. | Plain |
| `Surprises:QuietAfterMinutes` | `3` | How long the station stays quiet after a letter, a run or a test. | Plain |
| `Surprises:SongsBetween` | `true` | A carol or Christmas song halfway between two of the speakers' surprises. `false`: music only when the speakers' draw picks it. | Plain |
| `Surprises:Music` | `music` | The folder inside `data/` for your own music, as WAV files. | Plain |
| `Surprises:Weather:Enabled` | `true` | Santa's weather report, from Open-Meteo. | Plain |
| `Surprises:Weather:HomeName`, `HomeLatitude`, `HomeLongitude` | empty | A home for the weather report, for when no town is typed on the dashboard: what Santa calls it, and its coordinates in decimal degrees. Empty: the North Pole only. | Private |
| `Sleep:From`, `Sleep:To` | `21:00`, `07:00` | [Sleep mode](features.md#sleep-mode)'s hours, until they're set on the dashboard, where it's switched on. | Plain |
| `AskSanta:From`, `AskSanta:To` | `08:00`, `20:00` | When Santa listens for "Hello Santa" ([Ask Santa](features.md#ask-santa)), until the hours are set on the dashboard, where the microphone is switched on. | Plain |
| `AskSanta:QuestionsPerDay` | `100` | The most questions Santa answers in a day, all chats together. | Plain |
| `AskSanta:MicCard` | empty | The microphone's sound card, by its ALSA id. Empty: the speakers' card (`Voice:SoundCard`). | Plain |
| `AskSanta:WakeThreshold` | `0.1` | How sure the wake word model must be, 0 to 1. Higher if Santa wakes by mistake, lower if he doesn't hear you. The ears log each near miss with its score, to set it by. | Plain |
| `AskSanta:FirstWaitSeconds`, `FollowUpSeconds`, `QuestionSeconds` | `6`, `8`, `12` | How long Santa waits for a question after the chime, and after each answer, and the longest a question may run. | Plain |
| `AskSanta:KeepDays` | `30` | How long the dashboard keeps the questions and answers. | Plain |
| `Quiz:Rounds`, `Quiz:QuestionsPerRound` | `3`, `4` | How many rounds [Santa's quiz](features.md#santas-quiz) has, taking turns: Christmas and winter, the sound round, "Who am I?". Each round also ends with a bonus question. | Plain |
| `Quiz:PerDay` | `5` | The most quizzes in a day. | Plain |
| `Quiz:AnswerSeconds`, `Quiz:LongestAnswerSeconds` | `8`, `8` | After the bells, how long Santa waits for an answer to start, and the longest it may run. | Plain |
| `Quiz:SongSeconds` | `15` | How much of each carol the sound round plays. | Plain |
| `Quiz:Laps` | `true` | The train's lap between rounds and its victory lap. `false`: the quiz goes straight on. | Plain |
| `Quiz:KeepDays` | `30` | How long the dashboard keeps the quizzes played. | Plain |
| `House:Hub`, `House:Token`, `House:CertificateSha256` | empty | The IKEA DIRIGERA hub's address, the token from pairing and the fingerprint of the hub's certificate (see [IKEA smart lights](extras.md#ikea-smart-lights)). Put all three in `hq.env`. Empty: the house never joins in. | Secret |
| `House:RestoreAfterSeconds` | `60` | How long after the train is home the lamps and plugs go back to how they were. | Plain |
| `House:SantaLevel`, `House:SantaKelvin` | `40`, `2700` | While Santa speaks, the lamps that are on dim to this level and this warm white. | Plain |
| `House:ChatColourMinutes` | `30` | How long Ask Santa's colours stay. | Plain |
| `Qr:BaseUrl` | `http://np.local` | The address in every QR code. Change it before printing, only if phones can't reach `np.local`. | Plain |
| `Qr:BaseplateStuds` | `32` | The baseplate size for the LEGO plan. | Plain |
| `Qr:LegoPlans` | `false` | Whether the QR cards page also draws each card's LEGO build plan and parts list. | Plain |
| `Cipher:Enabled` | `false` | The Elf Cipher, the train's Advent puzzle. Off, no card comes and nothing links to it or mentions it: not the wish page, the board, the idle surprises or the dashboard's menu, and the post office has no morning shift. Its page still opens by its address, `/cipher.html`, and the cards and password stay saved there. | Plain |
| `Cipher:FirstDay`, `Cipher:Days` | `12-01`, `24` | The Elf Cipher's first day, as month-day, and how many daily cards, which is also the most letters the password can have. The cards win its letters in a jumbled order, the same for the same password, and the Elf Cipher page shows which letter each card wins. | Plain |
| `Cipher:MailUntil`, `Cipher:EveningFrom` | `12-06`, `16:00` | The last day for letters to Santa, and the time the post office opens on the days with both the cipher and the mail. Empty for letters all season, or all day. The Elf's card (`UnlimitedWishes`) posts whatever the hour. | Plain |
| `Cipher:MorningFrom`, `Cipher:Bedtime` | `06:00`, `20:00` | When each day's card waits at the North Pole, and when the elves crack a card still unsolved (the bedtime after it arrived). | Plain |
| `Mqtt:EmbeddedBroker`, `Mqtt:Host`, `Mqtt:Port` | `true`, `localhost`, `1883` | HQ runs the broker, listening on the Pi itself (127.0.0.1 and ::1); see [The MQTT broker](safety.md#the-mqtt-broker). With `EmbeddedBroker` set to `false`, HQ uses another broker, at `Host`. | Plain |
| `Mqtt:Lan` | `false` | LAN mode: the broker listens on every address, for a signal box on a second Pi or a digital twin, and only with a username and password. HQ won't start the broker in LAN mode without them. | Plain |
| `Mqtt:Username`, `Mqtt:Password` | empty | The broker's username and password. Set, the broker refuses any client without them, in either mode, and HQ uses them too. Put them in `hq.env`. | Secret |
| `DataDirectory` | `data` | Where letters, drawings and voices are kept. | Plain |
| `Urls` (top level) | `http://0.0.0.0:80` | Port 80 keeps the QR address short. Plain HTTP, on the home Wi-Fi only; see [Safety](safety.md). | Plain |

## Signal box settings (under `SignalBox`)

The signal box's only secret is the broker's password when it runs on a [second Pi](extras.md#splitting-across-two-pis). Its defaults match the wiring above.

| Key | Default | What it does |
|---|---|---|
| `Mqtt:Host`, `Mqtt:Port`, `Mqtt:ClientId` | `localhost` (from `appsettings.Pi.json`), `1883`, `signalbox` | HQ's broker, on the same Pi. Only a [split across two Pis](extras.md#splitting-across-two-pis) changes it. |
| `Mqtt:Username`, `Mqtt:Password` | empty | The broker's username and password in LAN mode, for a split. They go in `/etc/northpole/signalbox.env`, as `SignalBox__Mqtt__Username` and `SignalBox__Mqtt__Password`. |
| `Train:Mode` | `BlueZ` (from `appsettings.Pi.json`) | `BlueZ` (Linux Bluetooth), `PoweredUp` (SharpBrick with a BlueGiga BLED112 dongle) or `Simulated`. |
| `Train:BluetoothAdapter`, `Train:BlueGigaPort` | `hci0`, `/dev/ttyACM0` | Which radio: `hci1` for a USB adapter. |
| `Train:MotorPort`, `Train:LightPort`, `Train:ReverseDirection` | `0`, `1`, `false` | The hub's ports (A = 0); flip the direction if the train drives backwards. |
| `Train:CruiseSpeed`, `Train:ApproachSpeed`, `Train:MaxSpeed` | `20`, `25`, `70` | Speeds in percent; `MaxSpeed` caps whatever is asked for. The dashboard's run speed dial replaces `CruiseSpeed` once HQ is up, and the approach is never faster than the run speed. |
| `Train:ResetSpeed`, `Run:ResetTimeoutSeconds` | `50`, `300` | How fast **Reset train**, and the train coming round to the mailbox before a run, go back to the mailbox, and how long they look for it. The dashboard's reset speed dial replaces `ResetSpeed` once HQ is up. For **Reset train**, a train already at the mailbox stays put, unless you send it round anyway; before a letter it always goes: its magnet is past the contact, so it goes the whole loop. Before a test run or an Elf Cipher card it comes round only when the Pi doesn't know it's at the mailbox. Keep the timeout above a slow lap. |
| `Run:AfterFetchSeconds` | `4` | Once the train has come round to the mailbox for a letter, it stands this long before the letter loads, so its stopping sound is over before Santa's greeting. |
| `Run:PretendLegSeconds` | `5` | How long each leg of a pretend run takes, while the train stays put. |
| `Run:MaxWaitAtMailboxSeconds`, `Run:MaxWaitForGoAheadSeconds` | `30`, `15` | The train waits at the mailbox for the elves' greeting to end, and at every station for HQ's go-ahead (a second into the train's sound); without word from HQ it goes after this long. |
| `Train:LowBatteryPercent` | `15` | Below this, the train stays put: letters go as pretend runs, and test runs and spins are refused. |
| `Train:IdleMinutes` | `5` | Standby: with nothing happening this long, the hub is switched off to save its batteries, and its green button brings it back. The dashboard's slider overrides it; 0 never. |
| `Train:LowPowerMinutes` | `3` | Low power: with the train standing and nothing happening this long, its headlights and the hub's status light go off while it stays connected, until something happens. The dashboard's slider and switches override it; 0 never. |
| `Trackside:Mode` | `Gpio` (from `appsettings.Pi.json`) | `Gpio` or `Simulated`. |
| `Trackside:SimulatedTravelSeconds` | `6` | In simulation, how long the pretend train takes between stations. |
| `Trackside:NorthPoleSensor` | `Kind: Ultrasonic`, `Pin: 27`, `TriggerPin: 22`, `DetectWithinCm: 8` | The North Pole sensor. `Pin` is the sensor's output, an HC-SR04's Echo; `TriggerPin` is an HC-SR04's Trig. |
| `Trackside:HomeSensor` | `Kind: Magnet`, `Pin: 17`, `ActiveLow: true` | The mailbox sensor. |
| `Trackside:RedLedPin`, `Trackside:GreenLedPin` | `23`, `24` | The signal. |
| `Trackside:ServoEnabled`, `ServoPwmChip`, `ServoPwmChannel`, `FlagDownDuty`, `FlagUpDuty` | `true`, `-1`, `-1`, `0.05`, `0.10` | The mailbox flag, raised 90°: an SG90 turns about 90° for each extra millisecond of pulse, and 0.05 to 0.10 is 1 ms to 2 ms. Chip and channel `-1` find GPIO18's hardware PWM for the board: channel 2 of the RP1 PWM block on a Pi 5, channel 0 on a Pi 4. Tune the duties to your flag. |
| `Trackside:Board` | `Enabled: true`, RS 5, E 6, D4–D7 13, 19, 26, 21 | The station board. |
| `Run:LoadingSeconds`, `ArrivalTimeoutSeconds`, `MaxWaitAtNorthPoleSeconds`, `StatePublishSeconds` | `3`, `60`, `90`, `10` | The run's timings. |

After editing a JSON file, check it, because a stray comma stops the app starting:

```bash
python3 -m json.tool /opt/northpole/hq/appsettings.json > /dev/null && echo OK
```
