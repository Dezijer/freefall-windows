"""One local, owner-only brain for a Windows desktop task.

Bind the ephemeral port *before* telling the parent which one it is. No
shared CLI socket, user config discovery or saved tasks for this session.
"""

import argparse
import asyncio
import sys
import tempfile
import threading
from pathlib import Path

from .config import load_config
from .server import Hub, listen, take_owner_token, ws_logger


async def serve_desktop(config: Path, provider: str, folder: Path, owner: str) -> None:
    if not owner:
        raise ValueError("Missing desktop owner")
    cfg = load_config(
        config,
        overrides={
            "provider": provider,
            "decider": "local",
            "data_dir": str(folder),
            "app_notes": False,
            "confirmations": True,
            "log_sessions": False,
        },
    )
    hub = Hub(cfg, owner_token=owner)
    async with listen(hub.websocket, "127.0.0.1", 0, max_size=8 << 20, origins=[None], logger=ws_logger()) as server:
        print(f"freefall-desktop:{server.sockets[0].getsockname()[1]}", flush=True)
        loop = asyncio.get_running_loop()
        disconnected = asyncio.Event()

        def wait_for_parent():
            try:
                while sys.stdin.buffer.read(4096):
                    pass
            except (OSError, ValueError):
                pass
            loop.call_soon_threadsafe(disconnected.set)

        # EOF instead of SIGTERM: let the session, server, and any scratch
        # storage close in order even after the desktop window crashes.
        threading.Thread(target=wait_for_parent, daemon=True, name="desktop-parent").start()
        await disconnected.wait()


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--provider", required=True)
    args = parser.parse_args()
    owner = take_owner_token()
    if not owner:
        parser.error("The desktop app must launch this session.")
    with tempfile.TemporaryDirectory(prefix="freefall-session-") as folder:
        asyncio.run(serve_desktop(args.config, args.provider, Path(folder), owner))


if __name__ == "__main__":
    main()
