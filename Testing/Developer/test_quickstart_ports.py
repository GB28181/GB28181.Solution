import importlib.util
import socket
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("quickstart_run", ROOT / "examples/quickstart/run.py")
run = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(run)


class QuickstartPortTests(unittest.TestCase):
    def test_occupied_sip_port_is_rejected(self):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
            with self.assertRaisesRegex(RuntimeError, str(port)):
                run.preflight_ports(18082, 16051, port)

    def test_occupied_http_port_is_rejected(self):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
            sock.bind(("127.0.0.1", 0))
            sock.listen(1)
            port = sock.getsockname()[1]
            with self.assertRaisesRegex(RuntimeError, str(port)):
                run.preflight_ports(port, 16051, 15061)


if __name__ == "__main__":
    unittest.main(verbosity=2)
