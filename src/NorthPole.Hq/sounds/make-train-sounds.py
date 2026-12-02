"""
Makes the mail train's three sounds, which HQ plays on Santa's speakers on every run:

    train-start.wav    a two-toot steam whistle, and chuffs picking up speed with sleigh bells shaking along
    train-rolling.wav  the train at speed: chuffs, bells and the clickety-clack of the rails, made to loop, so HQ plays
                       it over and over until the train reaches the station
    train-stop.wav     chuffs slowing down, the brakes squealing, a sigh of steam and the station bell

Every sample is synthesised here from sine waves and noise, so the sounds are the project's own, with no recordings
in them. Needs numpy. Run it from anywhere:

    python make-train-sounds.py
"""
import wave
from pathlib import Path

import numpy as np

RATE = 22050
BEAT = 0.24  # seconds between chuffs at speed; the start ends on this beat, and the rolling loop keeps it
rng = np.random.default_rng(1225)  # the same sounds every time they're made


def lowpass(x, cutoff):
    """A one-pole low-pass filter: enough to turn white noise into steam."""
    a = np.exp(-2 * np.pi * cutoff / RATE)
    y = np.empty_like(x)
    acc = 0.0
    for i, v in enumerate(x):
        acc = (1 - a) * v + a * acc
        y[i] = acc
    return y


def envelope(m, attack, release):
    env = np.ones(m)
    a, r = int(attack * RATE), int(release * RATE)
    env[:a] = np.linspace(0, 1, a)
    env[-r:] = np.linspace(1, 0, r)
    return env


class Track:
    def __init__(self, seconds):
        self.n = int(round(seconds * RATE))
        self.mix = np.zeros(self.n)

    def add(self, at, sound):
        start = int(round(at * RATE))
        end = min(self.n, start + len(sound))
        if 0 <= start < self.n:
            self.mix[start:end] += sound[: end - start]


def whistle(seconds):
    """A steam whistle on a D major chord, breathy, scooping up at the start and wobbling a little."""
    m = int(seconds * RATE)
    t = np.arange(m) / RATE
    scoop = 1 - 0.03 * np.exp(-t / 0.05)
    wobble = 1 + 0.004 * np.sin(2 * np.pi * 5.5 * t)
    tone = np.zeros(m)
    for f, level in ((587.3, 1.0), (740.0, 0.8), (880.0, 0.7)):
        phase = 2 * np.pi * np.cumsum(f * scoop * wobble) / RATE
        tone += level * (np.sin(phase) + 0.3 * np.sin(2 * phase) + 0.1 * np.sin(3 * phase))
    breath = lowpass(rng.standard_normal(m), 3000) - lowpass(rng.standard_normal(m), 800)
    return (tone / 2.5 + 0.25 * breath) * envelope(m, 0.04, 0.12)


def chuff(strength, length=0.2, decay=0.07):
    """One puff of steam from the chimney."""
    m = int(length * RATE)
    t = np.arange(m) / RATE
    noise = rng.standard_normal(m)
    steam = lowpass(noise, 2200) - lowpass(noise, 250)
    return strength * steam * np.minimum(1, t / 0.005) * np.exp(-t / decay)


def bell(base, decay=None):
    """A sleigh bell: bright metallic partials that fade fast."""
    m = int(0.25 * RATE)
    t = np.arange(m) / RATE
    ping = sum(level * np.sin(2 * np.pi * base * ratio * t)
               for ratio, level in ((1.0, 1.0), (2.32, 0.6), (4.25, 0.35), (6.63, 0.2)) if base * ratio < RATE / 2 - 500)
    return ping * np.exp(-t / (decay or rng.uniform(0.05, 0.11)))


def shake(track, at, count=(3, 7), level=0.08):
    """A handful of sleigh bells, shaken with a chuff."""
    for _ in range(rng.integers(*count)):
        track.add(at + rng.uniform(0, 0.09), level * bell(rng.uniform(2300, 3300)))


def click(strength):
    """A wheel over a rail joint."""
    m = int(0.03 * RATE)
    t = np.arange(m) / RATE
    return strength * (lowpass(rng.standard_normal(m), 4000) * np.exp(-t / 0.006))


def station_bell():
    """The station's bell: a rounder, longer ring than the sleigh bells."""
    m = int(1.2 * RATE)
    t = np.arange(m) / RATE
    ring = sum(level * np.sin(2 * np.pi * 1318.5 * ratio * t) for ratio, level in ((1.0, 1.0), (2.76, 0.45), (5.4, 0.2)))
    return ring * np.exp(-t / 0.45) * np.minimum(1, t / 0.003)


# --- The start: toot, toooot, then the chuffs pick up speed until they reach the rolling beat. ---
times, at, gap = [], 0.7, 0.42
while gap > BEAT:
    times.append(at)
    at += gap
    gap = max(BEAT, gap * 0.9)
times.append(at)  # the first chuff at speed; the rolling loop's first chuff comes one beat after it
start = Track(at + BEAT)
start.add(0.05, 0.55 * whistle(0.30))
start.add(0.45, 0.55 * whistle(0.95))
for k, t in enumerate(times):
    start.add(t, chuff(1.0 if k % 2 == 0 else 0.6) * rng.uniform(0.85, 1.0))
    shake(start, t)

# --- The rolling loop: 30 beats at speed, every fourth with a clickety-clack, and a low rumble underneath. ---
BEATS = 30
rolling = Track(BEATS * BEAT)
for k in range(BEATS):
    t = k * BEAT
    rolling.add(t, chuff(1.0 if k % 2 == 0 else 0.6) * rng.uniform(0.85, 1.0))
    shake(rolling, t)
    if k % 4 == 2:
        rolling.add(t + 0.05, click(0.35))
        rolling.add(t + 0.14, click(0.3))
rumble = lowpass(rng.standard_normal(rolling.n), 180)
rolling.mix += 0.6 * rumble / np.max(np.abs(rumble)) * 0.15 * envelope(rolling.n, 0.01, 0.01)

# --- The stop: the chuffs slow and fade, the brakes squeal, the steam sighs out and the station bell rings twice. ---
stop = Track(3.6)
at = 0.0
for k, (stretch, strength) in enumerate(((1.1, 1.0), (1.25, 0.8), (1.45, 0.65), (1.7, 0.5), (2.0, 0.35))):
    stop.add(at, chuff(strength))
    shake(stop, at, count=(2, 5), level=0.06)
    at += BEAT * stretch
m = int(1.4 * RATE)
t = np.arange(m) / RATE
squeal = np.sin(2 * np.pi * 2900 * t * (1 + 0.002 * np.sin(2 * np.pi * 7 * t)))
squeal = (squeal + 0.3 * np.sin(2 * 2 * np.pi * 2900 * t)) * 0.12 * envelope(m, 0.25, 0.5)
stop.add(0.5, squeal + 0.04 * lowpass(rng.standard_normal(m), 5000))
m = int(1.7 * RATE)
t = np.arange(m) / RATE
noise = rng.standard_normal(m)
stop.add(1.3, 0.35 * (noise - lowpass(noise, 1500)) * np.minimum(1, t / 0.05) * np.exp(-t / 0.5))
stop.add(2.2, 0.35 * station_bell())
stop.add(2.55, 0.35 * station_bell())

# One gain for all three, so they sit at the same loudness, a touch under Santa's own voice (which peaks at full scale).
gain = 0.7 / max(np.max(np.abs(track.mix)) for track in (start, rolling, stop))
start.mix *= np.minimum(1, np.arange(start.n) / (0.02 * RATE))
stop.mix *= np.clip((stop.n - np.arange(stop.n)) / (0.4 * RATE), 0, 1)

here = Path(__file__).parent
for name, track in (("train-start.wav", start), ("train-rolling.wav", rolling), ("train-stop.wav", stop)):
    mix = track.mix * gain
    with wave.open(str(here / name), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes((np.clip(mix, -1, 1) * 32767).astype("<i2").tobytes())
    rms = 20 * np.log10(np.sqrt(np.mean(mix ** 2)))
    print(f"{name}: {track.n / RATE:.2f} s, peak {20 * np.log10(np.max(np.abs(mix))):.1f} dBFS, RMS {rms:.1f} dBFS")
