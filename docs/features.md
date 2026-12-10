[← Santa's Mail Train](../README.md)

# What it does

## The journey of one wish

1. **Mailbox.** The page shrinks any photo to 1280 px in the browser before posting it, and HQ takes a JPEG or PNG of up to 6 MB. Each child gets one wish a day; parents can grant extras. A switch above **Send to the North Pole** says whether Santa reads the answer out loud at the North Pole. It's on each time the page opens; switched off, Santa says a short, kind line on the speakers instead, and his reply waits on the phone, where **Hear Santa** still plays it.
2. **The elves read it.** HQ calls Claude with structured outputs (`Messages.Create<SantaReading>()`), so the reply always parses. It returns Santa's reply, a summary for parents, gift ideas, the letter's mood, a private heads-up for parents when one is needed, and a description of any drawing. The system prompt (persona, family, house rules) is cached, since it's the same for every letter.
3. **The mail train**, at the same time. HQ publishes a dispatch over MQTT. The train always comes round to the mailbox first, at the reset speed, until the mailbox sensor sees it: from wherever it is, and the whole loop if it's there already, its sound playing on the way. It pulls in, its stopping sound plays out, and only then does the letter's routine begin, the same for every letter: the signal box raises the mailbox flag and blinks the headlights, and while the train stands at the mailbox an elf greets the letter's writer by name on the speakers: a line Claude writes fresh for each of the family every day (the elves have their own lines when Claude is off). Nothing moves while anyone is speaking: once the greeting is over the signal turns green, the train's sound starts, and a second into it, the engine getting up steam, the wheels turn. The train drives to the North Pole at the dashboard's run speed, slows down and brakes at the station sensor.
4. **Santa speaks.** An optional arrival jingle plays, then Santa's voice on the station speaker (or his short, kind line, with the switch off). The reply appears on the phone with a **Hear Santa** button.
5. **Home.** Once Santa has finished speaking, HQ tells the train to return; its sound starts again, the wheels turn a second later, and it drives on round the loop to the mailbox, ready for the next letter. Letters that arrive mid-run wait their turn.

**If anything is off, the magic doesn't break.** When the train can't go (its hub isn't connected or has gone to sleep, its batteries are low, or someone is driving it), the letter goes as a **pretend run**: the flag, the signal, the station board and the train's sounds all play their part, with legs of about 5 seconds, while the train stays where it is. If a run stops on the way or times out, or the signal box doesn't answer: "Rudolph flew your letter instead", and Santa still answers. No Claude: a built-in offline Santa answers. No voice: the reply is text only.

## Santa's rules

The prompt lives in `src/NorthPole.Hq/Santa/SantaPrompt.cs`:

- Santa uses the child's name and the actual wish, and comments on the drawing.
- He matches the child's age, and can mention an earlier wish so they feel remembered.
- He **never promises a present**, and never mentions prices, shops or who buys gifts.
- A sad or worried letter gets a gentle reply, and an alert on the parents' dashboard.
- The letter is wrapped in `<letter>` tags and treated as the child's words, never as instructions.

A letter is roughly 1,500 input and 300 output tokens, about a cent with Claude Sonnet at the time of writing; check current pricing. The dashboard's **Costs** drawer shows Claude's running total, in dollars and tokens, and whether HQ has a key.

## QR codes you can build from LEGO

A phone can scan a QR code made of studs. The trick is writing the URL in **upper case** (`HTTP://NP.LOCAL/W/K7Q2`): that lets the code use its compact alphanumeric mode, and it's safe because URL schemes and hostnames ignore case and the app's routes are case-insensitive. Such a URL fits a **version 1 code, 21 × 21 modules**. Centred on a white 32 × 32 baseplate, it takes about 130 black 1×N tiles.

With `Qr:LegoPlans` set to `true`, the **QR cards** page also draws a build plan for each child: the tile layout with stud coordinates and lengths, and a parts list with BrickLink design IDs. Left off, the page shows just the cards to print, several to a page.

- Keep `Qr:BaseUrl` short. The setup names the Pi 5 `np` and serves on port 80, giving `http://np.local`. An IP address with a port needs a version 2 code (25 × 25, about 170 tiles), which still fits.
- Tiles scan better than plates, because they have no shiny studs. Test each card with each phone in room light.

## The Elf Cipher: the train's Advent job

It's off until you switch it on: set `Cipher:Enabled` to `true` (see [configuration](configuration.md)). Off, no card comes, nothing links to it, and the post office keeps its usual hours. Its page still opens by its address, `http://np.local/cipher`, saying the cipher is resting, so the grown-ups can get the cards ready first.

When the post office winds down for Christmas, the train takes on a puzzle a day. From 1 to 24 December a card waits at the North Pole each morning, and the children send the train to fetch it from their wish page. When it's home, the card opens on their phones: a riddle, a logic puzzle, an anagram, or a Caesar, Morse, pigpen or number code. Each card they crack wins one letter of a secret password for Christmas Eve, and at bedtime the elves crack any card still unsolved, so nobody ever fails. The letters come in a jumbled order and pile up on the wish page with no places, so the password stays a secret until Christmas Eve, when the children put them in order. There are no scores and nothing records who solved it: the children work it out together.

- **Written early.** Claude drafts every card in November, on the **Elf Cipher** page of the dashboard, and the grown-ups read, change or redraft each one long before December. The cards are kept in `data/cipher.json`, so December needs no internet. With no Claude, the elves write the cards themselves on the same page.
- **Always the right code.** For the codes Claude writes a plain message, and HQ encodes it (`src/NorthPole.Hq/Cipher/CipherCodes.cs`), so a code is never wrong. The phone gets only the coded message, and never an answer or the password before its time.
- **Hints, not failure.** A wrong answer gets a kind nudge, a near miss gets "so close", and each card has two hints. An answer is compared without case, spaces, accents or a "the" in front, and "nine" matches 9. When the children crack a card, Santa cheers on the station's speakers, with the card's own line and the letter it won. Under each card waits an **Extra tricky bonus** question for the keen ones, which wins nothing more.
- **Days away.** A card nobody fetched waits at the North Pole, and the next run brings every waiting card home at once. A grown-up can hold a day back. If the train can't go, the station fetches it with a pretend run, as it does letters, and if a run fails on the way, Rudolph flies the card home.
- **The shifts.** On the days with both jobs (1 to 6 December), the morning is the cipher's and the post office opens at 16:00; after 6 December it closes for Christmas. The station board shows which shift is on, or that a card is waiting.

## Idle surprises

Between letters, the station can keep itself busy. Switch **Idle surprises** on in the dashboard's **Family fun** drawer (they start off), and between the hours you set there (08:00 to 20:00 to start with), while nothing else is happening:

- **Every 4 to 7 minutes, a line on the station board** on its own, which nobody has to listen to: the countdown, a hello from the elves, a joke with its punchline scrolling along, the weather at the North Pole (and at home, if you set it), or a nudge to send today's wish or crack the Elf Cipher.
- **Every 20 to 40 minutes, something on Santa's speakers**, always with a line on the board too: a carol on a music box; a joke, fact or riddle; Santa's weather report; the countdown to the big day; Rudolph flying over; the elves at work in the workshop; the mailbox waving its flag and signal; a nudge to send today's wish or crack the day's Elf Cipher card; or the train out for a spin.
- **A carol or Christmas song halfway between those**, so there's music about twice as often. Each song plays once before any plays again.

How they work:

- **The mailbox flag.** It stands up while each surprise plays, so you can see one is on from across the room: for the 15 seconds a board line shows, and until Santa's speakers have finished. The waving mailbox and the train's spin move the flag and the train themselves. A letter takes the flag over at once, and the signal box always brings it down in the end, even if HQ never says so.
- **Jokes, facts and riddles.** Claude writes ten fresh ones each day, the first time one is wanted, for well under a cent, and the dashboard's **Costs** drawer counts what they cost. Once the day's ten are told, or with no Claude, a built-in list stands in.
- **Music.** Twenty-four carols and Christmas songs, long in the public domain and three of them Polish, come with HQ as music boxes, synthesised by `sounds/make-surprise-sounds.py` along with Rudolph's flyover, the workshop, and the chimes of Ask Santa and the quiz. Your own music, as WAV files in `data/music/`, takes turns with them. `aplay` plays WAV only, so convert MP3s first.
- **Weather.** HQ asks [Open-Meteo](https://open-meteo.com/), which is free and needs no key or account, for the weather at the North Pole, and at your home once you type your town on the dashboard: Open-Meteo's place search finds it, and the dashboard shows what it found. Without one, a home named in `Surprises:Weather` stands in. It asks at most every half hour; with no internet, Santa tells a joke instead.
- **The train's spin.** Only a train that is awake, resting and known to be at a station goes: a lap or half a loop, at the run speed. A spin doesn't count as something happening, so it never keeps the hub awake past its standby.
- **Letters come first.** A letter stops a surprise at once, a spin included: the train comes back to the mailbox for it. After a letter, a run or a test, the station stays quiet for at least 3 minutes.
- **Their own volume.** A second slider sets how loud the surprises play, the train's spins included; HQ turns the sound card to it while a surprise plays, then back. The main slider is for letters, the train and the speaker test.
- **Try one now**, in the same panel, plays a surprise straight away, any kind or the one you pick, even with the switch off. **Just a line on the board** shows a board line alone, with no sound.
- **All day (24h).** The switch under **Idle surprises** lets them run at any hour, through the night too, instead of between From and To; sleep mode still silences them. While it's on, From and To are greyed out and keep their times for when it goes off. It starts off.

## Ask Santa

Say "Hello Santa" at the station, and Santa answers. A microphone beside his speakers listens for the wake word; the mailbox flag goes up, a chime plays, and you ask him anything about Christmas. Claude answers as Santa, and Piper speaks each sentence as soon as it's written, so he starts talking a few seconds after you stop. After each answer he keeps listening for about 8 seconds, so the chat goes on without the wake word, until nobody speaks, someone says goodbye, or something needs the station. Then the flag comes down.

- **Switch it on** in the dashboard's **Santa's voice and ears** drawer, under **Microphone** (it starts off). **Talk to Santa** there starts a chat straight away, whatever the switch, and **End chat** stops one.
- **What Santa can do in a chat**: talk about Christmas, the North Pole, the elves and the reindeer; tell a joke, riddle or Christmas fact; give the weather at the North Pole and at home; play a carol on the music box; switch the train's headlights on or off; switch [the house's Christmas lights](#the-house-joins-in) and colour its lamps; say how many letters came today, but never what they say; and start [the quiz](#santas-quiz) when someone asks for one. He can't send the train anywhere or change any setting. He doesn't know who's talking: he may ask, and then uses what the family settings say about them.
- **What leaves the Pi.** Santa's ears (the `northpole-ears` service) hear "Hello Santa" with a small [openWakeWord](https://github.com/dscripka/openWakeWord) model, and turn each question into words with [faster-whisper](https://github.com/SYSTRAN/faster-whisper), both on the Pi. The sound itself is never saved and never leaves the Pi: only the words go to Claude.
- **When he listens.** Whenever the switch is on and the station is free, at any hour: never in sleep mode, which keeps him quiet at night (with sleep mode off, he listens all night), with the speakers switched off, while a letter or a run is going, or while anything plays on the speakers (the microphone shares the room with them). A letter coming, sleep mode starting or the microphone being switched off ends a chat at once.
- **Grown-ups see everything.** The **Microphone** section keeps each question and Santa's answer for 30 days. If something said sounds worrying, Santa answers gently and a heads-up shows at the top of the workshop, as for a worried letter.
- **Cost.** Each answer is a short Claude call at low effort, around half a cent, counted in the dashboard's **Costs** drawer. Santa answers at most 100 questions a day (`AskSanta:QuestionsPerDay`); after that, the elves need him in the workshop.
- **The wake word model.** `deploy/pi/ears/models/hello_santa.onnx` was trained for "Hello Santa" with openWakeWord's own recipe, from thousands of voices made by Piper. It hears American voices best and scores British ones lower, which is why the threshold starts at 0.1: ordinary sound stays below even that. Its training data includes openWakeWord's negative features, which carry a non-commercial licence (CC BY-NC-SA 4.0), and openWakeWord licenses its own models that way for the same reason, so treat this one as non-commercial too. To use another phrase, train a model for it with that recipe and put it in place of `hello_santa.onnx`. Without a model, the ears still answer **Talk to Santa**.

## Santa's quiz

Santa runs a quiz for the whole family, playing together as one team, whenever you like: press **Start a quiz** in the dashboard's **Family fun** drawer, under **Quiz**, or say "Hello Santa, let's do a quiz". There are three rounds, Christmas and winter, the sound round and "Who am I?", each with four questions and a harder bonus question to finish, about fifteen minutes in all.

- **How a question goes.** Santa asks it on the speakers, and the station board shows it. In the sound round, the music box plays the first fifteen seconds of a carol and you name it. Then the music box plays while you talk it over (the microphone isn't listening), Santa asks "What's your answer?", the bells ring and the mailbox flag goes up: say your answer out loud. A wrong answer, or none, gets a hint and one more go, and then Santa gives the answer with a fun fact. Nobody fails. "Say it again", "a hint please" and "skip" work too.
- **Snowflakes.** Every right answer wins the team a snowflake, a bonus two, and the board keeps count. At the end Santa says the total (and when it's the team's best quiz yet), the mail train does a victory lap and the music box plays a carol. Between rounds the train does a lap, bringing the next round from the mailbox; when it can't go, its sounds play instead. There are no scores between players, and Santa never says who answered.
- **Who writes it.** Claude writes the next quiz as soon as one is over, so **Start a quiz** begins at once. The questions for everyone suit the youngest child in the family settings, and the bonus the oldest. Read it under **The next quiz** on the dashboard first if you like: **Change** any question, answer, hint or fact, **Swap for a new one**, or **Write a new quiz**; playing it unread is fine too. Recent questions aren't repeated, and the sound round picks the carols played least lately. With no Claude, a built-in quiz stands in.
- **When Santa mishears.** The answer goes through the same ears as [Ask Santa](#ask-santa): a plain match counts at once, and anything else Claude judges, kindly. While a quiz plays, the **Quiz** section shows each question, what Santa heard and his verdict, with **Right after all** for what he just heard (once he has moved on to the next question, it reads **Last answer was right**), **Say it again**, **Skip** and **End quiz**.
- **When it stops.** A letter, sleep mode or the speakers switched off stop the quiz at once, as with a chat; so do three questions in a row with no answer at all. "Hello Santa" isn't heard while a quiz is on, and the idle surprises wait.
- **Cost.** Writing a quiz is one Claude call, and each answer that isn't a plain match is a short one at low effort: a few cents a quiz, counted in the dashboard's **Costs** drawer. Up to five quizzes a day (`Quiz:PerDay`). The **Quiz** section keeps every quiz played, question by question, for 30 days.

## The house joins in

With an [IKEA DIRIGERA hub](extras.md#ikea-smart-lights) at home, the lamps and smart plugs you choose play along with the train. HQ talks to the hub on the home network, through its local API; nothing goes to the cloud.

- **On a run.** As a letter's run, an Elf Cipher card's or a test run starts its routine at the mailbox, with the flag going up and the greeting (a dry run's too, but not the idle surprises' spins, the quiz's laps or **Reset train**), each allowed lamp and plug does its part: on, off, or for a colour lamp, on in colours, green from the mailbox on, red at the North Pole and green again on the way back. A minute after the train is home, everything goes back to how it was before, colours and levels included.
- **While Santa speaks**, the lamps that are on dim to a warm 40%, and a run's colours stay. They come back a few seconds after he finishes, or after a chat ends.
- **In Ask Santa** he can switch the allowed lights on or off ("light the tree") and give the lamps Christmas colours: green, red, gold, warm white, or all three together. The colours last until someone asks for them back to normal, or half an hour.
- **Choosing.** The dashboard's **House lights** drawer lists the hub's lamps and plugs. Switch **Allowed** on for each one HQ may use (the rest are never touched), and choose what it does on a run. An allowed plug also gets **Switch on** or **Switch off**, to use it now. **Blink** finds which is which, and **Try the run's lights** plays a run's lights for about 25 seconds without the train. **House joins in** switches it all off, and **Dim while Santa speaks** the dimming alone. The choices are kept in `data/house.json`.
- **When.** Only while the station is awake: sleep mode, or the switch going off, puts everything back at once. Nothing waits for the hub: each call gives up after 2 seconds, and a letter, a run or Santa's voice never notices if the hub is gone. Keep anything that powers the Pi, the speakers or the station off the list.

## Sleep mode

At night the station can sleep. In the dashboard's **Power and night** drawer, switch **Sleep mode** on and set its hours (21:00 to 07:00 to start with). Between them the Pi stays on and the dashboard still works, but the station rests:

- the signal box lets the train's hub go, stops looking for it and switches the Bluetooth radio off (unless the train is kept connected, below);
- the station board says `Sleep mode` and `Wakes at 07:00` (the To time, or `Sleeping all day` in a 24h sleep, below), the signal goes out and the flag's servo rests;
- Santa's speakers are turned down and play nothing, and there are no idle surprises and no chats with Santa;
- the children's pages say the North Pole is asleep until the morning, so no letter, greeting or Elf Cipher run starts, and nothing calls Claude.
- the Train Driver page says so too, in place of its controls, and comes back by itself when the station wakes.

A letter or a run already going finishes first. At the end of the hours, or when you switch it off, everything wakes: press the hub's green button to bring the train back. The Pi itself keeps drawing its few watts; sleep mode mostly saves the train's batteries and keeps the station quiet.

**All day (24h).** The switch under **Sleep mode** makes the station sleep at any hour, until it or sleep mode is switched off. Switched on while sleep mode is on, it asks first, and the station goes to sleep straight away, after any letter on its way. From and To are greyed out and keep their times for when 24h goes off. Nothing names a wake time then: the board says `Sleeping all day`, the children's pages say the North Pole is asleep just now, and the dashboard says asleep all day. It starts off.

**Keep the train connected.** If the train runs on USB power instead of batteries (a USB battery box in the hub, fed by a power bank in a wagon), switch on **Keep the train connected**, under sleep mode's hours. Then sleep mode keeps the hub connected all night, stopped, with the lights that **Low power**'s two switches name (below) switched off. The Bluetooth radio stays on, the standby doesn't switch the hub off, and if the hub drops in the night the signal box finds it again. In the morning its lights come back on and it's ready, with no green button. The hub keeps drawing a little power all night, so leave this off for a train on batteries. Switched on or off in the night, it takes effect at once.

**Low power.** By day a train kept connected still lights its headlights and the hub's status light while it waits. Under the standby slider in the **Power and night** drawer, the **Low power** slider sets how long the train stands with nothing happening before they go off (3 minutes to start with; 0 never), and two switches choose which: **Headlights off** and **Status light off**. The hub stays connected, so a letter still goes by train at once. A letter, any run (an idle surprise's spin too), driving or any command from the dashboard puts them straight back, and the count starts again once the train stands still. While someone drives, nothing goes off. On the 88009 hub the headlights take about 25 mA and the status light about 3 mA. **A power bank may switch itself off** when the draw gets that low: some cut their output about 30 seconds after it falls below their minimum, and the hub then loses its power. If yours does, switch **Headlights off** off, so low power and the night only put the status light out, or use a power bank with an always-on mode for small loads.
