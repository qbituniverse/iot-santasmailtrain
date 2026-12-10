[← Santa's Mail Train](../README.md)

# Building the track

## What you need

### Hardware

| Item | Notes |
|---|---|
| LEGO City train with a Powered Up hub (88009) | Built and set up for 60337 Express Passenger Train: motor on port A, lights on port B. Other Powered Up trains should work; set the ports in the configuration. The train only runs forwards, so put the mailbox and the North Pole on opposite sides of a loop. |
| Raspberry Pi 5, 4 GB or more | Runs everything. Put it beside the track by the mailbox, since the sensors, servo, LEDs and station board are wired to it. Use the official 27 W supply. Its built-in Bluetooth drives the hub. |
| microSD card, 32 GB or more | 64-bit Raspberry Pi OS (Bookworm or later), Lite recommended. |
| Speakers at the North Pole | The Pi 5 has no headphone jack: small speakers on a USB sound card, in one of the Pi's black USB 2.0 ports (see [Santa's speakers](install.md#santas-speakers)). |
| A microphone | Optional, for [Ask Santa](features.md#ask-santa): a desk microphone with a 3.5 mm plug in the speakers' USB sound card, if it has a mic input, or a USB microphone. An omnidirectional one, near the station, hears a child a metre or two away. |
| IKEA DIRIGERA hub, with IKEA smart lamps or plugs | Optional, for [the house joins in](features.md#the-house-joins-in). |
| Standard USB Bluetooth adapter | Optional: only if the built-in radio's link to the train is weak (see [Bluetooth on one Pi](install.md#bluetooth-on-one-pi)). |
| HC-SR04 ultrasonic sensor, plus 1 kΩ and 2 kΩ resistors | The North Pole sensor. The resistors protect the Pi from its 5 V Echo pin. IR obstacle modules (FC-51, TCRT5000) also work. |
| Magnetic door contact (reed switch) and magnet | The mailbox sensor; the magnet rides on the locomotive. |
| SG90 micro servo | Raises the mailbox flag. |
| Red and green 5 mm LEDs, 2 × 220 Ω | The signal. |
| 16x2 character LCD with an HD44780-compatible controller (such as the JHD162A), a 10 kΩ trimmer and a 220 Ω resistor | Optional: the station board. 5 V. |
| Breadboard and jumper wires | Long enough to reach both stations from the Pi. |

### Software and accounts

- The **.NET 10 SDK** on your computer, to build and to run the simulation.
- **ssh** to deploy. On Windows, use `deploy\publish.ps1`, which needs only the `ssh`, `scp` and `tar` that come with Windows. `deploy/publish.sh` needs bash and rsync too: Linux, macOS, or a WSL distribution with rsync installed.
- A **Claude API key** from the [Claude Console](https://console.anthropic.com/), with some credit. Optional: without one, the offline Santa answers.
- Optional: a **Scenario API key** from [Scenario](https://www.scenario.com/), with some credits, for [Santa's voice from the cloud](extras.md#santas-voice-from-the-cloud).
- A **Wi-Fi network** that the Pi and the phones join, with internet for Claude and, for the idle surprises, the weather from [Open-Meteo](https://open-meteo.com/) (free, no account).

## Wiring the track

Everything at the track wires to the Pi 5's 40-pin header (the same pins on a Pi 4). BCM pin numbers; every one is configurable. Physical pin 1 is the square pad.

| Part | Pin | Physical pin |
|---|---|---|
| North Pole HC-SR04 Trig | GPIO22 | 15 |
| North Pole HC-SR04 Echo, through 1 kΩ (and 2 kΩ from GPIO27 to GND) | GPIO27 | 13 |
| North Pole HC-SR04 Vcc / Gnd | 5 V rail / GND | 4 / 20 |
| Mailbox magnetic contact, one wire / the other | GPIO17 / GND | 11 / 9 |
| Red LED, through 220 Ω | GPIO23 | 16 |
| Green LED, through 220 Ω | GPIO24 | 18 |
| LED cathodes | GND | 14 |
| Servo signal (orange) | GPIO18 (PWM0) | 12 |
| Servo power (red / brown) | 5 V / GND | 2 / 6 |
| Station board RS / E (LCD pins 4 / 6) | GPIO5 / GPIO6 | 29 / 31 |
| Station board D4 / D5 / D6 / D7 (LCD pins 11 to 14) | GPIO13 / GPIO19 / GPIO26 / GPIO21 | 33 / 35 / 37 / 40 |
| Station board VSS, RW, backlight K (LCD pins 1, 5, 16) | GND | 39 |
| Station board VDD, and backlight A through 220 Ω (LCD pins 2, 15) | 5 V rail | 4 |

Pin 4 feeds a 5 V rail on the breadboard, shared by the HC-SR04 and the LCD. The LCD's contrast pin (3) goes to the trimmer's middle leg, with its outer legs on 5 V and ground; its D0 to D3 (pins 7 to 10) stay unconnected.

> **Two pins need care.** The **HC-SR04's Echo outputs 5 V**, which can damage a Pi pin: the 1 kΩ / 2 kΩ divider brings it down to about 3.3 V. **The LCD's RW pin must go to ground**, which keeps it in write mode, so its 5 V never reaches the Pi. Everything else is safe on the Pi's 3.3 V.

Switch the Pi off before wiring, and check with a multimeter before powering on: no short between 5 V and ground, and the resistors where they should be. If the Pi resets when the servo moves, give the servo its own 5 V supply and join the grounds.

### Placing the sensors

Each station's sensor is set in `Trackside:NorthPoleSensor` and `Trackside:HomeSensor`, with a `Kind` of `Magnet`, `Infrared`, `Ultrasonic` or `None`:

- **Magnet** (reed or Hall switch): fix the contact beside the track and the magnet on the side of the locomotive, within about 1.5 cm as it passes. Its first pulse counts. Most contacts close near the magnet, which is what `ActiveLow: true` expects; if yours reads the other way round, set it to `false`.
- **Ultrasonic** (HC-SR04): beside the track at coach height, aimed across the rails at open space, with nothing within about 30 cm beyond. Two close echoes in a row count as the train, so a stray echo doesn't.
- **Infrared** (FC-51, TCRT5000): powered from 3.3 V; it must still see the train after 30 ms, which ignores flickers.
- **None**: only for the mailbox. The train then parks at the North Pole.

Put each sensor a little *before* its platform. When it trips, the train slows to `ApproachSpeed`, then brakes; tune the speeds and positions together until it stops at the platform.

### The station board

An optional 16x2 LCD by the mailbox, like a departure board. Anyone in the room can read it, so it shows a first name and where the letter is, never what the letter says.

| When | Top line | Bottom line |
|---|---|---|
| Waiting | `North Pole Mail` + a tree | takes turns: `Scan your card!`, `22 sleeps to go` (to the day you open presents, `PresentsOn`), `Train ready 87%` |
| Fetching the train | `Quibble's letter` | `Train coming...` |
| The train pulls in | `Quibble's letter` | `Train is here!` |
| Loading | `Quibble's letter` | `Loading the post` |
| On the way | `Quibble's letter` | a little train running along to the tree |
| At the North Pole | `Quibble's letter` | `Santa's reading!` |
| Going home | `Letter delivered` | the train running along |
| A run failed | `Train stopped` | `Grown-up needed` (until the next run) |
| A test run | `Test run` | as for a letter, but `At North Pole` at the North Pole; going home, the top line says `Test run: home` |
| Fetching an Elf Cipher card | `Cipher 05` (two cards: `Cipher 05+06`) | `Train coming...`, `Train is here!`, `Off to fetch it`, the train running along to the tree, `Elves packing it`, then the train coming home |
| The card is home | `Cipher 05` | `has arrived!` |
| **Reset train** | `Back to mailbox` | the train running along |
| Out for a spin | `Out for a spin` | the train running along |
| An idle surprise | a few words, such as `Santa's joke!` or `North Pole` | the joke, or `-27C Cloudy`; a line too long for the board scrolls along |
| Something's off | `North Pole Mail` | `HQ not answering`, `Train is asleep` or `Battery low: 12%` |
| Sleep mode | `Sleep mode` + a tree | `Wakes at 07:00`, the To time, all night; `Sleeping all day` with sleep mode's **All day (24h)** on; or `Back tomorrow` if HQ hasn't said when |
| The signal box stops, as the Pi shuts down | `Signal box off` | blank |

The envelope, train and tree are the LCD's custom characters. Its character set is plain ASCII, so accents come off (Zoë shows as Zoe). Keep its wires under about 50 cm. To run without a board, set `Trackside:Board:Enabled` to `false`.

### Testing one part at a time

The signal box has a bench mode that drives one part at a time through the same code as a mail run, and opens only the pins that test needs. Wire a part, try it, then add the next. Run it on the Pi with the signal box service stopped (`sudo systemctl stop northpole-signalbox`), or before you install anything: from Windows, `deploy/bench.ps1` builds a self-contained copy and puts it in `~/northpole-bench` on the Pi, with no WSL needed.

```powershell
.\deploy\bench.ps1 -PiHost you@np.local
```

Then, on the Pi:

```bash
~/northpole-bench/NorthPole.SignalBox bench signal             # red 3 s, green 3 s, four swaps, then off
~/northpole-bench/NorthPole.SignalBox bench signal green 10    # hold one aspect
~/northpole-bench/NorthPole.SignalBox bench wait               # count magnet passes at the mailbox contact for 60 s
~/northpole-bench/NorthPole.SignalBox bench distance           # live readings from the North Pole HC-SR04 for 60 s
~/northpole-bench/NorthPole.SignalBox bench flag               # the mailbox flag: down, up, down, up, down
~/northpole-bench/NorthPole.SignalBox bench flag duty 0.06     # hold any position, to tune FlagUpDuty and FlagDownDuty
~/northpole-bench/NorthPole.SignalBox bench board              # a pretend mail run on the station board, screen by screen
~/northpole-bench/NorthPole.SignalBox bench board text "Hello" # any two lines
~/northpole-bench/NorthPole.SignalBox bench train              # the locomotive over Bluetooth: battery, headlights, a slow nudge
~/northpole-bench/NorthPole.SignalBox bench train power 30 3   # hold one motor power for 3 s, then brake
```

The signal LEDs tell you what each test wants. Red means it's waiting for you: bring the magnet or your hand to the sensor, or press the hub's green button. Green means it has seen it, the flag is moving, or the train is connected. For the train, press the hub's green button so its light flashes, and keep the LEGO remote switched off: the hub takes one connection at a time. Your user needs to be in the `gpio` group, as the first user on Raspberry Pi OS is. The installed copy works the same way, run through `dotnet`, with the service stopped: `dotnet /opt/northpole/signalbox/NorthPole.SignalBox.dll bench …`.

Next: [Deploying to the Raspberry Pi](install.md)
