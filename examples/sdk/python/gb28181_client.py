"""Minimal GB28181 HTTP client using only the Python standard library."""

import json
import time
import urllib.error
import urllib.request


class ApiError(RuntimeError):
    def __init__(self, status, body):
        super().__init__(f"HTTP {status}: {body}")
        self.status = status
        self.body = body


class Gb28181Client:
    def __init__(self, base_url, timeout=30):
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
                raise ApiError(401, "not logged in")
            headers["Cookie"] = self.cookie
        req = urllib.request.Request(self.base_url + path, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as response:
                raw = response.read().decode("utf-8")
                return json.loads(raw) if raw else {}
        except urllib.error.HTTPError as exc:
            raw = exc.read().decode("utf-8")
            try:
                body = json.loads(raw) if raw else {}
            except json.JSONDecodeError:
                body = {"raw": raw}
            raise ApiError(exc.code, body) from exc

    def login(self, username="admin", password="admin123"):
        req = urllib.request.Request(
            self.base_url + "/admin/api/auth/login",
            data=json.dumps({"username": username, "password": password}).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=self.timeout) as response:
            body = json.loads(response.read().decode("utf-8"))
            if not body.get("success"):
                raise ApiError(response.status, body)
            self.cookie = response.headers.get("Set-Cookie", "").split(";", 1)[0]
        return body

    def registered_devices(self):
        return self.request("POST", "/open/v1/DeviceFeature/GetRegisteredDevices", {})

    def wait_device(self, device_id, timeout=30):
        deadline = time.time() + timeout
        while time.time() < deadline:
            for item in self.registered_devices().get("devices", []):
                if item.get("deviceId") == device_id and item.get("online"):
                    return item
            time.sleep(1)
        raise TimeoutError(f"device not online: {device_id}")

    def catalog_query(self, device_id):
        return self.request("POST", "/open/v1/DeviceCatalog/DeviceCatalogQuery", {"deviceid": device_id})

    def channels(self, device_id):
        return self.request("GET", f"/open/api/channels?deviceid={device_id}")

    def device_info(self, device_id):
        return self.request("POST", "/open/v1/DeviceFeature/DeviceInfoQuery", {"deviceid": device_id})

    def start_live(self, channel_id, receive_ip="127.0.0.1", receive_port=9010):
        return self.request("POST", "/open/api/video/live", {
            "gbid": channel_id, "ipaddr": receive_ip, "port": receive_port,
        })

    def play_url(self, stream):
        return self.request("POST", "/open/v1/MediaServer/GetPlayUrl", {"stream": str(stream)})

    def stop_live(self, channel_id, session_id):
        return self.request("POST", "/open/api/video/stop", {
            "gbid": channel_id, "sessionid": session_id, "businessType": 0,
        })
