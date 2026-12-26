"""Check remote shutdown, headless texture lifetime or keyboard focus at startup."""
import argparse
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parents[3]
HERE = Path(__file__).resolve().parent
MAPS = {"xoylent": "1210 64 200", "darkzone": "296 -480 96"}
ERROR = re.compile(r"^ERROR:|^handle_crash:|^Menu focus check failed:|SCRIPT ERROR|Unhandled exception|Cannot access a disposed object|"
                   r"Leaked unsafe reference|\[Streamer\].*failed", re.M)


def read(path):
    return path.read_text(errors="replace")


def require_clean(log, code, *markers):
    text = read(log)
    if code or ERROR.search(text) or not all(marker in text for marker in markers):
        errors = [line for line in text.splitlines() if ERROR.search(line)]
        raise RuntimeError(f"{log.name} exited {code}. Expected {markers}.\n"
                           + "\n".join(errors[:10] + text.splitlines()[-12:]))
    return text


def shutdown(godot, folder, name):
    # Don't let a probe modify the player's config or bind an existing server's port.
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.bind(("127.0.0.1", 0))
        port = str(sock.getsockname()[1])
    host_log = folder / f"{name}-host.log"
    client_log = folder / f"{name}-client.log"
    base = [*godot, "--render-thread", "safe"]
    host = [*base, "--host", name, "--port", port, "--dedicated", "--gametype", "dm",
            "--bots", "0", "--cvar", "sv_public", "0", "--cvar", "sv_autopause", "0"]
    client = [*base, "--connect", "127.0.0.1:" + port, "--observe", MAPS[name],
              "--cvar", "cl_idle_warmup", "1", "--cvar", "cl_warm_at_boot", "1",
              "--script", str(HERE / "quit-during-work.gd"), "--", name]
    with host_log.open("w") as out, subprocess.Popen(
        host, cwd=ROOT, stdin=subprocess.PIPE, stdout=out, stderr=subprocess.STDOUT,
        env=dict(os.environ, VORTEX_USERDIR=str(folder / "host"))
    ) as server:
        try:
            deadline = time.monotonic() + 60
            while "listening on UDP " + port not in read(host_log):
                if server.poll() is not None or time.monotonic() > deadline:
                    raise RuntimeError("Server did not start\n" + read(host_log)[-1600:])
                time.sleep(0.2)
            with client_log.open("w") as log:
                result = subprocess.run(client, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT,
                                        timeout=90, env=dict(os.environ, VORTEX_USERDIR=str(folder / "client")))
            text = require_clean(client_log, result.returncode, "handshake accepted",
                                 "Lifecycle check " + name, "[Streamer] joined", "[Audio] joined Vorbis decoder")
            if "ObjectDB instances leaked" in text:
                raise RuntimeError(f"{name} client leaked ObjectDB instances")
            for line in text.splitlines():
                if line.startswith(("Lifecycle check", "[Streamer] joined", "[Audio] joined")):
                    print(line, flush=True)
        finally:
            try:
                server.communicate(b"quit\n", timeout=15)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()
                raise
    host_text = require_clean(host_log, server.returncode, "listening on UDP " + port)
    if "ObjectDB instances leaked" in host_text:
        print("Dedicated host reported an ObjectDB warning. Check --verbose for the instance type.")


def menu_focus(godot, folder):
    log = folder / "menu-focus.log"
    with log.open("w") as output:
        result = subprocess.run([*godot, "--render-thread", "safe", "--fixed-fps", "72",
                                 "--no-save-config", "--cvar", "cl_startup_disclaimer", "1",
                                 "--script", str(HERE / "menu-focus.gd")], cwd=ROOT, stdout=output,
                                stderr=subprocess.STDOUT, timeout=60,
                                env=dict(os.environ, VORTEX_USERDIR=str(folder / "menu")))
    text = require_clean(log, result.returncode, "Menu focus check passed")
    if "can't grab focus" in text:
        raise RuntimeError("Godot rejected a focus request during menu startup")
    print("Menu focus check passed", flush=True)


def textures(godot, folder):
    # The diagnostic deliberately includes the suspected failure case. Count its errors
    # even when the engine exits zero. A future engine may pass every combination.
    for mode in ("safe", "separate"):
        for lifetime in ("drop", "retain"):
            path = folder / f"{mode}-{lifetime}.log"
            with path.open("w") as log:
                result = subprocess.run([*godot, "--render-thread", mode, "--script",
                                         str(HERE / "texture-lifetime.gd"), "--", lifetime],
                                        cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, timeout=30)
            text = read(path)
            errors = ERROR.findall(text)
            print(f"{mode:9} {lifetime:6} errors={len(errors)}", flush=True)
            if errors:
                print(next(line for line in text.splitlines() if ERROR.search(line)))
            expected = (mode, lifetime) == ("separate", "drop")
            unexpected = any(
                not re.match(r'^ERROR: (Parameter "(t|texture)" is null|[0-9]+ RID allocations .*DummyTexture)', line)
                for line in text.splitlines() if ERROR.search(line)
            )
            if not expected or unexpected or not errors:
                require_clean(path, result.returncode, "Texture check completed")
            elif result.returncode or "Texture check completed" not in text:
                raise RuntimeError(text[-1600:])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("check", choices=("shutdown", "textures", "menu-focus"))
    parser.add_argument("--repeat", type=int, default=1)
    args = parser.parse_args()
    if args.repeat < 1:
        parser.error("--repeat must be positive")
    godot = os.environ.get("GODOT") or subprocess.check_output(
        ["sh", "-c", '. tools/lib/find-godot.sh && find_godot "$PWD"'], cwd=ROOT, text=True).strip()
    engine = [godot, "--headless", "--path", str(ROOT)]
    with tempfile.TemporaryDirectory(prefix="asset-lifecycle-") as tmp:
        for _ in range(args.repeat):
            if args.check == "textures":
                textures(engine, Path(tmp))
            elif args.check == "menu-focus":
                menu_focus(engine, Path(tmp))
            else:
                for name in MAPS:
                    shutdown(engine, Path(tmp), name)


if __name__ == "__main__":
    main()
