import json
import os
import unittest
import urllib.error
import urllib.request


BASE_URL = os.environ.get("GB28181_TEST_BASE_URL", "http://127.0.0.1:18082")
ADMIN_USER = os.environ.get("GB28181_TEST_ADMIN_USER", "admin")
ADMIN_PASSWORD = os.environ.get("GB28181_TEST_ADMIN_PASSWORD", "admin123")


class OpenApiSecurityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        status, body, headers = cls.request(
            "POST",
            "/admin/api/auth/login",
            {"username": ADMIN_USER, "password": ADMIN_PASSWORD},
            authenticated=False,
        )
        if status != 200 or not body.get("success"):
            raise RuntimeError(f"login failed: HTTP {status} {body}")
        cls.cookie = headers.get("Set-Cookie", "").split(";", 1)[0]
        if not cls.cookie:
            raise RuntimeError("login response did not set a session cookie")
        cls.model_id = None
        cls.media_id = None

    @classmethod
    def request(cls, method, path, payload=None, authenticated=True):
        data = None
        headers = {}
        if payload is not None:
            data = json.dumps(payload).encode("utf-8")
            headers["Content-Type"] = "application/json"
        if authenticated:
            headers["Cookie"] = cls.cookie
        req = urllib.request.Request(BASE_URL + path, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=15) as response:
                raw = response.read().decode("utf-8")
                return response.status, json.loads(raw) if raw else {}, response.headers
        except urllib.error.HTTPError as exc:
            raw = exc.read().decode("utf-8")
            try:
                body = json.loads(raw) if raw else {}
            except json.JSONDecodeError:
                body = {"raw": raw}
            return exc.code, body, exc.headers

    @classmethod
    def platform_payload(cls, data, password, grpc=False):
        names = [
            "localId", "localIp", "localPort", "remotePort", "authentication",
            "sipUsername", "msgProtocol", "streamProtocol", "msgEncode",
            "keepaliveInterval", "keepaliveNumber", "mediaIp", "mediaPort",
        ]
        result = {name: data.get(name) for name in names}
        if grpc:
            result = {
                {"localId": "local_id", "localIp": "local_ip", "localPort": "local_port",
                 "remotePort": "remote_port", "sipUsername": "sip_username",
                 "msgProtocol": "msg_protocol", "streamProtocol": "stream_protocol",
                 "msgEncode": "msg_encode", "keepaliveInterval": "keepalive_interval",
                 "keepaliveNumber": "keepalive_number", "mediaIp": "media_ip",
                 "mediaPort": "media_port"}.get(key, key): value
                for key, value in result.items()
            }
            result["sip_password"] = password
        else:
            result["sipPassword"] = password
        return result

    def assert_no_secret_fields(self, value):
        if isinstance(value, dict):
            for key, item in value.items():
                normalized = key.replace("_", "").lower()
                self.assertNotIn(normalized, {"sippassword", "apikey", "secret"}, f"secret field leaked: {key}")
                self.assert_no_secret_fields(item)
        elif isinstance(value, list):
            for item in value:
                self.assert_no_secret_fields(item)

    def test_01_open_routes_require_session(self):
        cases = [
            ("GET", "/open/api/platform-config", None),
            ("GET", "/open/api/device/devices", None),
            ("POST", "/open/v1/DeviceFeature/GetRegisteredDevices", {}),
        ]
        for method, path, payload in cases:
            with self.subTest(path=path):
                status, body, _ = self.request(method, path, payload, authenticated=False)
                self.assertEqual(401, status, f"expected authentication challenge, got {body}")

    def test_02_platform_reads_are_redacted(self):
        native_status, native, _ = self.request("GET", "/open/api/platform-config")
        self.assertEqual(200, native_status)
        self.assert_no_secret_fields(native)
        grpc_status, grpc, _ = self.request("POST", "/open/v1/PlatformConfig/GetPlatformConfig", {})
        self.assertEqual(200, grpc_status)
        self.assert_no_secret_fields(grpc)

    def test_03_llm_reads_are_redacted_and_blank_save_preserves_key(self):
        config = {
            "name": "security-smoke",
            "baseUrl": "http://127.0.0.1:19999/v1",
            "apiKey": "test-llm-secret",
            "model": "fake-vision-model",
            "systemPrompt": "test only",
            "timeoutSec": 1,
            "enabled": True,
        }
        status, saved, _ = self.request("POST", "/open/api/vision/llm-config-save", config)
        self.assertEqual(200, status)
        type(self).model_id = saved["data"]["id"]
        config["id"] = self.model_id

        for path in ["/open/api/vision/llm-configs", "/open/api/vision/config"]:
            with self.subTest(path=path):
                status, body, _ = self.request("GET", path)
                self.assertEqual(200, status)
                self.assert_no_secret_fields(body)
                self.assertNotIn("test-llm-secret", json.dumps(body))

        status, body, _ = self.request("GET", "/open/api/vision/llm-configs")
        model = next(item for item in body["data"] if item["id"] == self.model_id)
        self.assertTrue(model.get("hasApiKey"))

        config["apiKey"] = ""
        status, _, _ = self.request("POST", "/open/api/vision/llm-config-save", config)
        self.assertEqual(200, status)
        status, body, _ = self.request("GET", "/open/api/vision/llm-configs")
        model = next(item for item in body["data"] if item["id"] == self.model_id)
        self.assertTrue(model.get("hasApiKey"), "blank save cleared the stored ApiKey")

    def test_04_platform_blank_password_is_preserved(self):
        status, current, _ = self.request("GET", "/open/api/platform-config")
        self.assertEqual(200, status)
        data = current["data"]

        status, _, _ = self.request(
            "POST", "/open/api/platform-config/save", self.platform_payload(data, "test-sip-secret")
        )
        self.assertEqual(200, status)
        status, current, _ = self.request("GET", "/open/api/platform-config")
        self.assertTrue(current["data"].get("hasSipPassword"))

        status, _, _ = self.request(
            "POST", "/open/api/platform-config/save", self.platform_payload(current["data"], "")
        )
        self.assertEqual(200, status)
        status, current, _ = self.request("GET", "/open/api/platform-config")
        self.assertTrue(current["data"].get("hasSipPassword"), "native blank save cleared SIP password")

        status, _, _ = self.request(
            "POST",
            "/open/v1/PlatformConfig/SavePlatformConfig",
            self.platform_payload(current["data"], "", grpc=True),
        )
        self.assertEqual(200, status)
        status, grpc, _ = self.request("POST", "/open/v1/PlatformConfig/GetPlatformConfig", {})
        self.assertTrue(grpc.get("hasSipPassword"), "gRPC blank save cleared SIP password")
        self.assert_no_secret_fields(grpc)

    def test_05_media_server_reads_are_redacted_and_blank_save_preserves_secret(self):
        config = {
            "name": "security-smoke-media",
            "type": "custom",
            "apiBase": "http://127.0.0.1:19998",
            "secret": "test-media-secret",
            "mediaIp": "127.0.0.1",
            "rtpPort": 0,
            "playBase": "http://127.0.0.1:19998",
            "app": "test",
            "remark": "test only",
            "probeIntervalSeconds": 0,
        }
        status, _, _ = self.request("POST", "/open/api/media-server/save", config)
        self.assertEqual(200, status)
        status, body, _ = self.request("GET", "/open/api/media-server/servers")
        self.assertEqual(200, status)
        model = next(item for item in body["data"]["servers"] if item["name"] == config["name"])
        type(self).media_id = model["id"]
        config["id"] = self.media_id

        for method, path, payload in [
            ("GET", "/open/api/media-server/servers", None),
            ("GET", "/open/api/media-server/active", None),
            ("POST", "/open/v1/MediaServer/ListMediaServers", {}),
        ]:
            with self.subTest(path=path):
                status, body, _ = self.request(method, path, payload)
                self.assertEqual(200, status)
                self.assert_no_secret_fields(body)
                self.assertNotIn("test-media-secret", json.dumps(body))

        status, body, _ = self.request("GET", "/open/api/media-server/servers")
        model = next(item for item in body["data"]["servers"] if item["id"] == self.media_id)
        self.assertTrue(model.get("hasSecret"))

        config["secret"] = ""
        status, _, _ = self.request("POST", "/open/api/media-server/save", config)
        self.assertEqual(200, status)
        status, body, _ = self.request("GET", "/open/api/media-server/servers")
        model = next(item for item in body["data"]["servers"] if item["id"] == self.media_id)
        self.assertTrue(model.get("hasSecret"), "blank save cleared the stored media secret")

    def tearDown(self):
        if type(self).model_id:
            self.request("POST", "/open/api/vision/llm-config-delete", {"id": self.model_id})
            type(self).model_id = None
        if type(self).media_id:
            self.request("POST", "/open/api/media-server/delete", {"id": self.media_id})
            type(self).media_id = None


if __name__ == "__main__":
    unittest.main(verbosity=2)
