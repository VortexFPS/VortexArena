"""Verify Stormkeep warpzone prediction and remote observer interpolation under simulated network stress.

Launches:
  1. One headless dedicated server (--dedicated stormkeep, sv_cheats 1).
  2. A seeded bidirectional UDP proxy injecting delay, jitter, and packet loss.
  3. Client 1 (mover): remote --connect client that walks through Stormkeep's warpzone A -> B and back B -> A.
  4. Client 2 (observer): remote --connect client watching Portal A and recording Client 1's interpolated poses.

Example:
  python tools/verify-warpzone-multiplayer.py --godot <path-to-godot> --delay-ms 40 --jitter-ms 10 --loss 0.025
"""
import argparse
import heapq
import json
import math
import os
import random
import socket
import struct
import subprocess
import zipfile
import sys
import tempfile
import threading
import time
from pathlib import Path

PORTAL_A = (1216.0, 208.0, -8.0)
PORTAL_B = (-592.0, 224.0, 40.0)


class UdpFaultProxy:
    """Bidirectional UDP proxy between one local client port and the server with delay, jitter, and loss."""

    def __init__(self, listen_port: int, server_port: int, delay_ms: float, jitter_ms: float,
                 loss: float, warmup_packets: int, seed: int, name: str):
        self.listen_port = listen_port
        self.server_addr = ("127.0.0.1", server_port)
        self.delay_s = delay_ms / 1000.0
        self.jitter_s = jitter_ms / 1000.0
        self.loss = loss
        self.warmup = warmup_packets
        self.rng = random.Random(seed)
        self.name = name

        self.client_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.client_sock.bind(("127.0.0.1", listen_port))
        self.client_sock.settimeout(0.05)

        self.upstream_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.upstream_sock.bind(("127.0.0.1", 0))
        self.upstream_sock.settimeout(0.05)

        self.client_addr = None
        self.stop_event = threading.Event()
        self.queue: list[tuple[float, int, socket.socket, tuple[str, int], bytes]] = []
        self.seq = 0
        self.cv = threading.Condition()

        self.c2s_seen = 0
        self.s2c_seen = 0
        self.c2s_dropped = 0
        self.s2c_dropped = 0
        self.delays_ms: list[float] = []

        self.threads = [
            threading.Thread(target=self._recv_client, daemon=True),
            threading.Thread(target=self._recv_server, daemon=True),
            threading.Thread(target=self._deliver_loop, daemon=True),
        ]

    def start(self):
        for t in self.threads:
            t.start()

    def stop(self):
        self.stop_event.set()
        with self.cv:
            self.cv.notify_all()
        for t in self.threads:
            t.join(timeout=1.0)
        self.client_sock.close()
        self.upstream_sock.close()

    def _enqueue(self, sock: socket.socket, dst: tuple[str, int], data: bytes, is_c2s: bool):
        if is_c2s:
            self.c2s_seen += 1
            seen = self.c2s_seen
        else:
            self.s2c_seen += 1
            seen = self.s2c_seen

        if seen > self.warmup and self.loss > 0.0 and self.rng.random() < self.loss:
            if is_c2s:
                self.c2s_dropped += 1
            else:
                self.s2c_dropped += 1
            return

        d = max(0.0, self.delay_s + self.rng.uniform(-self.jitter_s, self.jitter_s))
        self.delays_ms.append(d * 1000.0)
        due = time.monotonic() + d
        with self.cv:
            self.seq += 1
            heapq.heappush(self.queue, (due, self.seq, sock, dst, data))
            self.cv.notify()

    def _recv_client(self):
        while not self.stop_event.is_set():
            try:
                data, addr = self.client_sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError:
                break
            self.client_addr = addr
            self._enqueue(self.upstream_sock, self.server_addr, data, is_c2s=True)

    def _recv_server(self):
        while not self.stop_event.is_set():
            try:
                data, _ = self.upstream_sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError:
                break
            if self.client_addr is not None:
                self._enqueue(self.client_sock, self.client_addr, data, is_c2s=False)

    def _deliver_loop(self):
        while not self.stop_event.is_set():
            with self.cv:
                if not self.queue:
                    self.cv.wait(timeout=0.05)
                    continue
                due = self.queue[0][0]
                wait = due - time.monotonic()
                if wait > 0.001:
                    self.cv.wait(timeout=wait)
                    continue
                _, _, sock, dst, data = heapq.heappop(self.queue)
            try:
                sock.sendto(data, dst)
            except OSError:
                pass

    def summary(self) -> str:
        avg = (sum(self.delays_ms) / len(self.delays_ms)) if self.delays_ms else 0.0
        return (f"{self.name}: c2s={self.c2s_seen} (drop {self.c2s_dropped}), "
                f"s2c={self.s2c_seen} (drop {self.s2c_dropped}), avg_oneway={avg:.1f}ms")


def wait_for_log(log_path: Path, marker: str, timeout: float) -> bool:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if log_path.exists():
            text = log_path.read_text(encoding="utf-8", errors="ignore")
            if marker in text:
                return True
        time.sleep(0.1)
    return False


def verify_mover(trace_path: Path) -> dict:
    frames = json.loads(trace_path.read_text(encoding="utf-8"))["frames"]
    if len(frames) < 100:
        raise ValueError(f"Mover trace too short: {len(frames)} frames")

    crossings = [
        (i, start == PORTAL_A)
        for i in range(1, len(frames))
        for start, end in ((PORTAL_A, PORTAL_B), (PORTAL_B, PORTAL_A))
        if math.dist(frames[i - 1]["physicsOrigin"], start) < 40.0
        and math.dist(frames[i]["physicsOrigin"], end) < 40.0
    ]
    if len(crossings) < 2:
        raise ValueError(f"Expected at least 2 crossings (A->B and B->A), got {crossings}")
    if not crossings[0][1] or crossings[1][1]:
        raise ValueError(f"Expected A->B then B->A crossings, got {crossings}")

    max_eye_error = 0.0
    max_cross_reconcile = 0.0
    max_overall_reconcile = max(f["reconcileError"] for f in frames)
    details = []

    for i, forward in crossings[:2]:
        before, after = frames[i - 1], frames[i]
        # Walk direction: forward A->B uses f=+1 (aim along -Y -> -X); return B->A uses f=-1 (aim stays -X -> -Y, velocity is +X -> +Y).
        aim_in, aim_out = ((0, -1, 0), (-1, 0, 0)) if forward else ((-1, 0, 0), (0, -1, 0))
        vel_in, vel_out = ((0, -1, 0), (-1, 0, 0)) if forward else ((1, 0, 0), (0, 1, 0))
        if i < 3 or i + 5 >= len(frames):
            raise ValueError(f"Crossing at frame {i} too close to trace edge")
        for j in range(i - 3, i + 6):
            sample = frames[j]
            values = (sample["viewOrigin"] + sample["viewForward"]
                      + sample["velocity"] + [sample["reconcileError"]])
            if not all(math.isfinite(x) for x in values):
                raise ValueError(f"Nonfinite value at frame {j}")
            aim_dir = aim_in if j < i else aim_out
            vel_dir = vel_in if j < i else vel_out
            if math.dist(sample["viewForward"], aim_dir) > 0.02:
                raise ValueError(f"Aim mismatch at frame {j}: {sample['viewForward']} vs {aim_dir}")
            max_cross_reconcile = max(max_cross_reconcile, sample["reconcileError"])
            if sample["reconcileError"] > 0.5:
                raise ValueError(f"Reconcile jump near crossing at frame {j}: {sample['reconcileError']:.4f}")
            speed_dot = sum(v * d for v, d in zip(sample["velocity"], vel_dir))
            if speed_dot < 280.0:
                raise ValueError(f"Momentum drop at frame {j}: vel={sample['velocity']} expected along {vel_dir}")

        x, y, z = before["viewOrigin"]
        warped = ((y - 208.0 - 592.0, 224.0 - (x - 1216.0), z + 48.0) if forward else
                  (1216.0 - (y - 224.0), 208.0 + x + 592.0, z - 48.0))
        expected = [p + after["dt"] * v for p, v in zip(warped, after["velocity"])]
        error = math.dist(expected, after["viewOrigin"])
        max_eye_error = max(max_eye_error, error)
        if error > 0.75:
            raise ValueError(f"Discontinuous eye at frame {i} ({'A->B' if forward else 'B->A'}): {error:.4f} u")
        details.append({"frame": i, "dir": "A->B" if forward else "B->A", "eyeError": error})

    return {
        "frames": len(frames),
        "crossings": details,
        "maxEyeError": max_eye_error,
        "maxCrossReconcile": max_cross_reconcile,
        "maxOverallReconcile": max_overall_reconcile,
    }


def verify_observer(trace_path: Path) -> dict:
    frames = json.loads(trace_path.read_text(encoding="utf-8"))["frames"]
    if len(frames) < 100:
        raise ValueError(f"Observer trace too short: {len(frames)} frames")

    room_a_frames = 0
    room_b_frames = 0
    void_frames = []
    transitions = []
    prev_room = None
    seen_ids = set()

    for idx, f in enumerate(frames):
        for rem in f.get("remotes", []):
            seen_ids.add(rem["id"])
            pos = rem["origin"]
            ang = rem["angles"]
            if not all(math.isfinite(x) for x in pos + ang):
                raise ValueError(f"Observer saw nonfinite remote pose at frame {idx}: {rem}")
            da = math.dist(pos, PORTAL_A)
            db = math.dist(pos, PORTAL_B)
            if da < 500.0:
                room = "A"
                room_a_frames += 1
            elif db < 500.0:
                room = "B"
                room_b_frames += 1
            else:
                # Ignore initial spawn frames before the mover's setpos takes effect (first 15 frames).
                if room_a_frames > 0 or room_b_frames > 0:
                    void_frames.append((idx, pos))
                continue

            if prev_room is not None and room != prev_room:
                transitions.append((idx, f"{prev_room}->{room}", pos))
            prev_room = room

    if room_a_frames < 10 or room_b_frames < 10:
        raise ValueError(f"Observer did not see mover in both rooms: A={room_a_frames}, B={room_b_frames}, ids={seen_ids}")
    if void_frames:
        raise ValueError(f"Observer interpolated mover into the void between rooms ({len(void_frames)} frames): first={void_frames[0]}")
    if len(transitions) < 2:
        raise ValueError(f"Expected >=2 clean room transitions on observer, got {transitions}")

    return {
        "frames": len(frames),
        "remoteIds": sorted(seen_ids),
        "roomAFrames": room_a_frames,
        "roomBFrames": room_b_frames,
        "voidFrames": len(void_frames),
        "transitions": transitions,
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--godot", required=True, help="Path to Godot executable")
    ap.add_argument("--project", default=".", help="Project root directory")
    ap.add_argument("--work-dir", default=None, help="Directory for logs and trace files")
    ap.add_argument("--server-port", type=int, default=26100)
    ap.add_argument("--delay-ms", type=float, default=40.0, help="One-way delay in ms (RTT = 2x)")
    ap.add_argument("--jitter-ms", type=float, default=10.0, help="Uniform +/- one-way jitter in ms")
    ap.add_argument("--loss", type=float, default=0.025, help="Packet drop probability per direction")
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--dynamic", action="store_true",
                    help="Flag both brushes as movable on the server only, forcing authoritative replication")
    args = ap.parse_args()

    work_dir = Path(args.work_dir) if args.work_dir else Path(tempfile.mkdtemp(prefix="wz-mp-"))
    work_dir.mkdir(parents=True, exist_ok=True)
    project_root = Path(args.project).resolve()

    server_env = os.environ.copy()
    if args.dynamic:
        # Keep the clients on the unmodified map. Never edit the installed map pack.
        server_dir = work_dir.resolve() / "dynamic-server"
        server_env["VORTEX_USERDIR"] = str(server_dir)
        with zipfile.ZipFile(project_root / "data/maps/stormkeep.pk3") as pack:
            bsp = pack.read("maps/stormkeep.bsp")
        offset, length = struct.unpack_from("<II", bsp, 8)
        entities = bsp[offset:offset + length].rstrip(b"\0")
        trigger = b'"classname" "trigger_warpzone"'
        if entities.count(trigger) != 2:
            raise ValueError("Expected two Stormkeep warpzone triggers")
        override = server_dir / "data/test.pk3dir/maps/stormkeep.ent"
        override.parent.mkdir(parents=True, exist_ok=True)
        override.write_bytes(entities.replace(trigger, trigger + b'\n"spawnflags" "1"'))

    # Mover: 180 idle in A (~2.5s so observer joins and settles at Portal A), 42 forward A->B,
    # 70 idle in B (~1.0s), 55 backward B->A, 45 idle in A = 392 frames (~5.4s at 72fps).
    mover_inputs = (
        [{"f": 0, "yaw": -90}] * 180
        + [{"f": 1, "yaw": -90}] * 42
        + [{"f": 0, "yaw": -90}] * 70
        + [{"f": -1, "yaw": -90}] * 55
        + [{"f": 0, "yaw": -90}] * 45
    )
    mover_scenario = work_dir / "mover_scenario.json"
    mover_out = work_dir / "mover_trace.json"
    mover_scenario.write_text(json.dumps({
        "map": "stormkeep",
        "gametype": "dm",
        "startOrigin": [1216, 312, -7],
        "waitForPlayerAt": [1150, 350, -7],
        "relativeAim": True,
        "inputs": mover_inputs,
    }), encoding="utf-8")

    # Observer: watches Portal A from Room A for 800 frames (~11s at 72fps) covering mover's entire A->B->A run.
    observer_scenario = work_dir / "observer_scenario.json"
    observer_out = work_dir / "observer_trace.json"
    observer_scenario.write_text(json.dumps({
        "map": "stormkeep",
        "gametype": "dm",
        "startOrigin": [1150, 350, -7],
        "waitForPlayerAt": [1216, 312, -7],
        "recordRemotes": True,
        "frames": 800,
        "input": {"f": 0, "yaw": -65},
    }), encoding="utf-8")

    p1 = UdpFaultProxy(args.server_port + 1, args.server_port, args.delay_ms, args.jitter_ms,
                       args.loss, warmup_packets=25, seed=args.seed, name="proxy-mover")
    p2 = UdpFaultProxy(args.server_port + 2, args.server_port, args.delay_ms, args.jitter_ms,
                       args.loss, warmup_packets=25, seed=args.seed + 1, name="proxy-observer")
    p1.start()
    p2.start()

    procs: list[subprocess.Popen] = []
    files = []
    try:
        srv_log = work_dir / "server.log"
        srv_err = work_dir / "server.err"
        f_srv_out = open(srv_log, "w", encoding="utf-8")
        f_srv_err = open(srv_err, "w", encoding="utf-8")
        files.extend([f_srv_out, f_srv_err])

        srv = subprocess.Popen(
            [
                args.godot, "--headless", "--audio-driver", "Dummy", "--path", str(project_root),
                "--dedicated", "stormkeep", "--port", str(args.server_port), "--bots", "0",
                "--quit-after-seconds", "80",
                "--cvar", "sv_cheats", "1",
                "--cvar", "sv_spectate", "0",
                "--cvar", "sv_autopause", "0",
                "--cvar", "sv_threaded", "1",
                "--cvar", "sv_warpzone_trace", "1",
            ],
            stdout=f_srv_out, stderr=f_srv_err, cwd=str(project_root), env=server_env,
        )
        procs.append(srv)

        if not wait_for_log(srv_log, f"dedicated server listening on UDP {args.server_port}", timeout=25.0):
            raise RuntimeError(f"Dedicated server did not start in time. Log:\n{srv_log.read_text(errors='ignore')[-1200:]}")

        def launch_client(name: str, port: int, scenario: Path, out_path: Path):
            c_log = open(work_dir / f"{name}.log", "w", encoding="utf-8")
            c_err = open(work_dir / f"{name}.err", "w", encoding="utf-8")
            files.extend([c_log, c_err])
            p = subprocess.Popen(
                [
                    args.godot, "--headless", "--audio-driver", "Dummy", "--path", str(project_root),
                    "--connect", f"127.0.0.1:{port}",
                    "--quit-after-seconds", "45",
                    "--cvar", "cl_welcome", "0",
                    "--cvar", "chase_active", "0",
                    "--cvar", "cl_maxfps", "72",
                    "--cvar", "sv_warpzone_trace", "1",
                    "--camera-trace", str(scenario), str(out_path),
                ],
                stdout=c_log, stderr=c_err, cwd=str(project_root),
                env={**os.environ, "VORTEX_USERDIR": str(work_dir.resolve() / f"{name}-user")},
            )
            procs.append(p)
            return p

        # Each client holds at its own start until it sees the other player there.
        c_mov = launch_client("mover", args.server_port + 1, mover_scenario, mover_out)
        c_obs = launch_client("observer", args.server_port + 2, observer_scenario, observer_out)

        c_mov.wait(timeout=45)
        c_obs.wait(timeout=45)

        print(f"exit codes: mover={c_mov.returncode}, observer={c_obs.returncode}")
        print(p1.summary())
        print(p2.summary())

        if not mover_out.exists():
            raise RuntimeError(f"Mover trace missing. Log tail:\n{(work_dir / 'mover.log').read_text(errors='ignore')[-1200:]}")
        if not observer_out.exists():
            raise RuntimeError(f"Observer trace missing. Log tail:\n{(work_dir / 'observer.log').read_text(errors='ignore')[-1200:]}")

        if args.dynamic:
            for client in ("mover", "observer"):
                log = (work_dir / f"{client}.log").read_text(errors="ignore")
                if "adopted 2 authoritative map portals" not in log:
                    raise RuntimeError(f"{client} did not adopt the server portal set")
        m_res = verify_mover(mover_out)
        o_res = verify_observer(observer_out)
        print("MOVER OK:", json.dumps(m_res))
        print("OBSERVER OK:", json.dumps(o_res))
    finally:
        for p in procs:
            if p.poll() is None:
                p.terminate()
        for p in procs:
            try:
                p.wait(timeout=5)
            except subprocess.TimeoutExpired:
                p.kill()
        for f in files:
            try:
                f.close()
            except OSError:
                pass
        p1.stop()
        p2.stop()


if __name__ == "__main__":
    main()
