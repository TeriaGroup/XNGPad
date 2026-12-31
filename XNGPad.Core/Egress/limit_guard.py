#!/usr/bin/env python3
"""Limit detection and automatic recovery for the XNGPad egress sidecar.

The guard tails the OpenCode log and the OwnApi bridge log.  When a provider
limit shows up it rotates the exit through the local proxy and, for OpenCode
sessions, optionally sends a ``continue`` command to the same session with the
rotated exit.  Every action is recorded in an in-memory event list exposed by
the sidecar control API.
"""
from __future__ import annotations

import collections
import json
import logging
import os
import re
import subprocess
import threading
import time
from pathlib import Path

LOG = logging.getLogger("xngpad-egress")

LIMIT_PATTERNS = [
    ("opencode_free_limit", re.compile(
        r"Free usage limit reached|provider\.free-limit|free[ _-]?limit|"
        r"бесплатн\w* (?:лимит|сообщени)|израсходованы бесплатные|"
        r"免费.*(?:限制|上限)|無料.*制限", re.I)),
    ("quota_exceeded", re.compile(
        r"QuotaExceeded|quota[ _-]?exceeded|insufficient[ _-]?quota|exceeded your current quota|"
        r"превышен[а-я]* (?:квота|лимит)|исчерпан[а-я]* (?:квота|лимит)|额度|配额", re.I)),
    ("rate_limit", re.compile(
        r"AI\.Error\.RateLimit|rate[ _-]?limit|too many requests|RESOURCE_EXHAUSTED|"
        r"usage limit|limit reached|请求过多|频率限制", re.I)),
    ("ownapi_429", re.compile(r'"(?:POST|GET) /v1/[^"]*" 429|PoolExhaustedError|REQUEST_QUEUE_TIMEOUT', re.I)),
]

SESSION_RE = re.compile(r"""["']?(?:sessionID|session[.]id|sessionId|session)["']?\s*[=:]\s*["']?(ses_[A-Za-z0-9]+)""")


def detect_limit(line: str) -> str | None:
    """Return the limit kind for a log line, or None."""
    for kind, pattern in LIMIT_PATTERNS:
        if pattern.search(line):
            return kind
    return None


def extract_session(line: str) -> str:
    match = SESSION_RE.search(line)
    return match.group(1) if match else ""


class LimitGuard:
    def __init__(self, pool, config: dict, data_dir: Path):
        self.pool = pool
        self.config = config
        self.data_dir = Path(data_dir)
        self.data_dir.mkdir(parents=True, exist_ok=True)

        self.watch = [Path(str(p)) for p in (config.get("watch_logs") or []) if str(p).strip()]
        self.offsets: dict[str, int] = {}
        self._initialized = False

        self.auto_rotate = bool(config.get("auto_rotate", True))
        self.auto_continue = bool(config.get("auto_continue", True))
        self.cooldown_seconds = float(config.get("guard_cooldown_seconds", 60))
        self.poll_seconds = float(config.get("guard_poll_seconds", 5))
        self.max_continue_attempts = int(config.get("max_continue_attempts", 3))
        self.continue_window = float(config.get("continue_window_seconds", 900))
        self.continue_timeout = float(config.get("continue_timeout_seconds", 240))
        self.cli = str(config.get("opencode_cli") or "").strip()
        self.cwd = str(config.get("opencode_cwd") or "").strip()
        self.model = str(config.get("opencode_model") or "").strip()
        self.agent = str(config.get("opencode_agent") or "").strip()
        self.dedupe_seconds = float(config.get("guard_dedupe_seconds", 20))
        self._recent_signals: dict[str, float] = {}

        self.events: collections.deque = collections.deque(maxlen=80)
        self._continue_attempts: dict[str, list[float]] = collections.defaultdict(list)
        self._lock = threading.RLock()
        self._handle_lock = threading.Lock()
        self._last_handle = 0.0
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        self._load_events()

    # -- persistence ---------------------------------------------------
    def _events_path(self) -> Path:
        return self.data_dir / "guard_events.json"

    def _load_events(self) -> None:
        try:
            if self._events_path().is_file():
                data = json.loads(self._events_path().read_text(encoding="utf-8"))
                cutoff = time.time() - 24 * 3600
                for item in data[-80:]:
                    if not isinstance(item, dict) or not item.get("text"):
                        continue
                    text = str(item.get("text") or "")
                    # Drop known stale errors from older builds and events
                    # older than a day so the card shows current state.
                    if "Unrecognized flag: --prompt" in text:
                        continue
                    if int(item.get("time") or 0) < cutoff:
                        continue
                    self.events.append(item)
        except Exception:
            LOG.debug("failed to load guard events", exc_info=True)

    def clear_events(self) -> None:
        with self._lock:
            self.events.clear()
        self._save_events()

    def _save_events(self) -> None:
        try:
            with self._lock:
                payload = list(self.events)
            tmp = self._events_path().with_suffix(".tmp")
            tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
            os.replace(tmp, self._events_path())
        except Exception:
            LOG.debug("failed to save guard events", exc_info=True)

    # -- lifecycle -----------------------------------------------------
    def start(self) -> None:
        if self._thread and self._thread.is_alive():
            return
        self._stop.clear()
        self._thread = threading.Thread(target=self._loop, daemon=True, name="guard")
        self._thread.start()
        LOG.info("guard watching %s log(s): auto_rotate=%s auto_continue=%s",
                 len(self.watch), self.auto_rotate, self.auto_continue)

    def stop(self) -> None:
        self._stop.set()

    def _loop(self) -> None:
        while not self._stop.wait(self.poll_seconds):
            try:
                self.poll_once()
            except Exception:
                LOG.warning("guard poll failed", exc_info=True)

    # -- log tailing ---------------------------------------------------
    def poll_once(self) -> None:
        now = time.time()
        for path in self.watch:
            key = str(path)
            try:
                if not path.is_file():
                    continue
                size = path.stat().st_size
                if not self._initialized:
                    # Do not replay historical limits present before start.
                    with self._lock:
                        self.offsets[key] = size
                    continue
                offset = self.offsets.get(key, 0)
                if size < offset:
                    offset = 0
                if size == offset:
                    continue
                with path.open("rb") as handle:
                    handle.seek(offset)
                    chunk = handle.read(512 * 1024)
                if not chunk:
                    continue
                cut = chunk.rfind(b"\n")
                if cut < 0:
                    continue
                consumed = chunk[: cut + 1]
                with self._lock:
                    self.offsets[key] = offset + len(consumed)
                for raw in consumed.decode("utf-8", "replace").splitlines():
                    line = raw.strip()
                    if not line:
                        continue
                    kind = detect_limit(line)
                    if not kind:
                        continue
                    event = {
                        "kind": kind,
                        "source": path.name,
                        "session": extract_session(line),
                        "line": line[:400],
                    }
                    self._on_limit(event, now)
            except Exception:
                LOG.debug("guard failed to read %s", path, exc_info=True)
        self._initialized = True

    # -- handling ------------------------------------------------------
    def _on_limit(self, event: dict, now: float) -> None:
        with self._handle_lock:
            if now - self._last_handle < self.cooldown_seconds:
                LOG.info("limit signal %s ignored (cooldown)", event["kind"])
                return
            signature = f"{event['kind']}|{event.get('session', '')}|{event.get('source', '')}"
            if now - self._recent_signals.get(signature, 0.0) < self.dedupe_seconds:
                LOG.info("limit signal %s ignored (duplicate)", event["kind"])
                return
            self._last_handle = now
            self._recent_signals[signature] = now
            if len(self._recent_signals) > 64:
                cutoff = now - self.continue_window
                self._recent_signals = {k: v for k, v in self._recent_signals.items() if v >= cutoff}
        self._record("limit", f"{event['kind']} in {event['source']}",
                     session=event.get("session", ""))
        LOG.warning("limit detected: %s in %s (session %s)",
                    event["kind"], event["source"], event.get("session") or "-")
        if self.auto_rotate:
            threading.Thread(target=self._rotate_and_resume, args=(event,), daemon=True,
                             name="guard-rotate").start()

    def _rotate_and_resume(self, event: dict) -> None:
        try:
            result = self.pool.rotate()
        except Exception as exc:  # pragma: no cover - defensive
            LOG.exception("rotation failed")
            self._record("error", f"rotate failed: {exc}")
            return
        if result.get("ok"):
            self._record("rotate", f"exit {result.get('current')} -> {result.get('current_ip')}")
        else:
            self._record("error", f"rotate failed: {result.get('message') or 'no exit'}")
            return
        session = event.get("session") or ""
        if not session or not self.auto_continue:
            return
        if event.get("source") != "opencode.log":
            # OwnApi 429 is handled by its own profile pool; nothing to resume.
            return
        self._continue_session(session)

    def _continue_session(self, session: str) -> None:
        if not self.cli:
            self._record("info", "continue skipped: opencode CLI not configured", session=session)
            return
        now = time.time()
        attempts = [t for t in self._continue_attempts[session] if now - t < self.continue_window]
        if len(attempts) >= self.max_continue_attempts:
            self._continue_attempts[session] = attempts
            self._record("info", "continue paused: attempt limit reached", session=session)
            return
        attempts.append(now)
        self._continue_attempts[session] = attempts

        port = int(self.config.get("listen_port") or 41987)
        proxy = f"http://127.0.0.1:{port}"
        env = os.environ.copy()
        env["HTTP_PROXY"] = proxy
        env["HTTPS_PROXY"] = proxy
        env["ALL_PROXY"] = proxy
        env["http_proxy"] = proxy
        env["https_proxy"] = proxy
        env["no_proxy"] = "localhost,127.0.0.1,::1"
        env["NO_PROXY"] = "localhost,127.0.0.1,::1"
        env["NODE_USE_ENV_PROXY"] = "1"
        args = [self.cli, "run", "--session", session, "--auto"]
        if self.model:
            args += ["--model", self.model]
        if self.agent:
            args += ["--agent", self.agent]
        args.append("continue")
        self._record("continue", "sending continue to session" + (f" ({self.model})" if self.model else ""),
                     session=session)
        try:
            flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
            si = None
            if hasattr(subprocess, "STARTUPINFO"):
                si = subprocess.STARTUPINFO()
                si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                si.wShowWindow = 0
            proc = subprocess.run(
                args,
                cwd=self.cwd or None,
                env=env,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=self.continue_timeout,
                creationflags=flags,
                startupinfo=si,
            )
            if proc.returncode == 0:
                self._record("continue", "continue accepted", session=session)
            else:
                tail = (proc.stderr or proc.stdout or "").strip().splitlines()
                detail = tail[-1][:200] if tail else f"exit {proc.returncode}"
                self._record("error", f"continue failed: {detail}", session=session)
        except subprocess.TimeoutExpired:
            self._record("info", "continue still running after timeout", session=session)
        except Exception as exc:
            self._record("error", f"continue failed: {exc}", session=session)

    # -- reporting -----------------------------------------------------
    def _record(self, kind: str, text: str, session: str = "") -> None:
        entry = {"time": int(time.time()), "kind": kind, "text": text}
        if session:
            entry["session"] = session
        with self._lock:
            self.events.append(entry)
        LOG.info("guard: %s %s %s", kind, text, session)
        self._save_events()

    def recent_events(self, limit: int = 20) -> list[dict]:
        with self._lock:
            return list(self.events)[-limit:]

    def status(self, rotate_count: int = 0) -> dict:
        with self._lock:
            events = list(self.events)
        return {
            "auto_rotate": self.auto_rotate,
            "auto_continue": self.auto_continue,
            "watching": len(self.watch),
            "cli": bool(self.cli),
            "model": self.model,
            "agent": self.agent,
            "session_attempts": {k: len(v) for k, v in self._continue_attempts.items()},
            "events_total": len(events),
            "last_event": events[-1] if events else None,
        }
