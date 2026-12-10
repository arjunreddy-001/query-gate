#!/usr/bin/env python3
"""Least-privilege Docker Compose updater sidecar for Query Gate."""

from __future__ import annotations

import hmac
import json
import os
import re
import subprocess
import threading
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

TAG_PATTERN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
JOB_ID_PATTERN = re.compile(r"^[A-Za-z0-9-]{8,64}$")


class UpdaterConfig:
    def __init__(self) -> None:
        self.listen_host = os.environ.get("UPDATER_LISTEN_HOST", "0.0.0.0")
        self.listen_port = int(os.environ.get("UPDATER_PORT", "9090"))
        self.token = os.environ.get("UPDATER_TOKEN", "")
        self.compose_dir = Path(os.environ.get("COMPOSE_DIR", "/opt/query-gate"))
        self.compose_file = Path(os.environ.get("COMPOSE_FILE", str(self.compose_dir / "compose.yaml")))
        self.env_file = Path(os.environ.get("ENV_FILE", str(self.compose_dir / ".env")))
        self.compose_project = os.environ.get("COMPOSE_PROJECT", "querygate")
        self.target_service = os.environ.get("TARGET_SERVICE", "query-gate")
        self.image_repo = os.environ.get("IMAGE_REPO", "ghcr.io/arjunreddy-001/query-gate")
        self.target_health_url = os.environ.get("TARGET_HEALTH_URL", "http://query-gate:5176/health")
        self.health_timeout_seconds = int(os.environ.get("HEALTH_TIMEOUT_SECONDS", "90"))
        self.state_dir = Path(os.environ.get("UPDATER_STATE_DIR", "/var/lib/querygate-updater/jobs"))


def utc_now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def validate_tag(tag: str) -> bool:
    return bool(tag and TAG_PATTERN.fullmatch(tag))


def read_env_version(env_path: Path) -> str:
    if not env_path.exists():
        return "latest"
    for line in env_path.read_text(encoding="utf-8").splitlines():
        stripped = line.strip()
        if not stripped or stripped.startswith("#") or "=" not in stripped:
            continue
        key, val = stripped.split("=", 1)
        if key.strip() == "QUERYGATE_VERSION":
            return val.strip().strip("'\"")
    return "latest"


def write_env_version(env_path: Path, new_tag: str) -> None:
    if not validate_tag(new_tag):
        raise ValueError(f"Invalid tag: {new_tag}")
    lines: list[str] = []
    replaced = False
    if env_path.exists():
        for line in env_path.read_text(encoding="utf-8").splitlines():
            if line.strip().startswith("QUERYGATE_VERSION="):
                lines.append(f"QUERYGATE_VERSION={new_tag}")
                replaced = True
            else:
                lines.append(line)
    if not replaced:
        lines.append(f"QUERYGATE_VERSION={new_tag}")
    env_path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = env_path.with_suffix(".env.tmp")
    tmp_path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    os.replace(tmp_path, env_path)


class JobManager:
    def __init__(self, cfg: UpdaterConfig, runner: Any = None, health_checker: Any = None) -> None:
        self.cfg = cfg
        self.runner = runner or self._default_run
        self.health_checker = health_checker or self._default_health_check
        self._lock = threading.Lock()
        self._active_job_id: str | None = None
        self.cfg.state_dir.mkdir(parents=True, exist_ok=True)

    def _job_path(self, job_id: str) -> Path:
        return self.cfg.state_dir / f"{job_id}.json"

    def save_job(self, job: dict[str, Any]) -> None:
        path = self._job_path(job["jobId"])
        tmp = path.with_suffix(".tmp")
        tmp.write_text(json.dumps(job, indent=2), encoding="utf-8")
        os.replace(tmp, path)

    def get_job(self, job_id: str) -> dict[str, Any] | None:
        if not JOB_ID_PATTERN.fullmatch(job_id):
            return None
        path = self._job_path(job_id)
        if not path.exists():
            return None
        return json.loads(path.read_text(encoding="utf-8"))

    @property
    def active_job_id(self) -> str | None:
        with self._lock:
            return self._active_job_id

    def start_update(self, job_id: str, target_tag: str, rollback_tag: str | None) -> tuple[bool, str]:
        if not JOB_ID_PATTERN.fullmatch(job_id):
            return False, "Invalid jobId format."
        if not validate_tag(target_tag):
            return False, "Invalid targetTag format."
        if rollback_tag and not validate_tag(rollback_tag):
            return False, "Invalid rollbackTag format."

        with self._lock:
            if self._active_job_id is not None:
                return False, f"Update job {self._active_job_id} is already running."
            self._active_job_id = job_id

        job: dict[str, Any] = {
            "jobId": job_id,
            "targetTag": target_tag,
            "rollbackTag": rollback_tag or read_env_version(self.cfg.env_file),
            "status": "running",
            "phase": "queued",
            "logs": "",
            "error": None,
            "rolledBack": False,
            "startedAt": utc_now_iso(),
            "completedAt": None,
        }
        self.save_job(job)

        thread = threading.Thread(target=self._execute_update, args=(job,), daemon=True)
        thread.start()
        return True, "Accepted"

    def _append_log(self, job: dict[str, Any], message: str) -> None:
        stamp = datetime.now(timezone.utc).strftime("%H:%M:%SZ")
        job["logs"] = f"{job['logs']}[{stamp}] {message}\n"
        self.save_job(job)

    def _default_run(self, args: list[str]) -> tuple[int, str]:
        proc = subprocess.run(args, capture_output=True, text=True, check=False)
        output = (proc.stdout or "") + (proc.stderr or "")
        return proc.returncode, output.strip()

    def _default_health_check(self, url: str) -> bool:
        try:
            req = urllib.request.Request(url, method="GET")
            with urllib.request.urlopen(req, timeout=4) as resp:
                return 200 <= resp.status < 300
        except Exception:
            return False

    def _wait_for_health(self, timeout_seconds: int) -> bool:
        deadline = time.monotonic() + timeout_seconds
        initial_delay = min(3.0, max(0.0, timeout_seconds * 0.25))
        if initial_delay > 0:
            time.sleep(initial_delay)
        while True:
            if self.health_checker(self.cfg.target_health_url):
                return True
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                return False
            time.sleep(min(2.0, remaining))

    def _compose_up(self) -> tuple[int, str]:
        return self.runner([
            "docker",
            "compose",
            "-f",
            str(self.cfg.compose_file),
            "--env-file",
            str(self.cfg.env_file),
            "-p",
            self.cfg.compose_project,
            "up",
            "-d",
            "--no-deps",
            self.cfg.target_service,
        ])

    def _execute_update(self, job: dict[str, Any]) -> None:
        target_tag = job["targetTag"]
        rollback_tag = job["rollbackTag"]
        image_ref = f"{self.cfg.image_repo}:{target_tag}"
        try:
            job["phase"] = "pulling"
            self._append_log(job, f"Pulling {image_ref}")
            rc, out = self.runner(["docker", "pull", image_ref])
            if out:
                self._append_log(job, out)
            if rc != 0:
                job["status"] = "failed"
                job["phase"] = "pull_failed"
                job["error"] = f"Failed to pull image {image_ref} (exit code {rc})."
                job["completedAt"] = utc_now_iso()
                self.save_job(job)
                return

            job["phase"] = "updating_env"
            write_env_version(self.cfg.env_file, target_tag)
            self._append_log(job, f"Updated QUERYGATE_VERSION={target_tag} in {self.cfg.env_file}")

            job["phase"] = "recreating"
            self._append_log(job, f"Recreating service {self.cfg.target_service}")
            rc, out = self._compose_up()
            if out:
                self._append_log(job, out)
            if rc != 0:
                raise RuntimeError(f"docker compose up failed with exit code {rc}")

            job["phase"] = "verifying"
            self._append_log(job, f"Waiting up to {self.cfg.health_timeout_seconds}s for {self.cfg.target_health_url}")
            if self._wait_for_health(self.cfg.health_timeout_seconds):
                job["status"] = "succeeded"
                job["phase"] = "completed"
                job["completedAt"] = utc_now_iso()
                self._append_log(job, "Target container is healthy.")
                self.save_job(job)
                return

            raise RuntimeError(f"Target container did not become healthy within {self.cfg.health_timeout_seconds}s.")

        except Exception as exc:
            self._append_log(job, f"Update error: {exc}")
            job["error"] = str(exc)
            if rollback_tag and rollback_tag != target_tag and validate_tag(rollback_tag):
                job["phase"] = "rolling_back"
                self._append_log(job, f"Rolling back to {rollback_tag}")
                try:
                    write_env_version(self.cfg.env_file, rollback_tag)
                    rc_rb, out_rb = self._compose_up()
                    if out_rb:
                        self._append_log(job, out_rb)
                    job["rolledBack"] = rc_rb == 0
                    job["status"] = "rolled_back" if rc_rb == 0 else "failed"
                except Exception as rb_exc:
                    self._append_log(job, f"Rollback failed: {rb_exc}")
                    job["status"] = "failed"
            else:
                job["status"] = "failed"
            job["phase"] = "failed"
            job["completedAt"] = utc_now_iso()
            self.save_job(job)
        finally:
            with self._lock:
                if self._active_job_id == job["jobId"]:
                    self._active_job_id = None


def make_handler(cfg: UpdaterConfig, manager: JobManager) -> type[BaseHTTPRequestHandler]:
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: Any) -> None:
            return

        def _send_json(self, code: int, payload: dict[str, Any]) -> None:
            body = json.dumps(payload).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def _is_authorized(self) -> bool:
            if not cfg.token:
                return False
            header = self.headers.get("Authorization", "")
            if not header.startswith("Bearer "):
                return False
            provided = header[7:].strip()
            return hmac.compare_digest(provided, cfg.token)

        def do_GET(self) -> None:
            if not self._is_authorized():
                self._send_json(401, {"error": "Unauthorized"})
                return

            if self.path == "/health":
                rc, _ = manager.runner(["docker", "info", "--format", "{{.ServerVersion}}"])
                self._send_json(200, {
                    "ok": rc == 0,
                    "dockerReady": rc == 0,
                    "currentTag": read_env_version(cfg.env_file),
                    "activeJobId": manager.active_job_id,
                    "composeFileExists": cfg.compose_file.exists(),
                })
                return

            if self.path.startswith("/jobs/"):
                job_id = self.path[len("/jobs/"):].split("?", 1)[0]
                job = manager.get_job(job_id)
                if job is None:
                    self._send_json(404, {"error": "Job not found"})
                    return
                self._send_json(200, job)
                return

            self._send_json(404, {"error": "Not found"})

        def do_POST(self) -> None:
            if not self._is_authorized():
                self._send_json(401, {"error": "Unauthorized"})
                return

            if self.path != "/update":
                self._send_json(404, {"error": "Not found"})
                return

            length = int(self.headers.get("Content-Length", "0"))
            if length <= 0 or length > 65536:
                self._send_json(400, {"error": "Invalid request body size"})
                return

            try:
                data = json.loads(self.rfile.read(length).decode("utf-8"))
            except json.JSONDecodeError:
                self._send_json(400, {"error": "Invalid JSON"})
                return

            job_id = str(data.get("jobId", "")).strip()
            target_tag = str(data.get("targetTag", "")).strip()
            rollback_tag = str(data.get("rollbackTag", "") or "").strip() or None

            ok, message = manager.start_update(job_id, target_tag, rollback_tag)
            if not ok:
                status = 409 if "already running" in message else 400
                self._send_json(status, {"error": message})
                return

            self._send_json(202, {"accepted": True, "jobId": job_id, "targetTag": target_tag})

    return Handler


def main() -> None:
    cfg = UpdaterConfig()
    if not cfg.token:
        raise SystemExit("UPDATER_TOKEN environment variable must be set.")
    manager = JobManager(cfg)
    server = ThreadingHTTPServer((cfg.listen_host, cfg.listen_port), make_handler(cfg, manager))
    print(f"querygate-updater listening on {cfg.listen_host}:{cfg.listen_port}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
