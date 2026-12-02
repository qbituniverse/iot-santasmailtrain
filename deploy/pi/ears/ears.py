#!/usr/bin/env python3
"""
Santa's ears, for Ask Santa: listens to the station's microphone for "Hello Santa", then for one question at a time,
and hands HQ the words. It runs on the Pi beside Piper as the northpole-ears service, and talks to HQ over the train's
MQTT broker (the one HQ hosts):

  northpole/ears/settings  HQ -> ears (retained)  whether to listen for the wake word now, the sound card, the
                                                  threshold, and whether the room is quiet enough to measure
  northpole/ears/wake      ears -> HQ             someone said "Hello Santa"
  northpole/ears/listen    HQ -> ears             record one question now (after Santa's chime, or after his answer)
  northpole/ears/stop      HQ -> ears             the chat is over: stop listening for a question
  northpole/ears/heard     ears -> HQ             the question's words, or why there are none
  northpole/ears/status    ears -> HQ (retained)  online, the wake word's model, the microphone, the room's noise floor

Sound never leaves the Pi and is never written to disk: a question is held in memory while it's recorded, turned into
text by Whisper here on the Pi, and dropped. Only the words go to HQ, and from there to Claude. The log never holds
them: only how many words there were.

HQ's broker listens on the Pi itself. In its LAN mode it asks for a username and password: the ears pass them from
NORTHPOLE_MQTT_USERNAME and NORTHPOLE_MQTT_PASSWORD, which the service reads from /etc/northpole/ears.env (root only).

The wake word is a small openWakeWord model trained for "Hello Santa" (models/hello_santa.onnx, with openWakeWord's
own melspectrogram.onnx and embedding_model.onnx beside it). Without it, the ears still take questions when HQ asks,
as for the dashboard's Talk to Santa button, but nobody can wake them by voice.

    python ears.py                      on the Pi, as the service does
    python ears.py --keyboard           no microphone and no models: type "wake" to say Hello Santa, or type a
                                        question while HQ is listening (for trying HQ on a laptop)
"""
import argparse
import json
import logging
import os
import queue
import re
import subprocess
import sys
import threading
import time
import uuid
from collections import deque
from datetime import datetime
from pathlib import Path

import paho.mqtt.client as mqtt

RATE = 16000
FRAME = 1280                 # samples: the 80 ms openWakeWord works in
FRAME_S = FRAME / RATE

T_SETTINGS = "northpole/ears/settings"
T_WAKE = "northpole/ears/wake"
T_LISTEN = "northpole/ears/listen"
T_STOP = "northpole/ears/stop"
T_HEARD = "northpole/ears/heard"
T_STATUS = "northpole/ears/status"

# Speech is louder than the room by this much. Measured at the station: a quiet room sits near -68 dBFS, a voice at a
# metre -41 to -46 dBFS, the TV across the room -56 to -58 dBFS.
START_DB = 14                # a question starts when the sound rises this far above the room...
KEEP_DB = 9                  # ...carries on while it stays this far above it...
END_SILENCE_S = 0.9          # ...and ends after this long below that
LEAST_SPEECH_S = 0.3         # anything shorter is a knock or a cough
PRE_ROLL_S = 0.4             # kept from before the start, so the first word isn't clipped
WAKE_REST_S = 3.0            # after a wake, the wake word rests this long
NEAR_MISS = 0.02             # a sound scoring this but under the threshold is logged as a near miss
WAITING_S = 6.0              # after a wake, how long to wait for HQ to say listen or stop

# What Whisper says to noise and music it can't make out: never a question.
NOT_SPEECH = re.compile(r"^\W*(thanks? (you )?for watching|(please )?(like and )?subscribe|don'?t forget to subscribe|"
                        r"see you (in the )?next (time|video)|music|applause|laughter|\[[^\]]*\]|\([^)]*\)|♪+)\W*$",
                        re.IGNORECASE)

# Whisper's hint about what it will hear: Christmas words it would otherwise get wrong ("reindeer" as "rain you").
PROMPT = ("A child is talking to Santa Claus at the North Pole about Christmas: the reindeer, Rudolph, the elves, "
          "the sleigh, Mrs Claus, presents, snow and the mail train.")

log = logging.getLogger("ears")


def now():
    return datetime.now().astimezone().isoformat()


def level_db(frame):
    import numpy as np
    x = frame.astype(np.float32) / 32768
    return 20 * float(np.log10(max(float(np.sqrt(np.mean(x * x))), 1e-7)))


class Mic:
    """The microphone, through arecord: 16 kHz mono frames of 80 ms, from the sound card HQ names ("" for the default
    capture device). If the card goes away it says so, and tries again every few seconds."""

    def __init__(self, on_frame, on_state):
        self._on_frame, self._on_state = on_frame, on_state
        self._lock = threading.Lock()
        self._want = None   # the card to use: None until HQ's settings arrive
        self._proc = None
        threading.Thread(target=self._run, name="mic", daemon=True).start()

    def use(self, card):
        with self._lock:
            if card == self._want:
                return
            self._want = card
            proc = self._proc
        if proc:
            proc.kill()     # start again on the new card

    def _run(self):
        import numpy as np
        while True:
            with self._lock:
                card = self._want
            if card is None:
                time.sleep(0.5)
                continue
            device = f"plughw:CARD={card},DEV=0" if card else "default"
            try:
                proc = subprocess.Popen(["arecord", "-q", "-D", device, "-f", "S16_LE", "-r", str(RATE), "-c", "1",
                                         "-t", "raw"], stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            except OSError as e:
                self._on_state(False, f"can't run arecord: {e}")
                time.sleep(10)
                continue
            with self._lock:
                self._proc = proc
            heard = False
            while True:
                data = proc.stdout.read(FRAME * 2)
                if len(data) < FRAME * 2:
                    break
                if not heard:
                    heard = True
                    log.info("Microphone on %s", device)
                    self._on_state(True, None)
                self._on_frame(np.frombuffer(data, dtype="<i2"))
            err = proc.stderr.read().decode(errors="replace").strip().splitlines()
            proc.wait()
            with self._lock:
                moved = self._want != card
            if not moved:
                why = err[-1] if err else f"arecord stopped (exit code {proc.returncode})"
                log.warning("Microphone on %s stopped: %s", device, why)
                self._on_state(False, why)
                time.sleep(5)


class Ears:
    def __init__(self, args):
        self.args = args
        self.models = Path(args.models)
        self.lock = threading.Lock()
        self.frames = queue.Queue(maxsize=int(20 / FRAME_S))   # 20 s; older frames go if the Pi falls behind
        self.settings = {"wake": False, "card": None, "threshold": 0.1, "measure": False}
        self.mode = "idle"        # idle, waiting (for HQ after a wake), listening (to a question), thinking (Whisper)
        self.listen = None        # the question being listened for: its turn, how long to wait, how long at most
        self.waiting_since = 0.0
        self.last_wake = 0.0
        self.near = 0.0           # the best score of a sound going on now that hasn't reached the threshold
        self.levels = deque(maxlen=int(30 / FRAME_S))           # the last 30 s of quiet, for the room's level
        self.floor = -65.0
        self.mic_ok, self.mic_problem = None, None
        self.typed = queue.Queue()
        self.wake_model = None if args.keyboard else self.load_wake()
        self.whisper = None if args.keyboard else self.load_whisper()
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"ears-{uuid.uuid4().hex[:6]}")
        username, password = os.environ.get("NORTHPOLE_MQTT_USERNAME"), os.environ.get("NORTHPOLE_MQTT_PASSWORD")
        if username and password:
            self.client.username_pw_set(username, password)
        self.client.will_set(T_STATUS, json.dumps({"online": False, "at": now()}), qos=1, retain=True)
        self.client.on_connect = self.on_connect
        self.client.on_message = self.on_message
        self.mic = None if args.keyboard else Mic(self.on_frame, self.on_mic)

    # ---- Models ------------------------------------------------------------------------------------------------------

    def load_wake(self):
        path = self.models / "hello_santa.onnx"
        if not path.exists():
            log.warning("No wake word model at %s: nobody can wake Santa by voice, only from the dashboard", path)
            return None
        from openwakeword.model import Model
        extra = {}
        for name, key in (("melspectrogram.onnx", "melspec_model_path"), ("embedding_model.onnx", "embedding_model_path")):
            if (self.models / name).exists():
                extra[key] = str(self.models / name)
        model = Model(wakeword_models=[str(path)], inference_framework="onnx", **extra)
        log.info("Wake word model %s loaded", path.name)
        return model

    def load_whisper(self):
        from faster_whisper import WhisperModel
        started = time.monotonic()
        model = WhisperModel(self.args.whisper, device="cpu", compute_type="int8", cpu_threads=4,
                             download_root=str(self.models / "whisper"))
        log.info("Whisper %s loaded in %.1f s", self.args.whisper, time.monotonic() - started)
        return model

    # ---- MQTT --------------------------------------------------------------------------------------------------------

    def on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            log.warning("MQTT refused: %s", reason_code)
            return
        log.info("MQTT connected to %s:%s", self.args.host, self.args.port)
        for topic in (T_SETTINGS, T_LISTEN, T_STOP):
            client.subscribe(topic, qos=1)
        self.tell_status()

    def on_message(self, client, userdata, msg):
        try:
            body = json.loads(msg.payload or b"{}")
        except ValueError:
            log.warning("Unreadable message on %s", msg.topic)
            return
        if msg.topic == T_SETTINGS:
            with self.lock:
                was = self.settings["wake"]
                self.settings.update(wake=bool(body.get("wake")), card=body.get("card") or "",
                                     threshold=float(body.get("threshold") or 0.1),
                                     measure=bool(body.get("measure", True)))
                if self.settings["wake"] and not was and self.wake_model:
                    self.wake_model.reset()   # nothing heard while it wasn't listening counts
            if self.mic:
                self.mic.use(self.settings["card"])
        elif msg.topic == T_LISTEN:
            turn = body.get("turn")
            if not turn:
                return
            with self.lock:
                self.listen = {"turn": turn, "wait": float(body.get("waitSeconds") or 6),
                               "most": float(body.get("maxSeconds") or 12), "since": time.monotonic()}
                self.mode = "listening"
            log.info("Listening for a question (turn %s)", turn[:8])
        elif msg.topic == T_STOP:
            # The chat is over: stop listening. Otherwise it's only a wake HQ won't answer, so stop waiting for it.
            over = bool(body.get("chatOver"))
            with self.lock:
                if self.mode == "waiting" or (over and self.mode in ("listening", "thinking")):
                    self.mode = "idle"
                if over:
                    self.listen = None
                if self.wake_model:
                    self.wake_model.reset()

    def publish(self, topic, body, retain=False):
        self.client.publish(topic, json.dumps(body), qos=1, retain=retain)

    def tell_status(self):
        with self.lock:
            body = {"online": True, "wakeModel": self.wake_model is not None, "whisper": None if self.args.keyboard
                    else self.args.whisper, "mic": self.mic_ok, "card": self.settings["card"],
                    "problem": self.mic_problem, "floorDb": round(self.floor, 1), "mode": self.mode,
                    "keyboard": self.args.keyboard, "at": now()}
        self.publish(T_STATUS, body, retain=True)

    def heard(self, turn, text, seconds=0.0, no_speech=None, level=None, why=None):
        body = {"turn": turn, "text": text, "seconds": round(seconds, 2), "noSpeech": no_speech, "levelDb": level,
                "why": why}
        self.publish(T_HEARD, body)
        # The words go to HQ only: the log keeps how many there were, never what they were.
        log.info("Heard (turn %s): %s", turn[:8], f"{len(text.split())} words" if text else f"nothing ({why})")

    # ---- Sound -------------------------------------------------------------------------------------------------------

    def on_mic(self, ok, problem):
        with self.lock:
            self.mic_ok, self.mic_problem = ok, problem
        self.tell_status()

    def on_frame(self, frame):
        try:
            self.frames.put_nowait(frame)
        except queue.Full:
            try:
                self.frames.get_nowait()
            except queue.Empty:
                pass
            self.frames.put_nowait(frame)

    def run(self):
        self.client.connect_async(self.args.host, self.args.port, keepalive=10)
        self.client.loop_start()
        threading.Thread(target=self.heartbeat, name="status", daemon=True).start()
        if self.args.keyboard:
            self.keyboard()
            return
        pre = deque(maxlen=int(PRE_ROLL_S / FRAME_S))
        take = None      # the question so far: frames, when it started, the quiet since the last loud frame
        while True:
            frame = self.frames.get()
            db = level_db(frame)
            with self.lock:
                mode, listen, settings = self.mode, self.listen, dict(self.settings)
            if mode == "idle":
                take = None
                if settings["measure"]:   # never while Santa's speakers play: his voice isn't the room
                    self.levels.append(db)
                if len(self.levels) >= 50:
                    ordered = sorted(self.levels)
                    self.floor = min(max(ordered[len(ordered) // 5], -90.0), -35.0)   # the room's quieter moments
                if self.wake_model and settings["wake"]:
                    self.check_wake(frame, settings["threshold"])
            elif mode == "waiting":
                if time.monotonic() - self.waiting_since > WAITING_S:
                    with self.lock:
                        self.mode = "idle"
            elif mode == "listening" and listen:
                take = self.hear(frame, db, listen, pre, take)
            pre.append(frame)

    def check_wake(self, frame, threshold):
        scores = self.wake_model.predict(frame)
        score = max(scores.values()) if scores else 0.0
        if time.monotonic() - self.last_wake < WAKE_REST_S:
            return
        if score < threshold:
            self.near_miss(score, threshold)
            return
        self.near = 0.0
        self.last_wake = time.monotonic()
        with self.lock:
            self.mode = "waiting"
            self.waiting_since = self.last_wake
        self.wake_model.reset()
        log.info("Hello Santa! (score %.2f)", score)
        self.publish(T_WAKE, {"score": round(float(score), 3), "at": now()})

    def near_miss(self, score, threshold):
        """Logs each sound that came close to "Hello Santa" but stayed under the threshold, once, at its best score.
        That's how a real voice scores, to set the threshold by. Only the score is kept, never the sound."""
        if score >= NEAR_MISS:
            self.near = max(self.near, score)
        elif self.near:
            log.info("Nearly \"Hello Santa\" (score %.2f, needs %.2f)", self.near, threshold)
            self.near = 0.0

    def hear(self, frame, db, listen, pre, take):
        """One frame of a question: waits for it to start, follows it, and hands it to Whisper once it ends."""
        elapsed = time.monotonic() - listen["since"]
        if take is None:
            if db >= self.floor + START_DB:
                take = {"frames": list(pre) + [frame], "loud": [db], "quiet": 0.0, "speech": FRAME_S}
            elif elapsed > listen["wait"]:
                self.finish(listen, None, why="silence")
            return take
        take["frames"].append(frame)
        if db >= self.floor + KEEP_DB:
            take["quiet"] = 0.0
            take["speech"] += FRAME_S
            take["loud"].append(db)
        else:
            take["quiet"] += FRAME_S
        too_long = len(take["frames"]) * FRAME_S >= listen["most"]
        if take["quiet"] >= END_SILENCE_S or too_long:
            if take["speech"] < LEAST_SPEECH_S:
                if elapsed > listen["wait"]:
                    self.finish(listen, None, why="silence")
                return None   # a knock or a cough: keep waiting for the question
            self.finish(listen, take)
            return None
        return take

    def finish(self, listen, take, why=None):
        with self.lock:
            if self.listen is not listen:
                return       # stopped meanwhile
            if take is None:
                self.listen = None
                self.mode = "idle"
            else:
                self.mode = "thinking"   # the question stays open: it may turn out to be no words at all
        if take is None:
            self.heard(listen["turn"], None, why=why)
            return
        threading.Thread(target=self.transcribe, args=(listen, take), name="whisper", daemon=True).start()

    def transcribe(self, listen, take):
        import numpy as np
        audio = np.concatenate(take["frames"]).astype(np.float32) / 32768
        loud = float(np.mean(take["loud"])) if take["loud"] else None
        started = time.monotonic()
        text, no_speech, why = None, None, None
        try:
            segments, _ = self.whisper.transcribe(
                audio, language="en", beam_size=3, temperature=0.0, condition_on_previous_text=False,
                without_timestamps=True, vad_filter=True,
                initial_prompt=PROMPT)
            segments = list(segments)
            words = " ".join(s.text.strip() for s in segments).strip()
            no_speech = round(max((s.no_speech_prob for s in segments), default=1.0), 3)
            if not words or NOT_SPEECH.match(words):
                why = "no words"
            elif no_speech >= 0.5:
                why = "not speech"
            elif loud is not None and loud < self.floor + START_DB:
                why = "too far away"
            else:
                text = words
        except Exception as e:    # Whisper failing must never take the ears down
            log.exception("Whisper failed")
            why = f"whisper: {e}"
        finally:
            del audio            # the sound itself goes here: only the words are kept
        log.info("Whisper took %.1f s for %.1f s of sound", time.monotonic() - started, len(take["frames"]) * FRAME_S)
        with self.lock:
            if self.listen is not listen:
                return           # the chat ended meanwhile
            # A sound with no words in it (the tail of Santa's own voice, a knock, a cough) isn't the question: while
            # there's still time to wait, keep listening for it rather than ending the chat.
            if text is None and time.monotonic() - listen["since"] < listen["wait"]:
                self.mode = "listening"
                log.info("Not a question (%s): still listening", why)
                return
            self.listen = None
            if self.mode == "thinking":
                self.mode = "idle"
        self.heard(listen["turn"], text, len(take["frames"]) * FRAME_S, no_speech,
                   None if loud is None else round(loud, 1), why)

    def heartbeat(self):
        while True:
            time.sleep(60)
            self.tell_status()

    # ---- Keyboard mode -----------------------------------------------------------------------------------------------

    def keyboard(self):
        print('Keyboard ears: type "wake" for Hello Santa, or a question while HQ is listening. Ctrl+C ends.')
        threading.Thread(target=self.keyboard_questions, name="questions", daemon=True).start()
        for line in sys.stdin:
            line = line.strip()
            if not line:
                continue
            if line.lower() == "wake":
                self.publish(T_WAKE, {"score": 1.0, "at": now()})
                print("(woke Santa)")
            else:
                self.typed.put(line)

    def keyboard_questions(self):
        while True:
            with self.lock:
                listen = self.listen
            if not listen:
                time.sleep(0.1)
                continue
            print(f"(Santa is listening for {listen['wait']:.0f} s: type your question)")
            try:
                text = self.typed.get(timeout=listen["wait"])
            except queue.Empty:
                text = None
            with self.lock:
                if self.listen is not listen:
                    continue
                self.listen = None
                self.mode = "idle"
            self.heard(listen["turn"], text, 2.0 if text else 0.0, 0.0 if text else None, -40.0 if text else None,
                       None if text else "silence")


def main():
    parser = argparse.ArgumentParser(description="Santa's ears: the wake word and speech to text, for Ask Santa")
    parser.add_argument("--host", default="localhost", help="HQ's MQTT broker")
    parser.add_argument("--port", type=int, default=1883)
    parser.add_argument("--models", default=str(Path(__file__).with_name("models")),
                        help="the folder with hello_santa.onnx, openWakeWord's two feature models and whisper/")
    parser.add_argument("--whisper", default="base.en", help="the Whisper model: base.en, or tiny.en for speed")
    parser.add_argument("--keyboard", action="store_true", help="no microphone: type instead")
    args = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s", stream=sys.stdout)
    try:
        Ears(args).run()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
