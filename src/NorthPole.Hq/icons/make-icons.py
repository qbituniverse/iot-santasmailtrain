"""
Makes the app's icons, the ones a phone shows when a page is added to its home screen: a red steam engine pulling a
mail wagon with a letter on it, puffing steam along a golden rail, on the pine green of the children's pages.

It writes favicon.svg, and renders the PNG sizes with Microsoft Edge (or Chrome) running headless, so no image library
is needed. Every shape is drawn here, so the icon is the project's own. Run it from anywhere:

    python make-icons.py

The files go to ../wwwroot/icons, which HQ serves as /icons.
"""
import shutil
import subprocess
import tempfile
from pathlib import Path

PINE, BERRY, BERRY_DARK, GOLD, LAMP, SNOW = "#0e3b2c", "#c62a3a", "#9e1f2c", "#f1b437", "#ffcf5c", "#fffaf1"

# The drawing, on a 512 × 512 canvas; its middle is about (256, 229). The engine faces right, so its steam trails back.
ART = f"""
  <g fill="{SNOW}" opacity="0.55">
    <circle cx="90" cy="120" r="7"/><circle cx="150" cy="84" r="5"/><circle cx="440" cy="250" r="6"/>
    <circle cx="70" cy="232" r="5"/><circle cx="196" cy="150" r="4"/><circle cx="410" cy="150" r="5"/>
  </g>
  <rect x="64" y="368" width="384" height="10" rx="5" fill="{GOLD}"/>
  <g fill="{SNOW}"><circle cx="340" cy="172" r="19"/><circle cx="310" cy="140" r="25"/><circle cx="270" cy="106" r="31"/></g>
  <rect x="84" y="300" width="128" height="34" rx="8" fill="{BERRY_DARK}"/>
  <rect x="92" y="226" width="112" height="78" rx="8" fill="{SNOW}"/>
  <path d="M92 232 L148 274 L204 232" fill="none" stroke="{BERRY}" stroke-width="9" stroke-linejoin="round" stroke-linecap="round"/>
  <circle cx="148" cy="274" r="11" fill="{GOLD}"/>
  <circle cx="114" cy="349" r="19" fill="{GOLD}"/><circle cx="114" cy="349" r="7" fill="{PINE}"/>
  <circle cx="182" cy="349" r="19" fill="{GOLD}"/><circle cx="182" cy="349" r="7" fill="{PINE}"/>
  <rect x="210" y="312" width="22" height="9" rx="3" fill="{GOLD}"/>
  <rect x="226" y="246" width="164" height="88" rx="24" fill="{BERRY}"/>
  <rect x="226" y="196" width="70" height="138" rx="12" fill="{BERRY}"/>
  <rect x="216" y="184" width="90" height="20" rx="8" fill="{GOLD}"/>
  <rect x="242" y="214" width="38" height="40" rx="8" fill="{SNOW}"/>
  <rect x="332" y="206" width="30" height="44" fill="{GOLD}"/>
  <rect x="324" y="194" width="46" height="16" rx="5" fill="{GOLD}"/>
  <rect x="314" y="246" width="8" height="88" fill="{BERRY_DARK}"/>
  <rect x="352" y="246" width="8" height="88" fill="{BERRY_DARK}"/>
  <circle cx="392" cy="276" r="10" fill="{LAMP}"/>
  <path d="M388 304 L420 336 L388 336 Z" fill="{GOLD}"/>
  <circle cx="262" cy="342" r="26" fill="{GOLD}"/><circle cx="262" cy="342" r="9" fill="{PINE}"/>
  <circle cx="346" cy="342" r="26" fill="{GOLD}"/><circle cx="346" cy="342" r="9" fill="{PINE}"/>
  <rect x="262" y="337" width="84" height="9" rx="4" fill="{SNOW}"/>
"""


def svg(size, scale, corner):
    """The icon at `size` px: the pine ground (rounded by `corner`, in 512ths), and the drawing at `scale`."""
    return (f'<svg xmlns="http://www.w3.org/2000/svg" width="{size}" height="{size}" viewBox="0 0 512 512">'
            f'<rect width="512" height="512" rx="{corner}" fill="{PINE}"/>'
            f'<g transform="translate(256 256) scale({scale}) translate(-256 -229)">{ART}</g></svg>')


# name, size, drawing scale, corner: maskable and Apple icons are full squares (the phone rounds them itself), with the
# drawing kept inside the middle the phone never crops.
ICONS = [
    ("icon-192.png", 192, 0.92, 96),
    ("icon-512.png", 512, 0.92, 96),
    ("icon-maskable-512.png", 512, 0.74, 0),
    ("apple-touch-icon.png", 180, 0.84, 0),
]  # browser tabs use favicon.svg; headless Edge won't render a window as small as 32 px

out = Path(__file__).resolve().parent.parent / "wwwroot" / "icons"
out.mkdir(parents=True, exist_ok=True)
(out / "favicon.svg").write_text(svg(512, 1.0, 112), encoding="utf-8")

browser = next((p for p in (shutil.which("msedge"), shutil.which("chrome"),
                            r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                            r"C:\Program Files\Google\Chrome\Application\chrome.exe") if p and Path(p).exists()), None)
if browser is None:
    raise SystemExit("Needs Microsoft Edge or Chrome to render the PNGs; favicon.svg is written.")

with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:  # Edge may still hold its profile
    for name, size, scale, corner in ICONS:
        page = Path(tmp) / f"{name}.svg"
        page.write_text(svg(size, scale, corner), encoding="utf-8")
        subprocess.run([browser, "--headless=new", "--disable-gpu", "--hide-scrollbars", "--default-background-color=00000000",
                        f"--user-data-dir={Path(tmp) / ('profile-' + name)}", f"--window-size={size},{size}",
                        f"--screenshot={out / name}", page.as_uri()], check=True, capture_output=True, timeout=60)
        print(f"{name}: {size} × {size}")
print(f"favicon.svg and {len(ICONS)} PNGs in {out}")
