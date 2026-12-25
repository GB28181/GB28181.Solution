#!/usr/bin/env python3
"""Minimal GB28181 developer API demo using only the Python standard library."""

import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.request


def field(obj, *names, default=None):
    if not isinstance(obj, dict):
        return default
    for name in names:
        if name in obj:
            return obj[name]
    return default


class Client:
    def __init__(self, base_url, timeout):
        self.base_url = base_url.rstrip("/")
        self.timeout = timeout
        self.cookie = None

    def request(self, method, path, payload=None, authenticated=True):
        data = None
        headers = {}
        if payload is not None:
            data = json.dumps(payload).encode("utf-8")
            headers["Content-Type"] = "application/json"
        if authenticated:
            if not self.cookie:
                raise RuntimeError("not logged in")
            headers["Cookie"] = self.cookie
        req = urllib.request.Request(self.base_url + path, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as response:
                raw = response.read().decode("utf-8")
                return response.status, json.loads(raw) if raw else {}, response.headers
        except urllib.error.HTTPError as exc:
            raw = exc.read().decode("utf-8")
            try:
                body = json.loads(raw) if raw else {}
            except json.JSONDecodeError:
                body = {"raw": raw}
            return exc.code, body, exc.headers

    def login(self, username, password):
        status, body, headers = self.request(
            "POST", "/admin/api/auth/login", {"username": username, "password": password}, authenticated=False
        )
        if status != 200 or not body.get("success"):
            raise RuntimeError(f"login failed: HTTP {status} {body}")
        self.cookie = headers.get("Set-Cookie", "").split(";", 1)[0]
        if not self.cookie:
            raise RuntimeError("login response did not set gb_console cookie")
        print("[ok] login")

    def post(self, path, payload=None):
        status, body, _ = self.request("POST", path, payload or {})
        if status != 200:
            raise RuntimeError(f"POST {path}: HTTP {status} {body}")
        return body

    def get(self, path):
        status, body, _ = self.request("GET", path)
        if status != 200:
            raise RuntimeError(f"GET {path}: HTTP {status} {body}")
        return body


def wait_device(client, device_id, timeout):
    deadline = time.time() + timeout
    while time.time() < deadline:
        reply = client.post("/open/v1/DeviceFeature/GetRegisteredDevices")
        for item in field(reply, "devices", default=[]):
            if field(item, "deviceId", "DeviceId") == device_id and field(item, "online", "Online"):
                print(f"[ok] device online: {device_id}")
                return item
        time.sleep(1)
    raise RuntimeError(f"device did not become online within {timeout}s: {device_id}")


def run_hello(client, args):
    wait_device(client, args.device_id, args.timeout)
    catalog = client.post("/open/v1/DeviceCatalog/DeviceCatalogQuery", {"deviceid": args.device_id})
    instance = field(catalog, "catalog", "Catalog", default={})
    device_list = field(instance, "deviceList", "DeviceList", default={})
    items = field(device_list, "items", "Items", default=[])
    print(f"[ok] catalog items: {len(items)}")
    for item in items:
        print("     -", field(item, "deviceID", "DeviceID"), field(item, "name", "Name", default=""))

    deadline = time.time() + args.timeout
    total = 0
    while time.time() < deadline:
        channels = client.get(f"/open/api/channels?deviceid={args.device_id}")
        data = field(channels, "data", default={})
        total = field(data, "total", default=0)
        if total > 0:
            break
        time.sleep(1)
    if total <= 0:
        raise RuntimeError("catalog returned items but no channel was persisted before timeout")
    print(f"[ok] persisted channels: {total}")

    info = client.post("/open/v1/DeviceFeature/DeviceInfoQuery", {"deviceid": args.device_id})
    if field(info, "success", "Success"):
        device_info = field(info, "deviceInfo", "DeviceInfo", default={})
        print("[ok] device info:", field(device_info, "deviceName", "DeviceName", default=""))
    else:
        print("[warn] device info:", field(info, "message", "Message", default="no reply"))


def run_live(client, args):
    live = client.post("/open/api/video/live", {"gbid": args.channel_id, "ipaddr": "", "port": 9010})
    data = field(live, "data", default={})
    if field(live, "respCode") != "200":
        raise RuntimeError(f"live failed: {live}")
    session_id = field(data, "sessionid", "sessionId")
    ssrc = field(data, "ssrc")
    stream = f"{int(ssrc):08X}"
    print(f"[ok] live signaling: session={session_id} ssrc={ssrc} stream={stream}")
    try:
        play = client.post("/open/v1/MediaServer/GetPlayUrl", {"stream": stream})
        print("[ok] play url:", json.dumps(play, ensure_ascii=False))
        if args.require_media:
            deadline = time.time() + args.timeout
            found = False
            while time.time() < deadline and not found:
                status, body, _ = client.request("GET", "/open/api/streams", authenticated=True)
                streams = field(field(body, "data", default={}), "streams", default=[])
                found = any(str(field(s, "stream", default="")) == stream for s in streams)
                if not found:
                    time.sleep(1)
            if not found:
                raise RuntimeError("live signaling succeeded but no media stream was observed")
            print("[ok] media stream observed")
    finally:
        stop = client.post("/open/api/video/stop", {"gbid": args.channel_id, "sessionid": session_id, "businessType": 0})
        print("[ok] stop:", field(stop, "respMsg", default=""))


def main():
    parser = argparse.ArgumentParser(description="GB28181 developer API demo")
    parser.add_argument("--base-url", default=os.environ.get("GB28181_DEMO_BASE_URL", "http://127.0.0.1:18082"))
    parser.add_argument("--username", default=os.environ.get("GB28181_DEMO_USER", "admin"))
    parser.add_argument("--password", default=os.environ.get("GB28181_DEMO_PASSWORD", "admin123"))
    parser.add_argument("--device-id", default="34020000001320000001")
    parser.add_argument("--channel-id", default="34020000001310000001")
    parser.add_argument("--stage", choices=["hello", "live", "all"], default="hello")
    parser.add_argument("--timeout", type=int, default=30)
    parser.add_argument("--require-media", action="store_true", help="fail if live signaling has no observable media stream")
    args = parser.parse_args()

    client = Client(args.base_url, args.timeout)
    client.login(args.username, args.password)
    if args.stage in ("hello", "all"):
        run_hello(client, args)
    if args.stage in ("live", "all"):
        run_live(client, args)
    print("[done] demo completed")


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print(f"[error] {exc}", file=sys.stderr)
        sys.exit(1)
