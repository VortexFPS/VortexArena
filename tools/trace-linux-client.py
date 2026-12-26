#!/usr/bin/env python3
"""Run one offline client against its own Xvfb, retaining logs and exit order.

Use one new output directory per launch. The command runs directly without a
shell. Pass --trace-lifecycle to the game for scene and shutdown markers in
client.stderr.log. Keep these separate from the engine's buffered load timings.
"""
import argparse
import json
import os
from pathlib import Path
import secrets
import select
import signal
import struct
import subprocess
import tempfile
import time


def stop(child):
    if child is None or child.poll() is not None:
        return
    child.terminate()
    try:
        child.wait(timeout=8)
    except subprocess.TimeoutExpired:
        child.kill()
        child.wait()


def trace(directory, command, timeout, emit):
    # Let X allocate its display atomically. A wildcard record covers the
    # as-yet unknown display number, only in this launch's private file.
    def field(data):
        return struct.pack(">H", len(data)) + data

    with (tempfile.NamedTemporaryFile() as auth,
          (directory / "display.log").open("xb") as display_log,
          (directory / "client.log").open("xb") as client_log,
          (directory / "client.stderr.log").open("xb") as client_err):
        auth.write(struct.pack(">H", 65535) + field(b"") + field(b"") +
                   field(b"MIT-MAGIC-COOKIE-1") + field(secrets.token_bytes(16)))
        auth.flush()
        client = None
        display = subprocess.Popen(
            ["Xvfb", "-displayfd", "1", "-nolisten", "tcp", "-auth", auth.name,
             "-audit", "2", "-screen", "0", "1920x1080x24"],
            stdout=subprocess.PIPE, stderr=display_log, start_new_session=True)
        try:
            emit("display-start", pid=display.pid)
            if not select.select([display.stdout], [], [], 10)[0]:
                emit("display-timeout")
                return 125
            number = display.stdout.readline(16).strip()
            if not number.isdigit():
                emit("display-failed")
                return 125
            name = ":" + number.decode("ascii")
            emit("display-ready", display=name)
            client = subprocess.Popen(
                command, env=dict(os.environ, DISPLAY=name, XAUTHORITY=auth.name),
                stdout=client_log, stderr=client_err, start_new_session=True)
            emit("client-start", pid=client.pid)
            deadline = time.monotonic() + timeout
            while True:
                if display.poll() is not None:
                    # Don't infer which died first if the two exits fell in
                    # the same polling interval. Keep the actual return codes.
                    emit("display-lost", client_running=client.poll() is None)
                    try:
                        client.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        emit("client-still-running")
                    return 125
                if client.poll() is not None:
                    code = client.returncode
                    return code if code >= 0 else 128 - code
                if time.monotonic() >= deadline:
                    emit("client-timeout", display_alive=display.poll() is None)
                    return 124
                time.sleep(.05)
        finally:
            if client is not None:
                if client.poll() is None:
                    emit("client-stop-request")
                stop(client)
                emit("client-exit", code=client.returncode)
            if display.poll() is None:
                emit("display-stop-request")
            stop(display)
            display.stdout.close()
            emit("display-exit", code=display.returncode)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--timeout", type=int, default=105)
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    command = args.command[1:] if args.command[:1] == ["--"] else args.command
    if not command or args.timeout <= 0:
        parser.error("supply a positive timeout and a command after --")
    if args.out.exists():
        parser.error("choose a fresh output directory to preserve the previous trace")
    args.out.mkdir(parents=True)
    start = time.monotonic_ns()
    with (args.out / "events.jsonl").open("x", buffering=1) as events:
        def emit(event, **details):
            print(json.dumps(dict(event=event, unix_ns=time.time_ns(),
                                  elapsed_ms=(time.monotonic_ns() - start) // 1000000,
                                  **details)), file=events)

        def interrupted(sig, _frame):
            emit("supervisor-signal", signal=sig)
            raise SystemExit(128 + sig)

        for sig in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
            signal.signal(sig, interrupted)
        return trace(args.out, command, args.timeout, emit)


if __name__ == "__main__":
    raise SystemExit(main())
