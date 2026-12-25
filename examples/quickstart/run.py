#!/usr/bin/env python3
"""One-command local GB28181 developer demo: platform + console + simulator."""

import argparse
import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]


def run_logged(command, cwd, log_path):
    print("[run]", " ".join(str(part) for part in command))
    with log_path.open("w", encoding="utf-8") as log:
        result = subprocess.run(command, cwd=cwd, stdout=log, stderr=subprocess.STDOUT)
    if result.returncode != 0:
        tail = log_path.read_text(encoding="utf-8", errors="replace").splitlines()[-30:]
        raise RuntimeError(f"command failed ({result.returncode}): {' '.join(map(str, command))}\n" + "\n".join(tail))


def publish(project, output, log_path, skip_build):
    dll = output / (project.stem + ".dll")
    if skip_build:
        if not dll.is_file():
            raise RuntimeError(f"--skip-build requires existing publish output: {dll}")
        return
    run_logged(
        ["dotnet", "publish", str(project), "-c", "Release", "-o", str(output), "--nologo"],
        ROOT,
        log_path,
    )


def write_server_config(server_dir, sip_port):
    config = server_dir / "Config"
    xml_path = config / "gb28181.xml"
    tree = ET.parse(xml_path)
    values = {
        "LocalIP": "127.0.0.1",
        "LocalPort": str(sip_port),
        "MediaIP": "127.0.0.1",
        "MediaPort": "9010",
        "Authentication": "false",
        "MsgEncode": "GB2312",
    }
    for tag, value in values.items():
        for node in tree.getroot().iter(tag):
            node.text = value
    tree.write(xml_path, encoding="utf-8", xml_declaration=True)
    media = {
        "ActiveId": "builtin-local",
        "Servers": [
            {
                "Id": "builtin-local",
                "Name": "内置流媒体（Demo）",
                "Type": "builtin",
                "ApiBase": "http://127.0.0.1:8038",
                "Secret": "",
                "MediaIp": "127.0.0.1",
                "RtpPort": 9010,
                "WebRtcPort": 23046,
                "WebRtcPortHigh": 23076,
                "PlayBase": "http://127.0.0.1:8038",
                "App": "rtp",
                "Active": True,
                "RecordDir": "file",
                "RecordEnabled": False,
                "TranscodeEnabled": False,
                "Remark": "quickstart demo",
            }
        ],
    }
    (config / "mediaServers.json").write_text(json.dumps(media, ensure_ascii=False, indent=2), encoding="utf-8")


def write_simulator_config(runtime, sip_port, stream_file):
    config = {
        "platform": {"host": "127.0.0.1", "port": sip_port, "id": "34020000002000000001"},
        "localIp": "127.0.0.1",
        "encoding": "gb2312",
        "allowSourceChange": False,
        "registerIntervalSeconds": 60,
        "expiresSeconds": 3600,
        "keepaliveIntervalSeconds": 5,
        "media": {"ip": "127.0.0.1", "port": 9010, "rtpPayloadType": 96},
        "stream": {
            "enabled": stream_file is not None,
            "psFile": str(stream_file) if stream_file else "",
            "durationSeconds": 3,
        },
        "devices": [
            {
                "deviceId": "34020000001320000001",
                "name": "Quickstart Demo Camera",
                "localPort": 15062,
                "ssrc": "0100000001",
                "channels": [{"id": "34020000001310000001", "name": "Demo Channel"}],
            }
        ],
    }
    path = runtime / "simulator.json"
    path.write_text(json.dumps(config, ensure_ascii=False, indent=2), encoding="utf-8")
    return path


def generate_sample(runtime):
    ffmpeg = shutil.which("ffmpeg")
    if not ffmpeg:
        return None
    media = runtime / "media"
    media.mkdir(parents=True, exist_ok=True)
    sample = media / "sample.ps"
    run_logged(
        [ffmpeg, "-y", "-f", "lavfi", "-i", "testsrc=size=640x480:rate=25",
         "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=44100", "-t", "3",
         "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-b:v", "512k",
         "-c:a", "mp2", "-b:a", "128k", "-f", "mpeg", str(sample)],
        ROOT,
        runtime / "ffmpeg.log",
    )
    return sample


def preflight_ports(server_port, console_port, sip_port, simulator_port=15062):
    checks = [
        ("TCP", server_port, socket.SOCK_STREAM),
        ("TCP", console_port, socket.SOCK_STREAM),
        ("UDP", sip_port, socket.SOCK_DGRAM),
        ("UDP", simulator_port, socket.SOCK_DGRAM),
    ]
    for kind, port, sock_type in checks:
        with socket.socket(socket.AF_INET, sock_type) as sock:
            if sock_type == socket.SOCK_STREAM:
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                sock.bind(("127.0.0.1", port))
            except OSError as exc:
                raise RuntimeError(f"{kind} port {port} is already in use; stop the conflicting process or choose another port") from exc


def wait_http(url, expected_statuses, timeout):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            with urllib.request.urlopen(url, timeout=2) as response:
                if response.status in expected_statuses:
                    return
        except urllib.error.HTTPError as exc:
            if exc.code in expected_statuses:
                return
        except OSError:
            pass
        time.sleep(0.5)
    raise RuntimeError(f"service did not become ready: {url}")


def start(name, command, cwd, log_path, env=None):
    log = log_path.open("w", encoding="utf-8")
    process = subprocess.Popen(command, cwd=cwd, stdout=log, stderr=subprocess.STDOUT, env=env)
    print(f"[start] {name} pid={process.pid} log={log_path}")
    return process, log


def stop_all(processes):
    for process, log in reversed(processes):
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait(timeout=5)
        log.close()


def main():
    parser = argparse.ArgumentParser(description="One-command GB28181 local developer demo")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--once", action="store_true", help="run the API demo and stop all services")
    mode.add_argument("--keep-running", action="store_true", help="keep console/services running after the demo (default)")
    parser.add_argument("--stage", choices=["hello", "live", "all"], default="hello")
    parser.add_argument("--server-port", type=int, default=18082)
    parser.add_argument("--console-port", type=int, default=16051)
    parser.add_argument("--sip-port", type=int, default=15061)
    parser.add_argument("--runtime-dir", type=Path, default=ROOT / ".demo-runtime")
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--require-media", action="store_true")
    parser.add_argument("--clean", action="store_true", help="remove the demo runtime directory and exit")
    args = parser.parse_args()

    runtime = args.runtime_dir.resolve()
    if args.clean:
        if runtime.exists():
            shutil.rmtree(runtime)
            print(f"[clean] removed {runtime}")
        return

    preflight_ports(args.server_port, args.console_port, args.sip_port)
    runtime.mkdir(parents=True, exist_ok=True)
    server_dir = runtime / "server"
    web_dir = runtime / "webadmin"
    simulator_dir = runtime / "simulator"
    publish(ROOT / "GB28181.Server/GB28181.Server.csproj", server_dir, runtime / "publish-server.log", args.skip_build)
    publish(ROOT / "WebAdmin/WebAdmin.csproj", web_dir, runtime / "publish-webadmin.log", args.skip_build)
    publish(ROOT / "GB28181.Simulator/GB28181.Simulator.csproj", simulator_dir, runtime / "publish-simulator.log", args.skip_build)

    write_server_config(server_dir, args.sip_port)
    stream_file = generate_sample(runtime) if args.stage in ("live", "all") else None
    if args.require_media and stream_file is None:
        raise RuntimeError("--require-media needs ffmpeg to generate a sample stream")
    simulator_config = write_simulator_config(runtime, args.sip_port, stream_file)

    processes = []
    try:
        server = start(
            "server",
            ["dotnet", "GB28181.Server.dll", "--urls", f"http://127.0.0.1:{args.server_port}"],
            server_dir,
            runtime / "server.log",
        )
        processes.append(server)
        wait_http(f"http://127.0.0.1:{args.server_port}/admin/api/auth/me", {200, 401}, 60)
        server_log = (runtime / "server.log").read_text(encoding="utf-8", errors="replace")
        if "Exception Start" in server_log or "Address already in use" in server_log:
            raise RuntimeError(f"SIP service failed to start; see {runtime / 'server.log'}")

        web_env = os.environ.copy()
        web_env["Backend"] = f"http://127.0.0.1:{args.server_port}"
        web = start(
            "webadmin",
            ["dotnet", "WebAdmin.dll", "--urls", f"http://127.0.0.1:{args.console_port}"],
            web_dir,
            runtime / "webadmin.log",
            web_env,
        )
        processes.append(web)
        wait_http(f"http://127.0.0.1:{args.console_port}/login.html", {200}, 30)

        simulator = start(
            "simulator",
            ["dotnet", "GB28181.Simulator.dll", "--config", str(simulator_config)],
            simulator_dir,
            runtime / "simulator.log",
        )
        processes.append(simulator)

        demo_command = [
            sys.executable, str(ROOT / "examples/quickstart/demo.py"),
            "--base-url", f"http://127.0.0.1:{args.server_port}",
            "--stage", args.stage,
        ]
        if args.require_media:
            demo_command.append("--require-media")
        result = subprocess.run(demo_command, cwd=ROOT)
        if result.returncode != 0:
            raise RuntimeError(f"demo failed with exit code {result.returncode}; see {runtime}")

        print()
        print(f"Console: http://127.0.0.1:{args.console_port}/login.html  (admin / admin123)")
        print(f"API:     http://127.0.0.1:{args.server_port}")
        print(f"Logs:    {runtime}")
        if args.once:
            return
        print("Press Ctrl+C to stop the demo services.")
        while True:
            time.sleep(1)
    finally:
        stop_all(processes)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        print("\n[stop] demo services stopped")
    except Exception as exc:
        print(f"[error] {exc}", file=sys.stderr)
        sys.exit(1)
