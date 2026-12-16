"""End-to-end test: real desktop brain and Rust shell bridge; fake OS only."""

import argparse
import hashlib
import hmac
import json
import os
import secrets
import subprocess
import sys
import threading
from pathlib import Path


def smoke(client, config):
    token = secrets.token_hex(32)
    nonce = secrets.token_hex(32)

    def proof(role):
        return hmac.new(token.encode(), f"freefall owner {role}\n{nonce}".encode(), hashlib.sha256).hexdigest()

    with subprocess.Popen(
        [sys.executable, "-B", "-m", "freefall.desktop", "--provider", "fake:demo", "--config", str(config)],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
        env={**os.environ, "FREEFALL_OWNER_TOKEN": token},
    ) as brain:
        watchdog = threading.Timer(50, brain.kill)
        watchdog.start()
        try:
            prefix, _, port = brain.stdout.readline().strip().partition(":")
            assert prefix == "freefall-desktop", "brain did not bind"
            base = dict(
                text="Check the example",
                provider="fake:demo",
                seconds=20,
                port=int(port),
                mode="dry-run",
                nonce=nonce,
                app_proof=proof("app"),
                brain_proof=proof("brain"),
            )

            def run(request):
                with subprocess.Popen(
                    [str(client), "--desktop"],
                    stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding="utf-8",
                ) as child:
                    child.stdin.write(json.dumps(request) + "\n")
                    child.stdin.flush()
                    try:
                        child.wait(timeout=25)
                    except subprocess.TimeoutExpired:
                        child.kill()
                        raise
                    return child.returncode, child.stdout.read(), child.stderr.read()

            # A Demo must never accept real capture metadata. Reject this
            # synthetic pin before the brain sees even a session handshake.
            pin = {"Pid": 0, "Created": 0, "Display": "synthetic-display"}
            code, out, err = run({**base, "review": pin})
            assert code and not out and "synthetic-display" not in err, (code, out, err)
            code, out, err = run({**base, "brain_proof": "0" * 64})
            assert code and not out and "mismatch" in err, (code, out, err)
            # The nonce is single-use. A second task must use a fresh nonce.
            nonce = secrets.token_hex(32)
            code, out, err = run({**base, "nonce": nonce, "app_proof": proof("app"), "brain_proof": proof("brain")})
            assert not code, (code, out, err)
            events = [json.loads(line) for line in out.splitlines()]
            assert any(e["kind"] == "step" for e in events), events
            assert all(e["kind"] in ("step", "answer", "status") for e in events), events
            assert all(value not in out + err for value in [token, nonce, proof("brain"), proof("app")])
            print("Verified: rejected untrusted peer; demo completed:", [e["kind"] for e in events])
        finally:
            watchdog.cancel()
            brain.stdin.close()
            try:
                brain.wait(timeout=5)
            except subprocess.TimeoutExpired:
                brain.kill()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("client", type=Path)
    parser.add_argument("--config", type=Path, default=Path(__file__).resolve().parent / "app" / "defaults.toml")
    args = parser.parse_args()
    smoke(args.client.resolve(), args.config)
