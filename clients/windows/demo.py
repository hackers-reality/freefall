"""Run the Windows release client against a one-shot, offline demo brain."""

import asyncio
import os
import secrets
import sys
import tempfile
from pathlib import Path

from websockets.asyncio.server import serve

from freefall.config import Config
from freefall.server import Hub

CLIENT = Path(__file__).resolve().parents[1] / "target" / "release" / "freefall-windows.exe"


async def demo(data_dir: str) -> int:
    # Construct the config directly: a real planner in the user's settings must
    # never replace the scripted model. --fake independently simulates the OS.
    cfg = Config(provider="fake:demo", decider="fake", stt="fake:search", data_dir=data_dir)
    token = secrets.token_hex(32)
    hub = Hub(cfg, owner_token=token)
    async with serve(hub.websocket, "127.0.0.1", 0, max_size=8 << 20, origins=[None]) as server:
        port = server.sockets[0].getsockname()[1]
        url = f"ws://127.0.0.1:{port}/v1/session"
        client = await asyncio.create_subprocess_exec(
            CLIENT,
            "--brain",
            url,
            "--fake",
            "--mode",
            "dry-run",
            "--text",
            "hi",
            cwd=data_dir,
            env={**os.environ, "FREEFALL_OWNER_TOKEN": token, "FREEFALL_OWNER_BRAIN": url},
            stdin=asyncio.subprocess.DEVNULL,
        )
        try:
            return await client.wait()
        finally:
            if client.returncode is None:
                client.kill()
                await client.wait()


if __name__ == "__main__":
    print("Freefall | Windows offline demo", flush=True)
    print('Planning a click and typing "hello from Freefall" on a simulated desktop.\n', flush=True)
    try:
        with tempfile.TemporaryDirectory(prefix="freefall-demo-") as directory:
            status = asyncio.run(demo(directory))
    except OSError as exc:
        sys.exit(f"Could not run the Windows demo: {exc}")
    if status == 0:
        print("\nDemo complete. No screen was captured and no input was sent to your apps.")
    sys.exit(status)
