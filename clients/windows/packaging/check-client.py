"""Run with the installed, isolated Python to exercise the installed Rust CLI.

The model and OS backends are fake. The loopback WebSocket, protocol and task
lifecycle are real. No API key, display, capture permission or user input.
"""

import asyncio
import sys
from tempfile import TemporaryDirectory

from websockets.asyncio.server import serve

from freefall.config import Config
from freefall.server import Hub


async def check(client: str) -> None:
    with TemporaryDirectory() as data:
        hub = Hub(Config(provider="fake:demo", decider="fake", stt="fake:search", data_dir=data))
        async with serve(hub.websocket, "127.0.0.1", 0, max_size=8 << 20, origins=[None]) as server:
            port = server.sockets[0].getsockname()[1]
            proc = await asyncio.create_subprocess_exec(
                client,
                "--fake",
                "--brain",
                f"ws://127.0.0.1:{port}/v1/session",
                "--mode",
                "dry-run",
                "--text",
                "zoom in",
                "--seconds",
                "15",
                stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.STDOUT,
            )
            try:
                output, _ = await asyncio.wait_for(proc.communicate(), timeout=30)
            except TimeoutError:
                proc.kill()
                await proc.wait()
                raise
            if proc.returncode or b"ok=true" not in output or b"ok=false" in output:
                raise SystemExit(f"installed dry-run failed ({proc.returncode}): {output!r}")
            print("installed client and brain: dry-run task completed")


if __name__ == "__main__":
    asyncio.run(check(sys.argv[1]))
