[← Santa's Mail Train](../README.md)

# Safety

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

The dashboard is behind a PIN, rate-limited to five tries in five minutes, counted for all phones and laptops together. HQ runs as your user; the only thing it can do as root is reboot or shut down the Pi, through a sudo rule for exactly those two commands, and only the dashboard asks it to.

## The MQTT broker

The broker carries the train's commands, the children's first names on their way to the station board, and the words Santa's ears hear, so it listens on the Pi itself, on 127.0.0.1 and ::1, where HQ, the signal box and the ears all run. Nothing else on the Wi-Fi can reach it.

**LAN mode** (`Mqtt:Lan`) opens it to the network, for a signal box on a [second Pi](extras.md#splitting-across-two-pis) or a [digital twin](../README.md#making-it-your-own), and only with a username and password: HQ won't start the broker in LAN mode without them, refuses any client that doesn't give them, and logs only that client's id. They live with the other secrets, readable by root only: HQ's in `/etc/northpole/hq.env` (`NorthPole__Mqtt__Username`, `NorthPole__Mqtt__Password`), the ears' in `ears.env` beside it, and a split signal box's in `signalbox.env` on its own Pi. `setup.sh hq` and `setup.sh signalbox` set it up for a split; one Pi stays on the Pi itself.

## The logs

The logs of HQ, the signal box and the ears (`journalctl`) never name a child and never hold what anyone wrote or said: not a letter, a question, a quiz answer, a greeting, Santa's reply or what the ears heard, only how many words. No card code goes in them either: the codes show only on the dashboard's cards. Each of the family goes by a short tag instead, such as `child-3f9a`, made from their profile id with a secret HQ keeps in `data/log-tags.key`, so it stays the same on every run and can't be guessed from a name. The dashboard's **The Pi** drawer shows each tag beside its name. The letters, questions and answers themselves stay in `data/` and on the dashboard, for the grown-ups.

## Plain HTTP on the home Wi-Fi

HQ serves its pages over plain HTTP on port 80, which keeps the QR address short enough to build in LEGO tiles and needs no certificate on a home network. Anyone on the same Wi-Fi could read the traffic, a child's card code included, so this is an accepted risk for a trusted home network only: never put the Pi on a guest or public network, or open port 80 to the internet.
