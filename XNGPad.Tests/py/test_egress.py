# -*- coding: utf-8 -*-
"""Unit tests for the Python egress sidecar and limit guard.

Run from the repository root with:
    python -m unittest discover XNGPad.Tests\\py -v
"""
from __future__ import annotations

import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
EGRESS_DIR = ROOT / "XNGPad.Core" / "Egress"
if str(EGRESS_DIR) not in sys.path:
    sys.path.insert(0, str(EGRESS_DIR))

import limit_guard  # noqa: E402
import xngpad_egress  # noqa: E402


class DetectLimitTests(unittest.TestCase):
    def test_recognises_known_limit_messages(self):
        cases = {
            "Free usage limit reached": "opencode_free_limit",
            "provider.free-limit": "opencode_free_limit",
            "QuotaExceeded": "quota_exceeded",
            "insufficient_quota": "quota_exceeded",
            "exceeded your current quota": "quota_exceeded",
            "AI.Error.RateLimit": "rate_limit",
            "HTTP 429 Too Many Requests": "rate_limit",
            "RESOURCE_EXHAUSTED": "rate_limit",
            "usage limit reached": "rate_limit",
            '"POST /v1/messages" 429': "ownapi_429",
            "PoolExhaustedError": "ownapi_429",
            "Превышена квота запросов": "quota_exceeded",
            "исчерпан лимит": "quota_exceeded",
            "израсходованы бесплатные сообщения": "opencode_free_limit",
            "请求过多": "rate_limit",
        }
        for line, expected in cases.items():
            with self.subTest(line=line):
                self.assertEqual(limit_guard.detect_limit(line), expected)

    def test_normal_log_line_is_not_a_limit(self):
        self.assertIsNone(limit_guard.detect_limit("session updated successfully"))
        self.assertIsNone(limit_guard.detect_limit("GET /v1/models 200"))

    def test_extract_session_from_log_line(self):
        self.assertEqual(limit_guard.extract_session("sessionID=ses_abc123 done"), "ses_abc123")
        self.assertEqual(limit_guard.extract_session('{"session.id":"ses_xyz9"}'), "ses_xyz9")
        self.assertEqual(limit_guard.extract_session("nothing here"), "")


class ExitPoolOrderTests(unittest.TestCase):
    def _pool(self, config: dict, tmp: str) -> xngpad_egress.ExitPool:
        return xngpad_egress.ExitPool(config, Path(tmp))

    def test_build_entries_sorts_by_exit_order(self):
        config = {
            "warp_socks": "127.0.0.1:40000",
            "tor_socks": "127.0.0.1:9050",
            "use_tor": True,
            "proxies": ["http://10.0.0.2:8080"],
            "exit_order": ["warp", "tor", "proxies"],
        }
        with tempfile.TemporaryDirectory() as tmp:
            pool = self._pool(config, tmp)
            labels = [xngpad_egress.proxy_label(e) for e in pool._entries]
        self.assertEqual(labels[0], "warp")
        self.assertEqual(labels[1], "tor")
        self.assertEqual(len(labels), 3)

    def test_build_entries_reorders_when_order_changes(self):
        config = {
            "warp_socks": "127.0.0.1:40000",
            "tor_socks": "127.0.0.1:9050",
            "use_tor": True,
            "proxies": ["http://10.0.0.2:8080"],
            "exit_order": ["proxies", "tor", "warp"],
        }
        with tempfile.TemporaryDirectory() as tmp:
            pool = self._pool(config, tmp)
            labels = [xngpad_egress.proxy_label(e) for e in pool._entries]
        self.assertEqual(labels[-1], "warp")
        self.assertEqual(labels[-2], "tor")

    def test_rotate_prefers_warp_and_records_history(self):
        config = {
            "warp_socks": "127.0.0.1:40000",
            "warp_command": "warp-cli reconnect",
            "tor_socks": "127.0.0.1:9050",
            "use_tor": True,
            "proxies": ["http://10.0.0.2:8080"],
            "exit_order": ["warp", "tor", "proxies"],
            "warp_settle_seconds": 0,
        }
        with tempfile.TemporaryDirectory() as tmp:
            pool = self._pool(config, tmp)
            pool.current_ip = "1.1.1.1"
            pool.verify_ip = lambda *a, **k: "1.1.1.1"
            pool._wait_tor_ready = lambda *a, **k: False
            pool._run_entry_command = lambda entry: ""
            pool._wait_entry_ready = lambda entry: True
            pool._verify_retry = lambda **k: "2.2.2.2"
            with mock.patch.object(xngpad_egress.time, "sleep", lambda *_: None):
                result = pool.rotate()
            self.assertTrue(result["ok"], result)
            self.assertEqual(result["current"], "warp")
            self.assertEqual(pool.current_ip, "2.2.2.2")
            self.assertEqual(pool.rotate_count, 1)
            self.assertEqual(pool.rotate_history[-1]["exit"], "warp")
            self.assertEqual(pool.rotate_history[-1]["from"], "1.1.1.1")
            self.assertEqual(pool.rotate_history[-1]["to"], "2.2.2.2")

    def test_rotate_skips_unbootstrapped_tor(self):
        config = {
            "tor_socks": "127.0.0.1:9050",
            "use_tor": True,
            "warp_socks": "127.0.0.1:40000",
            "warp_command": "warp-cli reconnect",
            "exit_order": ["tor", "warp", "proxies"],
            "warp_settle_seconds": 0,
            "tor_wait_seconds": 0.0,
        }
        with tempfile.TemporaryDirectory() as tmp:
            pool = self._pool(config, tmp)
            pool.current_ip = "1.1.1.1"
            pool.verify_ip = lambda *a, **k: "1.1.1.1"
            pool.tor_bootstrap_percent = lambda: 45
            pool._run_entry_command = lambda entry: ""
            pool._wait_entry_ready = lambda entry: True
            pool._verify_retry = lambda **k: "3.3.3.3"
            with mock.patch.object(xngpad_egress.time, "sleep", lambda *_: None):
                result = pool.rotate()
            self.assertTrue(result["ok"], result)
            self.assertEqual(result["current"], "warp")
            self.assertEqual(pool.current_ip, "3.3.3.3")

    def test_status_includes_guard_and_rotation_info(self):
        config = {
            "warp_socks": "127.0.0.1:40000",
            "exit_order": ["warp", "tor", "proxies"],
        }
        with tempfile.TemporaryDirectory() as tmp:
            pool = self._pool(config, tmp)
            pool.last_rotate = 1700000000
            pool.rotate_history = [{"time": 1700000000, "from": "1.1.1.1", "to": "2.2.2.2", "exit": "warp"}]
            status = pool.status()
        self.assertIn("rotate_history", status)
        self.assertIn("tor_bootstrap", status)
        self.assertEqual(status["rotate_history"][-1]["exit"], "warp")


class GuardContinueTests(unittest.TestCase):
    def _guard(self, tmp: str, **extra) -> limit_guard.LimitGuard:
        config = {
            "listen_port": 18087,
            "opencode_cli": "opencode-cli.exe",
            "opencode_model": "xai/grok-4.6",
            "opencode_cwd": tmp,
            "guard_cooldown_seconds": 0,
            "guard_dedupe_seconds": 0,
            "max_continue_attempts": 3,
        }
        config.update(extra)
        return limit_guard.LimitGuard(None, config, Path(tmp))

    def test_continue_uses_same_model_and_hidden_window(self):
        completed = subprocess.CompletedProcess([], 0, stdout="ok", stderr="")
        with tempfile.TemporaryDirectory() as tmp:
            guard = self._guard(tmp)
            with mock.patch.object(limit_guard.subprocess, "run", return_value=completed) as run:
                guard._continue_session("ses_abc123")
            run.assert_called_once()
            args, kwargs = run.call_args
            cmd = args[0]
            self.assertEqual(cmd[:2], ["opencode-cli.exe", "run"])
            self.assertIn("--session", cmd)
            self.assertEqual(cmd[cmd.index("--session") + 1], "ses_abc123")
            self.assertIn("--auto", cmd)
            self.assertEqual(cmd[cmd.index("--model") + 1], "xai/grok-4.6")
            self.assertEqual(cmd[-1], "continue")
            self.assertEqual(kwargs["env"]["HTTPS_PROXY"], "http://127.0.0.1:18087")
            self.assertEqual(kwargs["env"]["NODE_USE_ENV_PROXY"], "1")
            flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
            self.assertTrue(kwargs["creationflags"] & flags)
            si = kwargs.get("startupinfo")
            if hasattr(subprocess, "STARTUPINFO"):
                self.assertIsNotNone(si)
                self.assertTrue(si.dwFlags & subprocess.STARTF_USESHOWWINDOW)
                self.assertEqual(si.wShowWindow, 0)
            self.assertEqual(guard.status()["model"], "xai/grok-4.6")

    def test_continue_stops_after_attempt_limit(self):
        completed = subprocess.CompletedProcess([], 0, stdout="ok", stderr="")
        with tempfile.TemporaryDirectory() as tmp:
            guard = self._guard(tmp, max_continue_attempts=1)
            with mock.patch.object(limit_guard.subprocess, "run", return_value=completed) as run:
                guard._continue_session("ses_abc123")
                guard._continue_session("ses_abc123")
            self.assertEqual(run.call_count, 1)
            events = guard.recent_events(10)
            self.assertTrue(any("attempt limit reached" in e["text"] for e in events))

    def test_continue_without_cli_is_skipped(self):
        with tempfile.TemporaryDirectory() as tmp:
            guard = self._guard(tmp, opencode_cli="")
            with mock.patch.object(limit_guard.subprocess, "run") as run:
                guard._continue_session("ses_abc123")
            run.assert_not_called()


class RotationPolicyTests(unittest.TestCase):
    def _pool(self, config: dict, tmp: str) -> xngpad_egress.ExitPool:
        return xngpad_egress.ExitPool(config, Path(tmp))

    def test_hourly_limit_blocks_rotation(self):
        config = {
            "warp_socks": "127.0.0.1:40000",
            "exit_order": ["warp"],
            "max_rotations_per_hour": 2,
        }
        with tempfile.TemporaryDirectory() as tmp:
            pool = self._pool(config, tmp)
            pool.current_ip = "1.1.1.1"
            now_ts = int(xngpad_egress.time.time())
            pool.rotate_history = [
                {"time": now_ts - 10, "from": "0.0.0.0", "to": "1.1.1.1", "exit": "warp"},
                {"time": now_ts - 5, "from": "1.1.1.1", "to": "2.2.2.2", "exit": "warp"},
            ]
            result = pool.rotate()
            self.assertFalse(result["ok"])
            self.assertIn("hourly", result["message"])
            self.assertEqual(pool.hourly_rotations(), 2)

    def test_preferred_exit_goes_first(self):
        config = {
            "warp_socks": "127.0.0.1:40000",
            "warp_command": "warp-cli reconnect",
            "tor_socks": "127.0.0.1:9050",
            "use_tor": True,
            "exit_order": ["warp", "tor"],
            "preferred_exit": "tor",
            "warp_settle_seconds": 0,
        }
        with tempfile.TemporaryDirectory() as tmp:
            pool = self._pool(config, tmp)
            pool.current_ip = "1.1.1.1"
            pool._wait_tor_ready = lambda *a, **k: True
            pool._run_entry_command = lambda entry: ""
            pool._wait_entry_ready = lambda entry: True
            pool._verify_retry = lambda **k: "3.3.3.3"
            with mock.patch.object(xngpad_egress.time, "sleep", lambda *_: None):
                result = pool.rotate()
            self.assertTrue(result["ok"], result)
            self.assertEqual(result["current"], "tor")
            self.assertEqual(pool.exit_stats().get("tor"), 1)

    def test_guard_passes_agent_and_model(self):
        config = {
            "listen_port": 41987,
            "opencode_cli": "opencode-cli.exe",
            "opencode_model": "x/y",
            "opencode_agent": "build",
            "guard_cooldown_seconds": 0,
        }
        with tempfile.TemporaryDirectory() as tmp:
            guard = limit_guard.LimitGuard(None, config, Path(tmp))
            captured = {}

            def fake_run(args, **kwargs):
                captured["args"] = args
                captured["kwargs"] = kwargs
                return subprocess.CompletedProcess(args, 0, "ok", "")

            with mock.patch.object(limit_guard.subprocess, "run", fake_run):
                guard._continue_session("ses_abc123")
            self.assertEqual(captured["args"], ["opencode-cli.exe", "run", "--session", "ses_abc123",
                                                "--auto", "--model", "x/y", "--agent", "build", "continue"])
            self.assertEqual(captured["kwargs"]["env"]["HTTP_PROXY"], "http://127.0.0.1:41987")


if __name__ == "__main__":
    unittest.main()
