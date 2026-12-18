"""One desktop request. The MSI's Hub and Rust client own safety and execution."""

import asyncio
import json
import os
import re
import secrets
import socket
import sys
import tempfile
from pathlib import Path

from websockets.asyncio.server import serve

from freefall import instant
from freefall.config import Config, DEFAULT_KEY_ENVS
from freefall.server import Hub

HOST = socket.inet_ntoa(bytes((127, 0, 0, 1)))
CLIENT = Path(sys.executable).resolve().parents[2] / "bin" / "freefall-windows.exe"
HOSTED = {"openai", "anthropic", "gemini", "openrouter"}
LOCAL = {"ollama", "lmstudio"}
MAX_TASK = 1200


class RequestError(ValueError):
    pass


def publish(kind, message):
    # Never relay CLI output, window titles, frame data or raw provider errors.
    print(json.dumps({"kind": kind, "text": str(message)[:1800]}), flush=True)


def prepare(request, folder):
    mode = request["mode"]
    target = request["target"].strip()
    text = request["text"].strip()
    vendor = request["vendor"]
    simulated = request["simulated"] is True
    if not text or len(text) > MAX_TASK or not text.isprintable():
        raise RequestError("Enter one line of up to 1,200 characters.")
    if mode not in {"dry-run", "background"}:
        raise RequestError("Choose Preview or Background.")
    if simulated:
        if mode != "dry-run" or target or vendor != "offline":
            raise RequestError("The simulated desktop only supports offline previews.")
    else:
        if request["simulated"] is not False or request.get("approved") is not True:
            raise RequestError("Review the selected app and provider first.")
        if not re.fullmatch(r"[\w][\w. -]{0,99}", target) or target.lower().removesuffix(".exe") in {
            "applicationframehost",
            "windowsterminal",
            "freefall desktop",
            "freefall-windows",
        }:
            raise RequestError("Choose a single app by executable name, for example notepad.")

    cfg = Config(decider="local", stt="off", data_dir=folder, app_notes=False, log_sessions=False)
    cfg.max_seconds = 55
    expected = None
    if vendor == "offline":
        if simulated and text.casefold() == "show demo":
            cfg.provider = "fake:demo"
            text = "hi"
        else:
            match = instant.match(text, platform="windows", app=target or None)
            if not match or match.kind not in {"scroll", "press", "type"}:
                raise RequestError(
                    "Try “scroll down”, “press tab” or “type hello”. For other tasks, select an AI model."
                )
            # Never replay a scripted planner's fallback clicks in a real app.
            # These three instant intents are each exactly one command.
            expected = match.kind
            cfg.provider = "fake:instant"
    elif vendor in HOSTED | LOCAL:
        model = request["model"].strip()
        if not re.fullmatch(r"[\w][\w./:+-]{0,149}", model) or ".." in model:
            raise RequestError("Enter the model ID without a URL or provider prefix.")
        cfg.provider = vendor + ":" + model
        if vendor in HOSTED:
            key = request.pop("key", "").strip()
            if not key or not key.isascii() or not key.isprintable() or len(key) > 4096:
                raise RequestError("Enter the selected provider’s API key.")
            os.environ[DEFAULT_KEY_ENVS[vendor][0]] = key
    else:
        raise RequestError("Unsupported model provider.")
    args = ["--mode", mode, "--seconds", "60", "--text", text]
    if simulated:
        args += ["--fake"]
    else:
        # The UI asked for this exact run. Limit the Rust CLI's consent cache
        # to a disposable profile, separate from the user's terminal sessions.
        args += ["--private", target, "--yes"]
    return cfg, args, expected


class Activity:
    """Observe just the user-facing subset of the existing wire protocol."""

    def __init__(self, socket, expected):
        self.socket = socket
        self.expected = expected
        self.dispatched = 0
        self.blocked = False
        self.completed = False

    def __getattr__(self, name):
        return getattr(self.socket, name)

    def __aiter__(self):
        return self.socket.__aiter__()

    async def send(self, message):
        if isinstance(message, str):
            event = json.loads(message)
            data = event["data"]
            kind = event["type"]
            if kind == "computer.commands":
                for command in data["cmds"]:
                    line = command["line"]
                    if self.expected and (self.dispatched or not line.startswith(self.expected + " ")):
                        self.blocked = True
                        await self.socket.close(1008, "unexpected offline command")
                        return
                    self.dispatched += 1
                    if not line.startswith("say "):
                        publish("step", line)
            elif kind == "say":
                publish("reply", data["text"])
            elif kind == "computer.label.updated" and data["label"] in {"Working", "Thinking", "Paused"}:
                publish("status", data["label"])
            elif kind == "confirm.request":
                # The CLI refuses confirmation requests. Don't overrule it.
                self.blocked = True
                publish("notice", "An action needed approval. Freefall declined it. Finish that step yourself.")
            elif kind == "error":
                self.blocked = True
                if data.get("code") == "instant":
                    publish("notice", "The command was blocked. Check the target, focus and selected mode.")
                else:
                    publish("notice", "The task failed. Check the model ID, service availability and access.")
            elif kind == "task.updated" and data.get("state") == "done":
                self.completed = True
        await self.socket.send(message)


def client_environment(folder, token, url):
    allowed = {"WINDIR", "SYSTEMROOT", "SYSTEMDRIVE", "COMSPEC", "PROGRAMFILES", "PATHEXT"}
    return {
        **{k: v for k, v in os.environ.items() if k.upper() in allowed},
        "USERPROFILE": folder,
        "HOME": folder,
        "TEMP": folder,
        "TMP": folder,
        "FREEFALL_OWNER_TOKEN": token,
        "FREEFALL_OWNER_BRAIN": url,
    }


async def run(request, folder):
    config, args, expected = prepare(request, folder)
    token = secrets.token_hex(32)
    hub = Hub(config, owner_token=token)
    sessions = []

    async def connect(ws):
        feed = Activity(ws, expected)
        sessions.append(feed)
        await hub.websocket(feed)

    async with serve(connect, HOST, 0, max_size=8 << 20, origins=[None], close_timeout=2) as server:
        port = server.sockets[0].getsockname()[1]
        url = f"ws://{HOST}:{port}/v1/session"
        publish("status", "Connecting")
        proc = await asyncio.create_subprocess_exec(
            CLIENT,
            "--brain",
            url,
            *args,
            env=client_environment(folder, token, url),
            cwd=folder,
            stdin=asyncio.subprocess.DEVNULL,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.STDOUT,
            creationflags=0x08000000,  # CREATE_NO_WINDOW
        )
        try:
            output, _ = await asyncio.wait_for(proc.communicate(), timeout=75)
        finally:
            if proc.returncode is None:
                proc.kill()
                await proc.wait()
    if b"stopped: Esc" in output:
        raise RequestError("Stopped with Esc.")
    if b"no visible" in output:
        raise RequestError("Open the target app and keep it visible. Check its executable name.")
    if b"off_target_window" in output:
        raise RequestError("The scroll or click missed the app. Keep its window visible at the center of the display.")
    if proc.returncode or b"ok=false" in output or not any(s.completed and not s.blocked for s in sessions):
        raise RequestError("The task did not finish. Check the selected app, model and any messages above.")
    publish("done", "Preview complete" if request["mode"] == "dry-run" else "Task complete")


def main():
    try:
        request = json.loads(sys.stdin.buffer.readline(65536))
        with tempfile.TemporaryDirectory(prefix="Freefall-") as folder:
            asyncio.run(run(request, folder))
    except RequestError as exc:
        publish("error", exc)
        return 1
    except TimeoutError:
        publish("error", "The client took too long. Try a shorter request.")
        return 1
    except Exception:
        publish("error", "Could not run the Windows client. Check your Freefall x64 installation.")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
