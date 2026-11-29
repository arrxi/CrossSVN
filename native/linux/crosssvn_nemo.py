#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
CrossSVN Cinnamon Nemo Shell Extension (NFR #1 Zero-Blocking <= 20ms IPC).
Installed to:
  - ~/.local/share/nemo-python/extensions/crosssvn_nemo.py
  - /usr/share/nemo-python/extensions/crosssvn_nemo.py
Requires: python3-nemo / nemo-python (for real-time SVN file status emblems).
Note: Right-click menus work out-of-the-box without nemo-python via native
~/.local/share/nemo/actions/crosssvn_*.nemo_action + ~/.config/nemo/actions-tree.json.
"""

import json
import os
import shutil
import socket
import subprocess
import time
from urllib.parse import unquote, urlparse

import gi

gi.require_version("Nemo", "3.0")
from gi.repository import GLib, GObject, Nemo

DEFAULT_SOCK = os.path.join(os.path.expanduser("~"), ".crosssvn", "ipc.sock")
SOCKET_PATH = os.environ.get("CROSSSVN_IPC_SOCK", DEFAULT_SOCK)
NATIVE_NEMO_ACTION_PROBE = os.path.join(
    os.path.expanduser("~"), ".local", "share", "nemo", "actions", "crosssvn_01_update.nemo_action"
)

BADGE_EMBLEM_MAP = {
    "CONFLICTED": "emblem-important",
    "MODIFIED": "emblem-synchronizing",
    "ADDED": "emblem-new",
    "DELETED": "emblem-unreadable",
    "LOCKED": "emblem-readonly",
    "NEEDS_LOCK": "emblem-readonly",
    "NORMAL": "emblem-default",
}

MENU_ACTIONS = [
    ("update", "SVN 更新 (Update)"),
    ("commit", "SVN 提交 (Commit)..."),
    ("add", "SVN 添加 (Add)"),
    ("undoadd", "SVN 撤销添加 (Undo Add)"),
    ("ignore", "加入忽略列表 (Ignore)..."),
    ("diff", "SVN 对比差异 (Diff — 多选两文件可直接互比)..."),
    ("selectdiffleft", "设为左侧对比文件 (Select Left for Diff)"),
    ("diffwithleft", "与已选左侧文件对比 (Compare with Left)..."),
    ("log", "SVN 查看日志 (Show Log)..."),
    ("repobrowser", "SVN 版本浏览器 (Repo-Browser)..."),
    ("repostatus", "SVN 检查修改 (Check Modifications)..."),
    ("resolve", "SVN 解决冲突 (Resolve)..."),
    ("revert", "SVN 安全还原 (Revert)..."),
    ("cleanup", "SVN 深度清理 (Clean up)..."),
    ("shelve", "SVN 搁置与补丁 (Shelve/Patch)..."),
    ("revisiongraph", "SVN 分支演进图谱与统计 (Revision Graph)..."),
]

_last_daemon_spawn = 0.0
_wc_dir_cache = {}
_pending_retries = {}
_scheduled_invalidates = set()
_tracked_items = {}
_poll_timer_id = None
_ipc_sock = None
_ipc_rfile = None


def _close_ipc_sock():
    global _ipc_sock, _ipc_rfile
    if _ipc_rfile is not None:
        try:
            _ipc_rfile.close()
        except Exception:
            pass
        _ipc_rfile = None
    if _ipc_sock is not None:
        try:
            _ipc_sock.close()
        except Exception:
            pass
        _ipc_sock = None


def _ensure_ipc_sock():
    global _ipc_sock, _ipc_rfile
    if _ipc_sock is not None and _ipc_rfile is not None:
        return _ipc_sock, _ipc_rfile
    _close_ipc_sock()
    sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    sock.settimeout(0.06)
    sock.connect(SOCKET_PATH)
    rfile = sock.makefile("rb", buffering=0)
    _ipc_sock = sock
    _ipc_rfile = rfile
    return sock, rfile


def _resolve_binary(name: str) -> str:
    found = shutil.which(name)
    if found:
        return found
    for candidate_dir in (
        os.path.join(os.path.expanduser("~"), ".local", "share", "CrossSVN"),
        os.path.join(os.path.expanduser("~"), ".local", "bin"),
        "/opt/crosssvn",
        "/opt/CrossSVN",
    ):
        full = os.path.join(candidate_dir, name)
        if os.path.isfile(full) and os.access(full, os.X_OK):
            return full
    return name


def _is_inside_svn_wc(path: str) -> bool:
    if not path or "/.svn/" in path or path.endswith("/.svn"):
        return False
    probe = path if os.path.isdir(path) else os.path.dirname(path)
    now = time.monotonic()
    cached = _wc_dir_cache.get(probe)
    if cached and cached[1] > now:
        return cached[0]

    cur = probe
    inside = False
    while cur and cur != "/":
        if os.path.isfile(os.path.join(cur, ".svn", "wc.db")):
            inside = True
            break
        parent = os.path.dirname(cur)
        if parent == cur:
            break
        cur = parent

    if len(_wc_dir_cache) > 512:
        _wc_dir_cache.clear()
    _wc_dir_cache[probe] = (inside, now + 2.5)
    return inside


def _try_spawn_daemon():
    global _last_daemon_spawn
    now = time.monotonic()
    if now - _last_daemon_spawn < 8.0:
        return
    _last_daemon_spawn = now
    daemon_bin = _resolve_binary("xsvn-daemon")
    try:
        subprocess.Popen(
            [daemon_bin, "--background"],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            close_fds=True,
            start_new_session=True,
        )
    except Exception:
        pass


def _ipc_query(payload: dict) -> dict:
    """Non-blocking persistent-socket IPC query with automatic reconnect (<= 60ms timeout)."""
    if not os.path.exists(SOCKET_PATH):
        _close_ipc_sock()
        _try_spawn_daemon()
        return {}
    raw = (json.dumps(payload) + "\n").encode("utf-8")
    for _ in range(2):
        try:
            sock, rfile = _ensure_ipc_sock()
            sock.sendall(raw)
            line = rfile.readline()
            if not line:
                _close_ipc_sock()
                continue
            resp = line.decode("utf-8", errors="ignore").strip()
            return json.loads(resp) if resp else {}
        except Exception:
            _close_ipc_sock()
    _try_spawn_daemon()
    return {}


def _file_to_local_path(file_info) -> str:
    uri = file_info.get_uri()
    if not uri.startswith("file://"):
        return ""
    return unquote(urlparse(uri).path)


def _schedule_badge_retry(file_info, path: str):
    """Non-blocking delayed refresh when daemon is cold-starting or seeding wc.db (PENDING)."""
    if path in _scheduled_invalidates:
        return
    count = _pending_retries.get(path, 0)
    if count >= 4:
        return
    _pending_retries[path] = count + 1
    _scheduled_invalidates.add(path)

    def _on_retry():
        _scheduled_invalidates.discard(path)
        try:
            if not file_info.is_gone():
                file_info.invalidate_extension_info()
        except Exception:
            pass
        return False

    GLib.timeout_add(400, _on_retry)


def _ensure_live_poll_timer():
    global _poll_timer_id
    if _poll_timer_id is not None:
        return
    _poll_timer_id = GLib.timeout_add_seconds(2, _poll_tracked_badges)


def _poll_tracked_badges():
    global _poll_timer_id
    if not _tracked_items:
        _poll_timer_id = None
        return False

    live_paths = []
    dead_paths = []
    for path, (fi, _emblem) in list(_tracked_items.items()):
        try:
            if fi.is_gone() or not os.path.exists(path):
                dead_paths.append(path)
            else:
                live_paths.append(path)
        except Exception:
            dead_paths.append(path)

    for dp in dead_paths:
        _tracked_items.pop(dp, None)

    if not live_paths:
        _poll_timer_id = None
        return False

    resp = _ipc_query({"event": "RequestBadges", "params": {"paths": live_paths}})
    if not resp:
        return True

    badges = resp.get("badges", {})
    for path in live_paths:
        entry = _tracked_items.get(path)
        if not entry:
            continue
        fi, prev_emblem = entry
        state = badges.get(path)
        if state == "PENDING":
            continue
        next_emblem = BADGE_EMBLEM_MAP.get(state)
        if next_emblem != prev_emblem:
            _tracked_items[path] = (fi, next_emblem)
            try:
                if not fi.is_gone():
                    fi.invalidate_extension_info()
            except Exception:
                _tracked_items.pop(path, None)

    return True


class CrossSvnNemoExtension(GObject.GObject, Nemo.InfoProvider, Nemo.MenuProvider):
    def update_file_info(self, file_info):
        path = _file_to_local_path(file_info)
        if not path or not _is_inside_svn_wc(path):
            return
        resp = _ipc_query({"event": "RequestBadges", "params": {"paths": [path]}})
        if not resp:
            _schedule_badge_retry(file_info, path)
            return
        badges = resp.get("badges", {})
        state = badges.get(path)
        if state == "PENDING":
            _schedule_badge_retry(file_info, path)
            return
        _pending_retries.pop(path, None)
        emblem = BADGE_EMBLEM_MAP.get(state)
        if emblem:
            file_info.add_emblem(emblem)

        if len(_tracked_items) > 512:
            # Drop oldest half when cache grows large
            for old_key in list(_tracked_items.keys())[:256]:
                _tracked_items.pop(old_key, None)
        _tracked_items[path] = (file_info, emblem)
        _ensure_live_poll_timer()

    def get_file_items(self, *args):
        if os.path.isfile(NATIVE_NEMO_ACTION_PROBE):
            return []
        files = args[-1]
        if not files:
            return []
        paths = [p for p in (_file_to_local_path(f) for f in files) if p]
        if not paths:
            return []
        return self._build_dynamic_menus("CrossSVN::Selection", paths)

    def get_background_items(self, *args):
        if os.path.isfile(NATIVE_NEMO_ACTION_PROBE):
            return []
        folder = args[-1]
        path = _file_to_local_path(folder)
        if not path:
            return []
        return self._build_dynamic_menus("CrossSVN::Background", [path])

    def _build_dynamic_menus(self, name_prefix: str, paths: list) -> list:
        if any("/.svn/" in p or p.endswith("/.svn") for p in paths):
            return []

        resp = _ipc_query({"method": "BuildContextMenu", "params": {"selected_paths": paths, "platform": "linux"}})
        top_dtos = resp.get("top_menu")
        sub_dtos = resp.get("sub_menu")

        if top_dtos is None or sub_dtos is None:
            inside_wc = any(_is_inside_svn_wc(p) for p in paths)
            if inside_wc:
                top_dtos = [{"id": "update", "title": "SVN 更新 (Update)"}, {"id": "commit", "title": "SVN 提交 (Commit)..."}]
                sub_dtos = [{"id": cmd, "title": label} for cmd, label in MENU_ACTIONS if cmd not in ("update", "commit")]
            else:
                single_dir = len(paths) == 1 and os.path.isdir(paths[0])
                top_dtos = [{"id": "checkout", "title": "SVN 检出 (Checkout)..."}] if single_dir else []
                sub_dtos = [{"id": "repo_browser", "title": "SVN 版本浏览器 (Repo-Browser)..."}, {"id": "settings", "title": "SVN 设置与控制中心 (Settings)..."}]

        result = []
        for idx, dto in enumerate(top_dtos):
            cmd = dto.get("id", "")
            if not cmd or cmd == "-":
                continue
            label = dto.get("title") or cmd
            item = Nemo.MenuItem(name=f"{name_prefix}::Top_{idx}_{cmd}", label=label, icon="crosssvn")
            item.connect("activate", self._on_activate, cmd, paths)
            result.append(item)

        valid_subs = [d for d in sub_dtos if d.get("id") and d.get("id") != "-"]
        if valid_subs:
            root_item = Nemo.MenuItem(name=f"{name_prefix}::Root", label="CrossSVN", tip="CrossSVN 版本控制操作", icon="crosssvn")
            sub = Nemo.Menu()
            root_item.set_submenu(sub)
            for idx, dto in enumerate(valid_subs):
                cmd = dto["id"]
                label = dto.get("title") or cmd
                item = Nemo.MenuItem(name=f"{name_prefix}::Sub_{idx}_{cmd}", label=label)
                item.connect("activate", self._on_activate, cmd, paths)
                sub.append_item(item)
            result.append(root_item)

        return result

    def _on_activate(self, _menu_item, cmd: str, paths: list):
        gui_bin = _resolve_binary("CrossSVN")
        if gui_bin == "CrossSVN" and not shutil.which("CrossSVN"):
            gui_bin = _resolve_binary("xsvn-gui")
        joined = "*".join(paths)
        subprocess.Popen(
            [gui_bin, "--command", cmd, "--path", joined],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            close_fds=True,
            start_new_session=True,
        )
