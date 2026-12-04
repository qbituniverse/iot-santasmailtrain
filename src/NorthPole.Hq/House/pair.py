#!/usr/bin/env python3
"""Pair the Pi with an IKEA DIRIGERA hub once, for the house lights, then list the hub's lamps and plugs.

    python3 pair.py HUB_ADDRESS           pair (press the hub's action button when asked), then list
    python3 pair.py HUB_ADDRESS --check   only print the hub's certificate fingerprint

The hub signs its own certificate, so this prints its SHA-256 fingerprint for NorthPole__House__CertificateSha256. The
token goes to ~/northpole-dirigera/token (mode 600) and is never printed; docs/extras.md's "IKEA smart lights" shows how to put
it in hq.env. With a token already there, it skips pairing and lists the devices again, into
~/northpole-dirigera/devices.json too. It needs nothing beyond Python's own library.
"""
import base64
import hashlib
import json
import os
import secrets
import socket
import ssl
import string
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

args = [a for a in sys.argv[1:] if not a.startswith("--")]
if not args:
    sys.exit(__doc__)
HUB = args[0]
HERE = os.path.expanduser("~/northpole-dirigera")
TOKEN_FILE = os.path.join(HERE, "token")
ALPHABET = string.ascii_letters + string.digits + "_-~."

# The hub's certificate is its own (no certificate authority, no host name), so its fingerprint is what HQ checks.
CTX = ssl.create_default_context()
CTX.check_hostname = False
CTX.verify_mode = ssl.CERT_NONE


def fingerprint():
    with socket.create_connection((HUB, 8443), timeout=5) as raw:
        with CTX.wrap_socket(raw) as tls:
            return hashlib.sha256(tls.getpeercert(binary_form=True)).hexdigest()


def call(method, path, data=None, headers=None):
    req = urllib.request.Request(f"https://{HUB}:8443/v1{path}", data=data, method=method, headers=headers or {})
    with urllib.request.urlopen(req, context=CTX, timeout=10) as resp:
        body = resp.read()
        return json.loads(body) if body else None


def new_request():
    """A fresh pairing request: the hub lets each one lapse after about a minute."""
    verifier = "".join(secrets.choice(ALPHABET) for _ in range(128))
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode()
    query = urllib.parse.urlencode({"audience": "homesmart.local", "response_type": "code",
                                    "code_challenge": challenge, "code_challenge_method": "S256"})
    code = call("GET", f"/oauth/authorize?{query}")["code"]
    return urllib.parse.urlencode({"code": code, "name": "northpole-hq", "grant_type": "authorization_code",
                                   "code_verifier": verifier}).encode()


def pair():
    form = new_request()
    print("Press the action button on the hub now (on its bottom). Waiting up to 10 minutes...", flush=True)
    deadline, last, tries = time.time() + 600, "", 0
    while time.time() < deadline:
        tries += 1
        try:
            token = call("POST", "/oauth/token", form, {"Content-Type": "application/x-www-form-urlencoded"})
            token = token["access_token"]
            os.makedirs(HERE, mode=0o700, exist_ok=True)
            fd = os.open(TOKEN_FILE, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
            with os.fdopen(fd, "w") as f:
                f.write(token)
            print(f"Paired after {tries} tries. Token saved to {TOKEN_FILE} ({len(token)} characters).", flush=True)
            return token
        except urllib.error.HTTPError as e:
            msg = f"{e.code} {e.read()[:160].decode(errors='replace')}"
            if msg != last:
                print(f"  {time.strftime('%H:%M:%S')} hub says: {msg}", flush=True)
                last = msg
            # The request lapsed before the button was pressed: ask again and keep waiting.
            if "timed out" in msg and "Button" not in msg or "Invalid authorization code" in msg:
                form = new_request()
                last = ""
                continue
        time.sleep(1)
    sys.exit("No button press seen in 10 minutes. Nothing saved; run it again.")


def show_devices(token):
    devices = call("GET", "/devices", headers={"Authorization": f"Bearer {token}"})
    with open(os.path.join(HERE, "devices.json"), "w") as f:
        json.dump(devices, f, indent=2)
    lamps = [d for d in devices if d.get("type") in ("light", "outlet")]
    print(f"\n{len(lamps)} lamps and plugs (of {len(devices)} devices):")
    for d in sorted(lamps, key=lambda d: ((d.get("room") or {}).get("name", "~"), (d.get("attributes") or {}).get("customName", ""))):
        a = d.get("attributes", {})
        caps = (d.get("capabilities") or {}).get("canReceive", [])
        kind = "plug" if d["type"] == "outlet" else "colour lamp" if "colorHue" in caps \
            else "white lamp" if "colorTemperature" in caps else "dimmable lamp"
        print(" | ".join([(d.get("room") or {}).get("name", "(no room)"), a.get("customName") or "(no name)", kind,
                          "on" if a.get("isOn") else "off", "" if d.get("isReachable") else "NOT REACHABLE"]))


print(f"Hub {HUB}:8443, certificate SHA-256 {fingerprint()}", flush=True)
if "--check" in sys.argv:
    sys.exit(0)
if os.path.exists(TOKEN_FILE):
    print(f"Already paired ({TOKEN_FILE}); listing the devices.")
    show_devices(open(TOKEN_FILE).read().strip())
else:
    show_devices(pair())
