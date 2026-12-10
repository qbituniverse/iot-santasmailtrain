[← Santa's Mail Train](../README.md)

# Troubleshooting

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
| Santa doesn't answer "Hello Santa" | The microphone is off, the station is busy (sleep mode, the speakers off, a letter or run, the quiz, a chat), or the ears aren't running or have no wake word model. | The **Microphone** section says whether Santa is listening and, if not, why; it shows the last "Hello Santa" heard and why it wasn't answered. `journalctl -u northpole-ears` shows the ears' side, with each "Nearly Hello Santa" and its score: if your voices keep landing just under `AskSanta:WakeThreshold`, lower it. Speak within a metre or two, and try **Talk to Santa** to check the rest. |
| Santa wakes up by himself | Something on the TV or in the room sounds like "Hello Santa". | Raise `AskSanta:WakeThreshold` (to 0.3 or 0.5), or switch the microphone off when nobody's about (sleep mode does it at night). |
| Idle surprises never happen | They're off, which is how they start, it's outside their hours, sleep mode is on, or something happened in the last few minutes. | Switch them on under **Family fun**: it says when the next one is due, and **Try one now** plays one at once. |
| Santa's weather report has no home | No town on the dashboard or home in the settings, or no internet. | Type your town under **Idle surprises** and press **Save**; if Open-Meteo doesn't know it, try its name in English or a bigger town nearby. |
| The wish page says the North Pole is asleep | [Sleep mode](features.md#sleep-mode) is on, in its hours. | Wait for the morning, or switch it off in the dashboard's **Power and night** drawer. |
| An app won't start after a settings change | A JSON mistake. | `python3 -m json.tool` on the file shows where. |
| HQ won't start: "family.json is damaged" | The file holding the card codes is broken. | Restore `data/family.json` from a backup. Don't delete it: every child would get a new code, and the printed cards and LEGO mosaics would stop working. |
