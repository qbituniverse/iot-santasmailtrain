"""
Makes the sounds for HQ's idle surprises, which now and then play on Santa's speakers while nothing else is going on:

    carol-jingle-bells.wav      Jingle Bells on a music box: the chorus, then its last line once more to end on
    carol-we-wish-you-a-merry-christmas.wav We Wish You a Merry Christmas on a music box: the first verse, twice round
    carol-deck-the-halls.wav    Deck the Halls on a music box: the first verse, fa-la-las and all
    carol-o-christmas-tree.wav  O Christmas Tree on a music box: the opening lines of the first verse, "O Christmas
                                tree, O Christmas tree, how lovely are thy branches", which it sings twice
    carol-good-king-wenceslas.wav Good King Wenceslas on a music box: the first verse
    carol-silent-night.wav      Silent Night on a music box: the first verse, slow and gentle
    carol-ding-dong-merrily-on-high.wav Ding Dong Merrily on High on a music box: the first verse and its long "Gloria"
    carol-o-come-all-ye-faithful.wav O Come, All Ye Faithful on a music box: the first verse and its refrain
    carol-i-saw-three-ships.wav I Saw Three Ships on a music box: the first two verses, merrily
    carol-hark-the-herald-angels-sing.wav Hark! The Herald Angels Sing on a music box: the first verse
    carol-the-holly-and-the-ivy.wav The Holly and the Ivy on a music box: the first verse and its refrain
    carol-away-in-a-manger.wav  Away in a Manger on a music box (Kirkpatrick's Cradle Song tune): the first verse
    carol-joy-to-the-world.wav  Joy to the World on a music box: the first verse
    carol-god-rest-ye-merry-gentlemen.wav God Rest Ye Merry, Gentlemen on a music box: the first verse and its refrain
    carol-angels-we-have-heard-on-high.wav Angels We Have Heard on High on a music box: the first verse and the
                                "Gloria" twice
    carol-we-three-kings.wav    We Three Kings on a music box: the first verse and its refrain
    carol-o-little-town-of-bethlehem.wav O Little Town of Bethlehem on a music box (Redner's tune St. Louis): the
                                first verse
    carol-once-in-royal-davids-city.wav Once in Royal David's City on a music box: the first verse
    carol-it-came-upon-the-midnight-clear.wav It Came Upon the Midnight Clear on a music box (Willis's tune Carol):
                                the first verse
    carol-coventry-carol.wav    The Coventry Carol on a music box: the lullaby refrain and the first verse
    carol-carol-of-the-bells.wav Carol of the Bells on a music box: Leontovych's Shchedryk, its bells' figure, the
                                middle of the tune and the figure again, a little shortened
    carol-wsrod-nocnej-ciszy.wav Wśród nocnej ciszy, a Polish kolęda, on a music box: the first verse and its refrain
    carol-dzisiaj-w-betlejem.wav Dzisiaj w Betlejem, a Polish kolęda, on a music box: the first verse and its refrain
                                twice
    carol-lulajze-jezuniu.wav   Lulajże, Jezuniu, the Polish cradle-song kolęda, on a music box: the first verse and
                                its refrain
    sleigh-flyover.wav          Rudolph and the sleigh flying over the house: sleigh bells and a soft whoosh of air
                                swell in and fade away, dropping a little in pitch as they pass overhead
    workshop.wav                the elves' workshop: little hammers on wood and metal, a short saw, a bell or two, and
                                more elves busy at their benches further off
    ask-santa-listening.wav     Ask Santa's "I'm listening" chime: a shake of sleigh bells and two little bells rising
    ask-santa-done.wav          Ask Santa's "that's all" chime: the same two bells falling, and a softer shake
    quiz-thinking.wav           the quiz's thinking time: a little tune of our own on the music box, ticking along
                                like a clock for about fifteen seconds, 6 dB quieter than the rest so people can talk
    quiz-right.wav              the quiz's right answer: four little hand bells running up, over a shake of sleigh bells
    quiz-fanfare.wav            the quiz's fanfare, as it starts and as it ends: ta-ta-ta-taa on the music box

Like the train's sounds, every sample is synthesised here from sine waves and noise, so the sounds are the project's
own, with no recordings in them. The carols are all public domain; each is written out below a bar to a line, as
(note, beats) with the words beside it, and its chords under it. Every file is brought to the train sounds' loudness,
about -22 dBFS RMS with no peak over -3 dBFS, a touch under Santa's own voice. Needs numpy. Run it from anywhere:

    python make-surprise-sounds.py                          all of them
    python make-surprise-sounds.py ask-santa-done.wav       just the ones named
"""
import sys
import wave
from pathlib import Path

import numpy as np

RATE = 22050
LOUDNESS = -22.0  # dBFS RMS: between train-start.wav (-20.9) and train-rolling.wav (-23.1), so these sit with the train
CEILING = -3.0    # dBFS: the highest any peak may reach, as in the train sounds; Santa's voice peaks at full scale
LEAD = 0.12       # seconds of quiet before a carol's first note
rng = np.random.default_rng(2412)  # the same sounds every time they're made


def lowpass(x, cutoff):
    """A one-pole low-pass filter: enough to turn white noise into air or a knock. The cutoff is in Hz, or an array of
    them, one a sample, to sweep it as it goes."""
    a = np.exp(-2 * np.pi * np.broadcast_to(cutoff, x.shape) / RATE)
    y = []
    acc = 0.0
    for v, k in zip(x.tolist(), a.tolist()):
        acc = (1 - k) * v + k * acc
        y.append(acc)
    return np.array(y)


def smooth(x):
    """0 below 0, 1 above 1, and an S-curve between: for fades that start and end gently."""
    x = np.clip(x, 0, 1)
    return x * x * (3 - 2 * x)


def rms(x):
    return np.sqrt(np.mean(x ** 2))


class Track:
    def __init__(self, seconds):
        self.n = int(round(seconds * RATE))
        self.mix = np.zeros(self.n)

    def add(self, at, sound):
        start = int(round(at * RATE))
        end = min(self.n, start + len(sound))
        if 0 <= start < self.n:
            self.mix[start:end] += sound[: end - start]


def room(x, wet, size=0.4):
    """Puts a sound in a small wooden room: the sound, plus a soft wash of its own echoes dying away over `size`
    seconds."""
    m = int(size * RATE)
    t = np.arange(m) / RATE
    echoes = lowpass(rng.standard_normal(m), 3000) * np.exp(-t / (size / 6))
    echoes[: int(0.01 * RATE)] = 0  # the first echoes come back off the walls a hundredth of a second later
    echoes /= np.sqrt(np.sum(echoes ** 2))
    n = 1 << (len(x) + m).bit_length()
    wash = np.fft.irfft(np.fft.rfft(x, n) * np.fft.rfft(echoes, n), n)[: len(x)]
    return x + wet * wash


def limit(mix, hold=0.004):
    """Holds every peak to CEILING: the gain dips just ahead of each sample that's too loud and comes back just after,
    smoothly, and never rises above what that sample needs."""
    need = np.minimum(1, 10 ** (CEILING / 20) / np.maximum(np.abs(mix), 1e-12))
    if need.min() >= 1:
        return mix
    w = 2 * int(hold * RATE) + 1
    floor = np.lib.stride_tricks.sliding_window_view(np.pad(need, w // 2, mode="edge"), w).min(axis=1)
    gain = np.convolve(np.pad(floor, w // 2, mode="edge"), np.ones(w) / w, mode="valid")
    return mix * gain


def finish(mix, fade_in=0.02, fade_out=0.05):
    """Ready to play: a fade at each end, so nothing clicks, then the train's loudness. The whole sound is turned up or
    down to LOUDNESS, and any peak that would still go over CEILING is held down by the limiter. Returns the sound and
    how many dB the limiter took off its loudest peak."""
    i = np.arange(len(mix))
    mix = mix * smooth(i / (fade_in * RATE)) * smooth((len(mix) - 1 - i) / (fade_out * RATE))
    unlimited = np.max(np.abs(mix)) * 10 ** (LOUDNESS / 20) / rms(mix)  # the peak it would have at LOUDNESS
    for _ in range(4):  # the limiter takes a little off the RMS, so turn up and limit again until they settle
        mix = limit(mix * 10 ** (LOUDNESS / 20) / rms(mix))
    return mix, max(0.0, 20 * np.log10(unlimited / np.max(np.abs(mix))))


# ======================================================================================================================
# The music box: a steel comb whose teeth are plucked by the pins on a turning drum.
# ======================================================================================================================

STEPS = {"C": 0, "D": 2, "E": 4, "F": 5, "G": 7, "A": 9, "B": 11}


def midi(name):
    """A note's number from its name, as on a piano: C4 is middle C and A4 is 440 Hz; F#5 and Bb4 carry their sharp
    and flat."""
    return 12 * (int(name[-1]) + 1) + STEPS[name[0]] + name.count("#") - name.count("b")


def tine(number, level):
    """One tooth of the comb, plucked: the pin's tick, then a bell-like ring that dies away, the high teeth sooner than
    the low. The ring is two tones a hair apart (about 2 cents), so it shimmers as a real comb does, with a couple of
    overtones and the tooth's own clang, which is gone in a moment."""
    f = 440 * 2 ** ((number - 69) / 12)
    ring = float(np.clip(0.9 * np.sqrt(523.25 / f), 0.45, 1.3))  # seconds for the ring to fall to a third
    m = int(min(4 * ring, 3.5) * RATE)
    t = np.arange(m) / RATE
    tone = np.zeros(m)
    for ratio, amp, decay in ((0.9988, 0.5, ring), (1.0012, 0.5, ring), (2.0, 0.2, ring / 2.5), (3.0, 0.07, ring / 4),
                              (5.93, 0.15, 0.04)):
        if f * ratio < RATE / 2 - 500:
            tone += amp * np.sin(2 * np.pi * f * ratio * t) * np.exp(-t / decay)
    k = int(0.006 * RATE)
    tick = rng.standard_normal(k)
    tone[:k] += 0.12 * (tick - lowpass(tick, 3000)) * np.exp(-t[:k] / 0.0015)
    taper = np.clip((m - np.arange(m)) / (0.4 * RATE), 0, 1)  # the last of the ring tapers off, so it never stops dead
    return level * tone * np.minimum(1, t / 0.001) * taper


SHAPES = {"": (4, 7), "m": (3, 7), "7": (4, 10)}  # above the root: the third and fifth, or the third and seventh in a 7


def chord(name):
    """A chord's notes from its name (G, Am, D7, Bb): its root low down for the bass, its fifth for the bass to
    alternate with, and the two notes struck above them."""
    root = name.rstrip("m7")
    r = midi(root + "4")

    def into(n, low):  # the same note, moved by octaves into the octave from `low` up
        return low + (n - low) % 12

    return into(r, 55), into(r + 7, 55), [into(r + s, 62) for s in SHAPES[name[len(root):]]]  # G3 up; D4 up


def check(title, tune):
    """Every bar adds up: the melody and the chords both land on every bar line, and end together on the last."""
    meter, pickup = tune["meter"], tune.get("pickup", 0)
    ends = []
    for part in ("melody", "chords"):
        b, starts = 0.0, set()
        for _, beats in tune[part]:
            starts.add(b)
            b += beats
        bars = {pickup + k * meter for k in range(int((b - pickup) // meter))}
        assert (b - pickup) % meter == 0 and bars <= starts, f"{title}: the {part} doesn't fit its bars"
        ends.append(b)
    assert ends[0] == ends[1], f"{title}: the melody and the chords don't end together"


def music_box(title, tune):
    """Plays a carol on the music box. The melody is on top. Under it each chord goes oom-pah: the bass on the first
    beat of the bar (and in four time its fifth on the third), the chord's other two notes on the beats between. Over
    the last two bars the box slows, as one does running down, and the last chord rings out under the last note."""
    check(title, tune)
    meter, pickup, melody, chords = tune["meter"], tune.get("pickup", 0), tune["melody"], tune["chords"]
    total = sum(beats for _, beats in melody)
    beat_s, slow_from, slow_span, slow_by = 60 / tune["tempo"], total - 2 * meter, 2 * meter, 0.4

    def at(beat):  # when a beat falls, in seconds: steady, then each beat a little longer, the last 40% longer
        late = max(0.0, beat - slow_from)
        return LEAD + beat_s * (beat + slow_by * late ** 2 / (2 * slow_span))

    plucks = {}  # (beat, tooth): how hard

    def pluck(beat, tooth, level):  # a tooth plucks once a beat: where a chord's note is the tune's own, the tune's wins
        plucks[beat, tooth] = max(level, plucks.get((beat, tooth), 0))

    b = 0.0
    for name, beats in melody:
        if name != "-":
            pluck(b, midi(name), rng.uniform(0.9, 1.0))
        b += beats
    b = 0
    for k, (name, beats) in enumerate(chords):
        if name != "-":
            root, fifth, upper = chord(name)
            for i in range(int(beats)):
                beat = b + i
                place = (beat - pickup) % meter
                if k == len(chords) - 1:  # the last chord: all of it at once, to ring out
                    for n in [root] + upper:
                        pluck(beat, n, 0.4)
                    break
                if place == 0 or (meter == 4 and place == 2):
                    pluck(beat, root if i == 0 or place == 0 else fifth, 0.45)
                else:
                    if i == 0:  # a chord that comes in between the bass's beats brings its root along
                        pluck(beat, root, 0.3)
                    for n in upper:
                        pluck(beat, n, 0.25)
        b += beats
    plucks = sorted((at(beat) + rng.uniform(-0.004, 0.004), tooth, level) for (beat, tooth), level in plucks.items())
    box = Track(at(total) + 0.9)
    for k, (when, tooth, level) in enumerate(plucks):
        sound = tine(tooth, level)
        again = next((w for w, n, _ in plucks[k + 1:] if n == tooth), None)
        if again is not None and (again - when) * RATE < len(sound):  # the pin plucking it again stops its last ring
            stop = int((again - when) * RATE)
            sound = sound[:stop] * np.clip((stop - np.arange(stop)) / (0.008 * RATE), 0, 1)
        box.add(when, sound)
    mix = room(box.mix, wet=0.2)
    return mix * smooth((len(mix) - np.arange(len(mix))) / (1.5 * RATE))  # the last 1.5 s fade gently away


# Jingle Bells (James Lord Pierpont, 1857): the chorus, then "oh what fun..." once more to end on.
# G major, 4/4, a quarter note at 216 (a brisk two in a bar); the tune runs from G5 up to D6.
oh_what_fun = [
    ("C6", 1), ("C6", 1), ("C6", 1.5), ("C6", 0.5),               # Oh, what fun it
    ("C6", 1), ("B5", 1), ("B5", 1), ("B5", 0.5), ("B5", 0.5),    # is to ride in a
    ("D6", 1), ("D6", 1), ("C6", 1), ("A5", 1),                   # one-horse o-pen
    ("G5", 4),                                                    # sleigh!
]
jingle_bells = [
    ("B5", 1), ("B5", 1), ("B5", 2),                              # Jin-gle bells,
    ("B5", 1), ("B5", 1), ("B5", 2),                              # jin-gle bells,
    ("B5", 1), ("D6", 1), ("G5", 1.5), ("A5", 0.5),               # jin-gle all the
    ("B5", 4),                                                    # way!
]
JINGLE_BELLS = dict(
    tempo=216, meter=4,
    melody=jingle_bells + [
        ("C6", 1), ("C6", 1), ("C6", 1.5), ("C6", 0.5),           # Oh, what fun it
        ("C6", 1), ("B5", 1), ("B5", 1), ("B5", 0.5), ("B5", 0.5),  # is to ride in a
        ("B5", 1), ("A5", 1), ("A5", 1), ("B5", 1),               # one-horse o-pen
        ("A5", 2), ("D6", 2),                                     # sleigh, hey!
    ] + jingle_bells + oh_what_fun + oh_what_fun,
    chords=[("G", 4), ("G", 4), ("G", 4), ("G", 4), ("C", 4), ("G", 4), ("A7", 4), ("D7", 4),
            ("G", 4), ("G", 4), ("G", 4), ("G", 4), ("C", 4), ("G", 4), ("D7", 4), ("G", 4),
            ("C", 4), ("G", 4), ("D7", 4), ("G", 4)],
)

# We Wish You a Merry Christmas (traditional English): the first verse, twice round.
# F major, 3/4, a quarter note at 168; the tune runs from C5 up to Bb5.
we_wish = [
    ("F5", 1), ("F5", 0.5), ("G5", 0.5), ("F5", 0.5), ("E5", 0.5),    # wish you a mer-ry
    ("D5", 1), ("D5", 1), ("D5", 1),                                  # Christ-mas, we
    ("G5", 1), ("G5", 0.5), ("A5", 0.5), ("G5", 0.5), ("F5", 0.5),    # wish you a mer-ry
    ("E5", 1), ("C5", 1), ("C5", 1),                                  # Christ-mas, we
    ("A5", 1), ("A5", 0.5), ("Bb5", 0.5), ("A5", 0.5), ("G5", 0.5),   # wish you a mer-ry
    ("F5", 1), ("D5", 1), ("C5", 0.5), ("C5", 0.5),                   # Christ-mas and a
    ("D5", 1), ("G5", 1), ("E5", 1),                                  # hap-py new
]
we_wish_chords = [("F", 3), ("Bb", 3), ("G7", 3), ("C", 3), ("A7", 3), ("Dm", 3), ("Bb", 1), ("C7", 2)]
WE_WISH = dict(
    tempo=168, meter=3, pickup=1,
    melody=[("C5", 1)]                                                # We
    + we_wish + [("F5", 2), ("C5", 1)]                                # year! We (and round again)
    + we_wish + [("F5", 3)],                                          # year!
    chords=[("-", 1)] + we_wish_chords + [("F", 3)] + we_wish_chords + [("F", 3)],
)

# Deck the Halls (traditional Welsh): the first verse, fa-la-las and all.
# D major, 4/4, a quarter note at 176; the tune runs from C#5 up to D6.
deck_the_halls = [
    ("A5", 1.5), ("G5", 0.5), ("F#5", 1), ("E5", 1),                                  # Deck the halls with
    ("D5", 1), ("E5", 1), ("F#5", 1), ("D5", 1),                                      # boughs of hol-ly,
    ("E5", 0.5), ("F#5", 0.5), ("G5", 0.5), ("E5", 0.5), ("F#5", 1.5), ("E5", 0.5),   # fa la la la la, la
    ("D5", 1), ("C#5", 1), ("D5", 2),                                                 # la la la!
]
deck_chords = [("D", 3), ("A", 1), ("D", 4), ("A7", 2), ("D", 2), ("D", 1), ("A7", 1), ("D", 2)]
DECK_THE_HALLS = dict(
    tempo=176, meter=4,
    melody=deck_the_halls                                                             # Deck the halls...
    + deck_the_halls                                                                  # 'Tis the season...
    + [
        ("E5", 1.5), ("F#5", 0.5), ("G5", 1), ("E5", 1),                              # Don we now our
        ("F#5", 1.5), ("G5", 0.5), ("A5", 1), ("E5", 1),                              # gay ap-par-el,
        ("F#5", 0.5), ("G#5", 0.5), ("A5", 1), ("B5", 0.5), ("C#6", 0.5), ("D6", 1),  # fa la la, la la la,
        ("C#6", 1), ("B5", 1), ("A5", 2),                                             # la la la!
        ("A5", 1.5), ("G5", 0.5), ("F#5", 1), ("E5", 1),                              # Troll the an-cient
        ("D5", 1), ("E5", 1), ("F#5", 1), ("D5", 1),                                  # Yule-tide car-ol,
        ("B5", 0.5), ("B5", 0.5), ("B5", 0.5), ("B5", 0.5), ("A5", 1.5), ("G5", 0.5),  # fa la la la la, la
        ("F#5", 1), ("E5", 1), ("D5", 2),                                             # la la la!
    ],
    chords=deck_chords + deck_chords
    + [("A7", 4), ("D", 2), ("A", 2), ("D", 2), ("E7", 2), ("A", 1), ("E7", 1), ("A7", 2)]
    + [("D", 3), ("A", 1), ("D", 4), ("G", 2), ("D", 1), ("A7", 1), ("D", 1), ("A7", 1), ("D", 2)],
)

# O Christmas Tree (O Tannenbaum, a German folk tune): the first verse's opening lines, which it sings twice. Its middle
# lines ("thy leaves are green in summertime...") are left out, as their rhythm couldn't be pinned down for certain.
# G major, 3/4, a quarter note at 100; the tune runs from D5 up to C6.
christmas_tree = [
    ("G5", 0.75), ("G5", 0.25), ("G5", 1.5), ("A5", 0.5),    # Christ-mas tree, O
    ("B5", 0.75), ("B5", 0.25), ("B5", 1.5), ("B5", 0.5),    # Christ-mas tree, how
    ("A5", 0.5), ("B5", 0.5), ("C6", 1), ("F#5", 1),         # love-ly are thy
]
tree_chords = [("G", 3), ("G", 3), ("Am", 2), ("D7", 1)]
O_CHRISTMAS_TREE = dict(
    tempo=100, meter=3, pickup=1,
    melody=[("D5", 1)]                                       # O
    + christmas_tree + [("A5", 1), ("G5", 1), ("D5", 1)]     # branch-es! O
    + christmas_tree + [("A5", 1), ("G5", 2)],               # branch-es!
    chords=[("-", 1)] + tree_chords + [("D7", 1), ("G", 2)] + tree_chords + [("D7", 1), ("G", 2)],
)

# Good King Wenceslas (John Mason Neale's words, 1853, to the spring carol Tempus adest floridum from the songbook Piae
# Cantiones, 1582): the first verse.
# G major, 4/4, a quarter note at 112; the tune runs from D5 up to D6.
wenceslas = [
    ("G5", 1), ("G5", 1), ("G5", 1), ("A5", 1),     # Good King Wen-ces-
    ("G5", 1), ("G5", 1), ("D5", 2),                # las looked out
    ("E5", 1), ("D5", 1), ("E5", 1), ("F#5", 1),    # on the feast of
    ("G5", 2), ("G5", 2),                           # Ste-phen,
]
wenceslas_chords = [("G", 4), ("G", 2), ("D", 2), ("C", 2), ("D7", 2), ("G", 4)]
GOOD_KING_WENCESLAS = dict(
    tempo=112, meter=4,
    melody=wenceslas                                # Good King Wenceslas...
    + wenceslas                                     # When the snow lay round about...
    + [
        ("D6", 1), ("C6", 1), ("B5", 1), ("A5", 1),     # Bright-ly shone the
        ("B5", 1), ("A5", 1), ("G5", 2),                # moon that night,
        ("E5", 1), ("D5", 1), ("E5", 1), ("F#5", 1),    # though the frost was
        ("G5", 2), ("G5", 2),                           # cru-el,
        ("D5", 1), ("D5", 1), ("E5", 1), ("F#5", 1),    # when a poor man
        ("G5", 1), ("G5", 1), ("A5", 2),                # came in sight,
        ("D6", 1), ("C6", 1), ("B5", 1), ("A5", 1),     # gath-'ring win-ter
        ("G5", 2), ("C6", 2),                           # fu-
        ("G5", 4),                                      # el.
    ],
    chords=wenceslas_chords + wenceslas_chords
    + [("G", 3), ("D", 1), ("G", 1), ("D", 1), ("G", 2), ("C", 2), ("D7", 2), ("G", 4)]
    + [("G", 2), ("D", 2), ("G", 2), ("D", 2), ("G", 3), ("D", 1), ("G", 2), ("D7", 2), ("G", 4)],
)

# Silent Night (Stille Nacht, Franz Xaver Gruber, 1818): the first verse, as it's sung today. Gruber wrote it in 6/8;
# here each half of his bar is a bar of 3/4, so the beat is his eighth note.
# B-flat major, 3/4, a quarter note at 112; the tune runs from B-flat 4 up to E-flat 6.
SILENT_NIGHT = dict(
    tempo=112, meter=3,
    melody=[
        ("F5", 1.5), ("G5", 0.5), ("F5", 1),    # Si-lent
        ("D5", 3),                              # night,
        ("F5", 1.5), ("G5", 0.5), ("F5", 1),    # ho-ly
        ("D5", 3),                              # night,
        ("C6", 2), ("C6", 1),                   # All is
        ("A5", 3),                              # calm,
        ("Bb5", 2), ("Bb5", 1),                 # all is
        ("F5", 3),                              # bright
        ("G5", 2), ("G5", 1),                   # Round yon
        ("Bb5", 1.5), ("A5", 0.5), ("G5", 1),   # Vir-gin,
        ("F5", 1.5), ("G5", 0.5), ("F5", 1),    # Mo-ther and
        ("D5", 3),                              # Child.
        ("G5", 2), ("G5", 1),                   # Ho-ly
        ("Bb5", 1.5), ("A5", 0.5), ("G5", 1),   # In-fant so
        ("F5", 1.5), ("G5", 0.5), ("F5", 1),    # ten-der and
        ("D5", 3),                              # mild,
        ("C6", 2), ("C6", 1),                   # sleep in
        ("Eb6", 1.5), ("C6", 0.5), ("A5", 1),   # hea-ven-ly
        ("Bb5", 3),                             # peace,
        ("D6", 2), ("-", 1),                    # (peace,)
        ("Bb5", 1.5), ("F5", 0.5), ("D5", 1),   # sleep in hea-
        ("F5", 1.5), ("Eb5", 0.5), ("C5", 1),   # ven-ly
        ("Bb4", 3),                             # peace.
    ],
    chords=[("Bb", 3)] * 4 + [("F7", 3)] * 2 + [("Bb", 3)] * 2 + [("Eb", 3)] * 2 + [("Bb", 3)] * 2 + [("Eb", 3)] * 2
    + [("Bb", 3)] * 2 + [("F7", 3)] * 2 + [("Bb", 3)] * 3 + [("F7", 3), ("Bb", 3)],
)

# Ding Dong Merrily on High (G. R. Woodward's words, 1924, to the dance tune Branle de l'Official, printed by Thoinot
# Arbeau in 1589): the first verse, its opening lines twice, then the long "Gloria".
# G major, 4/4, a quarter note at 132; the tune runs from D5 up to D6.
ding_dong = [
    ("G5", 1), ("G5", 1), ("A5", 0.5), ("G5", 0.5), ("F#5", 0.5), ("E5", 0.5),     # Ding dong mer-ri-ly on
    ("D5", 3), ("D5", 1),                                                         # high, in
    ("E5", 1), ("G5", 1), ("G5", 1), ("F#5", 1),                                  # heav'n the bells are
    ("G5", 2), ("G5", 2),                                                         # ring-ing:
]
ding_dong_chords = [("G", 2), ("C", 1), ("D", 1), ("D", 3), ("G", 1), ("C", 2), ("D", 2), ("G", 4)]
DING_DONG_MERRILY = dict(
    tempo=132, meter=4,
    melody=ding_dong                                                              # Ding dong merrily on high...
    + ding_dong                                                                   # Ding dong verily the sky...
    + [
        ("D6", 1.5), ("C6", 0.5), ("B5", 0.5), ("C6", 0.5), ("D6", 0.5), ("B5", 0.5),     # Glo-
        ("C6", 1.5), ("B5", 0.5), ("A5", 0.5), ("B5", 0.5), ("C6", 0.5), ("A5", 0.5),     #
        ("B5", 1.5), ("A5", 0.5), ("G5", 0.5), ("A5", 0.5), ("B5", 0.5), ("G5", 0.5),     #
        ("A5", 1.5), ("G5", 0.5), ("F#5", 0.5), ("G5", 0.5), ("A5", 0.5), ("F#5", 0.5),   #
        ("G5", 1.5), ("F#5", 0.5), ("E5", 0.5), ("F#5", 0.5), ("G5", 0.5), ("E5", 0.5),   #
        ("F#5", 1.5), ("E5", 0.5), ("D5", 1), ("D5", 1),                                  # -ri-a, Ho-
        ("E5", 1), ("G5", 1), ("G5", 1), ("F#5", 1),                                      # san-na in ex-
        ("G5", 2), ("G5", 2),                                                             # cel-sis!
    ],
    chords=ding_dong_chords + ding_dong_chords
    + [("D", 2), ("G", 2), ("Am", 2), ("D7", 2), ("G", 2), ("Em", 2), ("D", 4), ("G", 2), ("C", 2), ("D", 3), ("G", 1)]
    + [("C", 2), ("D", 2), ("G", 4)],
)

# O Come, All Ye Faithful (Adeste Fideles, the tune in John Francis Wade's manuscripts of about 1750): the first verse
# and its refrain.
# G major, 4/4, a quarter note at 116; the tune runs from D5 up to D6.
O_COME_ALL_YE_FAITHFUL = dict(
    tempo=116, meter=4, pickup=1,
    melody=[
        ("G5", 1),                                      # O
        ("G5", 2), ("D5", 1), ("G5", 1),                # come, all ye
        ("A5", 2), ("D5", 2),                           # faith-ful,
        ("B5", 1), ("A5", 1), ("B5", 1), ("C6", 1),     # joy-ful and tri-
        ("B5", 2), ("A5", 1), ("G5", 1),                # um-phant, O
        ("G5", 2), ("F#5", 1), ("E5", 1),               # come ye, O
        ("F#5", 1), ("G5", 1), ("A5", 1), ("B5", 1),    # come ye to
        ("F#5", 2), ("E5", 1.5), ("D5", 0.5),           # Beth-le-
        ("D5", 4),                                      # hem.
        ("D6", 2), ("C6", 1), ("B5", 1),                # Come and be-
        ("C6", 2), ("B5", 2),                           # hold him,
        ("A5", 1), ("B5", 1), ("G5", 1), ("A5", 1),     # born the King of
        ("F#5", 2), ("D5", 1), ("G5", 1),               # an-gels. O
        ("G5", 1), ("F#5", 1), ("G5", 1), ("A5", 1),    # come, let us a-
        ("G5", 2), ("D5", 1), ("B5", 1),                # dore him, O
        ("B5", 1), ("A5", 1), ("B5", 1), ("C6", 1),     # come, let us a-
        ("B5", 2), ("A5", 1), ("B5", 1),                # dore him, O
        ("C6", 1), ("B5", 1), ("A5", 1), ("G5", 1),     # come, let us a-
        ("F#5", 2), ("G5", 1), ("C6", 1),               # dore him,
        ("B5", 2), ("A5", 1.5), ("G5", 0.5),            # Christ the
        ("G5", 4),                                      # Lord.
    ],
    chords=[("-", 1), ("G", 4), ("Am", 2), ("D", 2), ("G", 3), ("C", 1), ("G", 2), ("D", 1), ("Em", 1)]
    + [("Em", 2), ("D", 1), ("A", 1), ("D", 1), ("G", 1), ("D", 1), ("G", 1), ("D", 2), ("A7", 2), ("D", 4)]
    + [("G", 2), ("Am", 1), ("G", 1), ("Am", 2), ("G", 2), ("D", 1), ("G", 1), ("Em", 1), ("Am", 1), ("D", 3), ("G", 1)]
    + [("G", 3), ("D", 1), ("G", 4), ("G", 3), ("C", 1), ("G", 2), ("D", 1), ("G", 1)]
    + [("D7", 1), ("G", 1), ("D", 1), ("Em", 1), ("D7", 2), ("G", 1), ("C", 1), ("G", 2), ("D7", 2), ("G", 4)],
)

# I Saw Three Ships (traditional English): the first verse, then the second ("And what was in those ships all three?").
# G major, 6/8, an eighth note at 216 (the beat here, so the chords go oom-pah-pah twice a bar); the tune runs from D5
# up to D6.
three_ships = [
    ("G5", 2), ("G5", 1), ("A5", 2), ("B5", 1),             # saw three ships come
    ("D6", 2), ("B5", 1), ("A5", 2), ("C6", 1),             # sail-ing in, on
    ("B5", 2), ("G5", 1), ("G5", 2), ("B5", 1),             # Christ-mas Day, on
    ("A5", 2), ("F#5", 1), ("D5", 2), ("D5", 1),            # Christ-mas Day; I
    ("G5", 2), ("G5", 1), ("A5", 2), ("B5", 1),             # saw three ships come
    ("D6", 2), ("B5", 1), ("A5", 2), ("C6", 1),             # sail-ing in on
    ("B5", 2), ("G5", 1), ("G5", 1), ("A5", 1), ("B5", 1),  # Christ-mas Day in the
]
three_ships_chords = [("G", 3), ("Am", 3), ("G", 3), ("D7", 3), ("G", 3), ("G", 3), ("D", 3), ("D", 3),
                      ("G", 3), ("Am", 3), ("G", 3), ("D7", 3), ("G", 3), ("G", 3)]
I_SAW_THREE_SHIPS = dict(
    tempo=216, meter=6, pickup=1,
    melody=[("D5", 1)]                                      # I
    + three_ships + [("A5", 3), ("G5", 2), ("D5", 1)]       # morn-ing. And (and round again)
    + three_ships + [("A5", 3), ("G5", 3)],                 # morn-ing.
    chords=[("-", 1)] + three_ships_chords + [("D7", 3), ("G", 3)] + three_ships_chords + [("D7", 3), ("G", 3)],
)

# Hark! The Herald Angels Sing (Felix Mendelssohn's Festgesang tune of 1840, fitted to Charles Wesley's words by William
# Hayman Cummings in 1855): the first verse.
# F major, 4/4, a quarter note at 116; the tune runs from C5 up to D6.
HARK_THE_HERALD = dict(
    tempo=116, meter=4,
    melody=[
        ("C5", 1), ("F5", 1), ("F5", 1.5), ("E5", 0.5),                 # Hark! the her-ald
        ("F5", 1), ("A5", 1), ("A5", 1), ("G5", 1),                     # an-gels sing,
        ("C6", 1), ("C6", 1), ("C6", 1.5), ("Bb5", 0.5),                # "Glo-ry to the
        ("A5", 1), ("G5", 1), ("A5", 2),                                # new-born King;
        ("C5", 1), ("F5", 1), ("F5", 1.5), ("E5", 0.5),                 # peace on earth and
        ("F5", 1), ("A5", 1), ("A5", 1), ("G5", 1),                     # mer-cy mild,
        ("C6", 1), ("G5", 1), ("G5", 1.5), ("E5", 0.5),                 # God and sin-ners
        ("E5", 1), ("D5", 1), ("C5", 2),                                # re-con-ciled!"
        ("C6", 1), ("C6", 1), ("C6", 1), ("F5", 1),                     # Joy-ful, all ye
        ("Bb5", 1), ("A5", 1), ("A5", 1), ("G5", 1),                    # na-tions, rise,
        ("C6", 1), ("C6", 1), ("C6", 1), ("F5", 1),                     # join the tri-umph
        ("Bb5", 1), ("A5", 1), ("A5", 1), ("G5", 1),                    # of the skies;
        ("D6", 1), ("D6", 1), ("D6", 1), ("C6", 1),                     # with th'an-gel-ic
        ("Bb5", 1), ("A5", 1), ("Bb5", 2),                              # host pro-claim,
        ("G5", 1), ("A5", 0.5), ("Bb5", 0.5), ("C6", 1.5), ("F5", 0.5),  # "Christ is born in
        ("F5", 1), ("G5", 1), ("A5", 2),                                # Beth-le-hem!"
        ("D6", 1.5), ("D6", 0.5), ("D6", 1), ("C6", 1),                 # Hark! the her-ald
        ("Bb5", 1), ("A5", 1), ("Bb5", 2),                              # an-gels sing,
        ("G5", 1), ("A5", 0.5), ("Bb5", 0.5), ("C6", 1.5), ("F5", 0.5),  # "Glo-ry to the
        ("F5", 1), ("G5", 1), ("F5", 2),                                # new-born King!"
    ],
    chords=[("F", 3), ("C", 1), ("F", 3), ("C", 1), ("F", 2), ("C7", 2), ("F", 1), ("C", 1), ("F", 2)]
    + [("F", 3), ("C", 1), ("F", 2), ("Dm", 1), ("G", 1), ("Am", 1), ("G", 1), ("C", 2), ("C", 1), ("G7", 1), ("C", 2)]
    + [("F", 4), ("C7", 1), ("F", 2), ("C", 1), ("F", 4), ("C7", 1), ("F", 2), ("C", 1)]
    + [("Bb", 3), ("F", 1), ("Gm", 1), ("D7", 1), ("Gm", 2), ("C7", 2), ("F", 2), ("F", 1), ("C", 1), ("F", 2)]
    + [("Bb", 3), ("F", 1), ("Gm", 1), ("D7", 1), ("Gm", 2), ("C7", 2), ("F", 2), ("F", 1), ("C7", 1), ("F", 2)],
)

# The Holly and the Ivy (traditional English, the tune Cecil Sharp collected in Gloucestershire): the first verse and
# its refrain.
# F major, 3/4, a quarter note at 120; the tune runs from C5 up to D6.
THE_HOLLY_AND_THE_IVY = dict(
    tempo=120, meter=3, pickup=1,
    melody=[
        ("F5", 1),                                                          # The
        ("F5", 0.5), ("F5", 0.5), ("F5", 1), ("D6", 1),                     # hol-ly and the
        ("C6", 1), ("A5", 1.5), ("F5", 0.5),                                # i-vy, when
        ("F5", 0.5), ("F5", 0.5), ("F5", 1), ("D6", 1),                     # they are both full
        ("C6", 2), ("C6", 0.5), ("Bb5", 0.5),                               # grown, of
        ("A5", 0.5), ("G5", 0.5), ("F5", 1), ("A5", 0.5), ("A5", 0.5),      # all the trees that are
        ("D5", 0.5), ("D5", 0.5), ("C5", 1), ("F5", 0.5), ("G5", 0.5),      # in the wood, the
        ("A5", 0.5), ("Bb5", 0.5), ("A5", 1), ("G5", 1),                    # hol-ly bears the
        ("F5", 2), ("-", 0.5), ("F5", 0.5),                                 # crown. O the
        ("F5", 0.5), ("F5", 0.5), ("F5", 1), ("D6", 1),                     # ris-ing of the
        ("C6", 1), ("A5", 1), ("F5", 0.5), ("F5", 0.5),                     # sun, and the
        ("F5", 0.5), ("F5", 0.5), ("F5", 1), ("D6", 1),                     # run-ning of the
        ("C6", 2), ("C6", 0.5), ("Bb5", 0.5),                               # deer, the
        ("A5", 0.5), ("G5", 0.5), ("F5", 1), ("A5", 1),                     # play-ing of the
        ("D5", 0.5), ("D5", 0.5), ("C5", 1), ("F5", 0.5), ("G5", 0.5),      # mer-ry or-gan, sweet
        ("A5", 0.5), ("Bb5", 0.5), ("A5", 1), ("G5", 1),                    # sing-ing in the
        ("F5", 3),                                                          # choir.
    ],
    chords=[("-", 1), ("F", 2), ("Bb", 1), ("F", 3), ("F", 2), ("Bb", 1), ("C", 2), ("C7", 1)]
    + [("F", 3), ("Bb", 1), ("F", 2), ("F", 2), ("C", 1), ("F", 3)]
    + [("F", 2), ("Bb", 1), ("F", 3), ("F", 2), ("Bb", 1), ("C", 2), ("C7", 1)]
    + [("F", 3), ("Bb", 1), ("F", 2), ("F", 2), ("C7", 1), ("F", 3)],
)

# Away in a Manger (William James Kirkpatrick's tune Cradle Song, 1895, the one sung in Britain): the first verse.
# F major, 3/4, a quarter note at 92; the tune runs from C5 up to D6.
AWAY_IN_A_MANGER = dict(
    tempo=92, meter=3, pickup=1,
    melody=[
        ("C5", 1),                                          # A-
        ("F5", 1), ("F5", 1), ("G5", 0.5), ("A5", 0.5),     # way in a
        ("F5", 1), ("F5", 1), ("A5", 0.5), ("Bb5", 0.5),    # man-ger, no
        ("C6", 1), ("C6", 1), ("D6", 1),                    # crib for a
        ("Bb5", 2), ("G5", 0.5), ("A5", 0.5),               # bed, the
        ("Bb5", 1), ("Bb5", 1), ("C6", 1),                  # lit-tle Lord
        ("A5", 1), ("A5", 1), ("F5", 0.5), ("A5", 0.5),     # Je-sus laid
        ("G5", 1), ("D5", 1), ("F5", 1),                    # down his sweet
        ("E5", 2), ("C5", 1),                               # head. The
        ("F5", 1), ("F5", 1), ("G5", 0.5), ("A5", 0.5),     # stars in the
        ("F5", 1), ("F5", 1), ("A5", 0.5), ("Bb5", 0.5),    # bright sky looked
        ("C6", 1), ("C6", 1), ("D6", 1),                    # down where he
        ("Bb5", 2), ("G5", 0.5), ("A5", 0.5),               # lay, the
        ("Bb5", 1), ("Bb5", 1), ("C6", 1),                  # lit-tle Lord
        ("A5", 1), ("A5", 1), ("F5", 0.5), ("A5", 0.5),     # Je-sus a-
        ("G5", 1), ("D5", 1), ("E5", 1),                    # sleep on the
        ("F5", 3),                                          # hay.
    ],
    chords=[("-", 1), ("F", 3), ("F", 3), ("F", 2), ("Bb", 1), ("Bb", 2), ("Gm", 1), ("C7", 3), ("F", 3)]
    + [("G7", 3), ("C", 3), ("F", 3), ("F", 3), ("F", 2), ("Bb", 1), ("Bb", 2), ("Gm", 1), ("C7", 3), ("F", 3)]
    + [("Gm", 2), ("C7", 1), ("F", 3)],
)

# Joy to the World (the tune Antioch, as Lowell Mason printed it in 1839, drawn from Handel): the first verse.
# D major, 2/4, a quarter note at 104; the tune runs from D5 up to D6.
JOY_TO_THE_WORLD = dict(
    tempo=104, meter=2,
    melody=[
        ("D6", 1), ("C#6", 0.75), ("B5", 0.25),                     # Joy to the
        ("A5", 1.5), ("G5", 0.5),                                   # world! The
        ("F#5", 1), ("E5", 1),                                      # Lord is
        ("D5", 1.5), ("A5", 0.5),                                   # come; let
        ("B5", 1.5), ("B5", 0.5),                                   # earth re-
        ("C#6", 1.5), ("C#6", 0.5),                                 # ceive her
        ("D6", 2),                                                  # King;
        ("-", 1.5), ("D6", 0.5),                                    # let
        ("D6", 0.5), ("C#6", 0.5), ("B5", 0.5), ("A5", 0.5),        # ev-ery heart pre-
        ("A5", 0.75), ("G5", 0.25), ("F#5", 0.5), ("D6", 0.5),      # pare him room, and
        ("D6", 0.5), ("C#6", 0.5), ("B5", 0.5), ("A5", 0.5),        # heav'n and na-ture
        ("A5", 0.75), ("G5", 0.25), ("F#5", 0.5), ("F#5", 0.5),     # sing, and
        ("F#5", 0.5), ("F#5", 0.5), ("F#5", 0.5), ("F#5", 0.25), ("G5", 0.25),  # heav'n and na-ture
        ("A5", 1.5), ("G5", 0.25), ("F#5", 0.25),                   # sing, and
        ("E5", 0.5), ("E5", 0.5), ("E5", 0.5), ("E5", 0.25), ("F#5", 0.25),     # heav'n and na-ture
        ("G5", 1.5), ("F#5", 0.25), ("E5", 0.25),                   # sing, and
        ("F#5", 0.5), ("D6", 1), ("B5", 0.5),                       # heav'n, and
        ("A5", 0.75), ("G5", 0.25), ("F#5", 0.5), ("G5", 0.5),      # heav'n and na-
        ("F#5", 1), ("E5", 1),                                      # ture
        ("D5", 2),                                                  # sing!
    ],
    chords=[("D", 2), ("D", 2), ("D", 1), ("A7", 1), ("D", 2), ("G", 2), ("A", 2)] + [("D", 2)] * 8
    + [("A7", 2), ("A7", 2), ("D", 1), ("G", 1), ("D", 2), ("D", 1), ("A7", 1), ("D", 2)],
)

# God Rest Ye Merry, Gentlemen (traditional English, the tune best known today): the first verse and its refrain.
# D minor, 4/4, a quarter note at 152; the tune runs from C5 up to D6.
god_rest_ye = [
    ("D5", 1), ("A5", 1), ("A5", 1), ("G5", 1),     # rest ye mer-ry
    ("F5", 1), ("E5", 1), ("D5", 1), ("C5", 1),     # gen-tle-men, let
    ("D5", 1), ("E5", 1), ("F5", 1), ("G5", 1),     # no-thing you dis-
]
god_rest_ye_chords = [("Dm", 2), ("A7", 2), ("Dm", 2), ("Bb", 1), ("F", 1), ("Bb", 1), ("A", 1), ("Dm", 1), ("Gm", 1)]
GOD_REST_YE_MERRY = dict(
    tempo=152, meter=4, pickup=1,
    melody=[("D5", 1)]                                  # God
    + god_rest_ye + [("A5", 3), ("D5", 1)]              # may. Re- (and round again: "-member Christ our Saviour...")
    + god_rest_ye + [("A5", 3), ("A5", 1)]              # day, to
    + [
        ("Bb5", 1), ("G5", 1), ("A5", 1), ("Bb5", 1),   # save us all from
        ("C6", 1), ("D6", 1), ("A5", 1), ("G5", 1),     # Sa-tan's pow'r when
        ("F5", 1), ("D5", 1), ("E5", 1), ("F5", 1),     # we were gone a-
        ("G5", 2), ("F5", 1), ("G5", 1),                # stray. O
        ("A5", 2), ("Bb5", 1), ("A5", 1),               # ti-dings of
        ("A5", 1), ("G5", 1), ("F5", 1), ("E5", 1),     # com-fort and
        ("D5", 2), ("F5", 0.5), ("E5", 0.5), ("D5", 1), # joy, com-fort and
        ("G5", 2), ("F5", 1), ("G5", 1),                # joy, O
        ("A5", 1), ("Bb5", 1), ("C6", 1), ("D6", 1),    # ti-dings of
        ("A5", 1), ("G5", 1), ("F5", 1), ("E5", 1),     # com-fort and
        ("D5", 4),                                      # joy!
    ],
    chords=[("-", 1)] + god_rest_ye_chords + [("A", 3), ("Dm", 1)] + god_rest_ye_chords + [("A", 3), ("D", 1)]
    + [("Gm", 2), ("F", 1), ("Bb", 1), ("F", 1), ("Bb", 1), ("F", 1), ("A7", 1)]
    + [("Dm", 1), ("G7", 1), ("C", 1), ("F", 1)]
    + [("C7", 2), ("Dm", 1), ("C", 1), ("F", 2), ("Bb", 1), ("F", 1), ("F", 1), ("C7", 1), ("Dm", 1), ("A", 1)]
    + [("Dm", 3), ("G7", 1), ("C", 2), ("F", 1), ("C7", 1), ("F", 1), ("Bb", 1), ("F", 1), ("Bb", 1)]
    + [("F", 1), ("C7", 1), ("Dm", 1), ("A", 1), ("Dm", 4)],
)

# Angels We Have Heard on High (Les Anges dans nos campagnes, a French carol, the tune known as Gloria): the first
# verse, its two lines each sung twice, then the "Gloria" refrain twice.
# F major, 4/4, a quarter note at 120; the tune runs from C5 up to D6.
angels = [
    ("A5", 1), ("A5", 1), ("A5", 1), ("C6", 1),     # An-gels we have
    ("C6", 1.5), ("Bb5", 0.5), ("A5", 2),           # heard on high,
    ("A5", 1), ("G5", 1), ("A5", 1), ("C6", 1),     # sweet-ly sing-ing
    ("A5", 1.5), ("G5", 0.5), ("F5", 2),            # o'er the plains,
]
gloria = [
    ("C6", 2), ("D6", 0.5), ("C6", 0.5), ("Bb5", 0.5), ("A5", 0.5),     # Glo-
    ("Bb5", 2), ("C6", 0.5), ("Bb5", 0.5), ("A5", 0.5), ("G5", 0.5),    #
    ("A5", 2), ("Bb5", 0.5), ("A5", 0.5), ("G5", 0.5), ("F5", 0.5),     #
    ("G5", 1.5), ("C5", 0.5), ("C5", 2),                                # -ri-a,
    ("F5", 1), ("G5", 1), ("A5", 1), ("Bb5", 1),                        # in ex-cel-sis
    ("A5", 2), ("G5", 2),                                               # De-o!
]
angels_chords = [("F", 2), ("Am", 2), ("C7", 2), ("F", 2), ("F", 1), ("C", 1), ("F", 2), ("F", 1), ("C7", 1), ("F", 2)]
gloria_chords = [("F", 2), ("Dm", 2), ("Gm", 2), ("C", 2), ("F", 2), ("Bb", 2), ("C", 2), ("C7", 2)]
ANGELS_WE_HAVE_HEARD = dict(
    tempo=120, meter=4,
    melody=angels                                   # Angels we have heard on high...
    + angels                                        # And the mountains in reply...
    + gloria + gloria + [("F5", 4)],                # Gloria... in excelsis De-o!
    chords=angels_chords + angels_chords
    + gloria_chords + [("F", 1), ("C", 1), ("F", 1), ("Bb", 1), ("F", 2), ("C", 2)]
    + gloria_chords + [("F", 1), ("C", 1), ("F", 1), ("Bb", 1), ("F", 2), ("C7", 2), ("F", 4)],
)

# We Three Kings of Orient Are (John Henry Hopkins Jr., 1857): the first verse and its refrain.
# E minor, the refrain in G major, 3/8, an eighth note at 192 (the beat here); the tune runs from D5 up to D6.
we_three_kings = [
    ("B5", 2), ("A5", 1),               # We three
    ("G5", 2), ("E5", 1),               # kings of
    ("F#5", 1), ("G5", 1), ("F#5", 1),  # O-ri-ent
    ("E5", 2), ("-", 1),                # are;
]
star_of_wonder = [
    ("G5", 2), ("G5", 1),               # star of
    ("G5", 2), ("D5", 1),               # won-der,
    ("G5", 2), ("E5", 1),               # star of
    ("G5", 2), ("-", 1),                # night,
]
WE_THREE_KINGS = dict(
    tempo=192, meter=3,
    melody=we_three_kings               # We three kings of Orient are;
    + we_three_kings                    # bearing gifts we traverse afar,
    + [
        ("G5", 2), ("G5", 1),               # field and
        ("A5", 2), ("A5", 1),               # foun-tain,
        ("B5", 2), ("B5", 1),               # moor and
        ("D6", 1), ("C6", 1), ("B5", 1),    # moun-tain,
        ("A5", 1), ("B5", 1), ("A5", 1),    # fol-low-ing
        ("G5", 2), ("F#5", 1),              # yon-der
        ("E5", 2), ("-", 1),                # star.
        ("F#5", 2), ("A5", 1),              # O__
    ]
    + star_of_wonder                    # star of wonder, star of night,
    + star_of_wonder                    # star with royal beauty bright,
    + [
        ("G5", 2), ("G5", 1),               # west-ward
        ("A5", 2), ("B5", 1),               # lead-ing,
        ("C6", 2), ("B5", 1),               # still pro-
        ("A5", 2), ("B5", 1),               # ceed-ing,
        ("G5", 2), ("G5", 1),               # guide us
        ("G5", 2), ("D5", 1),               # to thy
        ("G5", 2), ("E5", 1),               # per-fect
        ("G5", 3),                          # light.
    ],
    chords=[("Em", 3), ("Em", 3), ("B7", 3), ("Em", 3)] * 2
    + [("Em", 3), ("D", 3), ("G", 3), ("G", 3), ("Am", 3), ("Em", 2), ("B7", 1), ("Em", 3), ("D7", 3)]
    + [("G", 3), ("G", 3), ("C", 3), ("G", 3)] * 2
    + [("Em", 3), ("D", 2), ("G", 1), ("C", 2), ("G", 1), ("D", 2), ("G", 1), ("G", 2), ("C", 1), ("G", 3), ("C", 3)]
    + [("G", 3)],
)

# O Little Town of Bethlehem (the American tune St. Louis, Lewis Redner, 1868): the first verse.
# F major, 4/4, a quarter note at 96; the tune runs from C5 up to D6.
O_LITTLE_TOWN = dict(
    tempo=96, meter=4, pickup=1,
    melody=[
        ("A5", 1),                                                  # O
        ("A5", 1), ("A5", 1), ("G#5", 1), ("A5", 1),                # lit-tle town of
        ("C6", 1), ("Bb5", 1), ("D5", 1), ("G5", 1),                # Beth-le-hem, how
        ("F5", 1), ("E5", 0.5), ("F5", 0.5), ("G5", 1), ("C5", 1),  # still we see thee
        ("A5", 3), ("A5", 1),                                       # lie! A-
        ("A5", 1), ("A5", 1), ("D6", 1), ("C6", 1),                 # bove thy deep and
        ("C6", 1), ("Bb5", 1), ("D5", 1), ("G5", 1),                # dream-less sleep the
        ("F5", 1), ("E5", 0.5), ("F5", 0.5), ("A5", 1), ("G5", 1),  # si-lent stars go
        ("F5", 3), ("A5", 1),                                       # by. Yet
        ("A5", 1), ("A5", 1), ("G5", 1), ("F5", 1),                 # in thy dark streets
        ("E5", 2), ("E5", 1), ("E5", 1),                            # shin-eth the
        ("D5", 1), ("E5", 1), ("F5", 1), ("G5", 1),                 # ev-er-last-ing
        ("A5", 3), ("A5", 1),                                       # light; the
        ("A5", 1), ("A5", 1), ("G#5", 1), ("A5", 1),                # hopes and fears of
        ("C6", 1), ("Bb5", 1), ("D5", 1), ("D6", 1),                # all the years are
        ("C6", 1), ("F5", 1), ("A5", 1.5), ("G5", 0.5),             # met in thee to-
        ("F5", 4),                                                  # night.
    ],
    chords=[("-", 1), ("F", 4), ("F", 1), ("Bb", 2), ("C", 1), ("F", 1), ("C7", 3), ("F", 4)]
    + [("F", 2), ("Bb", 1), ("F", 1), ("F", 1), ("Bb", 2), ("C", 1), ("F", 1), ("C7", 1), ("F", 1), ("C", 1), ("F", 4)]
    + [("F", 2), ("C", 1), ("Dm", 1), ("A7", 4), ("Dm", 3), ("C7", 1), ("F", 4)]
    + [("F", 4), ("F", 1), ("Bb", 3), ("F", 3), ("C7", 1), ("F", 4)],
)

# Once in Royal David's City (Henry John Gauntlett's tune Irby, 1849): the first verse.
# F major, 4/4, a quarter note at 88; the tune runs from C5 up to D6.
royal_davids = [
    ("F5", 1.5), ("F5", 0.5), ("F5", 0.5), ("E5", 0.5), ("F5", 0.5), ("G5", 0.5),  # roy-al Da-vid's
    ("G5", 1), ("F5", 1), ("F5", 1), ("A5", 1),                                    # ci-ty stood a
    ("C6", 1.5), ("A5", 0.5), ("A5", 0.5), ("G5", 0.5), ("F5", 0.5), ("E5", 0.5),  # low-ly cat-tle
]
royal_davids_chords = [("F", 2), ("G7", 2), ("C7", 1), ("F", 3), ("F", 3), ("C7", 1)]
ONCE_IN_ROYAL = dict(
    tempo=88, meter=4, pickup=2,
    melody=[("C5", 1), ("E5", 1)]                       # Once in
    + royal_davids + [("F5", 2), ("C5", 1), ("E5", 1)]  # shed, where a (and round again: "mother laid her baby...")
    + royal_davids + [("F5", 2), ("D6", 1), ("D6", 1)]  # bed: Ma-ry
    + [
        ("C6", 1.5), ("F5", 0.5), ("Bb5", 1), ("Bb5", 1),                              # was that mo-ther
        ("A5", 2), ("D6", 1), ("D6", 1),                                               # mild, Je-sus
        ("C6", 1.5), ("A5", 0.5), ("A5", 0.5), ("G5", 0.5), ("F5", 0.5), ("E5", 0.5),  # Christ her lit-tle
        ("F5", 4),                                                                     # child.
    ],
    chords=[("F", 1), ("C7", 1)] + royal_davids_chords + [("F", 3), ("C7", 1)]
    + royal_davids_chords + [("F", 2), ("Bb", 2)]
    + [("F", 2), ("Gm", 1), ("C7", 1), ("F", 2), ("Bb", 2), ("F", 3), ("C7", 1), ("F", 4)],
)

# It Came Upon the Midnight Clear (Richard Storrs Willis's tune Carol, 1850, the one sung in America): the first verse.
# B-flat major, 6/8, an eighth note at 168 (the beat here); the tune runs from D5 up to D6.
midnight_clear = [
    ("D6", 2), ("A5", 1), ("C6", 1), ("Bb5", 1), ("G5", 1),     # came up-on the mid-
    ("F5", 2), ("G5", 1), ("F5", 2), ("F5", 1),                 # night clear, that
]
MIDNIGHT_CLEAR = dict(
    tempo=168, meter=6, pickup=1,
    melody=[("F5", 1)]                                              # It
    + midnight_clear + [
        ("G5", 1), ("A5", 1), ("Bb5", 1), ("Bb5", 1), ("C6", 1), ("D6", 1),     # glo-rious song of
        ("C6", 3), ("-", 2), ("F5", 1),                                         # old, from
    ]
    + midnight_clear + [                                            # an-gels bend-ing near the earth to
        ("G5", 2), ("G5", 1), ("A5", 1), ("G5", 1), ("F5", 1),                  # touch their harps of
        ("Bb5", 3), ("-", 2), ("D6", 1),                                        # gold: "Peace
        ("D6", 2), ("D5", 1), ("D5", 1), ("E5", 1), ("F#5", 1),                 # on the earth, good
        ("G5", 2), ("A5", 1), ("Bb5", 2), ("D6", 1),                            # will to men, from
        ("C6", 1), ("Bb5", 1), ("A5", 1), ("G5", 1), ("A5", 1), ("G5", 1),      # heav'n's all gra-cious
        ("F5", 3), ("-", 2), ("F5", 1),                                         # King!" The
    ]
    + midnight_clear + [                                            # world in sol-emn still-ness lay to
        ("G5", 2), ("G5", 1), ("A5", 1), ("G5", 1), ("F5", 1),                  # hear the an-gels
        ("Bb5", 6),                                                             # sing.
    ],
    chords=[("-", 1), ("Bb", 3), ("Cm", 3), ("Bb", 3), ("Bb", 3), ("Eb", 3), ("Bb", 3), ("F", 3), ("F7", 3)]
    + [("Bb", 3), ("Cm", 3), ("Bb", 3), ("Bb", 3), ("Eb", 3), ("F7", 3), ("Bb", 3), ("D7", 3)]
    + [("Gm", 3), ("D7", 3), ("Gm", 3), ("Bb", 3), ("F", 3), ("C7", 3), ("F", 3), ("F7", 3)]
    + [("Bb", 3), ("Cm", 3), ("Bb", 3), ("Bb", 3), ("Eb", 3), ("F7", 3), ("Bb", 6)],
)

# The Coventry Carol (from the Coventry mystery play of the Shearmen and Tailors, its tune written down in 1591): the
# lullaby refrain and the first verse, ending, as it always has, on a major chord.
# G minor, 3/4, a quarter note at 76; the tune runs from F#5 up to D6.
COVENTRY_CAROL = dict(
    tempo=76, meter=3,
    melody=[
        ("G5", 1), ("G5", 1), ("F#5", 1),   # Lul-lay, thou
        ("G5", 2), ("Bb5", 1),              # lit-tle
        ("A5", 2), ("G5", 1),               # ti-ny
        ("F#5", 3),                         # child,
        ("G5", 1), ("A5", 1), ("Bb5", 1),   # by, by, lul-
        ("C6", 1), ("A5", 2),               # ly, lul-
        ("G5", 3),                          # lay.
        ("-", 2), ("D6", 1),                # O
        ("C6", 2), ("Bb5", 1),              # sis-ters
        ("A5", 2), ("Bb5", 1),              # too, how
        ("A5", 2), ("G5", 1),               # may we
        ("F#5", 3),                         # do
        ("G5", 1), ("F#5", 1), ("G5", 1),   # for to pre-
        ("C6", 1), ("A5", 2),               # serve this
        ("B5", 3),                          # day?
    ],
    chords=[("Gm", 2), ("D7", 1), ("Gm", 2), ("Bb", 1), ("F", 2), ("Gm", 1), ("D", 3)]
    + [("Gm", 1), ("F", 1), ("Bb", 1), ("Cm", 1), ("F", 2), ("Gm", 3), ("Gm", 2), ("Bb", 1)]
    + [("F", 2), ("Bb", 1), ("Dm", 2), ("Gm", 1), ("F7", 2), ("Cm", 1), ("D", 3)]
    + [("Gm", 1), ("D7", 1), ("Gm", 1), ("Cm", 1), ("D", 2), ("G", 3)],
)

# Carol of the Bells (Shchedryk, Mykola Leontovych's 1916 setting of a Ukrainian New Year song; only his melody, none of
# the later English arrangement): the bells' four-note figure, the middle of the tune, and the figure again to end. It's
# shortened: Leontovych rings the figure sixteen times before the tune moves on, eight here, and his closing flourish,
# whose octave the score this came from leaves unclear, is left out; the box ends on the figure's last note held.
# E minor, 3/4, a quarter note at 184; the tune runs from B4 up to E6.
bells = [("G5", 1), ("F#5", 0.5), ("G5", 0.5), ("E5", 1)]  # Shche-dryk, shche-dryk (the bells' figure)
bells_higher = [("B5", 1), ("A5", 0.5), ("B5", 0.5), ("G5", 1)]
bells_run = [
    ("B4", 0.5), ("C#5", 0.5), ("D#5", 0.5), ("E5", 0.5), ("F#5", 0.5), ("G5", 0.5),  # up the scale
    ("A5", 0.5), ("B5", 0.5), ("A5", 1), ("G5", 1),                                    # and home
]
CAROL_OF_THE_BELLS = dict(
    tempo=184, meter=3,
    melody=bells * 8                                                    # the figure, eight times
    + bells_higher * 4                                                  # a third higher, four times
    + [
        ("E6", 1), ("E6", 0.5), ("E6", 0.5), ("D6", 0.5), ("C6", 0.5),  # the tune
        ("B5", 1), ("B5", 0.5), ("B5", 0.5), ("A5", 0.5), ("G5", 0.5),  # stepping
        ("A5", 1), ("A5", 0.5), ("A5", 0.5), ("B5", 0.5), ("A5", 0.5),  # down
        ("E5", 1), ("E5", 0.5), ("E5", 0.5), ("E5", 1),                 # home
    ]
    + bells_run * 2                                                     # two runs up the scale
    + bells * 4 + [("E5", 3)],                                          # the figure to end, and its last note held
    chords=[("Em", 3)] * 4 + [("C", 3), ("G", 3), ("Am", 3), ("Em", 3)] + [("Em", 3), ("A7", 3), ("D", 3), ("Em", 3)]
    + [("Em", 2), ("Am", 1), ("Em", 3), ("Am", 3), ("Em", 3)] + [("B", 3), ("B7", 3)] * 2
    + [("D", 3), ("C", 3), ("Bm", 3), ("Am", 3), ("Em", 3)],
)

# Wśród nocnej ciszy (In the Still of the Night, a Polish kolęda; the tune traditional): the first verse and its
# refrain.
# G major, 2/4, a quarter note at 92; the tune runs from D5 up to C6.
wsrod_nocnej_ciszy = [
    ("G5", 1), ("A5", 0.5), ("F#5", 0.5),               # Wśród noc-nej
    ("G5", 1), ("D5", 1),                               # ci-szy
    ("B5", 0.5), ("B5", 0.5), ("C6", 0.5), ("A5", 0.5), # głos się roz-cho-
    ("B5", 1), ("-", 1),                                # dzi:
]
czem_predzej = [
    ("G5", 0.5), ("B5", 0.5), ("G5", 0.5), ("B5", 0.5),         # Czem prę-dzej się
    ("C6", 0.75), ("A5", 0.25), ("F#5", 0.5), ("D5", 0.5),      # wy-bie-raj-cie,
    ("G5", 0.5), ("B5", 0.5), ("G5", 0.5), ("B5", 0.5),         # do Bet-le-jem
    ("C6", 0.75), ("A5", 0.25), ("F#5", 0.5), ("D5", 0.5),      # po-spie-szaj-cie
    ("G5", 0.5), ("G5", 0.5), ("A5", 0.5), ("A5", 0.5),         # przy-wi-tać Pa-
]
wsrod_chords = [("G", 1), ("D", 1), ("G", 2), ("G", 1), ("D7", 1), ("G", 2)]
czem_predzej_chords = [("G", 2), ("C", 1), ("D", 1), ("G", 2), ("C", 1), ("D", 1), ("G", 1), ("D7", 1)]
WSROD_NOCNEJ_CISZY = dict(
    tempo=92, meter=2,
    melody=wsrod_nocnej_ciszy                           # Wśród nocnej ciszy głos się rozchodzi:
    + wsrod_nocnej_ciszy                                # wstańcie, pasterze, Bóg się wam rodzi!
    + czem_predzej + [("G5", 1), ("-", 1)]              # na.
    + czem_predzej + [("G5", 2)],                       # na.
    chords=wsrod_chords + wsrod_chords + czem_predzej_chords + [("G", 2)] + czem_predzej_chords + [("G", 2)],
)

# Dzisiaj w Betlejem (Today in Bethlehem, a Polish kolęda; the tune traditional): the first verse and its refrain, sung
# twice ("Chrystus się rodzi..." and "...pasterze śpiewają...").
# D major, 2/4, a quarter note at 108; the tune runs from C#5 up to D6.
dzisiaj_w_betlejem = [
    ("D5", 0.5), ("C#5", 0.5), ("D5", 0.5), ("E5", 0.5),    # Dzi-siaj w Bet-le-
    ("F#5", 0.5), ("E5", 0.5), ("F#5", 0.5), ("G5", 0.5),   # jem we-so-ła
    ("A5", 1), ("B5", 1),                                   # no-wi-
    ("A5", 2),                                              # na,
]
chrystus_sie_rodzi = [
    ("D6", 1), ("A5", 0.5), ("A5", 0.5),                    # Chry-stus się
    ("B5", 0.5), ("A5", 0.5), ("G5", 0.5), ("F#5", 0.5),    # ro-dzi, nas o-
    ("G5", 1), ("G5", 0.5), ("G5", 0.5),                    # swo-bo-dzi,
    ("A5", 0.5), ("G5", 0.5), ("F#5", 0.5), ("E5", 0.5),    # A-nie-li gra-
    ("F#5", 1), ("G5", 1),                                  # ją, kró-
    ("A5", 2),                                              # le
    ("F#5", 1), ("E5", 1),                                  # wi-ta-
    ("D5", 2),                                              # ją,
]
dzisiaj_chords = [("D", 2), ("D", 2), ("D", 1), ("G", 1), ("A", 2)]
chrystus_chords = [("D", 2), ("G", 1), ("D", 1), ("G", 2), ("A7", 2), ("D", 1), ("G", 1), ("D", 2), ("D", 1), ("A7", 1)]
DZISIAJ_W_BETLEJEM = dict(
    tempo=108, meter=2,
    melody=dzisiaj_w_betlejem                           # Dzisiaj w Betlejem wesoła nowina,
    + dzisiaj_w_betlejem                                # że Panna czysta porodziła Syna.
    + chrystus_sie_rodzi + chrystus_sie_rodzi,          # Chrystus się rodzi... cuda, cuda ogłaszają.
    chords=dzisiaj_chords + dzisiaj_chords + chrystus_chords + [("D", 2)] + chrystus_chords + [("D", 2)],
)

# Lulajże, Jezuniu (Sleep, Little Jesus, a Polish kolęda, a cradle song; the tune traditional, the one Chopin weaves
# into his first Scherzo): the first verse and its refrain, the refrain sung once rather than twice, to keep it short.
# F major, 3/4, a quarter note at 84; the tune runs from D5 up to D6.
LULAJZE_JEZUNIU = dict(
    tempo=84, meter=3,
    melody=[
        ("A5", 1), ("A5", 1), ("A5", 1),        # Lu-laj-że,
        ("Bb5", 1), ("Bb5", 1.5), ("A5", 0.5),  # Je-zu-niu,
        ("G5", 1), ("G5", 1), ("G5", 1),        # mo-ja pe-
        ("Bb5", 1), ("A5", 1), ("-", 1),        # reł-ko,
        ("F5", 1), ("F5", 1), ("F5", 1),        # lu-laj, u-
        ("G5", 1), ("G5", 1.5), ("F5", 0.5),    # lu-bio-ne
        ("E5", 1), ("D5", 1), ("E5", 1),        # me pie-ści-
        ("G5", 1), ("F5", 1), ("-", 1),         # deł-ko.
        ("C6", 1), ("C6", 1), ("C6", 1),        # Lu-laj-że,
        ("D6", 1), ("D6", 1.5), ("C6", 0.5),    # Je-zu-niu,
        ("Bb5", 1), ("Bb5", 1), ("D6", 1),      # lu-laj-że,
        ("D6", 1), ("C6", 1), ("-", 1),         # lu-laj,
        ("A5", 1), ("A5", 1), ("A5", 1),        # a ty go,
        ("Bb5", 1), ("Bb5", 1.5), ("A5", 0.5),  # ma-tu-lu,
        ("G5", 1), ("C6", 1.5), ("Bb5", 0.5),   # w pła-czu u-
        ("Bb5", 1), ("A5", 2),                  # tu-laj.
    ],
    chords=[("F", 3), ("Bb", 3), ("C7", 3), ("C7", 1), ("F", 2), ("F", 3), ("C7", 3), ("C", 3), ("C7", 1), ("F", 2)]
    + [("F", 3), ("Bb", 3), ("Bb", 3), ("Bb", 1), ("F", 2), ("F", 3), ("Bb", 3), ("C7", 3), ("C7", 1), ("F", 2)],
)

# The carols added since the first four, in the order they're made (after every other sound: see the end).
MORE_CAROLS = (
    ("carol-good-king-wenceslas.wav", "Good King Wenceslas", GOOD_KING_WENCESLAS),
    ("carol-silent-night.wav", "Silent Night", SILENT_NIGHT),
    ("carol-ding-dong-merrily-on-high.wav", "Ding Dong Merrily on High", DING_DONG_MERRILY),
    ("carol-o-come-all-ye-faithful.wav", "O Come, All Ye Faithful", O_COME_ALL_YE_FAITHFUL),
    ("carol-i-saw-three-ships.wav", "I Saw Three Ships", I_SAW_THREE_SHIPS),
    ("carol-hark-the-herald-angels-sing.wav", "Hark! The Herald Angels Sing", HARK_THE_HERALD),
    ("carol-the-holly-and-the-ivy.wav", "The Holly and the Ivy", THE_HOLLY_AND_THE_IVY),
    ("carol-away-in-a-manger.wav", "Away in a Manger", AWAY_IN_A_MANGER),
    ("carol-joy-to-the-world.wav", "Joy to the World", JOY_TO_THE_WORLD),
    ("carol-god-rest-ye-merry-gentlemen.wav", "God Rest Ye Merry, Gentlemen", GOD_REST_YE_MERRY),
    ("carol-angels-we-have-heard-on-high.wav", "Angels We Have Heard on High", ANGELS_WE_HAVE_HEARD),
    ("carol-we-three-kings.wav", "We Three Kings", WE_THREE_KINGS),
    ("carol-o-little-town-of-bethlehem.wav", "O Little Town of Bethlehem", O_LITTLE_TOWN),
    ("carol-once-in-royal-davids-city.wav", "Once in Royal David's City", ONCE_IN_ROYAL),
    ("carol-it-came-upon-the-midnight-clear.wav", "It Came Upon the Midnight Clear", MIDNIGHT_CLEAR),
    ("carol-coventry-carol.wav", "The Coventry Carol", COVENTRY_CAROL),
    ("carol-carol-of-the-bells.wav", "Carol of the Bells", CAROL_OF_THE_BELLS),
    ("carol-wsrod-nocnej-ciszy.wav", "Wśród nocnej ciszy", WSROD_NOCNEJ_CISZY),
    ("carol-dzisiaj-w-betlejem.wav", "Dzisiaj w Betlejem", DZISIAJ_W_BETLEJEM),
    ("carol-lulajze-jezuniu.wav", "Lulajże, Jezuniu", LULAJZE_JEZUNIU),
)


# ======================================================================================================================
# Rudolph and the sleigh fly over the house.
# ======================================================================================================================

FLY = 6.0          # seconds
OVERHEAD = 2.9     # seconds in, when the sleigh is right over the roof
BELL_SIZES = (2300, 2700, 3200, 3800)  # Hz: the harness carries bells of four sizes


def near(s):
    """How close the sleigh is: 1 right overhead, falling away either side."""
    return 1 / np.sqrt(1 + ((s - OVERHEAD) / 0.8) ** 2)


def doppler(s):
    """The pitch as it passes: 3% sharp on the way in, 3% flat on the way out, about a semitone's drop in all."""
    return 1 - 0.03 * np.tanh((s - OVERHEAD) / 0.5)


def swell(s):
    """How loud the sleigh is: up out of silence to the pass, then away into silence again."""
    return near(s) * smooth(s / 1.2) * smooth((FLY - s) / 1.4)


def jingle(base, brightness):
    """One sleigh bell, shaken: a bright metallic ping that's gone in a tenth of a second or so. Far off, the air takes
    the edge off its upper ring (brightness under 1)."""
    m = int(0.3 * RATE)
    t = np.arange(m) / RATE
    ping = np.zeros(m)
    for ratio, level in ((1.0, 1.0), (1.47, 0.5), (2.32, 0.45), (3.12, 0.25)):
        if base * ratio < RATE / 2 - 500:
            ping += level * (1 if ratio == 1 else brightness) * np.sin(2 * np.pi * base * ratio * t
                                                                        + rng.uniform(0, 2 * np.pi))
    return ping * np.exp(-t / rng.uniform(0.04, 0.1)) * np.minimum(1, t / 0.0005)


def ring_bell(track, when, level):
    track.add(when, level * swell(when) * jingle(rng.choice(BELL_SIZES) * rng.uniform(0.985, 1.015) * doppler(when),
                                                 0.35 + 0.65 * near(when)))


def flyover():
    """The reindeer's harness shaking its bells in a trot, a shake every 0.18 s or so with loose bells between, and the
    rush of air past the runners, brighter coming in than going away."""
    bells = Track(FLY)
    at, k = 0.05, 0
    while at < FLY:
        for _ in range(rng.integers(3, 6) + int(7 * swell(at))):  # more bells heard the nearer it comes
            ring_bell(bells, at + rng.uniform(0, 0.06), (1.0 if k % 2 == 0 else 0.7) * rng.uniform(0.4, 1.0) * 0.1)
        at += 0.18 + rng.uniform(-0.015, 0.015)
        k += 1
    for at in rng.uniform(0, FLY, 140):
        ring_bell(bells, at, rng.uniform(0.2, 0.6) * 0.1)
    t = np.arange(bells.n) / RATE
    noise = rng.standard_normal(bells.n)
    cut = (300 + 2500 * near(t) ** 2) * (1 - 0.3 * np.tanh((t - OVERHEAD) / 0.6))
    air = (lowpass(noise, cut) - lowpass(noise, 0.3 * cut)) * swell(t)
    air *= 0.45 * rms(bells.mix) / rms(air)  # soft: well under the bells
    return room(bells.mix + air, wet=0.12)


# ======================================================================================================================
# The elves' workshop.
# ======================================================================================================================

EIGHTH = 0.18  # seconds: the elves hammer in eighth notes, at 167 beats a minute


def tok(pitch):
    """A little hammer on wood: a hollow knock that drops a touch in pitch as it lands, over in a few hundredths of a
    second."""
    m = int(0.15 * RATE)
    t = np.arange(m) / RATE
    phase = 2 * np.pi * np.cumsum(pitch * (1 + 0.2 * np.exp(-t / 0.004))) / RATE
    knock = np.sin(phase) * np.exp(-t / 0.03) + 0.35 * np.sin(2.71 * phase) * np.exp(-t / 0.012)
    k = int(0.01 * RATE)
    tap = rng.standard_normal(k)
    knock[:k] += 0.8 * lowpass(tap, 2500) * np.exp(-t[:k] / 0.002)
    return knock * np.minimum(1, t / 0.0005)


def ting(pitch):
    """A little hammer on a little anvil: a bright ting that rings on for a moment."""
    m = int(0.6 * RATE)
    t = np.arange(m) / RATE
    ring = sum(level * np.sin(2 * np.pi * pitch * ratio * t) * np.exp(-t / decay)
               for ratio, level, decay in ((1.0, 1.0, 0.18), (2.76, 0.5, 0.09), (5.4, 0.25, 0.05))
               if pitch * ratio < RATE / 2 - 500)
    k = int(0.006 * RATE)
    tap = rng.standard_normal(k)
    ring[:k] += 0.5 * (tap - lowpass(tap, 2500)) * np.exp(-t[:k] / 0.0015)
    return ring * np.minimum(1, t / 0.0005)


def saw_stroke(seconds, push):
    """One stroke of a little saw through a toy's wood: a rasp of teeth, quickest and loudest mid-stroke. Pushing
    sounds a little brighter than pulling back."""
    m = int(seconds * RATE)
    t = np.arange(m) / RATE
    speed = np.sin(np.pi * t / seconds)                 # the saw speeds up, then slows to turn round
    teeth = np.cumsum(70 + 110 * speed) / RATE           # teeth catching each second, faster as it speeds up
    bite = (0.5 + 0.5 * np.cos(2 * np.pi * teeth)) ** 3  # each tooth's catch
    noise = rng.standard_normal(m)
    rasp = lowpass(noise, 5000 if push else 3800) - lowpass(noise, 1400)
    return rasp * (0.35 + 0.65 * bite) * speed ** 0.7


def hand_bell(pitch):
    """A little brass hand bell: one ding, ringing on."""
    m = int(1.2 * RATE)
    t = np.arange(m) / RATE
    ring = sum(level * np.sin(2 * np.pi * pitch * ratio * t) * np.exp(-t / decay)
               for ratio, level, decay in ((1.0, 1.0, 0.5), (2.01, 0.35, 0.3), (2.42, 0.2, 0.22), (3.98, 0.12, 0.12))
               if pitch * ratio < RATE / 2 - 500)
    return ring * np.minimum(1, t / 0.001)


HAMMERS = {"w": lambda: 0.5 * tok(900), "W": lambda: 0.5 * tok(1150),        # wood: a bigger block and a smaller
           "m": lambda: 0.3 * ting(2350), "M": lambda: 0.3 * ting(2950)}     # metal: a lower ting and a higher


def hammer(track, at, pattern):
    """A bar of hammering, an eighth note a letter: w and W tap on wood, m and M on metal, and . is a rest."""
    for k, c in enumerate(pattern):
        if c in HAMMERS:
            track.add(at + k * EIGHTH + rng.uniform(-0.006, 0.006), rng.uniform(0.75, 1.0) * HAMMERS[c]())


def workshop():
    """Two bars of hammering on a toy, a ding when it's done, a short saw, then "shave and a haircut... two bits!" on
    the hammers and the bell rung twice; and all the while, other elves tapping away at their benches further off."""
    shop = Track(8.0)
    hammer(shop, 0.12, "w.W.w.m.")
    hammer(shop, 1.56, "w.WwM.m.")
    shop.add(2.82, 0.3 * hand_bell(1568))                    # G6: that one's done
    for k in range(4):
        shop.add(3.1 + 0.33 * k, 0.35 * saw_stroke(0.3, push=k % 2 == 0))
    hammer(shop, 4.55, "w.WWw.w.")                           # shave and a hair-cut...
    hammer(shop, 5.99, "..m.M...")                           # ...two bits!
    shop.add(7.05, 0.3 * hand_bell(1568))
    shop.add(7.2, 0.25 * hand_bell(1568 * 1.002))
    far = Track(8.0)
    for at in rng.uniform(0.2, 7.6, 26):
        far.add(at, rng.uniform(0.5, 1.0) * (tok(rng.uniform(600, 1000)) if rng.random() < 0.7
                                             else 0.6 * ting(rng.uniform(1700, 2800))))
    mix = shop.mix + 0.12 * lowpass(far.mix, 1800)          # further off: quieter, and duller through the air
    mix = room(mix, wet=0.3)
    return mix * smooth((len(mix) - np.arange(len(mix))) / (0.6 * RATE))


# ======================================================================================================================
# Ask Santa's chimes. They draw on a random generator of their own, so making them leaves every sound above unchanged.
# ======================================================================================================================

def chime(rising):
    """Two little hand bells a fifth apart, rising for "I'm listening" and falling for "that's all", over a short shake
    of sleigh bells: under a second, so Santa's ears can start straight after."""
    own = np.random.default_rng(1412)
    track = Track(1.1)
    shake = 0.25 if rising else 0.0
    for k in range(14):  # a shake of the harness bells, quickest in the middle
        at = shake + 0.035 * k + own.uniform(0, 0.012)
        m = int(0.25 * RATE)
        t = np.arange(m) / RATE
        base = own.choice(BELL_SIZES) * own.uniform(0.99, 1.01)
        ping = sum(level * np.sin(2 * np.pi * base * ratio * t + own.uniform(0, 2 * np.pi))
                   for ratio, level in ((1.0, 1.0), (1.47, 0.5), (2.32, 0.4)) if base * ratio < RATE / 2 - 500)
        track.add(at, (0.05 if rising else 0.03) * np.sin(np.pi * (k + 0.5) / 14) * ping * np.exp(-t / own.uniform(0.03, 0.07)))
    low, high = 1046.5, 1568.0  # C6 and G6
    notes = (low, high) if rising else (high, low)
    track.add(0.0 if rising else 0.05, 0.22 * hand_bell(notes[0])[: int(0.9 * RATE)])
    track.add(0.16 if rising else 0.24, 0.26 * hand_bell(notes[1])[: int(0.85 * RATE)])
    mix = room(track.mix, wet=0.15)
    return mix * smooth((len(mix) - np.arange(len(mix))) / (0.3 * RATE))


# ======================================================================================================================
# The quiz's sounds. Each is made with a random generator of its own (own_rng), so making them leaves every sound above
# unchanged, and they come out the same whichever are made.
# ======================================================================================================================

def own_rng(seed, make):
    """Makes a sound with the shared random generator swapped for one of its own, then puts the shared one back."""
    global rng
    shared, rng = rng, np.random.default_rng(seed)
    try:
        return make()
    finally:
        rng = shared


THINKING = dict(  # a tune of our own: arpeggios ticking along like a clock, and home to C at the end
    meter=4, tempo=136,
    melody=[
        ("E5", 0.5), ("G5", 0.5), ("C6", 0.5), ("G5", 0.5), ("E5", 0.5), ("G5", 0.5), ("C6", 0.5), ("G5", 0.5),
        ("F5", 0.5), ("A5", 0.5), ("C6", 0.5), ("A5", 0.5), ("F5", 0.5), ("A5", 0.5), ("C6", 0.5), ("A5", 0.5),
        ("D5", 0.5), ("G5", 0.5), ("B5", 0.5), ("G5", 0.5), ("D5", 0.5), ("G5", 0.5), ("B5", 0.5), ("G5", 0.5),
        ("E5", 0.5), ("G5", 0.5), ("C6", 0.5), ("E6", 0.5), ("D6", 1), ("C6", 1),
        ("A5", 0.5), ("C6", 0.5), ("E6", 0.5), ("C6", 0.5), ("A5", 0.5), ("C6", 0.5), ("E6", 0.5), ("C6", 0.5),
        ("F5", 0.5), ("A5", 0.5), ("D6", 0.5), ("A5", 0.5), ("F5", 0.5), ("A5", 0.5), ("D6", 0.5), ("A5", 0.5),
        ("G5", 0.5), ("B5", 0.5), ("D6", 0.5), ("B5", 0.5), ("F5", 0.5), ("G5", 0.5), ("B5", 0.5), ("D6", 0.5),
        ("C6", 4),
    ],
    chords=[("C", 4), ("F", 4), ("G", 4), ("C", 4), ("Am", 4), ("F", 4), ("G7", 4), ("C", 4)],
)

FANFARE = dict(  # ta-ta-ta-taa, and up to the top
    meter=4, tempo=150,
    melody=[("G5", 0.5), ("G5", 0.5), ("G5", 0.5), ("C6", 1.5), ("E6", 1), ("G6", 4)],
    chords=[("C", 4), ("C", 4)],
)


def quiz_right():
    """A happy peal for a right answer: four little hand bells running up, C, E, G and the high C, over a quick shake
    of sleigh bells: under two seconds."""
    track = Track(1.9)
    for k in range(10):  # a quick shake of the harness bells as the peal begins
        m = int(0.25 * RATE)
        t = np.arange(m) / RATE
        base = rng.choice(BELL_SIZES) * rng.uniform(0.99, 1.01)
        ping = sum(level * np.sin(2 * np.pi * base * ratio * t + rng.uniform(0, 2 * np.pi))
                   for ratio, level in ((1.0, 1.0), (1.47, 0.5), (2.32, 0.4)) if base * ratio < RATE / 2 - 500)
        track.add(0.03 * k + rng.uniform(0, 0.01), 0.05 * np.sin(np.pi * (k + 0.5) / 10) * ping * np.exp(-t / 0.05))
    for k, pitch in enumerate((1046.5, 1318.5, 1568.0, 2093.0)):  # C6, E6, G6, C7
        track.add(0.05 + 0.11 * k, (0.22 + 0.02 * k) * hand_bell(pitch))
    mix = room(track.mix, wet=0.15)
    return mix * smooth((len(mix) - np.arange(len(mix))) / (0.4 * RATE))


# ======================================================================================================================

here = Path(__file__).parent
sounds = (("carol-jingle-bells.wav", lambda: music_box("Jingle Bells", JINGLE_BELLS)),
          ("carol-we-wish-you-a-merry-christmas.wav", lambda: music_box("We Wish You a Merry Christmas", WE_WISH)),
          ("carol-deck-the-halls.wav", lambda: music_box("Deck the Halls", DECK_THE_HALLS)),
          ("carol-o-christmas-tree.wav", lambda: music_box("O Christmas Tree", O_CHRISTMAS_TREE)),
          ("sleigh-flyover.wav", flyover),
          ("workshop.wav", workshop))
# Every sound draws on the one random generator, so the carols added since are made last: the sounds above find it just
# as they always have, and come out the same as ever.
sounds += tuple((name, lambda title=title, tune=tune: music_box(title, tune)) for name, title, tune in MORE_CAROLS)
sounds += (("ask-santa-listening.wav", lambda: chime(rising=True)), ("ask-santa-done.wav", lambda: chime(rising=False)))
sounds += (("quiz-thinking.wav", lambda: own_rng(2601, lambda: music_box("Thinking time", THINKING)), 6.0),
           ("quiz-right.wav", lambda: own_rng(2602, quiz_right)),
           ("quiz-fanfare.wav", lambda: own_rng(2603, lambda: music_box("Fanfare", FANFARE))))
wanted = set(sys.argv[1:])
for name, make, *quieter in sounds:  # a third value: how many dB under the train's loudness it sits
    if wanted and name not in wanted:
        continue
    mix, squeeze = finish(make())
    if quieter:
        mix = mix * 10 ** (-quieter[0] / 20)
    with wave.open(str(here / name), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes((np.clip(mix, -1, 1) * 32767).astype("<i2").tobytes())
    print(f"{name}: {len(mix) / RATE:.2f} s, peak {20 * np.log10(np.max(np.abs(mix))):.1f} dBFS, "
          f"RMS {20 * np.log10(rms(mix)):.1f} dBFS, limiter {squeeze:.1f} dB")
