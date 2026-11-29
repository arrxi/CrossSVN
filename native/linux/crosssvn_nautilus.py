#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
CrossSVN GNOME Nautilus / Nemo / Caja Shell Extension (NFR #1 Zero-Blocking <= 20ms IPC).
Installed to: ~/.local/share/nautilus-python/extensions/crosssvn_nautilus.py
Requires: python3-nautilus (apt install python3-nautilus / dnf install nautilus-python)
"""

import json
import os
import shutil
import socket
import subprocess
import time
from urllib.parse import unquote, urlparse
from gi.repository import GLib, GObject, Nautilus

DEFAULT_SOCK = os.path.join(os.path.expanduser("~"), ".crosssvn", "ipc.sock")
SOCKET_PATH = os.environ.get("CROSSSVN_IPC_SOCK", DEFAULT_SOCK)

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
    ("diff", "SVN 对比差异 (Diff)..."),
    ("shelve", "SVN 搁置与补丁 (Shelve/Patch)..."),
    ("log", "SVN 查看日志 (Show Log)..."),
    ("revisiongraph", "SVN 分支图谱与统计 (Revision Graph)..."),
    ("repobrowser", "SVN 版本浏览器 (Repo-Browser)..."),
    ("resolve", "SVN 解决冲突 (Resolve)..."),
    ("revert", "SVN 安全还原 (Revert)..."),
    ("cleanup", "SVN 深度清理 (Clean up)..."),
]

_last_daemon_spawn = 0.0
_wc_dir_cache = {}
_pending_retries = {}
_scheduled_invalidates = set()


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
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            start_new_session=True,
        )
    except Exception:
        pass


def _ipc_query(payload: dict) -> dict:
    """Non-blocking IPC query with 60ms timeout and full-line response reading."""
    if not os.path.exists(SOCKET_PATH):
        _try_spawn_daemon()
        return {}
    sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    sock.settimeout(0.06)
    try:
        sock.connect(SOCKET_PATH)
        raw = (json.dumps(payload) + "\n").encode("utf-8")
        sock.sendall(raw)
        with sock.makefile("rb", buffering=0) as rfile:
            line = rfile.readline()
        resp = line.decode("utf-8", errors="ignore").strip() if line else ""
        return json.loads(resp) if resp else {}
    except Exception:
        _try_spawn_daemon()
        return {}
    finally:
        sock.close()


def _file_to_local_path(file_info) -> str:
    uri = file_info.get_uri()
    if not uri.startswith("file://"):
        return ""
    return unquote(urlparse(uri).path)


def _schedule_badge_retry(file_info, path: str):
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
            file_info.invalidate_extension_info()
        except Exception:
            pass
        return False

    GLib.timeout_add(450, _on_retry)


class CrossSvnNautilusExtension(GObject.GObject, Nautilus.InfoProvider, Nautilus.MenuProvider):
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

    def get_file_items(self, *args):
        files = args[-1]
        if not files:
            return []
        paths = [p for p in (_file_to_local_path(f) for f in files) if p]
        if not paths:
            return []
        return self._build_dynamic_menus("CrossSVN::Selection", paths)

    def get_background_items(self, *args):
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
            item = Nautilus.MenuItem(name=f"{name_prefix}::Top_{idx}_{cmd}", label=label)
            item.connect("activate", self._on_activate, cmd, paths)
            result.append(item)

        valid_subs = [d for d in sub_dtos if d.get("id") and d.get("id") != "-"]
        if valid_subs:
            root_item = Nautilus.MenuItem(name=f"{name_prefix}::Root", label="CrossSVN", tip="CrossSVN 版本控制操作")
            sub = Nautilus.Menu()
            root_item.set_submenu(sub)
            for idx, dto in enumerate(valid_subs):
                cmd = dto["id"]
                label = dto.get("title") or cmd
                item = Nautilus.MenuItem(name=f"{name_prefix}::Sub_{idx}_{cmd}", label=label)
                item.connect("activate", self._on_activate, cmd, paths)
                sub.append_item(item)
            result.append(root_item)

        return result

    def _on_activate(self, _menu_item, cmd: str, paths: list):
        gui_bin = _resolve_binary("CrossSVN")
        if gui_bin == "CrossSVN" and not shutil.which("CrossSVN"):
            gui_bin = _resolve_binary("xsvn-gui")
        joined = "*".join(paths)
        subprocess.Popen([gui_bin, "--command", cmd, "--path", joined], start_new_session=True)
