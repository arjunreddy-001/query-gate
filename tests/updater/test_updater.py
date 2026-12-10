import io
import json
import sys
import tempfile
import time
import unittest
from email.message import Message
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "deploy" / "updater"))
import updater  # noqa: E402


def invoke_handler(handler_cls, method: str, path: str, headers: dict[str, str] | None = None, body: bytes = b"") -> tuple[int, dict]:
    class FakeHandler(handler_cls):
        def __init__(self) -> None:
            self.path = path
            self.command = method
            self.headers = Message()
            for k, v in (headers or {}).items():
                self.headers[k] = v
            if body and "Content-Length" not in self.headers:
                self.headers["Content-Length"] = str(len(body))
            self.rfile = io.BytesIO(body)
            self.wfile = io.BytesIO()
            self.response_code = 0

        def send_response(self, code: int, message: str | None = None) -> None:
            self.response_code = code

        def send_header(self, keyword: str, value: str) -> None:
            pass

        def end_headers(self) -> None:
            pass

    h = FakeHandler()
    if method == "GET":
        h.do_GET()
    else:
        h.do_POST()
    payload = json.loads(h.wfile.getvalue().decode("utf-8"))
    return h.response_code, payload


class UpdaterTests(unittest.TestCase):
    def test_tag_validation_and_env_update(self) -> None:
        self.assertTrue(updater.validate_tag("0.1.0"))
        self.assertTrue(updater.validate_tag("v0.2.0-rc.1"))
        self.assertFalse(updater.validate_tag(""))
        self.assertFalse(updater.validate_tag("0.1.0;rm -rf /"))
        self.assertFalse(updater.validate_tag("../etc/passwd"))

        with tempfile.TemporaryDirectory() as tmp:
            env_path = Path(tmp) / ".env"
            env_path.write_text("PORT=5176\nQUERYGATE_VERSION=0.1.0\n", encoding="utf-8")
            self.assertEqual(updater.read_env_version(env_path), "0.1.0")
            updater.write_env_version(env_path, "0.2.0")
            self.assertEqual(updater.read_env_version(env_path), "0.2.0")
            self.assertIn("PORT=5176", env_path.read_text(encoding="utf-8"))

    def test_successful_update_flow_and_auth(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            env_path = root / ".env"
            env_path.write_text("QUERYGATE_VERSION=0.1.0\n", encoding="utf-8")
            (root / "compose.yaml").write_text("services: {}\n", encoding="utf-8")

            cfg = updater.UpdaterConfig()
            cfg.token = "unit-test-token"
            cfg.compose_dir = root
            cfg.compose_file = root / "compose.yaml"
            cfg.env_file = env_path
            cfg.state_dir = root / "jobs"
            cfg.health_timeout_seconds = 2

            commands: list[list[str]] = []

            def fake_runner(args: list[str]) -> tuple[int, str]:
                commands.append(args)
                return 0, "ok"

            manager = updater.JobManager(cfg, runner=fake_runner, health_checker=lambda _: True)
            handler_cls = updater.make_handler(cfg, manager)

            # Unauthorized rejected
            code, _ = invoke_handler(handler_cls, "GET", "/health")
            self.assertEqual(code, 401)

            # Health check authorized
            code, health = invoke_handler(handler_cls, "GET", "/health", {"Authorization": "Bearer unit-test-token"})
            self.assertEqual(code, 200)
            self.assertTrue(health["ok"])
            self.assertEqual(health["currentTag"], "0.1.0")

            # Trigger update
            job_id = "11111111-1111-1111-1111-111111111111"
            body = json.dumps({"jobId": job_id, "targetTag": "0.2.0", "rollbackTag": "0.1.0"}).encode("utf-8")
            code, resp = invoke_handler(handler_cls, "POST", "/update", {"Authorization": "Bearer unit-test-token"}, body)
            self.assertEqual(code, 202)
            self.assertTrue(resp["accepted"])

            # Wait for completion
            job = None
            for _ in range(40):
                code, job = invoke_handler(handler_cls, "GET", f"/jobs/{job_id}", {"Authorization": "Bearer unit-test-token"})
                self.assertEqual(code, 200)
                if job["status"] in ("succeeded", "failed", "rolled_back"):
                    break
                time.sleep(0.1)

            self.assertIsNotNone(job)
            self.assertEqual(job["status"], "succeeded")
            self.assertEqual(updater.read_env_version(env_path), "0.2.0")
            self.assertTrue(any(cmd[:2] == ["docker", "pull"] for cmd in commands))

    def test_failed_healthcheck_triggers_automatic_rollback(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            env_path = root / ".env"
            env_path.write_text("QUERYGATE_VERSION=0.1.0\n", encoding="utf-8")
            (root / "compose.yaml").write_text("services: {}\n", encoding="utf-8")

            cfg = updater.UpdaterConfig()
            cfg.token = "unit-test-token"
            cfg.compose_dir = root
            cfg.compose_file = root / "compose.yaml"
            cfg.env_file = env_path
            cfg.state_dir = root / "jobs"
            cfg.health_timeout_seconds = 1

            manager = updater.JobManager(cfg, runner=lambda _: (0, "ok"), health_checker=lambda _: False)
            job_id = "22222222-2222-2222-2222-222222222222"
            ok, _ = manager.start_update(job_id, "0.2.0", "0.1.0")
            self.assertTrue(ok)

            job = None
            for _ in range(30):
                job = manager.get_job(job_id)
                if job and job["status"] in ("succeeded", "failed", "rolled_back"):
                    break
                time.sleep(0.1)

            self.assertIsNotNone(job)
            self.assertEqual(job["status"], "rolled_back")
            self.assertTrue(job["rolledBack"])
            self.assertEqual(updater.read_env_version(env_path), "0.1.0")


if __name__ == "__main__":
    unittest.main()
