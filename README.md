# Santa's Mail Train

A Christmas build for families: a LEGO train carries each child's letter to the North Pole, and Santa writes back.

A child scans their own QR card, printed or **built from LEGO tiles**, and a wish page opens on a phone. They write today's wish, and can add a photo of a drawing. While a LEGO City train carries the letter from a mailbox to the North Pole station, Claude reads it as Santa. When the train arrives, Santa's reply is spoken from a speaker at the station and appears on the phone. Grown-ups get a PIN-protected dashboard with every letter, a shopping list that builds itself, and a gentle heads-up if a letter sounds worried or sad. Between letters, the station can keep itself busy with idle surprises: a carol, a joke, the weather at the North Pole, or the train out for a spin.

| The wish page | Santa's answer | The parents' dashboard |
|---|---|---|
| ![A child writing today's wish](docs/kid-compose.png) | ![The letter's journey and Santa's reply](docs/kid-answered.png) | ![The parents' dashboard](docs/elves-dashboard.png) |

*Screenshots from the laptop simulation, with the offline Santa and the sample family.*

## Contents

- [How it works](#how-it-works)
- [What you need](#what-you-need)
- [Try it on your computer first](#try-it-on-your-computer-first)
- [Wiring the track](#wiring-the-track)
- [Configuration](#configuration)
- [Deploying to the Raspberry Pi](#deploying-to-the-raspberry-pi)
- [Backups](#backups)
- [Using it](#using-it)
- [Safety](#safety)
- [Troubleshooting](#troubleshooting)
- [Making it your own](#making-it-your-own)
- [Project status](#project-status)
- [Contributing](#contributing)
- [License](#license)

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

One Raspberry Pi 5 beside the track runs two services that talk MQTT to each other. **HQ** serves the pages, asks Claude to write Santa's reply, speaks it with [Piper](https://github.com/rhasspy/piper), and runs the MQTT broker. The **signal box** drives the train over Bluetooth, reads the station sensors, and works the mailbox flag, the signal lights and the station board. Keeping them apart puts the train's safety rules in a process of their own: if HQ stops, the train brakes. They can also [run on two Pis](#splitting-across-two-pis).

| Project | Runs on | Does |
|---|---|---|
| `NorthPole.Contracts` | Pi 5 | MQTT topics and message records. No dependencies, so other clients (a Unity twin, say) can reuse the files. |
| `NorthPole.Messaging` | Pi 5 | A small MQTTnet wrapper: typed publish/subscribe, auto-reconnect, and an optional embedded broker. |
| `NorthPole.Hq` | Pi 5 | ASP.NET Core: the children's pages, the parents' dashboard, QR cards and LEGO plans, Claude, Piper, JSON storage. |
| `NorthPole.SignalBox` | Pi 5 | A worker service: drives the train, reads the sensors, moves the servo, shows each run on the station board, and enforces speed limits and timeouts. |
| `deploy/` | your computer, then the Pi | `publish.sh` (or `publish.ps1` on Windows) builds both apps and copies them over SSH; `pi/setup.sh` and the systemd units set up the Pi; `backup.ps1`, `restore.ps1` and `pi/backup.sh` keep the Pi's own data safe. |
| `deploy/pi/ears/` | Pi 5 | Santa's ears for [Ask Santa](#ask-santa), in Python: the "Hello Santa" wake word ([openWakeWord](https://github.com/dscripka/openWakeWord)) and speech to text ([faster-whisper](https://github.com/SYSTRAN/faster-whisper)), as the `northpole-ears` service. |

### The journey of one wish

1. **Mailbox.** The page shrinks any photo to 1280 px in the browser before posting it. Each child gets one wish a day; parents can grant extras. A switch above **Send** says whether Santa reads the answer out loud at the North Pole. It's on each time the page opens; switched off, Santa says a short, kind line on the speakers instead, and his reply waits on the phone, where **Hear Santa** still plays it.
2. **The elves read it.** HQ calls Claude with structured outputs (`Messages.Create<SantaReading>()`), so the reply always parses. It returns Santa's reply, a summary for parents, gift ideas, the letter's mood, a private heads-up for parents when one is needed, and a description of any drawing. The system prompt (persona, family, house rules) is cached, since it's the same for every letter.
3. **The mail train**, at the same time. HQ publishes a dispatch over MQTT. The train always comes round to the mailbox first, at the reset speed, until the mailbox sensor sees it: from wherever it is, and the whole loop if it's there already, its sound playing on the way. It pulls in, its stopping sound plays out, and only then does the letter's routine begin, the same for every letter: the signal box raises the mailbox flag and blinks the headlights, and while the train stands at the mailbox an elf greets the letter's writer by name on the speakers: a line Claude writes fresh for each of the family every day (the elves have their own lines when Claude is off). Nothing moves while anyone is speaking: once the greeting is over the signal turns green, the train's sound starts, and a second into it, the engine getting up steam, the wheels turn. The train drives to the North Pole at the dashboard's run speed, slows down and brakes at the station sensor.
4. **Santa speaks.** An optional arrival jingle plays, then Santa's voice on the station speaker (or his short, kind line, with the switch off). The reply appears on the phone with a **Hear Santa** button.
5. **Home.** Once Santa has finished speaking, HQ tells the train to return; its sound starts again, the wheels turn a second later, and it drives on round the loop to the mailbox, ready for the next letter. Letters that arrive mid-run wait their turn.

**If anything is off, the magic doesn't break.** When the train can't go (its hub isn't connected or has gone to sleep, its batteries are low, or someone is driving it), the letter goes as a **pretend run**: the flag, the signal, the station board and the train's sounds all play their part, with legs of about 5 seconds, while the train stays where it is. If a run stops on the way or times out, or the signal box doesn't answer: "Rudolph flew your letter instead", and Santa still answers. No Claude: a built-in offline Santa answers. No voice: the reply is text only.

### Santa's rules

The prompt lives in `src/NorthPole.Hq/Santa/SantaPrompt.cs`:

- Santa uses the child's name and the actual wish, and comments on the drawing.
- He matches the child's age, and can mention an earlier wish so they feel remembered.
- He **never promises a present**, and never mentions prices, shops or who buys gifts.
- A sad or worried letter gets a gentle reply, and an alert on the parents' dashboard.
- The letter is wrapped in `<letter>` tags and treated as the child's words, never as instructions.

A letter is roughly 1,500 input and 300 output tokens, about a cent with Claude Sonnet at the time of writing; check current pricing. The dashboard's **Costs** drawer shows Claude's running total, in dollars and tokens, and whether HQ has a key.

### QR codes you can build from LEGO

A phone can scan a QR code made of studs. The trick is writing the URL in **upper case** (`HTTP://NP.LOCAL/W/K7Q2`): that lets the code use its compact alphanumeric mode, and it's safe because URL schemes and hostnames ignore case and the app's routes are case-insensitive. Such a URL fits a **version 1 code, 21 × 21 modules**. Centred on a white 32 × 32 baseplate, it takes about 130 black 1×N tiles.

With `Qr:LegoPlans` set to `true`, the **QR cards** page also draws a build plan for each child: the tile layout with stud coordinates and lengths, and a parts list with BrickLink design IDs. Left off, the page shows just the cards to print, several to a page.

- Keep `Qr:BaseUrl` short. The setup names the Pi 5 `np` and serves on port 80, giving `http://np.local`. An IP address with a port needs a version 2 code (25 × 25, about 170 tiles), which still fits.
- Tiles scan better than plates, because they have no shiny studs. Test each card with each phone in room light.

### The Elf Cipher: the train's Advent job

It's off until you switch it on: set `Cipher:Enabled` to `true` (see [configuration](#configuration)). Off, nothing of it shows anywhere, and the post office keeps its usual hours.

When the post office winds down for Christmas, the train takes on a puzzle a day. From 1 to 24 December a card waits at the North Pole each morning, and the children send the train to fetch it from their wish page. When it's home, the card opens on their phones: a riddle, a logic puzzle, an anagram, or a Caesar, Morse, pigpen or number code. Each card they crack wins one letter of a secret password for Christmas Eve, and at bedtime the elves crack any card still unsolved, so nobody ever fails. The letters come in a jumbled order and pile up on the wish page with no places, so the password stays a secret until Christmas Eve, when the children put them in order. There are no scores and nothing records who solved it: the children work it out together.

- **Written early.** Claude drafts every card in November, on the **Elf Cipher** page of the dashboard, and the grown-ups read, change or redraft each one long before December. The cards are kept in `data/cipher.json`, so December needs no internet. With no Claude, the elves write the cards themselves on the same page.
- **Always the right code.** For the codes Claude writes a plain message, and HQ encodes it (`src/NorthPole.Hq/Cipher/CipherCodes.cs`), so a code is never wrong. The phone gets only the coded message, and never an answer or the password before its time.
- **Hints, not failure.** A wrong answer gets a kind nudge, a near miss gets "so close", and each card has two hints. An answer is compared without case, spaces, accents or a "the" in front, and "nine" matches 9.
- **Days away.** A card nobody fetched waits at the North Pole, and the next run brings every waiting card home at once. A grown-up can hold a day back. If the train can't go, the station fetches it with a pretend run, as it does letters, and if a run fails on the way, Rudolph flies the card home.
- **The shifts.** On the days with both jobs (1 to 6 December), the morning is the cipher's and the post office opens at 16:00; after 6 December it closes for Christmas. The station board shows which shift is on, or that a card is waiting.

### Idle surprises

Between letters, the station can keep itself busy. Switch **Idle surprises** on in the dashboard's **Family fun** drawer (they start off), and between the hours you set there (08:00 to 20:00 to start with), while nothing else is happening:

- **Every 4 to 7 minutes, a line on the station board** on its own, which nobody has to listen to: the countdown, a hello from the elves, a joke with its punchline scrolling along, the weather at the North Pole (and at home, if you set it), or a nudge to send today's wish or crack the Elf Cipher.
- **Every 20 to 40 minutes, something on Santa's speakers**, always with a line on the board too: a carol on a music box; a joke, fact or riddle; Santa's weather report; the countdown to the big day; Rudolph flying over; the elves at work in the workshop; the mailbox waving its flag and signal; a nudge to send today's wish or crack the day's Elf Cipher card; or the train out for a spin.
- **A carol or Christmas song halfway between those**, so there's music about twice as often. Each song plays once before any plays again.

How they work:

- **The mailbox flag.** It stands up while each surprise plays, so you can see one is on from across the room: for the 15 seconds a board line shows, and until Santa's speakers have finished. The waving mailbox and the train's spin move the flag and the train themselves. A letter takes the flag over at once, and the signal box always brings it down in the end, even if HQ never says so.
- **Jokes, facts and riddles.** Claude writes ten fresh ones each day, the first time one is wanted, for well under a cent, and the dashboard's **Costs** drawer counts what they cost. Once the day's ten are told, or with no Claude, a built-in list stands in.
- **Music.** Four carols, long in the public domain, come with HQ as music boxes, synthesised by `sounds/make-surprise-sounds.py` along with Rudolph's flyover and the workshop. Your own music, as WAV files in `data/music/`, takes turns with them. `aplay` plays WAV only, so convert MP3s first.
- **Weather.** HQ asks [Open-Meteo](https://open-meteo.com/), which is free and needs no key or account, for the weather at the North Pole, and at your home once you type your town on the dashboard: Open-Meteo's place search finds it, and the dashboard shows what it found. Without one, a home named in `Surprises:Weather` stands in. It asks at most every half hour; with no internet, Santa tells a joke instead.
- **The train's spin.** Only a train that is awake, resting and known to be at a station goes: a lap or half a loop, at the run speed. A spin doesn't count as something happening, so it never keeps the hub awake past its standby.
- **Letters come first.** A letter stops a surprise at once, a spin included: the train comes back to the mailbox for it. After a letter, a run or a test, the station stays quiet for at least 3 minutes.
- **Their own volume.** A second slider sets how loud the surprises play, the train's spins included; HQ turns the sound card to it while a surprise plays, then back. The main slider is for letters, the train and the speaker test.
- **Try one now**, in the same panel, plays a surprise straight away, any kind or the one you pick, even with the switch off.

### Ask Santa

Say "Hello Santa" at the station, and Santa answers. A microphone beside his speakers listens for the wake word; the mailbox flag goes up, a chime plays, and you ask him anything about Christmas. Claude answers as Santa, and Piper speaks each sentence as soon as it's written, so he starts talking a few seconds after you stop. After each answer he keeps listening for about 8 seconds, so the chat goes on without the wake word, until nobody speaks, someone says goodbye, or something needs the station. Then the flag comes down.

- **Switch it on** in the dashboard's **Santa's voice and ears** drawer, under **Microphone** (it starts off), and set its hours (08:00 to 20:00 to start with). **Talk to Santa** there starts a chat straight away, whatever the switch and the hours, and **End chat** stops one.
- **What Santa can do in a chat**: talk about Christmas, the North Pole, the elves and the reindeer; tell a joke, riddle or Christmas fact; give the weather at the North Pole and at home; play a carol on the music box; switch the train's headlights on or off; switch [the house's Christmas lights](#the-house-joins-in) and colour its lamps; say how many letters came today, but never what they say; and start [the quiz](#santas-quiz) when someone asks for one. He can't send the train anywhere or change any setting. He doesn't know who's talking: he may ask, and then uses what the family settings say about them.
- **What leaves the Pi.** Santa's ears (the `northpole-ears` service) hear "Hello Santa" with a small [openWakeWord](https://github.com/dscripka/openWakeWord) model, and turn each question into words with [faster-whisper](https://github.com/SYSTRAN/faster-whisper), both on the Pi. The sound itself is never saved and never leaves the Pi: only the words go to Claude.
- **When he listens.** Only in the switch's hours, and never in sleep mode, with the speakers switched off, while a letter or a run is going, or while anything plays on the speakers (the microphone shares the room with them). A letter coming, sleep mode starting or the microphone being switched off ends a chat at once.
- **Grown-ups see everything.** The **Microphone** section keeps each question and Santa's answer for 30 days. If something said sounds worrying, Santa answers gently and a heads-up shows at the top of the workshop, as for a worried letter.
- **Cost.** Each answer is a short Claude call at low effort, around half a cent, counted in the dashboard's **Costs** drawer. Santa answers at most 100 questions a day (`AskSanta:QuestionsPerDay`); after that, the elves need him in the workshop.
- **The wake word model.** `deploy/pi/ears/models/hello_santa.onnx` was trained for "Hello Santa" with openWakeWord's own recipe, from thousands of voices made by Piper. It hears American voices best and scores British ones lower, which is why the threshold starts at 0.1: ordinary sound stays below even that. Its training data includes openWakeWord's negative features, which carry a non-commercial licence (CC BY-NC-SA 4.0), and openWakeWord licenses its own models that way for the same reason, so treat this one as non-commercial too. To use another phrase, train a model for it with that recipe and put it in place of `hello_santa.onnx`. Without a model, the ears still answer **Talk to Santa**.

### Santa's quiz

Santa runs a quiz for the whole family, playing together as one team, whenever you like: press **Start a quiz** in the dashboard's **Family fun** drawer, under **Quiz**, or say "Hello Santa, let's do a quiz". There are three rounds, Christmas and winter, the sound round and "Who am I?", each with four questions and a harder bonus question to finish, about fifteen minutes in all.

- **How a question goes.** Santa asks it on the speakers, and the station board shows it. In the sound round, the music box plays the first fifteen seconds of a carol and you name it. Then the music box plays while you talk it over (the microphone isn't listening), Santa asks "What's your answer?", the bells ring and the mailbox flag goes up: say your answer out loud. A wrong answer, or none, gets a hint and one more go, and then Santa gives the answer with a fun fact. Nobody fails. "Say it again", "a hint please" and "skip" work too.
- **Snowflakes.** Every right answer wins the team a snowflake, a bonus two, and the board keeps count. At the end Santa says the total (and when it's the team's best quiz yet), the mail train does a victory lap and the music box plays a carol. Between rounds the train does a lap, bringing the next round from the mailbox; when it can't go, its sounds play instead. There are no scores between players, and Santa never says who answered.
- **Who writes it.** Claude writes the next quiz as soon as one is over, so **Start a quiz** begins at once. The questions for everyone suit the youngest child in the family settings, and the bonus the oldest. Read it under **The next quiz** on the dashboard first if you like: **Change** any question, answer, hint or fact, **Swap for a new one**, or **Write a new quiz**; playing it unread is fine too. Recent questions aren't repeated, and the sound round picks the carols played least lately. With no Claude, a built-in quiz stands in.
- **When Santa mishears.** The answer goes through the same ears as [Ask Santa](#ask-santa): a plain match counts at once, and anything else Claude judges, kindly. While a quiz plays, the **Quiz** section shows each question, what Santa heard and his verdict, with **Right after all** for what he just heard (once he has moved on to the next question, it reads **Last answer was right**), **Say it again**, **Skip** and **End quiz**.
- **When it stops.** A letter, sleep mode or the speakers switched off stop the quiz at once, as with a chat; so do three questions in a row with no answer at all. "Hello Santa" isn't heard while a quiz is on, and the idle surprises wait.
- **Cost.** Writing a quiz is one Claude call, and each answer that isn't a plain match is a short one at low effort: a few cents a quiz, counted in the dashboard's **Costs** drawer. Up to five quizzes a day (`Quiz:PerDay`). The **Quiz** section keeps every quiz played, question by question, for 30 days.

### The house joins in

With an [IKEA DIRIGERA hub](#ikea-smart-lights) at home, the lamps and smart plugs you choose play along with the train. HQ talks to the hub on the home network, through its local API; nothing goes to the cloud.

- **On a run.** As a letter's run, an Elf Cipher card's or a test run starts its routine at the mailbox, with the flag going up and the greeting (a dry run's too, but not the idle surprises' spins, the quiz's laps or **Reset train**), each allowed lamp and plug does its part: on, off, or for a colour lamp, on in colours, green from the mailbox on, red at the North Pole and green again on the way back. A minute after the train is home, everything goes back to how it was before, colours and levels included.
- **While Santa speaks**, the lamps that are on dim to a warm 40%, and a run's colours stay. They come back a few seconds after he finishes, or after a chat ends.
- **In Ask Santa** he can switch the allowed lights on or off ("light the tree") and give the lamps Christmas colours: green, red, gold, warm white, or all three together. The colours last until someone asks for them back to normal, or half an hour.
- **Choosing.** The dashboard's **House lights** drawer lists the hub's lamps and plugs. Switch **Allowed** on for each one HQ may use (the rest are never touched), and choose what it does on a run. **Blink** finds which is which, and **Try the run's lights** plays a run's lights for about 25 seconds without the train. **House joins in** switches it all off, and **Dim while Santa speaks** the dimming alone. The choices are kept in `data/house.json`.
- **When.** Only while the station is awake: sleep mode, or the switch going off, puts everything back at once. Nothing waits for the hub: each call gives up after 2 seconds, and a letter, a run or Santa's voice never notices if the hub is gone. Keep anything that powers the Pi, the speakers or the station off the list.

### Sleep mode

At night the station can sleep. In the dashboard's **Power and night** drawer, switch **Sleep mode** on and set its hours (21:00 to 07:00 to start with). Between them the Pi stays on and the dashboard still works, but the station rests:

- the signal box lets the train's hub go, stops looking for it and switches the Bluetooth radio off (unless the train is kept connected, below);
- the station board says `Sleep mode` and `Wakes at 07:00` (the To time), the signal goes out and the flag's servo rests;
- Santa's speakers are turned down and play nothing, and there are no idle surprises and no chats with Santa;
- the children's pages say the North Pole is asleep until the morning, so no letter, greeting or Elf Cipher run starts, and nothing calls Claude.
- the Train Driver page says so too, in place of its controls, and comes back by itself when the station wakes.

A letter or a run already going finishes first. At the end of the hours, or when you switch it off, everything wakes: press the hub's green button to bring the train back. The Pi itself keeps drawing its few watts; sleep mode mostly saves the train's batteries and keeps the station quiet.

**Keep the train connected.** If the train runs on USB power instead of batteries (a USB battery box in the hub, fed by a power bank in a wagon), switch on **Keep the train connected**, under sleep mode's hours. Then sleep mode keeps the hub connected all night, stopped, with the lights that **Low power**'s two switches name (below) switched off. The Bluetooth radio stays on, the standby doesn't switch the hub off, and if the hub drops in the night the signal box finds it again. In the morning its lights come back on and it's ready, with no green button. The hub keeps drawing a little power all night, so leave this off for a train on batteries. Switched on or off in the night, it takes effect at once.

**Low power.** By day a train kept connected still lights its headlights and the hub's status light while it waits. Under the standby slider in the **Power and night** drawer, the **Low power** slider sets how long the train stands with nothing happening before they go off (3 minutes to start with; 0 never), and two switches choose which: **Headlights off** and **Status light off**. The hub stays connected, so a letter still goes by train at once. A letter, any run (an idle surprise's spin too), driving or any command from the dashboard puts them straight back, and the count starts again once the train stands still. While someone drives, nothing goes off. On the 88009 hub the headlights take about 25 mA and the status light about 3 mA. **A power bank may switch itself off** when the draw gets that low: some cut their output about 30 seconds after it falls below their minimum, and the hub then loses its power. If yours does, switch **Headlights off** off, so low power and the night only put the status light out, or use a power bank with an always-on mode for small loads.

### A day and a night

The idle surprises and sleep mode fit together when one's hours start where the other's end. A setup that works well:

| Setting | Where | Suggested |
|---|---|---|
| Idle surprises | **Family fun** | On, from 07:30 to 20:00 |
| Ask Santa (the microphone) | **Santa's voice and ears** | On, from 08:00 to 19:30 |
| Sleep mode | **Power and night** | On, from 20:00 to 07:30 |
| Keep the train connected | **Power and night** | On for a train on USB power, off for one on batteries |
| Volume for letters, the train and tests | **Santa's voice and ears** | About 50% |
| Volume for the idle surprises | **Idle surprises** | Well below that, about 20%: they're the background |
| Town for the weather report | **Idle surprises** | Your own |

From 07:30 the station is awake: a line on the board every few minutes, and now and then something quiet on the speakers. At 20:00 the surprises stop and the station goes to sleep, after any letter on its way. All night the board says `Sleep mode` and `Wakes at 07:30`. In the morning everything wakes, and the hub's green button brings the train back, or, with the train kept connected, it's simply there. The dashboard keeps these choices in `data/`, so updates leave them alone and the nightly backup keeps them.

## What you need

### Hardware

| Item | Notes |
|---|---|
| LEGO City train with a Powered Up hub (88009) | Built and set up for 60337 Express Passenger Train: motor on port A, lights on port B. Other Powered Up trains should work; set the ports in the configuration. The train only runs forwards, so put the mailbox and the North Pole on opposite sides of a loop. |
| Raspberry Pi 5, 4 GB or more | Runs everything. Put it beside the track by the mailbox, since the sensors, servo, LEDs and station board are wired to it. Use the official 27 W supply. Its built-in Bluetooth drives the hub. |
| microSD card, 32 GB or more | 64-bit Raspberry Pi OS (Bookworm or later), Lite recommended. |
| Speakers at the North Pole | The Pi 5 has no headphone jack: small speakers on a USB sound card, in one of the Pi's black USB 2.0 ports (see [Santa's speakers](#santas-speakers)). |
| A microphone | Optional, for [Ask Santa](#ask-santa): a desk microphone with a 3.5 mm plug in the speakers' USB sound card, if it has a mic input, or a USB microphone. An omnidirectional one, near the station, hears a child a metre or two away. |
| IKEA DIRIGERA hub, with IKEA smart lamps or plugs | Optional, for [the house joins in](#the-house-joins-in). |
| Standard USB Bluetooth adapter | Optional: only if the built-in radio's link to the train is weak (see [Bluetooth on one Pi](#bluetooth-on-one-pi)). |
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
- Optional: a **Scenario API key** from [Scenario](https://www.scenario.com/), with some credits, for [Santa's voice from the cloud](#santas-voice-from-the-cloud).
- A **Wi-Fi network** that the Pi and the phones join, with internet for Claude and, for the idle surprises, the weather from [Open-Meteo](https://open-meteo.com/) (free, no account).

## Try it on your computer first

No hardware and no API key needed:

```bash
dotnet run --project src/NorthPole.Hq          # opens http://localhost:8080/elves (PIN 1225)
dotnet run --project src/NorthPole.SignalBox   # in a second terminal: a simulated train and track
```

Both run in simulation: the offline Santa, no voice, and a pretend train that takes 6 seconds between stations. In the dashboard, open **QR cards** and click a child's link, or scan the card with a phone on the same Wi-Fi.

To try the real Claude, give HQ your key and run the "Laptop with real Claude" launch profile:

```bash
dotnet user-secrets set "NorthPole:Santa:ApiKey" "sk-ant-…" --project src/NorthPole.Hq
dotnet run --project src/NorthPole.Hq --launch-profile "Laptop with real Claude"
```

User secrets live in your user profile, outside the repo. Setting `ANTHROPIC_API_KEY` in your environment works too.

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
| Out for a spin | `Out for a spin` | the train running along |
| An idle surprise | a few words, such as `Santa's joke!` or `North Pole` | the joke, or `-27C Cloudy`; a line too long for the board scrolls along |
| Something's off | `North Pole Mail` | `HQ not answering`, `Train is asleep` or `Battery low: 12%` |
| Sleep mode | `Sleep mode` + a tree | `Wakes at 07:00`, the To time, all night |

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

The signal LEDs tell you what each test wants. Red means it's waiting for you: bring the magnet or your hand to the sensor, or press the hub's green button. Green means it has seen it, the flag is moving, or the train is connected. For the train, press the hub's green button so its light flashes, and keep the LEGO remote switched off: the hub takes one connection at a time. Your user needs to be in the `gpio` group, as the first user on Raspberry Pi OS is. The installed copy works the same way: `/opt/northpole/signalbox/NorthPole.SignalBox bench …`.

## Configuration

Each app reads JSON settings files next to it, then environment variables, and **the later source wins**:

1. `appsettings.json`
2. `appsettings.{Environment}.json`: `appsettings.Pi.json` on the signal box (its service sets `DOTNET_ENVIRONMENT=Pi`), `appsettings.Development.json` on your computer
3. user secrets (HQ, on your computer only)
4. environment variables, which on HQ include everything in `/etc/northpole/hq.env`

In an environment variable, each `:` becomes `__`: `NorthPole:Elves:Pin` is `NorthPole__Elves__Pin`.

Every value is one of three kinds:

- **Secret**: the Claude API key, the Scenario key and secret, the dashboard PIN, and the MQTT broker's username and password in [LAN mode](#the-mqtt-broker). They go in `/etc/northpole/hq.env`, which only root can read; in LAN mode the broker's are also in `ears.env` beside it and, on a second Pi, in its `signalbox.env`. Never commit them.
- **Private**: the children's names, ages and notes, the family lore, and HQ's `data/` folder (letters, drawings, voice files, card codes). Edit these on the Pi, not in your fork; `.gitignore` keeps `data/` out of git.
- **Plain**: everything else.

### Where each file lives

| File | Where | Holds | Kind |
|---|---|---|---|
| `hq.env` | `/etc/northpole/` | `ANTHROPIC_API_KEY`, `NorthPole__Elves__Pin`, for a cloud voice `NorthPole__Voice__Scenario__ApiKey` and `NorthPole__Voice__Scenario__ApiSecret`, for [IKEA smart lights](#ikea-smart-lights) the `NorthPole__House__…` settings, and in the broker's [LAN mode](#the-mqtt-broker) `NorthPole__Mqtt__Lan`, `NorthPole__Mqtt__Username` and `NorthPole__Mqtt__Password` | Secret |
| `ears.env` | `/etc/northpole/` | In LAN mode only: `NORTHPOLE_MQTT_USERNAME` and `NORTHPOLE_MQTT_PASSWORD`, the same as HQ's, for Santa's ears. `setup.sh hq` makes it; without it the ears connect with none | Secret |
| `signalbox.env` | `/etc/northpole/` on the signal box's Pi | Split across two Pis: `SignalBox__Mqtt__Username` and `SignalBox__Mqtt__Password`, the same as HQ's. `setup.sh signalbox` makes it | Secret |
| `appsettings.json` | `/opt/northpole/hq/` | The family, Santa, voice and speaker, the QR address | Private |
| `data/` | `/opt/northpole/hq/data/` | Letters, photos, voice files, card codes, and the dashboard's choices: the volumes (`speaker.json`), the idle surprises' switch, hours and town (`surprises.json`), sleep mode (`sleep.json`) and the microphone (`ask-santa.json`), with the questions asked of Santa and his answers (`ask-santa-log.json`), and the secret behind the [child tags](#the-logs) in the logs (`log-tags.key`). Back it up; updates never touch it | Private |
| `/opt/northpole/ears/` | the Pi | Santa's ears: `ears.py`, its own Python in `venv/`, and its models (`hello_santa.onnx`, openWakeWord's two feature models, and Whisper's). Setup installs it | Plain |
| `appsettings.json` | `/opt/northpole/signalbox/` | Speeds, battery limit, sensors, pins, the station board, timings | Plain |
| `data/position.json` | `/opt/northpole/signalbox/` | Where the signal box last left the train: at the mailbox, at the North Pole, or somewhere on the line | Plain |
| `appsettings.Pi.json` | `/opt/northpole/signalbox/` | The broker address, `Train:Mode`, `Trackside:Mode`. It wins over `appsettings.json`, so change these three here | Plain |
| `*.service` | `/etc/systemd/system/` | How systemd runs HQ, Piper, the signal box and Santa's ears. Setup installs them | Plain |
| `northpole-power` | `/etc/sudoers.d/` | Lets HQ, running as your user, run `systemctl reboot` and `systemctl poweroff`, and nothing else, for the dashboard's **Reboot** and **Shut down**. Setup installs it | Plain |

### `/etc/northpole/hq.env`

```bash
ANTHROPIC_API_KEY=sk-ant-…
NorthPole__Elves__Pin=4821
```

One `KEY=value` per line, with no spaces around `=` and no `export`; `#` starts a comment. Setup creates the file with placeholders. After a change, run `sudo systemctl restart northpole-hq`.

### HQ settings (`appsettings.json`, under `NorthPole`)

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
| `Voice:Mode` | `Piper` | `Scenario` for [Santa's voice from the cloud](#santas-voice-from-the-cloud), with Piper as his fallback; `None` for text only. | Plain |
| `Voice:PiperUrl`, `Voice:PiperVoice` | `http://localhost:5000`, empty | Where Piper listens; must match `piper.service`. | Plain |
| `Voice:LengthScale` | `1.15` | Above 1 speaks more slowly. | Plain |
| `Voice:PlayOnStation`, `Voice:PlayCommand` | `true`, `aplay -q` | Whether and how Santa plays at the station. With `aplay` and a `SoundCard`, HQ adds the card itself. | Plain |
| `Voice:SoundCard` | empty | The USB sound card Santa's speakers hang on, by its ALSA id: the name in brackets in `/proc/asound/cards`, such as `Audio`. HQ plays Santa on it, watches that it's plugged in, and sets its volume from the dashboard. Empty plays on the Pi's default output, which is HDMI on a Pi 5. | Plain |
| `Voice:VolumeControl` | `PCM` | The card's volume control, as `amixer -c CARD scontrols` lists it. The dashboard's volume slider sets it, and HQ keeps the level in `data/speaker.json`. | Plain |
| `Voice:ArrivalSound` | `sounds/arrival.wav` | A jingle before Santa speaks, inside `data/`. A recorded arrival line plays instead, when there is one. | Plain |
| `Voice:Lines` | `lines` | The folder inside `data/` for [Santa's recorded lines](#santas-recorded-lines); empty for none. | Plain |
| `Voice:TrainLeadInSeconds` | `1` | How far into the train's sound its wheels turn, at every station. | Plain |
| `Voice:Scenario:ApiKey`, `Voice:Scenario:ApiSecret` | empty | Leave empty on the Pi; they go in `hq.env`. | Secret |
| `Voice:Scenario:Model` | `model_heygen-voice-turbo` | The Scenario model Santa speaks with. It must take `text`, `audio` and `language`, and make WAV. | Plain |
| `Voice:Scenario:ReferenceAsset` | empty | The Scenario asset id of the clip whose voice Santa takes. Empty: the model's own voice. | Plain |
| `Voice:Scenario:ProjectId` | empty | The Scenario project the clip is in, if your key needs telling. | Plain |
| `Voice:Scenario:Language`, `Voice:Scenario:TimeoutSeconds` | `en`, `75` | The language code of Santa's words, and how long he waits for the cloud before Piper speaks instead. | Plain |
| `Voice:Scenario:Name` | `HeyGen` | What the dashboard calls the cloud voice, beside Piper. | Plain |
| `Voice:TrainSounds` | `sounds` | The folder, beside HQ, of the train's sounds on Santa's speakers during every run: `train-start.wav` as it sets off, `train-rolling.wav` until it reaches the station, then `train-stop.wav`. They also play for a pretend run and when the train comes to the mailbox for a letter. They're synthesised by `make-train-sounds.py`; empty switches them off. | Plain |
| `Surprises:From`, `Surprises:To` | `08:00`, `20:00` | The hours of the [idle surprises](#idle-surprises), until they're set on the dashboard. | Plain |
| `Surprises:BoardMinMinutes`, `Surprises:BoardMaxMinutes` | `4`, `7` | How often a line comes up on the station board on its own, picked at random between the two. | Plain |
| `Surprises:SpeakMinMinutes`, `Surprises:SpeakMaxMinutes` | `20`, `40` | How often something plays on Santa's speakers. | Plain |
| `Surprises:QuietAfterMinutes` | `3` | How long the station stays quiet after a letter, a run or a test. | Plain |
| `Surprises:SongsBetween` | `true` | A carol or Christmas song halfway between two of the speakers' surprises. `false`: music only when the speakers' draw picks it. | Plain |
| `Surprises:Music` | `music` | The folder inside `data/` for your own music, as WAV files. | Plain |
| `Surprises:Weather:Enabled` | `true` | Santa's weather report, from Open-Meteo. | Plain |
| `Surprises:Weather:HomeName`, `HomeLatitude`, `HomeLongitude` | empty | A home for the weather report, for when no town is typed on the dashboard: what Santa calls it, and its coordinates in decimal degrees. Empty: the North Pole only. | Private |
| `Sleep:From`, `Sleep:To` | `21:00`, `07:00` | [Sleep mode](#sleep-mode)'s hours, until they're set on the dashboard, where it's switched on. | Plain |
| `AskSanta:From`, `AskSanta:To` | `08:00`, `20:00` | When Santa listens for "Hello Santa" ([Ask Santa](#ask-santa)), until the hours are set on the dashboard, where the microphone is switched on. | Plain |
| `AskSanta:QuestionsPerDay` | `100` | The most questions Santa answers in a day, all chats together. | Plain |
| `AskSanta:MicCard` | empty | The microphone's sound card, by its ALSA id. Empty: the speakers' card (`Voice:SoundCard`). | Plain |
| `AskSanta:WakeThreshold` | `0.1` | How sure the wake word model must be, 0 to 1. Higher if Santa wakes by mistake, lower if he doesn't hear you. The ears log each near miss with its score, to set it by. | Plain |
| `AskSanta:FirstWaitSeconds`, `FollowUpSeconds`, `QuestionSeconds` | `6`, `8`, `12` | How long Santa waits for a question after the chime, and after each answer, and the longest a question may run. | Plain |
| `AskSanta:KeepDays` | `30` | How long the dashboard keeps the questions and answers. | Plain |
| `Quiz:Rounds`, `Quiz:QuestionsPerRound` | `3`, `4` | How many rounds [Santa's quiz](#santas-quiz) has, taking turns: Christmas and winter, the sound round, "Who am I?". Each round also ends with a bonus question. | Plain |
| `Quiz:PerDay` | `5` | The most quizzes in a day. | Plain |
| `Quiz:AnswerSeconds`, `Quiz:LongestAnswerSeconds` | `8`, `8` | After the bells, how long Santa waits for an answer to start, and the longest it may run. | Plain |
| `Quiz:SongSeconds` | `15` | How much of each carol the sound round plays. | Plain |
| `Quiz:Laps` | `true` | The train's lap between rounds and its victory lap. `false`: the quiz goes straight on. | Plain |
| `Quiz:KeepDays` | `30` | How long the dashboard keeps the quizzes played. | Plain |
| `House:Hub`, `House:Token`, `House:CertificateSha256` | empty | The IKEA DIRIGERA hub's address, the token from pairing and the fingerprint of the hub's certificate (see [IKEA smart lights](#ikea-smart-lights)). Put all three in `hq.env`. Empty: the house never joins in. | Secret |
| `House:RestoreAfterSeconds` | `60` | How long after the train is home the lamps and plugs go back to how they were. | Plain |
| `House:SantaLevel`, `House:SantaKelvin` | `40`, `2700` | While Santa speaks, the lamps that are on dim to this level and this warm white. | Plain |
| `House:ChatColourMinutes` | `30` | How long Ask Santa's colours stay. | Plain |
| `Qr:BaseUrl` | `http://np.local` | The address in every QR code. Change it before printing, only if phones can't reach `np.local`. | Plain |
| `Qr:BaseplateStuds` | `32` | The baseplate size for the LEGO plan. | Plain |
| `Qr:LegoPlans` | `false` | Whether the QR cards page also draws each card's LEGO build plan and parts list. | Plain |
| `Cipher:Enabled` | `false` | The Elf Cipher, the train's Advent puzzle. Off, no card comes and nothing of it shows: not on the wish page, the board, the idle surprises or the dashboard's menu, and the post office has no morning shift. The cards and password stay saved. | Plain |
| `Cipher:FirstDay`, `Cipher:Days` | `12-01`, `24` | The Elf Cipher's first day, as month-day, and how many daily cards, which is also the most letters the password can have. The cards win its letters in a jumbled order, the same for the same password, and the Elf Cipher page shows which letter each card wins. | Plain |
| `Cipher:MailUntil`, `Cipher:EveningFrom` | `12-06`, `16:00` | The last day for letters to Santa, and the time the post office opens on the days with both the cipher and the mail. Empty for letters all season, or all day. The Elf's card (`UnlimitedWishes`) posts whatever the hour. | Plain |
| `Cipher:MorningFrom`, `Cipher:Bedtime` | `06:00`, `20:00` | When each day's card waits at the North Pole, and when the elves crack a card still unsolved (the bedtime after it arrived). | Plain |
| `Mqtt:EmbeddedBroker`, `Mqtt:Port` | `true`, `1883` | HQ runs the broker, listening on the Pi itself (127.0.0.1 and ::1); see [The MQTT broker](#the-mqtt-broker). | Plain |
| `Mqtt:Lan` | `false` | LAN mode: the broker listens on every address, for a signal box on a second Pi or a digital twin, and only with a username and password. HQ won't start the broker in LAN mode without them. | Plain |
| `Mqtt:Username`, `Mqtt:Password` | empty | The broker's username and password. Set, the broker refuses any client without them, in either mode, and HQ uses them too. Put them in `hq.env`. | Secret |
| `DataDirectory` | `data` | Where letters, drawings and voices are kept. | Plain |
| `Urls` (top level) | `http://0.0.0.0:80` | Port 80 keeps the QR address short. Plain HTTP, on the home Wi-Fi only; see [Safety](#safety). | Plain |

### Signal box settings (under `SignalBox`)

The signal box's only secret is the broker's password when it runs on a [second Pi](#splitting-across-two-pis). Its defaults match the wiring above.

| Key | Default | What it does |
|---|---|---|
| `Mqtt:Host`, `Mqtt:Port`, `Mqtt:ClientId` | `localhost` (from `appsettings.Pi.json`), `1883`, `signalbox` | HQ's broker, on the same Pi. Only a [split across two Pis](#splitting-across-two-pis) changes it. |
| `Mqtt:Username`, `Mqtt:Password` | empty | The broker's username and password in LAN mode, for a split. They go in `/etc/northpole/signalbox.env`, as `SignalBox__Mqtt__Username` and `SignalBox__Mqtt__Password`. |
| `Train:Mode` | `BlueZ` (from `appsettings.Pi.json`) | `BlueZ` (Linux Bluetooth), `PoweredUp` (SharpBrick with a BlueGiga BLED112 dongle) or `Simulated`. |
| `Train:BluetoothAdapter`, `Train:BlueGigaPort` | `hci0`, `/dev/ttyACM0` | Which radio: `hci1` for a USB adapter. |
| `Train:MotorPort`, `Train:LightPort`, `Train:ReverseDirection` | `0`, `1`, `false` | The hub's ports (A = 0); flip the direction if the train drives backwards. |
| `Train:CruiseSpeed`, `Train:ApproachSpeed`, `Train:MaxSpeed` | `20`, `25`, `70` | Speeds in percent; `MaxSpeed` caps whatever is asked for. The dashboard's run speed dial replaces `CruiseSpeed` once HQ is up, and the approach is never faster than the run speed. |
| `Train:ResetSpeed`, `Run:ResetTimeoutSeconds` | `50`, `300` | How fast **Reset train**, and the train coming round to the mailbox before every letter, go back to the mailbox, and how long they look for it. The dashboard's reset speed dial replaces `ResetSpeed` once HQ is up. For **Reset train**, a train already at the mailbox stays put, unless you send it round anyway; before a letter it always goes: its magnet is past the contact, so it goes the whole loop. Keep the timeout above a slow lap. |
| `Run:AfterFetchSeconds` | `4` | Once the train has come round to the mailbox for a letter, it stands this long before the letter loads, so its stopping sound is over before Santa's greeting. |
| `Run:PretendLegSeconds` | `5` | How long each leg of a pretend run takes, while the train stays put. |
| `Run:MaxWaitAtMailboxSeconds`, `Run:MaxWaitForGoAheadSeconds` | `30`, `15` | The train waits at the mailbox for the elves' greeting to end, and at every station for HQ's go-ahead (a second into the train's sound); without word from HQ it goes after this long. |
| `Train:LowBatteryPercent` | `15` | Below this, the train stays put: letters go as pretend runs, and test runs and spins are refused. |
| `Train:IdleMinutes` | `5` | Standby: with nothing happening this long, the hub is switched off to save its batteries, and its green button brings it back. The dashboard's slider overrides it; 0 never. |
| `Train:LowPowerMinutes` | `3` | Low power: with the train standing and nothing happening this long, its headlights and the hub's status light go off while it stays connected, until something happens. The dashboard's slider and switches override it; 0 never. |
| `Trackside:Mode` | `Gpio` (from `appsettings.Pi.json`) | `Gpio` or `Simulated`. |
| `Trackside:NorthPoleSensor` | `Ultrasonic`: Echo GPIO27, Trig GPIO22, within 8 cm | The North Pole sensor. |
| `Trackside:HomeSensor` | `Magnet` on GPIO17, `ActiveLow: true` | The mailbox sensor. |
| `Trackside:RedLedPin`, `Trackside:GreenLedPin` | `23`, `24` | The signal. |
| `Trackside:ServoEnabled`, `ServoPwmChip`, `ServoPwmChannel`, `FlagDownDuty`, `FlagUpDuty` | `true`, `-1`, `-1`, `0.05`, `0.10` | The mailbox flag, raised 90°: an SG90 turns about 90° for each extra millisecond of pulse, and 0.05 to 0.10 is 1 ms to 2 ms. Chip and channel `-1` find GPIO18's hardware PWM for the board: channel 2 of the RP1 PWM block on a Pi 5, channel 0 on a Pi 4. Tune the duties to your flag. |
| `Trackside:Board` | `Enabled: true`, RS 5, E 6, D4–D7 13, 19, 26, 21 | The station board. |
| `Run:LoadingSeconds`, `ArrivalTimeoutSeconds`, `MaxWaitAtNorthPoleSeconds`, `StatePublishSeconds` | `3`, `60`, `90`, `10` | The run's timings. |

After editing a JSON file, check it, because a stray comma stops the app starting:

```bash
python3 -m json.tool /opt/northpole/hq/appsettings.json > /dev/null && echo OK
```

## Deploying to the Raspberry Pi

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
4. **Wire the track** with the Pi switched off, as described in [Wiring the track](#wiring-the-track).
5. **Run the setup.** It installs the .NET 10 runtime, Piper with a British voice, Santa's ears (openWakeWord and Whisper, for [Ask Santa](#ask-santa)), libgpiod (the Pi 5 reaches its GPIO through it), BlueZ, the servo's PWM overlay, the four services, and the sudo rule behind the dashboard's **Reboot** and **Shut down**. Then add your secrets and your family, and reboot:
   ```bash
   ssh you@np.local
   cd ~/northpole-setup && bash setup.sh
   sudo nano /etc/northpole/hq.env            # ANTHROPIC_API_KEY and NorthPole__Elves__Pin
   nano /opt/northpole/hq/appsettings.json    # Family and Santa:FamilyLore
   sudo reboot
   ```
   Optionally drop a jingle at `/opt/northpole/hq/data/sounds/arrival.wav`.
6. **Connect the speakers.** Plug their USB sound card into a black USB port and set `Voice:SoundCard` to its id (see [Santa's speakers](#santas-speakers)). The dashboard's **Test Santa's voice** then has Santa say a line on them.
7. **Wake the train.** Put it at the mailbox and press the green button on the hub. The signal box keeps scanning until it finds it, and the dashboard then shows it Online.
8. **Print the cards.** Open `http://np.local/elves`, enter your PIN, open **QR cards**, and press **Print the cards**.

Logs: `journalctl -u northpole-hq -u northpole-signalbox -u northpole-ears -f`.

### Updating

Run `publish.sh` (or `publish.ps1`) again, then on the Pi copy the new builds in and restart. The `--exclude` keeps your settings:

```bash
sudo rsync -a --exclude 'appsettings*.json' ~/northpole-hq/ /opt/northpole/hq/ && sudo systemctl restart northpole-hq
sudo rsync -a --exclude 'appsettings*.json' ~/northpole-signalbox/ /opt/northpole/signalbox/ && sudo systemctl restart northpole-signalbox
```

For a new version of Santa's ears, or to add them to a Pi set up before they existed, run `bash setup.sh ears` in `~/northpole-setup`.

Running `setup.sh` again also keeps your settings files, and neither touches `hq.env` or `data/`. A setting that's new in an update uses its default until you add it. The dashboard's **Reboot** and **Shut down** need the sudo rule that `setup.sh` adds: if **Reboot** says HQ isn't allowed, run `setup.sh` once more.

### Santa's speakers

Small speakers on a USB sound card are the station speakers. Plug the card into one of the Pi's black USB 2.0 ports (a sound card gains nothing from the blue USB 3.0 ones), and the speakers' USB power into the other. Find the card's id, the name in brackets, and try it:

```bash
cat /proc/asound/cards      # for example:  2 [Audio          ]: USB-Audio - USB Audio
speaker-test -D plughw:CARD=Audio,DEV=0 -t wav -c 2 -l 1
```

Then set `"SoundCard": "Audio"` under `Voice` in `/opt/northpole/hq/appsettings.json`, with your card's id, and restart HQ (`sudo systemctl restart northpole-hq`).

The **Speakers** part of the dashboard's **Santa's voice and ears** drawer shows whether the card is plugged in and for how long, its name, what Santa is saying while he speaks, when he last spoke, and why the last try failed, if it did. Its volume slider sets the card's volume for letters, the train and the speaker test, which HQ keeps in `data/speaker.json` and sets again whenever the card is plugged back in. The idle surprises have a volume slider of their own. HQ can't see the speakers' own power or knob: if a test plays but nothing is heard, check those. A hiss or whine usually goes away with the speakers powered from a separate USB charger.

### Bluetooth on one Pi

The Pi 5's one radio carries the Wi-Fi and the link to the train's hub; Santa's voice goes over USB, so it never shares the radio. If the train drops its link or the hub is out of range, plug in a standard USB Bluetooth adapter and give it the train: set `Train:BluetoothAdapter` to `hci1`.

### Splitting across two Pis

If Santa should speak far from the track, the signal box can run on a second Pi beside the track (a Pi 4 works), with HQ's Pi 5 at the North Pole:

1. Flash the second Pi as above, named, for example, `signalbox`.
2. Publish to both: `PI_HOST=you@np.local SIGNAL_HOST=you@signalbox.local bash deploy/publish.sh`.
3. Run `bash setup.sh hq` on the Pi 5, and `bash setup.sh signalbox` on the second Pi. That sets the signal box's broker address to `np.local`, in its `appsettings.Pi.json`; use HQ's IP address there if `np.local` doesn't resolve.
4. **The broker's password.** `setup.sh hq` opens HQ's broker to the network in [LAN mode](#the-mqtt-broker), with a username and a long random password it makes once and keeps in `/etc/northpole/hq.env` (and gives Santa's ears, in `ears.env`). Copy it to the signal box: read it on the Pi 5 with `sudo grep Mqtt__Password /etc/northpole/hq.env`, put it in `/etc/northpole/signalbox.env` on the second Pi as `SignalBox__Mqtt__Password`, and `sudo systemctl restart northpole-signalbox`.

The safety rules work the same: if the signal box loses HQ, the train brakes.

### Santa's voice from the cloud

Piper is free and works offline. For a livelier Santa, HQ can have each reply spoken by a voice-cloning model on [Scenario](https://www.scenario.com/), in the voice of a clip you give it:

1. Upload a clip of the voice to your Scenario project: one speaker, clean, with no music or echo, under three minutes. Note its asset id.
2. Make a project API key in Scenario. A custom role with **Run** on Models and **Write** on Assets is enough; it needs no Delete. Add its key and secret to `/etc/northpole/hq.env` as `NorthPole__Voice__Scenario__ApiKey` and `NorthPole__Voice__Scenario__ApiSecret`.
3. In HQ's `appsettings.json`, set `Voice:Mode` to `Scenario` and `Voice:Scenario:ReferenceAsset` to the clip's id, then restart HQ.

Each reply is a paid job: HeyGen Voice Turbo, the default model, costs about one Scenario credit and takes about half a minute, while the train travels. Santa's words, with the child's name, go to Scenario and the model's maker. Whenever the cloud fails or takes too long, Piper speaks instead, and the elves' greetings at the mailbox always use Piper. The dashboard's speaker test speaks the way Santa does, so each test costs a credit too.

The dashboard's **Costs** drawer counts his calls to Scenario and the credits Scenario charged for them, in `data/scenario-calls.json`, which keeps no words.

### IKEA smart lights

For [the house joins in](#the-house-joins-in), HQ needs the IKEA DIRIGERA hub's address, a token and the hub's certificate fingerprint:

1. Give the hub a fixed address in your router (a DHCP reservation), say `192.168.1.20`.
2. On the Pi, pair with the hub: run `python3 /opt/northpole/hq/House/pair.py 192.168.1.20`, and press the action button on the bottom of the hub when it asks. It waits up to 10 minutes. It prints the certificate's fingerprint, saves the token to `~/northpole-dirigera/token` without printing it, and lists the hub's lamps and plugs.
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

### Santa's recorded lines

Some of Santa's lines are the same every time, so they can be recorded once, in any voice you like, even one the Pi can't make, while Piper keeps speaking his replies. Put them in `data/lines/` as WAV files with these names; each one there plays in its place, and one that isn't is simply left out:

| File | When it plays |
|---|---|
| `greeting*.wav` (one or more) | At the mailbox as the train takes a letter, one a day in turn, for everyone. Instead of the elves' greeting, which then isn't written or spoken. |
| `arrival.wav` | At the North Pole when the train arrives, just before Santa's reply. Instead of `Voice:ArrivalSound`. |
| `arrival-rudolph.wav` | The same, when Rudolph brings the letter because the train is asleep or snowed in. |
| `home.wav` | Back at the mailbox, after the train's stopping sound, when it brought a letter. |
| `speaker-test.wav` | The dashboard's **Test Santa's voice** with the box left empty. Typed words still go to Piper. |

Keep them mono WAV at the loudness of Piper's speech, so the speakers' volume suits both. The backup takes `data/` with them.

### Santa in another language

Set `Santa:Language` (for example, "Polish"), download a matching [Piper voice](https://github.com/rhasspy/piper/blob/master/VOICES.md), and change the voice name in `piper.service`.

## Using it

**For the children**

1. Point the phone's camera at your card and tap the link.
2. Write today's wish, and tap **Add a drawing** to send a photo of a picture.
3. Leave **Santa reads my answer out loud** on to hear him at the North Pole, or switch it off to keep his answer for the phone.
4. Tap **Send to the North Pole**, and watch the flag go up and the train set off.
5. Santa answers out loud at the North Pole (or says a few kind words, with the switch off), and his letter appears on the phone.
6. In Advent, the **Elf Cipher** sits at the top of the page: tap **Bring it on the train** when a card is waiting, crack it together, and type the answer. Stuck? Ask the elves for a hint.

**For grown-ups**

- Each morning, press the train's green button, unless [sleep mode](#sleep-mode) keeps it connected. The signal box brings the train round to the mailbox before every letter, wherever it is, so moving it by hand does no harm. Swap the six AAA batteries when the dashboard shows them low.
- **Standby.** A connected hub draws about 70 mA just waiting, which empties six AAA cells in about half a day, so after 5 minutes with nothing happening the signal box switches it off, as holding its green button does, and its light goes out. The signal box keeps looking for it, so a press of the hub's green button connects it again within seconds, by itself. Meanwhile letters go as pretend runs. A slider on the dashboard sets the minutes, up to 30, or 0 for never; HQ keeps it in `data/standby.json`.
- The dashboard (`http://np.local/elves`) starts with a row of tiles that stays at the top while you scroll: the train, sleep mode, the idle surprises, Santa's voice and ears, what has been spent today, and the Pi's uptime and temperature, each with a dot for how it's doing, and a tap opens its part. Under them a day bar shows sleep mode's, Ask Santa's and the idle surprises' hours across the day, with a red line for now. Everything else sits in drawers, each with its live state on its bar, so a closed one still says how it's doing. They're all closed when the page opens, and only one is open at a time. The longer explanations fold away under **How it works**. **Train** has the train's status (how long the hub has been connected, its battery in percent and volts, where the signal box last left it, and how fresh the news is, updated every few seconds), the **Listen for the train** switch (see [Safety](#safety)), the **run speed** dial (the speed letters and test runs go at, 50 to start with), and **Train reset**, with its own speed dial (50 to start with) and **Reset train**, which stops whatever is going, puts the run and reset speeds both back to 50, and drives forward at 50 until the mailbox sensor sees the train; if the Pi knows the train is at the mailbox already, it asks before sending it round. Then three things the train can do besides the post, each with one button that starts and stops it, and each waiting for the others to end: a **Test run** (a lap with no letter), a **Dry run** (a pretend train with the real station, while you play the sensors by hand) and the **Train driver** (once **Start driving** is pressed: Forward, Reverse and Stop, a speed slider in steps of 10 up to `MaxSpeed`, and the lights); **Power and night** has the standby and [low power](#sleep-mode) sliders, low power's two switches, and [sleep mode](#sleep-mode) with its hours and **Keep the train connected**; **Family fun** has **Quiz** ([Santa's quiz](#santas-quiz): **Start a quiz** and **End quiz**, the question going on now with what Santa heard and the buttons that put him right, the next quiz to read and change, and the quizzes played) and **Idle surprises** (the switch, its hours, its own volume, your town for the weather report, when the next one is due, and **Try one now**); **Santa's voice and ears** has **Speakers** (a **Speakers** switch: off, nothing plays at the station, Santa's letters, the train's sounds and the idle surprises included, and the surprises keep to the board's lines, until it's switched on again; HQ keeps it in `data/speaker.json`, so it holds through restarts. Then whether their sound card is plugged in and for how long, what Santa is saying, when he last spoke, a **volume** slider for letters, the train and tests, and **Test Santa's voice**, with a box for your own words), **Microphone** (for [Ask Santa](#ask-santa): whether Santa's ears are running and listening, the **Microphone** switch and its hours, **Talk to Santa** and **End chat**, today's questions, and the questions with Santa's answers); **Costs** has Claude (whether HQ has a key, and what the letters, the day's jokes, the chats and the quizzes have cost in dollars and tokens) and, with a cloud voice, Scenario's Creative Units; and a red drawer, **The Pi**, has the Pi's temperature and throttling, each of the family's [tag in the logs](#the-logs) beside their name, and **Reboot** and **Shut down** for the whole Pi. A worried or sad letter, or something worrying said to Santa, shows as an alert at the top.
- Any page added to a phone's home screen gets the mail train's own icon: a red engine pulling a letter, drawn by `src/NorthPole.Hq/icons/make-icons.py`.
- **Letters & shopping list** (`http://np.local/letters.html`, linked from the dashboard's top bar) opens with **This December**: the wishes so far, a square for each day of the season and each of the family, darker for more wishes, and each child's **Extra wish today**. Below it is every letter with its mood and Santa's reply, and the shopping list beside it, one gift idea a row to tick off. A wish asked for again in a later letter stays one row, and ticking it ticks it everywhere. A row of name buttons shows everyone or one of the family, and **Print the shopping list** prints the list on its own. **Delete the letter** takes a letter away for good, with its gift ideas, its drawing and Santa's recording, once Santa has answered it.
- **The Train Driver card** on **QR cards** opens `http://np.local/D/` with the card's own code (like the children's cards): the train's status, the **Listen for the train** switch, and **Start driving**, then the driver's Forward, Reverse, Stop, speed and lights, with no PIN, no test run and no dry run. Anyone on the home Wi-Fi with the card can drive; the signal box keeps its speed cap, won't drive during a mail run, and brakes if HQ goes quiet. **Stop** works there too, and ends a mail run as it does on the dashboard.
- **Elf Cipher** (`http://np.local/cipher`, in the dashboard's top bar while `Cipher:Enabled` is on) holds the password, the timetable and every card. **Draft the empty cards with Claude** writes the ones not written yet, one after another, for about a cent each. Open a card to see it as the children will, change its words, **Redraft this card** with a note for Claude, **Hold this day back** for a day away, or **Send it now, to try**, which sends the train for it whatever its day. **Clear progress** puts every card back to unsent and unsolved afterwards, keeping the words and the password. Save the password before 1 December: each card's letter is the next one of it, and until then a won letter shows as a star.
- **Lost card?** On **QR cards**, click **Lost this card? Make a new code** under it, the train driver's card included. The old card and any LEGO mosaic of it stop working at once, and the new card is ready to print.
- **After a power cut** everything starts by itself, and today's unfinished letters carry on. If the dashboard shows the train Offline, press its green button, and make sure it's back at the mailbox before the next letter. For a planned shutdown, use the dashboard's **Shut down** (or `sudo poweroff`) rather than pulling the plug.
- **The Pi**, the red drawer at the bottom of the dashboard, starts with the Pi's health: how long it has been up, counting on each second, and when it last booted, then, from `vcgencmd measure_temp` and `vcgencmd get_throttled`, its temperature (amber from 70 °C, red from 80 °C, where the Pi 5 starts slowing itself down) and any under-voltage, capped speed, throttling or soft temperature limit, now or since the last boot. Those since-boot flags clear only at the next reboot. Under-voltage means the power supply or its cable can't keep up. Below that, it reboots or shuts down the whole Pi after you confirm. The train brakes and lets go of the hub first, and a few seconds later the Pi goes. After **Reboot** the page waits and reloads itself when HQ is back, in about a minute. After **Shut down** it tells you once HQ has stopped; unplug the power only when the Pi's light stays red, and plug it back in to start it again.

## Backups

Some of what matters lives only on the Pi's card: the QR card codes (a new code means a new card and a new LEGO mosaic), every letter with its gift ideas and what's been bought, the drawings and Santa's voice files, and the settings that hold your family. A fresh card starts without them, so keep snapshots off the Pi.

- **On the Pi, every night:** `setup.sh` installs `northpole-backup` and a timer that snapshots HQ's `data/` folder and the settings files into `~/northpole-backups` at 03:15, keeping the newest 14. Those protect against mistakes, but not against losing the card. `northpole-backup check` says how old the newest one is, and fails when it's over two days old. `bash setup.sh backup` adds just this to a Pi that's already set up.
- **On your PC, daily:** `.\deploy\backup.ps1 -PiHost pi@np.local` copies the Pi's snapshots that the PC doesn't have yet into the backup folder, and tidies it: it keeps the last 7 days, the Sundays of the last 4 weeks, the 1st of each of the last 6 months, and always the newest 7, so a train packed away for the summer keeps its last week. `-Schedule` adds a Windows task that runs it at 08:00 and at each sign-in, catching up if the PC was off. Before you reflash the card, run it by hand with `-Now`, which makes a fresh snapshot first. The folder is `Documents\NorthPole backups` unless the `NORTHPOLE_BACKUPS` environment variable names another (`-To` overrides both); a cloud-synced folder gives a copy away from the house as well.
- **Checking on it:** each run adds a few lines to `fetch.log` in the backup folder, and warns there when the newest snapshot is over 48 hours old. The task's Last Run Result in Task Scheduler says the same: 0 is fine, 0x2 means a copy failed, 0x3 means there's no recent snapshot. While the train is packed away, switch the task off in Task Scheduler, or it warns every day.
- **The secrets stay out:** snapshots never hold the Claude key or the PIN from `/etc/northpole/hq.env`. Keep those in your password manager, and keep the family's settings in `appsettings.json` rather than `hq.env`, so snapshots carry them.

To restore, after a fresh card or on a new Pi: publish and run `setup.sh` as usual, then

```powershell
.\deploy\restore.ps1 -PiHost pi@np.local     # copies the newest snapshot over and prints the line below
```

```bash
sudo bash ~/northpole-setup/restore.sh ~/northpole-np-20261215-210000.tar.gz
```

`restore.sh` stops HQ and the signal box, sets aside what's there in `/var/backups`, unpacks the snapshot and starts them again. Put the key and the PIN back in `hq.env`, and every card works as before.

## Safety

HQ, and the AI behind it, can only *ask* the signal box to do things. The signal box decides:

- Every speed request is clamped to `MaxSpeed`.
- Every leg has an arrival timeout, after which the train brakes and the run reports a failure.
- If the link to HQ drops while the train is moving, it brakes at once.
- Below `LowBatteryPercent`, the train stays put: test runs and spins are refused, and letters go as pretend runs.
- If the signal box stops, its MQTT "last will" tells HQ the train is offline.
- An idle surprise asks for a spin like any other run, and the signal box refuses it unless the train is awake, resting and known to be at a station. A letter stops a spin at once.
- **Stop test run**, and the train driver's **Stop**, brake at once and end the run in progress; Stop also ends a letter's run, and Rudolph takes the letter.
- **Listen for the train**, a switch on the dashboard and the Train Driver page. Switched off, the signal box brakes, ends any run (the page asks first), lets the hub go and stops looking for it, so letters go as pretend runs until it's switched on again; it's the way to hand the train to another controller, such as the LEGO app. HQ keeps the switch in `data/standby.json` and hands it to the signal box with the train's other settings, so it stays off through restarts and sleep mode's mornings; starting a dry run switches it on. Switched on, the signal box keeps looking for the hub whenever it isn't connected (from start-up, after the standby, and after a dropped link) except in sleep mode: press the hub's green button if its light isn't flashing.
- The train driver works only between mail runs, after **Start driving**, and a letter sent while an elf is driving goes as a pretend run, leaving the train with the driver. A change of direction stops the train first, then pulls away the other way.

The dashboard is behind a PIN, rate-limited to five tries in five minutes. HQ runs as your user; the only thing it can do as root is reboot or shut down the Pi, through a sudo rule for exactly those two commands, and only the dashboard asks it to.

### The MQTT broker

The broker carries the train's commands, the children's first names on their way to the station board, and the words Santa's ears hear, so it listens on the Pi itself, on 127.0.0.1 and ::1, where HQ, the signal box and the ears all run. Nothing else on the Wi-Fi can reach it.

**LAN mode** (`Mqtt:Lan`) opens it to the network, for a signal box on a [second Pi](#splitting-across-two-pis) or a [digital twin](#making-it-your-own), and only with a username and password: HQ won't start the broker in LAN mode without them, refuses any client that doesn't give them, and logs only that client's id. They live with the other secrets, readable by root only: HQ's in `/etc/northpole/hq.env` (`NorthPole__Mqtt__Username`, `NorthPole__Mqtt__Password`), the ears' in `ears.env` beside it, and a split signal box's in `signalbox.env` on its own Pi. `setup.sh hq` and `setup.sh signalbox` set it up for a split; one Pi stays on the Pi itself.

### The logs

The logs of HQ, the signal box and the ears (`journalctl`) never name a child and never hold what anyone wrote or said: not a letter, a question, a quiz answer, a greeting, Santa's reply or what the ears heard, only how many words. No card code goes in them either: the codes show only on the dashboard's cards. Each of the family goes by a short tag instead, such as `child-3f9a`, made from their profile id with a secret HQ keeps in `data/log-tags.key`, so it stays the same on every run and can't be guessed from a name. The dashboard's **The Pi** drawer shows each tag beside its name. The letters, questions and answers themselves stay in `data/` and on the dashboard, for the grown-ups.

### Plain HTTP on the home Wi-Fi

HQ serves its pages over plain HTTP on port 80, which keeps the QR address short enough to build in LEGO tiles and needs no certificate on a home network. Anyone on the same Wi-Fi could read the traffic, a child's card code included, so this is an accepted risk for a trusted home network only: never put the Pi on a guest or public network, or open port 80 to the internet.

## Troubleshooting

| Symptom | Likely cause | What to do |
|---|---|---|
| A card opens nothing | The phone can't resolve `np.local` (some Android phones), or it's on another network. | Join the same Wi-Fi. If `http://np.local` fails in the phone's browser, set `Qr:BaseUrl` to the Pi's IP address and reprint. |
| Santa sounds like a template | No API key, a wrong one, or no internet. The log says it's using the offline Santa. | Put the key in `hq.env` and restart HQ. |
| No voice, but the reply shows | Piper isn't running. | `systemctl status piper`; the first setup needs internet to download the voice. |
| No sound at the station | The speakers' sound card isn't plugged in or isn't named, or the speakers are off. | The **Speakers** part of the dashboard's **Santa's voice and ears** drawer says whether HQ sees the card and why the last try failed. `Voice:SoundCard` must match the name in brackets in `/proc/asound/cards`. Check the speakers' power and knob. |
| "Bluetooth adapter hci0 not found" | The Pi's Bluetooth is off. | `sudo rfkill unblock bluetooth`; remove any `dtoverlay=disable-bt` from `/boot/firmware/config.txt`; reboot. |
| "Looking for the hub: press its green button" every half hour | The hub is off, after the standby or by hand, out of range, or connected to the LEGO remote. | That's normal while it's away. Press the hub's green button within a few metres of the Pi, with the remote switched off. |
| The train runs past the North Pole and times out | The HC-SR04 doesn't see the train. | Check the divider and the Trig wire, aim it across the rails, and raise `DetectWithinCm` a little. |
| The return leg times out | The magnet misses the contact, or it switches the other way. | Bring the magnet within 1.5 cm; check with `pinctrl get 17` with and without it, and flip `ActiveLow` if needed. |
| The train stops short of or past a platform | Speed and sensor position. | Move the sensor, or tune `CruiseSpeed` and `ApproachSpeed`. Weak batteries slow it too. |
| The flag doesn't move | No hardware PWM. | Make sure `dtoverlay=pwm,pin=18,func=2` is in `/boot/firmware/config.txt`, then reboot. The log names the PWM it found, "Mailbox flag servo on pwmchip0 channel 2" on a recent Pi 5; nothing else may claim GPIO18, such as an SPI overlay. |
| The signal box logs "Couldn't find the default GPIO chip" | libgpiod isn't installed; the Pi 5 reaches its GPIO through it. | `sudo apt install libgpiod2` on Bookworm, `libgpiod3` on Trixie, or run `setup.sh` again. |
| The train drops its Bluetooth link | The hub is far from the Pi, or the one radio is busy with the Wi-Fi. | Give the train a USB Bluetooth adapter (`Train:BluetoothAdapter` `hci1`). |
| The Pi resets when the flag moves | The servo draws too much from the Pi. | Give the servo its own 5 V supply, with a shared ground. |
| The station board is lit but blank, or shows solid blocks | Contrast, or the LCD was never started. | Turn the trimmer. If the top row stays solid, check RS, E and D4 to D7, and that the signal box is running. |
| The signal box waits for the MQTT broker | HQ isn't running, or, split across two Pis, can't be reached or doesn't take its password. | `systemctl status northpole-hq`. Split: check `Mqtt:Host` in the signal box's `appsettings.Pi.json`, and that `signalbox.env` has the password in HQ's `hq.env`: the signal box logs "refused this client's username and password" when it doesn't. HQ logs "The MQTT broker didn't start" in LAN mode with no username and password. |
| A letter starts with the train going round to the mailbox, even when it's there already | Every letter does: the train comes round to the mailbox first, so each letter starts the same way, greeting and all. | Nothing's wrong. |
| Santa doesn't answer "Hello Santa" | The microphone is off, it's outside its hours, the station is busy, or the ears aren't running or have no wake word model. | The **Microphone** section says whether Santa is listening and, if not, why; it shows the last "Hello Santa" heard and why it wasn't answered. `journalctl -u northpole-ears` shows the ears' side, with each "Nearly Hello Santa" and its score: if your voices keep landing just under `AskSanta:WakeThreshold`, lower it. Speak within a metre or two, and try **Talk to Santa** to check the rest. |
| Santa wakes up by himself | Something on the TV or in the room sounds like "Hello Santa". | Raise `AskSanta:WakeThreshold` (to 0.3 or 0.5), or set the microphone's hours to when the family is about. |
| Idle surprises never happen | They're off, which is how they start, it's outside their hours, sleep mode is on, or something happened in the last few minutes. | Switch them on under **Family fun**: it says when the next one is due, and **Try one now** plays one at once. |
| Santa's weather report has no home | No town on the dashboard or home in the settings, or no internet. | Type your town under **Idle surprises** and press **Save**; if Open-Meteo doesn't know it, try its name in English or a bigger town nearby. |
| The wish page says the North Pole is asleep | [Sleep mode](#sleep-mode) is on, in its hours. | Wait for the morning, or switch it off in the dashboard's **Power and night** drawer. |
| An app won't start after a settings change | A JSON mistake. | `python3 -m json.tool` on the file shows where. |
| HQ won't start: "family.json is damaged" | The file holding the card codes is broken. | Restore `data/family.json` from a backup. Don't delete it: every child would get a new code, and the printed cards and LEGO mosaics would stop working. |

## Making it your own

- **Your family's world.** `Santa:FamilyLore` is the easiest way to make Santa feel real: elf names, pets, traditions.
- **Another train or layout.** Set the hub ports and speeds in the signal box settings, and move the sensors to your stations.
- **Different sensors.** Each station takes a magnetic contact, an IR module or an HC-SR04, or none at the mailbox.
- **Santa's personality.** Edit the prompt in `src/NorthPole.Hq/Santa/SantaPrompt.cs`.
- **The cipher's puzzles.** The head elf's brief for Claude, and the kinds of card, are in `src/NorthPole.Hq/Cipher/CipherWriter.cs`.
- **A digital twin.** Subscribe to `northpole/#` on port 1883 and mirror the train, in Unity or anything else; `NorthPole.Contracts` has no dependencies, so its files copy straight in. From another machine, switch the broker to [LAN mode](#the-mqtt-broker) and connect with its username and password.
- **Your own music.** WAV files in `data/music/` take turns with the music-box carols in the idle surprises.
- **A keepsake.** Every letter is in `data/wishes.json`, ready to print after Christmas.

## Project status

Santa's Mail Train runs on its real hardware, and has since November 2026: a Raspberry Pi 5 driving a LEGO City train over Bluetooth, with the station sensors, the mailbox flag, the signal lights, the station board, the speakers and the microphone. The whole system also runs end to end in simulation on a computer, as in [Try it on your computer first](#try-it-on-your-computer-first).

It was built for one layout and one set of parts, so expect some tuning on yours, and please open an issue if something doesn't work.

## Contributing

Issues and pull requests are welcome: a fix for your setup, a better LEGO build, Santa in another language, or a question about any of it.

The code arrives here as releases, each one a single commit and a tag. A pull request merged here is carried into the next release, so nothing is lost when one comes. There's no contributor licence agreement: by opening a pull request, you agree that your work is shared under the project's MIT licence.

## License

Everything here is [MIT](LICENSE), except the wake-word model `deploy/pi/ears/models/hello_santa.onnx`, which is [CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/) because its training data carries that licence. Use it only in non-commercial projects, or train your own (see [Ask Santa](#ask-santa)).

LEGO® is a trademark of the LEGO Group, which does not sponsor, authorise or endorse this project. Claude is a trademark of Anthropic. Santa's voice comes from [Piper](https://github.com/rhasspy/piper) and its voice models, which have their own licences.
