#!/usr/bin/env python3
"""XNGPad Egress sidecar.

Local HTTP proxy with a swappable upstream exit.  It is intentionally
standard-library only: XNGPad starts it with the managed Python 3.12 runtime.

Traffic from OpenCode and OwnApi is pointed at ``127.0.0.1:<listen_port>``.
The sidecar opens a tunnel to the currently selected exit (direct, a custom
SOCKS5/HTTP proxy, Tor or an optional WARP reconnect hook).  A small loopback
control API exposes status, manual rotation and proxy-list refresh.
"""
from __future__ import annotations

import argparse
import base64
import ipaddress
import json
import logging
import os
import re
import select
import socket
import socketserver
import struct
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

try:
    from limit_guard import LimitGuard
except Exception:  # pragma: no cover - guard is optional if script copied alone
    LimitGuard = None  # type: ignore[assignment]

LOG = logging.getLogger("xngpad-egress")

SCHEMES = {
    "socks5": "socks5",
    "socks5h": "socks5",
    "socks": "socks5",
    "http": "http",
    "https": "http",
}

# Python's socket module does not expose IP_UNICAST_IF on Windows, but the
# Winsock option number is 31 and expects the interface index in network byte
# order.  It forces outbound sockets onto the phone adapter even when another
# interface owns the default route.
IP_UNICAST_IF_OPT = getattr(socket, "IP_UNICAST_IF", 31)


def now() -> int:
    return int(time.time())


# ---------------------------------------------------------------------------
# Proxy list parsing
# ---------------------------------------------------------------------------

def parse_proxy_item(item: str, default_scheme: str = "socks5") -> dict | None:
    """Parse one proxy in the usual paid/free list formats.

    Supported: host:port, host:port:user:password, user:password@host:port,
    user:password:host:port, scheme://[user:pass@]host:port, [ipv6]:port.
    Returns a dict or None.
    """
    clean = (item or "").strip().strip("/")
    if not clean or clean.startswith("#"):
        return None
    scheme = ""
    head, sep, rest = clean.partition("://")
    if sep:
        scheme = SCHEMES.get(head.lower(), "")
        if not scheme:
            return None
        clean = rest.strip("/")
    user = password = ""
    if "@" in clean:
        creds, _, clean = clean.rpartition("@")
        user, _, password = creds.partition(":")
    if clean.startswith("["):
        host, _, port_s = clean[1:].partition("]")
        port_s = port_s.lstrip(":")
        ipv6 = True
    else:
        parts = clean.split(":")
        ipv6 = False
        if len(parts) == 1:
            return None
        if len(parts) == 2:
            host, port_s = parts
        elif len(parts) == 3:
            # host:port:user (rare) - treat as invalid unless port-like
            return None
        elif len(parts) == 4:
            if parts[1].isdigit() and parts[3].isdigit():
                host, port_s, user, password = parts
            elif parts[0].isdigit() and parts[2].isdigit():
                user, password, host, port_s = parts
            else:
                return None
        else:
            # Bare IPv6 with port last
            host, _, port_s = clean.rpartition(":")
            ipv6 = ":" in host
        if not ipv6 and "." not in host and not re.fullmatch(r"[A-Za-z0-9.-]+", host or ""):
            return None
    host = (host or "").strip()
    if not host or not port_s.isdigit():
        return None
    port = int(port_s)
    if not 0 < port < 65536:
        return None
    return {
        "kind": "proxy",
        "host": host,
        "port": port,
        "user": user or "",
        "password": password or "",
        "scheme": scheme or default_scheme,
    }


def proxy_label(entry: dict | None) -> str:
    if not entry or entry.get("kind") == "direct":
        return "direct"
    if entry.get("kind") == "warp":
        return "warp"
    if entry.get("label") in ("warp", "tor", "phone"):
        return str(entry["label"])
    host = entry.get("host", "?")
    label_host = f"[{host}]" if ":" in host else host
    return f"{entry.get('scheme', 'socks5')}://{label_host}:{entry.get('port', 0)}"


# ---------------------------------------------------------------------------
# Upstream tunnel helpers
# ---------------------------------------------------------------------------

def _recv_exact(sock: socket.socket, size: int) -> bytes:
    buf = b""
    while len(buf) < size:
        chunk = sock.recv(size - len(buf))
        if not chunk:
            raise ConnectionError("upstream closed connection")
        buf += chunk
    return buf


def _read_until(sock: socket.socket, marker: bytes, limit: int = 65536) -> bytes:
    buf = b""
    while marker not in buf:
        chunk = sock.recv(4096)
        if not chunk:
            raise ConnectionError("upstream closed connection")
        buf += chunk
        if len(buf) > limit:
            raise ConnectionError("upstream response too large")
    return buf


def open_http_tunnel(dest_host: str, dest_port: int, entry: dict, timeout: float) -> socket.socket:
    s = socket.create_connection((entry["host"], entry["port"]), timeout=timeout)
    try:
        auth = ""
        if entry.get("user"):
            token = base64.b64encode(
                f"{entry['user']}:{entry.get('password', '')}".encode("utf-8")
            ).decode("ascii")
            auth = f"Proxy-Authorization: Basic {token}\r\n"
        target = f"[{dest_host}]:{dest_port}" if ":" in dest_host else f"{dest_host}:{dest_port}"
        request = (
            f"CONNECT {target} HTTP/1.1\r\n"
            f"Host: {target}\r\n"
            f"{auth}"
            "Proxy-Connection: Keep-Alive\r\n\r\n"
        )
        s.sendall(request.encode("latin-1"))
        response = _read_until(s, b"\r\n\r\n")
        status = response.split(b"\r\n", 1)[0].decode("latin-1", "replace")
        if " 200 " not in status:
            raise ConnectionError(f"HTTP proxy rejected CONNECT: {status}")
        return s
    except Exception:
        try:
            s.close()
        except Exception:
            pass
        raise


def open_socks5_tunnel(dest_host: str, dest_port: int, entry: dict, timeout: float) -> socket.socket:
    s = socket.create_connection((entry["host"], entry["port"]), timeout=timeout)
    try:
        user = entry.get("user", "")
        password = entry.get("password", "")
        methods = b"\x00\x02" if user else b"\x00"
        s.sendall(b"\x05" + bytes([len(methods)]) + methods)
        reply = _recv_exact(s, 2)
        if reply[0] != 5:
            raise ConnectionError("not a SOCKS5 proxy")
        method = reply[1]
        if method == 0x02:
            u = user.encode("utf-8")
            p = password.encode("utf-8")
            if len(u) > 255 or len(p) > 255:
                raise ConnectionError("SOCKS5 credentials too long")
            s.sendall(b"\x01" + bytes([len(u)]) + u + bytes([len(p)]) + p)
            auth_reply = _recv_exact(s, 2)
            if auth_reply[1] != 0:
                raise ConnectionError("SOCKS5 authentication failed")
        elif method != 0x00:
            raise ConnectionError(f"SOCKS5 method not supported: {method}")
        try:
            ip = ipaddress.ip_address(dest_host)
            if ip.version == 4:
                addr = b"\x01" + ip.packed
            else:
                addr = b"\x04" + ip.packed
        except ValueError:
            host_bytes = dest_host.encode("idna")
            if len(host_bytes) > 255:
                raise ConnectionError("destination host too long")
            addr = b"\x03" + bytes([len(host_bytes)]) + host_bytes
        s.sendall(b"\x05\x01\x00" + addr + struct.pack("!H", int(dest_port)))
        head = _recv_exact(s, 4)
        if head[0] != 5:
            raise ConnectionError("bad SOCKS5 reply")
        if head[1] != 0:
            raise ConnectionError(f"SOCKS5 connect failed: {head[1]}")
        atyp = head[3]
        if atyp == 1:
            _recv_exact(s, 4 + 2)
        elif atyp == 4:
            _recv_exact(s, 16 + 2)
        elif atyp == 3:
            length = _recv_exact(s, 1)[0]
            _recv_exact(s, length + 2)
        else:
            raise ConnectionError("bad SOCKS5 address type")
        return s
    except Exception:
        try:
            s.close()
        except Exception:
            pass
        raise


def open_phone_socket(local_ip: str, dest_host: str, dest_port: int,
                      timeout: float, if_index: int = 0) -> socket.socket:
    """Open a TCP connection through the USB-tethered phone interface.

    Binding the source address (and, on Windows, IP_UNICAST_IF) keeps this
    socket on the phone adapter even if the host default route is elsewhere.
    """
    infos = socket.getaddrinfo(dest_host, int(dest_port), socket.AF_INET, socket.SOCK_STREAM)
    last_exc: Exception | None = None
    for family, socktype, proto, _, sockaddr in infos:
        s = socket.socket(family, socktype, proto)
        try:
            if if_index:
                try:
                    s.setsockopt(socket.IPPROTO_IP, IP_UNICAST_IF_OPT,
                                 struct.pack("!I", int(if_index)))
                except OSError:
                    pass
            s.bind((local_ip, 0))
            s.settimeout(timeout)
            s.connect(sockaddr)
            return s
        except Exception as exc:
            last_exc = exc
            try:
                s.close()
            except Exception:
                pass
    raise last_exc or OSError("phone exit connect failed")


def open_via_exit(entry: dict | None, dest_host: str, dest_port: int, timeout: float = 12.0) -> socket.socket:
    if not entry or entry.get("kind") in ("direct", "warp"):
        return socket.create_connection((dest_host, int(dest_port)), timeout=timeout)
    if entry.get("kind") == "phone":
        return open_phone_socket(str(entry.get("local_ip") or ""), dest_host, dest_port,
                                 timeout, int(entry.get("if_index") or 0))
    scheme = entry.get("scheme", "socks5")
    if scheme == "http":
        return open_http_tunnel(dest_host, dest_port, entry, timeout)
    return open_socks5_tunnel(dest_host, dest_port, entry, timeout)


# ---------------------------------------------------------------------------
# State / exit pool
# ---------------------------------------------------------------------------

class ExitPool:
    def __init__(self, config: dict, data_dir: Path):
        self.config = config
        self.data_dir = data_dir
        self.data_dir.mkdir(parents=True, exist_ok=True)
        self._lock = threading.RLock()
        self._rotate_lock = threading.Lock()
        self._active: set[socket.socket] = set()
        self.blacklist: set[str] = set()
        self.used_ips: list[str] = []
        self.index = -1
        self.current: dict | None = {"kind": "direct"}
        self.current_ip = ""
        self.rotate_count = 0
        self.last_rotate = 0
        self.last_verify = 0
        self.rotate_history: list[dict] = []
        self._rotate_times: list[float] = []
        self.phone_tx = 0
        self.phone_rx = 0
        self.phone_day = time.strftime("%Y-%m-%d")
        self._phone_last_save = 0.0
        self._phone_limit_warned = False
        self._phone_limit_rotate_started = False
        self.list_proxies: list[dict] = []
        self._load_state()
        self._entries = self._build_entries()

    # -- state ---------------------------------------------------------
    def _state_path(self) -> Path:
        return self.data_dir / "state.json"

    def _load_state(self) -> None:
        try:
            if self._state_path().is_file():
                data = json.loads(self._state_path().read_text(encoding="utf-8"))
                self.blacklist = set(data.get("blacklist") or [])
                self.used_ips = list(data.get("used_ips") or [])
                self.current_ip = str(data.get("current_ip") or "")
                self.rotate_count = int(data.get("rotate_count") or 0)
                self.last_rotate = int(data.get("last_rotate") or 0)
                self.last_verify = int(data.get("last_verify") or 0)
                self.rotate_history = list(data.get("rotate_history") or [])[-20:]
                today = time.strftime("%Y-%m-%d")
                if str(data.get("phone_day") or "") == today:
                    self.phone_day = today
                    self.phone_tx = max(0, int(data.get("phone_tx") or 0))
                    self.phone_rx = max(0, int(data.get("phone_rx") or 0))
        except Exception:
            pass

    def _save_state(self) -> None:
        try:
            payload = {
                "blacklist": sorted(self.blacklist),
                "used_ips": self.used_ips[-200:],
                "current_ip": self.current_ip,
                "current": proxy_label(self.current),
                "rotate_count": self.rotate_count,
                "last_rotate": self.last_rotate,
                "last_verify": self.last_verify,
                "rotate_history": self.rotate_history[-20:],
                "phone_day": self.phone_day,
                "phone_tx": self.phone_tx,
                "phone_rx": self.phone_rx,
            }
            tmp = self._state_path().with_suffix(".tmp")
            tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
            os.replace(tmp, self._state_path())
        except Exception:
            LOG.debug("failed to save state", exc_info=True)

    # -- phone traffic accounting -------------------------------------
    def _reset_phone_day_locked(self) -> None:
        today = time.strftime("%Y-%m-%d")
        if self.phone_day != today:
            self.phone_day = today
            self.phone_tx = 0
            self.phone_rx = 0
            self._phone_limit_warned = False
            self._phone_limit_rotate_started = False

    def add_phone_traffic(self, tx: int = 0, rx: int = 0) -> None:
        if tx <= 0 and rx <= 0:
            return
        start_limit_rotation = False
        with self._lock:
            self._reset_phone_day_locked()
            self.phone_tx += max(0, int(tx))
            self.phone_rx += max(0, int(rx))
            now = time.time()
            if now - self._phone_last_save >= 5.0:
                self._phone_last_save = now
                self._save_state()
            status = self.phone_traffic_status()
            if (status["warn"] or status["exceeded"]) and not self._phone_limit_warned:
                self._phone_limit_warned = True
                LOG.warning("phone daily traffic %s: %s/%s bytes (%s%%)",
                            "limit exceeded" if status["exceeded"] else "approaching limit",
                            status["total"], status["limit_bytes"], status["percent"])
            if (status["exceeded"] and not self._phone_limit_rotate_started
                    and self.config.get("auto_rotate", True)):
                self._phone_limit_rotate_started = True
                start_limit_rotation = True
        if start_limit_rotation:
            threading.Thread(target=self._rotate_after_phone_limit,
                             name="phone-limit-rotate", daemon=True).start()

    def _rotate_after_phone_limit(self) -> None:
        try:
            result = self.rotate()
            LOG.info("phone traffic limit rotation: %s", result.get("current") or result.get("message"))
        except Exception:
            LOG.debug("phone traffic limit rotation failed", exc_info=True)

    def _phone_limit_exceeded(self) -> bool:
        return bool(self.phone_traffic_status().get("exceeded"))

    def phone_traffic_status(self) -> dict:
        with self._lock:
            self._reset_phone_day_locked()
            phone_cfg = self.config.get("phone") or {}
            limit = 0
            if isinstance(phone_cfg, dict):
                try:
                    limit = max(0, int(phone_cfg.get("limit_bytes") or 0))
                except (TypeError, ValueError):
                    limit = 0
            total = self.phone_tx + self.phone_rx
            percent = int(total * 100 / limit) if limit > 0 else 0
            warn_percent = 80
            if isinstance(phone_cfg, dict):
                try:
                    warn_percent = int(phone_cfg.get("warn_percent") or 80)
                except (TypeError, ValueError):
                    warn_percent = 80
            warn = limit > 0 and total * 100 >= limit * warn_percent and total < limit
            exceeded = limit > 0 and total >= limit
            return {
                "day": self.phone_day,
                "tx": self.phone_tx,
                "rx": self.phone_rx,
                "total": total,
                "limit_bytes": limit,
                "percent": percent,
                "warn": warn,
                "exceeded": exceeded,
                "blocked": exceeded,
            }

    # -- entries -------------------------------------------------------
    def _build_entries(self) -> list[dict]:
        default_scheme = str(self.config.get("default_proxy_scheme") or "socks5").lower()
        entries: list[dict] = []
        seen: set[str] = set()

        def add(entry: dict | None) -> None:
            if not entry:
                return
            label = proxy_label(entry)
            if label in seen:
                return
            seen.add(label)
            entries.append(entry)

        # Mobile phone exit first when enabled: USB tethering + ADB airplane
        # toggle gives a fresh carrier IP without touching host routes.
        phone = self.config.get("phone") or {}
        if isinstance(phone, dict) and phone.get("enabled") and phone.get("local_ip"):
            add({
                "kind": "phone",
                "label": "phone",
                "local_ip": str(phone.get("local_ip") or "").strip(),
                "if_index": int(phone.get("if_index") or 0),
                "adb_path": str(phone.get("adb_path") or "").strip(),
                "serial": str(phone.get("serial") or "").strip(),
                "offline_seconds": float(phone.get("offline_seconds") or 5),
                "online_timeout": float(phone.get("online_timeout") or 45),
                "airplane_toggle": bool(phone.get("airplane_toggle", True)),
            })

        warp_socks = str(self.config.get("warp_socks") or "").strip()
        warp_command = str(self.config.get("warp_command") or "").strip()
        if warp_socks:
            # WARP in local proxy mode: the system route stays untouched and
            # only traffic sent to this SOCKS5 endpoint goes through WARP.
            host, port = _split_host_port(warp_socks)
            warp_entry = {"kind": "proxy", "host": host, "port": port, "user": "",
                          "password": "", "scheme": "socks5", "label": "warp"}
            if warp_command:
                warp_entry["command"] = warp_command
            add(warp_entry)
        elif warp_command:
            add({"kind": "warp", "label": "warp", "command": warp_command})

        tor_socks = str(self.config.get("tor_socks") or "").strip()
        if tor_socks and self.config.get("use_tor", True):
            host, port = _split_host_port(tor_socks)
            add({"kind": "proxy", "host": host, "port": port, "user": "", "password": "",
                 "scheme": "socks5", "label": "tor"})

        for raw in self.config.get("proxies") or []:
            add(parse_proxy_item(str(raw), default_scheme))
        for entry in self.list_proxies:
            add(entry)

        # Configurable exit priority: "phone", "warp", "tor", "proxies".
        order = self.config.get("exit_order")
        if isinstance(order, list) and order:
            rank: dict[str, int] = {}
            for i, name in enumerate(order):
                token = str(name or "").strip().lower()
                if token in ("proxy", "proxies"):
                    token = "proxies"
                if token and token not in rank:
                    rank[token] = i

            def sort_key(entry: dict) -> int:
                label = proxy_label(entry)
                if label == "phone":
                    key = "phone"
                elif label == "warp":
                    key = "warp"
                elif label == "tor":
                    key = "tor"
                else:
                    key = "proxies"
                return rank.get(key, len(rank) + 1)

            entries.sort(key=sort_key)
        return entries

    def entries(self) -> list[dict]:
        with self._lock:
            return list(self._entries)

    def refresh(self) -> dict:
        urls = self.config.get("proxy_list_urls") or []
        default_scheme = str(self.config.get("default_proxy_scheme") or "socks5").lower()
        fetched: list[dict] = []
        errors: list[str] = []
        seen = {proxy_label(e) for e in self._entries}
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        for item in urls:
            if isinstance(item, dict):
                url = str(item.get("url") or "")
                scheme = str(item.get("scheme") or "").lower()
            else:
                url = str(item)
                scheme = ""
            if not url:
                continue
            if not scheme:
                low = url.lower()
                if "socks5" in low or "socks" in low:
                    scheme = "socks5"
                elif "http" in low:
                    scheme = "http"
                else:
                    scheme = default_scheme
            if scheme not in SCHEMES:
                continue
            try:
                req = urllib.request.Request(url, headers={"User-Agent": "XNGPad-Egress/1.0"})
                with opener.open(req, timeout=12) as resp:
                    text = resp.read(512 * 1024).decode("utf-8", "replace")
                count = 0
                parsed: list[dict] = []
                stripped = text.lstrip()
                if stripped.startswith("{") or stripped.startswith("["):
                    # JSON APIs such as proxylist.geonode.com.
                    try:
                        payload = json.loads(stripped)
                        rows = payload.get("data") if isinstance(payload, dict) else payload
                        for row in rows or []:
                            if not isinstance(row, dict):
                                continue
                            host = str(row.get("ip") or row.get("host") or "").strip()
                            port_raw = str(row.get("port") or "").strip()
                            proto = row.get("protocols") or row.get("protocol") or []
                            if isinstance(proto, list):
                                proto = proto[0] if proto else ""
                            row_scheme = SCHEMES.get(str(proto or scheme).lower().split(",")[0], scheme)
                            if host and port_raw.isdigit():
                                parsed.append(parse_proxy_item(f"{row_scheme}://{host}:{port_raw}", row_scheme) or {})
                    except Exception as exc:
                        errors.append(f"{url}: {exc}")
                        LOG.warning("proxy JSON parse failed: %s (%s)", url, exc)
                else:
                    for line in text.splitlines():
                        line = line.strip()
                        if not line or line.startswith("#"):
                            continue
                        entry = parse_proxy_item(line, scheme)
                        if entry:
                            entry["scheme"] = scheme
                            parsed.append(entry)
                for entry in parsed:
                    if not entry:
                        continue
                    label = proxy_label(entry)
                    if label in seen:
                        continue
                    seen.add(label)
                    fetched.append(entry)
                    count += 1
                    if len(fetched) >= 2000:
                        break
                LOG.info("fetched %s proxies from %s", count, url)
            except Exception as exc:
                errors.append(f"{url}: {exc}")
                LOG.warning("proxy list fetch failed: %s (%s)", url, exc)
            if len(fetched) >= 2000:
                break
        with self._lock:
            self.list_proxies = fetched
            self._entries = self._build_entries()
            result = {"ok": bool(fetched) or not errors, "added": len(fetched),
                      "total": len(self._entries), "errors": errors[:5]}
            self._save_state()
        return result

    # -- entry preparation ---------------------------------------------
    def _entry_reachable(self, entry: dict | None) -> bool:
        if not entry:
            return False
        if entry.get("kind") == "proxy":
            try:
                with socket.create_connection((entry.get("host", ""), int(entry.get("port", 0))), timeout=1.5):
                    return True
            except Exception:
                return False
        return False

    def _run_entry_command(self, entry: dict) -> str:
        command = str(entry.get("command") or "").strip()
        if not command:
            return ""
        try:
            LOG.info("running exit command for %s", proxy_label(entry))
            proc = subprocess.run(command, shell=True, timeout=90,
                                  stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                  creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            if proc.returncode != 0:
                return f"command exit {proc.returncode}"
            return ""
        except Exception as exc:
            return f"command: {exc}"

    def _wait_entry_ready(self, entry: dict, timeout: float = 25.0) -> bool:
        if entry.get("kind") != "proxy":
            return True
        host = str(entry.get("host") or "")
        port = int(entry.get("port") or 0)
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self._entry_reachable(entry):
                return True
            time.sleep(0.5)
        return self._entry_reachable(entry)

    def prepare_entry(self, entry: dict | None, force: bool = False) -> None:
        """Make sure the configured exit is usable before sending traffic."""
        if not entry or not entry.get("command"):
            return
        if not force and self._entry_reachable(entry):
            return
        error = self._run_entry_command(entry)
        if error:
            LOG.warning("exit %s not prepared: %s", proxy_label(entry), error)
            return
        self._wait_entry_ready(entry)

    def _adb(self, entry: dict, args: list[str], timeout: float = 30) -> None:
        adb = str(entry.get("adb_path") or "adb").strip()
        serial = str(entry.get("serial") or "").strip()
        cmd = [adb] + (["-s", serial] if serial else []) + args
        LOG.info("phone adb: %s", " ".join(args))
        subprocess.run(cmd, timeout=timeout, stdout=subprocess.DEVNULL,
                       stderr=subprocess.DEVNULL,
                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))

    def _phone_ready(self, entry: dict) -> bool:
        try:
            s = open_phone_socket(str(entry.get("local_ip") or ""), "1.1.1.1", 80,
                                  timeout=4, if_index=int(entry.get("if_index") or 0))
            s.close()
            return True
        except Exception:
            return False

    def _rotate_phone(self, entry: dict) -> str:
        """Toggle phone airplane mode so the carrier assigns a new mobile IP."""
        if not entry.get("airplane_toggle", True):
            return ""
        adb = str(entry.get("adb_path") or "").strip()
        if not adb:
            return "adb path is not configured"
        offline = float(entry.get("offline_seconds") or 5)
        online_timeout = float(entry.get("online_timeout") or 45)
        try:
            self._adb(entry, ["shell", "cmd", "connectivity", "airplane-mode", "enable"])
        except Exception as exc:
            return f"airplane enable: {exc}"
        try:
            time.sleep(offline)
        finally:
            try:
                self._adb(entry, ["shell", "cmd", "connectivity", "airplane-mode", "disable"])
            except Exception as exc:
                LOG.warning("phone airplane disable failed: %s", exc)
        deadline = time.time() + online_timeout
        while time.time() < deadline:
            if self._phone_ready(entry):
                # Give the carrier a moment to finish assigning the new IP.
                time.sleep(1.5)
                return ""
            time.sleep(1.0)
        return "phone did not come back online"

    def _verify_retry(self, attempts: int = 3, delay: float = 2.0, timeout: float | None = None,
                      first_only: bool = False) -> str:
        last = ""
        for i in range(attempts):
            last = self.verify_ip(timeout=timeout, first_only=first_only)
            if last:
                return last
            if i + 1 < attempts:
                time.sleep(delay)
        return last

    # -- selection -----------------------------------------------------
    def current_exit(self) -> dict | None:
        with self._lock:
            return self.current

    def open_upstream(self, dest_host: str, dest_port: int) -> socket.socket:
        entry = self.current_exit()
        return open_via_exit(entry, dest_host, dest_port, timeout=float(self.config.get("connect_timeout", 15)))

    def register(self, *socks: socket.socket) -> None:
        with self._lock:
            for s in socks:
                self._active.add(s)

    def unregister(self, *socks: socket.socket) -> None:
        with self._lock:
            for s in socks:
                self._active.discard(s)

    def close_active(self) -> None:
        with self._lock:
            sockets = list(self._active)
            self._active.clear()
        for s in sockets:
            try:
                s.shutdown(socket.SHUT_RDWR)
            except Exception:
                pass
            try:
                s.close()
            except Exception:
                pass

    def tor_bootstrap_percent(self) -> int | None:
        """Bootstrap progress from Tor's control port (None if control is unavailable)."""
        port = int(self.config.get("tor_control_port") or 9051)
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=2) as sock:
                sock.settimeout(2)
                handle = sock.makefile("rwb", buffering=0)
                handle.write(b"AUTHENTICATE\r\n")
                auth = handle.readline().decode("utf-8", "replace")
                if not auth.startswith("250"):
                    return None
                handle.write(b"GETINFO status/bootstrap-phase\r\n")
                lines = []
                for _ in range(8):
                    line = handle.readline().decode("utf-8", "replace")
                    if not line:
                        break
                    lines.append(line)
                    if line.startswith("250 "):
                        break
                match = re.search(r"PROGRESS=(\d+)", "".join(lines))
                return int(match.group(1)) if match else None
        except Exception:
            return None

    def _wait_tor_ready(self, timeout: float | None = None) -> bool:
        timeout = timeout if timeout is not None else float(self.config.get("tor_wait_seconds", 25))
        deadline = time.time() + max(0.0, timeout)
        while True:
            percent = self.tor_bootstrap_percent()
            if percent == 100:
                return True
            if time.time() >= deadline:
                return False
            time.sleep(1.0)

    def verify_ip(self, timeout: float | None = None, first_only: bool = False) -> str:
        """Ask an external service for our IP through the local proxy."""
        timeout = timeout or float(self.config.get("verify_timeout", 12))
        port = int(self.config.get("listen_port", 41987))
        proxy_url = f"http://127.0.0.1:{port}"
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({"http": proxy_url, "https": proxy_url}))
        urls = list(self.config.get("verify_urls") or ["https://api.ipify.org?format=json", "https://ifconfig.me/ip"])
        if first_only:
            urls = urls[:1]
        for url in urls:
            try:
                req = urllib.request.Request(url, headers={"User-Agent": "XNGPad-Egress/1.0"})
                with opener.open(req, timeout=timeout) as resp:
                    text = resp.read(4096).decode("utf-8", "replace").strip()
                if text.startswith("{"):
                    try:
                        data = json.loads(text)
                        ip = str(data.get("ip") or data.get("origin") or "").split(",")[0].strip()
                    except Exception:
                        ip = ""
                else:
                    ip = text.splitlines()[0].strip() if text else ""
                if ip and re.fullmatch(r"[0-9a-fA-F:.]+", ip):
                    with self._lock:
                        self.last_verify = now()
                        if not self.current_ip or proxy_label(self.current) == "direct":
                            self.current_ip = ip
                    return ip
            except Exception:
                LOG.debug("verify via %s failed", url, exc_info=True)
        return ""

    def hourly_rotations(self) -> int:
        cutoff = now() - 3600
        with self._lock:
            return sum(1 for t in self.rotate_history if int(t.get("time") or 0) >= cutoff)

    def exit_stats(self) -> dict:
        with self._lock:
            counts: dict[str, int] = {}
            for item in self.rotate_history:
                label = str(item.get("exit") or "?")
                counts[label] = counts.get(label, 0) + 1
            return counts

    def _interval_loop(self, stop_event: threading.Event, interval_seconds: float) -> None:
        """Rotates the exit on a fixed schedule while the sidecar is running."""
        while not stop_event.is_set():
            if stop_event.wait(min(30.0, interval_seconds)):
                return
            try:
                last = int(self.last_rotate or 0)
                if last and now() - last < interval_seconds:
                    continue
                LOG.info("interval rotation: %.0fs elapsed", interval_seconds)
                result = self.rotate()
                if not result.get("ok"):
                    LOG.warning("interval rotation failed: %s", result.get("message"))
            except Exception:
                LOG.exception("interval rotation error")

    def rotate(self) -> dict:
        if not self._rotate_lock.acquire(blocking=False):
            with self._lock:
                return {"ok": False, "message": "rotation already in progress",
                        "current": proxy_label(self.current), "current_ip": self.current_ip,
                        "entries": len(self._entries)}
        try:
            return self._rotate_impl()
        finally:
            self._rotate_lock.release()

    def _rotate_impl(self) -> dict:
        # Never hold self._lock while verifying: verification goes through the
        # local proxy and the proxy handler needs the same lock.
        with self._lock:
            entries = [e for e in self._entries if proxy_label(e) not in self.blacklist]
            all_count = len(self._entries)
            if not all_count:
                return {"ok": False, "message": "no exits configured", "current": proxy_label(self.current),
                        "current_ip": self.current_ip, "entries": 0}
            max_hourly = int(self.config.get("max_rotations_per_hour") or 0)
            if max_hourly > 0 and self.hourly_rotations() >= max_hourly:
                LOG.warning("rotation skipped: hourly limit %s reached", max_hourly)
                return {"ok": False, "message": "hourly rotation limit reached",
                        "current": proxy_label(self.current), "current_ip": self.current_ip,
                        "entries": all_count}
            if not entries:
                # Everything is blacklisted; give the pool another chance.
                self.blacklist.clear()
                entries = list(self._entries)
            old_ip = self.current_ip
            order = [str(x).strip().lower() for x in (self.config.get("exit_order") or [])]
            preferred = str(self.config.get("preferred_exit") or "").strip().lower()
            if preferred not in ("warp", "tor", "phone", "proxies"):
                preferred = ""

            def priority(entry: dict) -> int:
                label = proxy_label(entry).lower()
                key = label if label in ("warp", "tor", "phone") else "proxies"
                if preferred and key == preferred:
                    return -1
                return order.index(key) if key in order else len(order) + 1

            # Always try exits in configured priority order. A reconnectable
            # WARP/phone exit is reused first instead of walking through
            # hundreds of unreliable free proxies after the first rotation.
            candidates = sorted(entries, key=priority)
        if not old_ip:
            old_ip = self.verify_ip()
            with self._lock:
                self.current_ip = old_ip or self.current_ip
        max_attempts = int(self.config.get("max_rotate_attempts", 8))
        attempts = 0
        tried_labels: set[str] = set()
        last_error = ""
        for candidate in candidates:
            if attempts >= max_attempts:
                break
            label = proxy_label(candidate)
            if label in tried_labels:
                continue
            tried_labels.add(label)
            attempts += 1
            if label == "phone" and self._phone_limit_exceeded():
                last_error = "phone daily traffic limit exceeded"
                LOG.info("skipping phone exit: daily traffic limit exceeded")
                continue
            if label == "tor" and not self._wait_tor_ready():
                percent = self.tor_bootstrap_percent()
                last_error = f"tor is not bootstrapped yet ({percent if percent is not None else 'control port unavailable'}%)"
                LOG.warning("skipping tor exit: %s", last_error)
                continue
            with self._lock:
                self.current = candidate
            self.close_active()

            new_ip = ""
            max_entry_tries = 3 if label == "phone" else 2 if label == "warp" else 1
            for entry_try in range(max_entry_tries):
                command_error = ""
                if label == "phone":
                    phone_error = self._rotate_phone(candidate)
                    if phone_error:
                        last_error = f"phone {phone_error}"
                        LOG.warning("phone rotate attempt %s/%s: %s", entry_try + 1, max_entry_tries, phone_error)
                        if entry_try + 1 < max_entry_tries:
                            time.sleep(2)
                        continue
                elif candidate.get("command"):
                    command_error = self._run_entry_command(candidate)
                    if command_error:
                        last_error = f"warp {command_error}" if label == "warp" else command_error
                        with self._lock:
                            self.blacklist.add(label)
                        break
                    if not self._wait_entry_ready(candidate):
                        last_error = f"exit {label} did not open its proxy port"
                        if label != "warp":
                            with self._lock:
                                self.blacklist.add(label)
                        continue
                    if label == "warp":
                        # The WARP tunnel comes up a few seconds after
                        # connect even though the SOCKS port is already open.
                        time.sleep(float(self.config.get("warp_settle_seconds", 6)))
                try:
                    if label == "warp":
                        new_ip = self._verify_retry(attempts=2, delay=2.0,
                                                    timeout=float(self.config.get("warp_verify_timeout", 6)))
                    elif label == "phone":
                        new_ip = self._verify_retry(attempts=2, delay=2.0,
                                                    timeout=float(self.config.get("phone_verify_timeout", 8)))
                    else:
                        # Quick check for public proxies: most free exits are
                        # dead, so do not spend a minute on each one.
                        new_ip = self._verify_retry(attempts=1, timeout=5, first_only=True)
                except Exception as exc:
                    new_ip = ""
                    last_error = str(exc)
                with self._lock:
                    used = new_ip in self.used_ips
                if new_ip and new_ip != old_ip and not used:
                    break
                if new_ip and new_ip == old_ip:
                    last_error = "exit returned the same IP"
                elif new_ip and used:
                    last_error = "exit returned an already used IP"
                elif not new_ip:
                    last_error = last_error or "exit did not verify"
                if label in ("warp", "phone"):
                    LOG.info("%s rotate attempt %s/%s kept %s", label, entry_try + 1, max_entry_tries, new_ip or "no exit")
                    if entry_try + 1 < max_entry_tries:
                        time.sleep(1.5)
                else:
                    break
            with self._lock:
                already_used = new_ip in self.used_ips
            if new_ip and new_ip != old_ip and not already_used:
                with self._lock:
                    self.current_ip = new_ip
                    self.rotate_count += 1
                    self.last_rotate = now()
                    self.last_verify = now()
                    self.used_ips.append(new_ip)
                    self.rotate_history.append({
                        "time": self.last_rotate,
                        "from": old_ip,
                        "to": new_ip,
                        "exit": label,
                    })
                    self.rotate_history = self.rotate_history[-20:]
                    self._save_state()
                LOG.info("rotated to %s via %s (old %s)", new_ip, label, old_ip or "?")
                return {"ok": True, "current": label, "current_ip": new_ip,
                        "old_ip": old_ip, "attempts": attempts,
                        "entries": all_count}
            if label not in ("warp", "tor", "phone"):
                with self._lock:
                    self.blacklist.add(label)
            LOG.warning("exit %s rejected: %s", label, last_error)
        with self._lock:
            self._save_state()
            return {"ok": False, "message": last_error or "no working exit", "current": proxy_label(self.current),
                    "current_ip": self.current_ip, "attempts": attempts, "entries": len(self._entries)}

    def current_healthy(self) -> bool:
        entry = self.current_exit()
        if not entry:
            return True
        if entry.get("kind") == "phone":
            return self._phone_ready(entry)
        if entry.get("kind") == "proxy":
            return self._entry_reachable(entry)
        return True

    def health_watchdog(self, stop_event: threading.Event, interval: float,
                        failures_limit: int = 2) -> None:
        """Recover from a dead current exit (phone data loss, proxy down)."""
        failures = 0
        cooldown_until = 0.0
        while not stop_event.wait(interval):
            try:
                if self.current_healthy():
                    failures = 0
                    continue
                failures += 1
                LOG.warning("health check: current exit %s failed (%s/%s)",
                            proxy_label(self.current_exit()), failures, failures_limit)
                if failures < failures_limit or time.time() < cooldown_until:
                    continue
                failures = 0
                result = self.rotate()
                if not result.get("ok"):
                    cooldown_until = time.time() + max(interval * 2, 60)
                    LOG.warning("health check: failover failed: %s", result.get("message"))
                else:
                    LOG.info("health check: failed over to %s (%s)",
                             result.get("current"), result.get("current_ip"))
            except Exception:
                LOG.debug("health check iteration failed", exc_info=True)

    def status(self) -> dict:
        with self._lock:
            return {
                "ok": True,
                "listen_port": int(self.config.get("listen_port", 41987)),
                "current": proxy_label(self.current),
                "current_ip": self.current_ip,
                "entries": len(self._entries),
                "proxies": len([e for e in self._entries if e.get("kind") == "proxy"]),
                "warp": any(e.get("kind") == "warp" or e.get("label") == "warp" for e in self._entries),
                "tor": any(e.get("label") == "tor" for e in self._entries),
                "phone": any(e.get("kind") == "phone" for e in self._entries),
                "blacklisted": len(self.blacklist),
                "used_ips": len(self.used_ips),
                "rotate_count": self.rotate_count,
                "last_rotate": self.last_rotate,
                "last_verify": self.last_verify,
                "rotate_history": self.rotate_history[-10:],
                "tor_bootstrap": self.tor_bootstrap_percent(),
                "exits": [proxy_label(e) for e in self._entries[:50]],
                "phone_traffic": self.phone_traffic_status(),
                "preferred_exit": str(self.config.get("preferred_exit") or ""),
                "exit_stats": self.exit_stats(),
                "hourly_rotations": self.hourly_rotations(),
                "max_rotations_per_hour": int(self.config.get("max_rotations_per_hour") or 0),
                "rotate_interval_seconds": int(self.config.get("rotate_interval_seconds") or 0),
            }


def _split_host_port(value: str) -> tuple[str, int]:
    value = value.strip()
    if value.startswith("["):
        host, _, rest = value[1:].partition("]")
        port = rest.lstrip(":")
    else:
        host, _, port = value.rpartition(":")
    if not port.isdigit():
        raise ValueError(f"bad host:port: {value}")
    return host, int(port)


def _split_target(target: str) -> tuple[str, int]:
    target = target.strip()
    if target.startswith("["):
        host, _, rest = target[1:].partition("]")
        port_s = rest.lstrip(":")
    else:
        host, _, port_s = target.rpartition(":")
    if not host or not port_s.isdigit():
        raise ValueError(f"bad CONNECT target: {target}")
    return host, int(port_s)


# ---------------------------------------------------------------------------
# Local proxy server
# ---------------------------------------------------------------------------

class LocalProxyServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True
    pool: ExitPool


def _send_error(conn: socket.socket, code: int, text: str) -> None:
    body = text.encode("utf-8", "replace")
    headers = (
        f"HTTP/1.1 {code} {text}\r\n"
        "Content-Type: text/plain; charset=utf-8\r\n"
        f"Content-Length: {len(body)}\r\n"
        "Connection: close\r\n\r\n"
    ).encode("latin-1")
    try:
        conn.sendall(headers + body)
    except Exception:
        pass


def _relay(a: socket.socket, b: socket.socket, on_tx=None, on_rx=None) -> None:
    sockets = [a, b]
    for s in sockets:
        try:
            s.setblocking(False)
        except Exception:
            pass
    try:
        while True:
            readable, _, _ = select.select(sockets, [], [], 120)
            if not readable:
                continue
            for s in readable:
                try:
                    data = s.recv(65536)
                except (BlockingIOError, InterruptedError):
                    continue
                except OSError:
                    return
                if not data:
                    return
                other = b if s is a else a
                try:
                    other.sendall(data)
                except OSError:
                    return
                if s is a:
                    if on_tx is not None:
                        on_tx(len(data))
                elif on_rx is not None:
                    on_rx(len(data))
    finally:
        for s in sockets:
            try:
                s.close()
            except Exception:
                pass


class ProxyHandler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        conn: socket.socket = self.request
        pool: ExitPool = self.server.pool  # type: ignore[attr-defined]
        upstream: socket.socket | None = None
        registered = False
        try:
            conn.settimeout(30)
            header = b""
            while b"\r\n\r\n" not in header and len(header) < 65536:
                chunk = conn.recv(4096)
                if not chunk:
                    return
                header += chunk
            if not header:
                return
            head, _, rest = header.partition(b"\r\n\r\n")
            lines = head.split(b"\r\n")
            first = lines[0].decode("latin-1", "replace").split()
            if len(first) < 3:
                return
            method, target, version = first
            if method.upper() == "CONNECT":
                host, port = _split_target(target)
                phone_exit = (pool.current_exit() or {}).get("kind") == "phone"
                upstream = pool.open_upstream(host, port)
                conn.sendall(b"HTTP/1.1 200 Connection Established\r\nProxy-Agent: XNGPad-Egress\r\n\r\n")
                if rest:
                    try:
                        upstream.sendall(rest)
                        if phone_exit:
                            pool.add_phone_traffic(tx=len(rest))
                    except OSError:
                        pass
                pool.register(conn, upstream)
                registered = True
                _relay(conn, upstream,
                       (lambda n: pool.add_phone_traffic(tx=n)) if phone_exit else None,
                       (lambda n: pool.add_phone_traffic(rx=n)) if phone_exit else None)
            else:
                parsed = urllib.parse.urlsplit(target)
                if parsed.scheme in ("http", "https") and parsed.hostname:
                    host = parsed.hostname
                    port = parsed.port or (443 if parsed.scheme == "https" else 80)
                    path = parsed.path or "/"
                    if parsed.query:
                        path += "?" + parsed.query
                    first_line = f"{method} {path} {version}"
                else:
                    host_hdr = ""
                    for line in lines[1:]:
                        if line.lower().startswith(b"host:"):
                            host_hdr = line.split(b":", 1)[1].decode("latin-1").strip()
                            break
                    if not host_hdr:
                        return
                    host, port = _split_target(host_hdr) if host_hdr.count(":") else (host_hdr, 80)
                    first_line = lines[0].decode("latin-1", "replace")
                out_lines = [first_line.encode("latin-1", "replace")]
                for line in lines[1:]:
                    low = line.lower()
                    if low.startswith(b"proxy-connection:") or low.startswith(b"proxy-authorization:"):
                        continue
                    out_lines.append(line)
                phone_exit = (pool.current_exit() or {}).get("kind") == "phone"
                upstream = pool.open_upstream(host, port)
                payload = b"\r\n".join(out_lines) + b"\r\n\r\n" + rest
                upstream.sendall(payload)
                if phone_exit:
                    pool.add_phone_traffic(tx=len(payload))
                pool.register(conn, upstream)
                registered = True
                _relay(conn, upstream,
                       (lambda n: pool.add_phone_traffic(tx=n)) if phone_exit else None,
                       (lambda n: pool.add_phone_traffic(rx=n)) if phone_exit else None)
        except Exception as exc:
            LOG.debug("proxy request failed: %s", exc)
            try:
                _send_error(conn, 502, "Bad Gateway")
            except Exception:
                pass
        finally:
            if registered and upstream is not None:
                pool.unregister(conn, upstream)
            for s in (conn, upstream):
                if s is not None:
                    try:
                        s.close()
                    except Exception:
                        pass


# ---------------------------------------------------------------------------
# Control API
# ---------------------------------------------------------------------------

class ControlHandler(socketserver.StreamRequestHandler):
    def _json(self, code: int, payload: dict) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.wfile.write(
            f"HTTP/1.1 {code} OK\r\nContent-Type: application/json; charset=utf-8\r\n"
            f"Content-Length: {len(body)}\r\nConnection: close\r\n\r\n".encode("latin-1")
        )
        self.wfile.write(body)

    def handle(self) -> None:
        server = self.server
        pool: ExitPool = server.pool  # type: ignore[attr-defined]
        token = str(server.token)  # type: ignore[attr-defined]
        try:
            line = self.rfile.readline(4096).decode("latin-1", "replace").strip()
            if not line:
                return
            parts = line.split()
            if len(parts) < 2:
                self._json(400, {"ok": False, "message": "bad request"})
                return
            method, path = parts[0].upper(), parts[1].split("?", 1)[0]
            # Consume headers.
            while True:
                h = self.rfile.readline(4096)
                if not h or h in (b"\r\n", b"\n"):
                    break
            if token:
                # Header check is done by reading again would be lost; token is
                # passed in the query for simplicity of the loopback API.
                query = urllib.parse.parse_qs(parts[1].partition("?")[2])
                if (query.get("token") or [""])[0] != token:
                    self._json(403, {"ok": False, "message": "forbidden"})
                    return
            if method == "GET" and path == "/status":
                payload = pool.status()
                guard = getattr(server, "guard", None)
                if guard is not None:
                    payload["guard"] = guard.status()
                    payload["events"] = guard.recent_events(25)
                self._json(200, payload)
            elif method == "POST" and path == "/rotate":
                self._json(200, pool.rotate())
            elif method == "POST" and path == "/refresh":
                self._json(200, pool.refresh())
            elif method == "POST" and path == "/preferred":
                query = urllib.parse.parse_qs(parts[1].partition("?")[2])
                value = (query.get("exit") or [""])[0].strip().lower()
                if value not in ("", "warp", "tor", "phone", "proxies"):
                    self._json(400, {"ok": False, "message": "unknown exit"})
                    return
                with pool._lock:
                    pool.config["preferred_exit"] = value
                LOG.info("preferred exit set to %s", value or "auto")
                self._json(200, {"ok": True, "preferred_exit": value})
            elif method == "POST" and path == "/guard/clear":
                guard = getattr(server, "guard", None)
                if guard is not None:
                    guard.clear_events()
                self._json(200, {"ok": True})
            elif method == "POST" and path == "/shutdown":
                self._json(200, {"ok": True})
                threading.Thread(target=server.shutdown_requested, daemon=True).start()  # type: ignore[attr-defined]
            else:
                self._json(404, {"ok": False, "message": "not found"})
        except Exception as exc:
            try:
                self._json(500, {"ok": False, "message": str(exc)})
            except Exception:
                pass


class ControlServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True
    pool: ExitPool
    token: str


# ---------------------------------------------------------------------------
# Entrypoint
# ---------------------------------------------------------------------------

def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="XNGPad Egress sidecar")
    parser.add_argument("--config", required=True)
    parser.add_argument("--data-dir", default="")
    parser.add_argument("--log-file", default="")
    args = parser.parse_args(argv)

    handlers: list[logging.Handler] = [logging.StreamHandler()]
    if args.log_file:
        try:
            Path(args.log_file).parent.mkdir(parents=True, exist_ok=True)
            from logging.handlers import RotatingFileHandler
            handlers.append(RotatingFileHandler(args.log_file, maxBytes=5 * 1024 * 1024,
                                                backupCount=3, encoding="utf-8"))
        except Exception:
            pass
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(message)s",
        datefmt="%Y-%m-%d %H:%M:%S",
        handlers=handlers,
    )
    config_path = Path(args.config)
    config = json.loads(config_path.read_text(encoding="utf-8"))
    data_dir = Path(args.data_dir) if args.data_dir else config_path.parent / "egress-state"
    pool = ExitPool(config, data_dir)

    listen_host = str(config.get("listen_host") or "127.0.0.1")
    listen_port = int(config.get("listen_port") or 41987)
    control_port = int(config.get("control_port") or 41988)
    token = str(config.get("control_token") or "")

    proxy_server = LocalProxyServer((listen_host, listen_port), ProxyHandler)
    proxy_server.pool = pool
    control_server = ControlServer((listen_host, control_port), ControlHandler)
    control_server.pool = pool
    control_server.token = token
    guard = LimitGuard(pool, config, data_dir) if LimitGuard is not None else None
    control_server.guard = guard  # type: ignore[attr-defined]
    stop_event = threading.Event()
    control_server.shutdown_requested = stop_event.set  # type: ignore[attr-defined]

    if guard is not None and config.get("watch_logs"):
        guard.start()

    rotate_interval = float(config.get("rotate_interval_seconds") or 0)
    if rotate_interval > 0:
        threading.Thread(target=pool._interval_loop,
                         args=(stop_event, rotate_interval),
                         daemon=True, name="interval-rotate").start()

    health_seconds = float(config.get("health_check_seconds") or 0)
    if health_seconds > 0:
        threading.Thread(target=pool.health_watchdog,
                         args=(stop_event, health_seconds),
                         daemon=True, name="health").start()

    if pool.entries() and pool.index < 0:
        # Start from the first configured exit rather than direct.
        pool.index = 0
        pool.current = pool.entries()[0]

    threading.Thread(target=proxy_server.serve_forever, daemon=True, name="proxy").start()
    threading.Thread(target=control_server.serve_forever, daemon=True, name="control").start()
    LOG.info("listening on %s:%s, control %s, exits=%s, current=%s",
             listen_host, listen_port, control_port, len(pool.entries()), proxy_label(pool.current))

    if config.get("refresh_on_start") and config.get("proxy_list_urls"):
        threading.Thread(target=pool.refresh, daemon=True, name="refresh").start()
    if config.get("verify_on_start", True):
        def _initial_verify() -> None:
            current = pool.current_exit()
            if current and current.get("command") and not pool._entry_reachable(current):
                pool.prepare_entry(current, force=True)
            ip = pool.verify_ip()
            if ip:
                with pool._lock:  # noqa: SLF001 - same module
                    pool.current_ip = ip
                    pool._save_state()
                LOG.info("current exit %s -> %s", proxy_label(pool.current), ip)
            elif len(pool.entries()) > 1:
                LOG.warning("initial exit %s did not verify; trying next exit",
                            proxy_label(pool.current_exit()))
                result = pool.rotate()
                if result.get("ok"):
                    LOG.info("initial failover to %s (%s)",
                             result.get("current"), result.get("current_ip"))
                else:
                    LOG.warning("initial failover failed: %s", result.get("message"))
        threading.Thread(target=_initial_verify, daemon=True, name="verify").start()

    try:
        while not stop_event.wait(0.5):
            pass
    except KeyboardInterrupt:
        pass
    finally:
        if guard is not None:
            guard.stop()
        try:
            control_server.shutdown()
            control_server.server_close()
        except Exception:
            pass
        try:
            proxy_server.shutdown()
            proxy_server.server_close()
        except Exception:
            pass
        pool.close_active()
        with pool._lock:  # noqa: SLF001 - flush counters on shutdown
            pool._save_state()
        LOG.info("stopped")
    return 0


if __name__ == "__main__":
    sys.exit(main())
