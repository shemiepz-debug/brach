#!/usr/bin/env python3
"""
Branch Ops Tracker - local one-way backup mirror (source -> backup).

* 100 % local: no network, no sync server, no server code of any kind.
* One-way: the SOURCE is never modified. The BACKUP is made to match it exactly
  (new/changed files overwritten, files and folders deleted in the source are
  deleted in the backup, so no old leftovers remain).
* Dynamic: every file and sub-folder found in the source is synced, including
  folders/fields you add later under Staff Management (nothing is hard-coded
  to Civil ID / Passport / Visa).
* Strict segregation: each "lane" (Staff Management, License Dashboard, ...)
  has its own source and its own backup folder. A lane only ever reads its own
  source and only ever writes/deletes inside its own backup folder. The script
  refuses to run if two lanes' folders overlap, so data can never mix.

Usage
-----
  python branchops_backup_sync.py --config backup_config.json
  python branchops_backup_sync.py --config backup_config.json --dry-run
  python branchops_backup_sync.py --config backup_config.json --lane staff
  python branchops_backup_sync.py --config backup_config.json --verify   # compare by SHA-256

backup_config.json example
--------------------------
{
  "lanes": {
    "staff":   {"source": "D:/BranchOps/Staff Management", "target": "E:/Backup/Staff Management"},
    "license": {"source": "D:/BranchOps/License Dashboard", "target": "E:/Backup/License Dashboard"}
  }
}

Or from Python:
  from branchops_backup_sync import mirror_lane
  mirror_lane("staff", "D:/BranchOps/Staff Management", "E:/Backup/Staff Management")
"""
from __future__ import annotations

import argparse
import hashlib
import json
import logging
import os
import shutil
import sys
import time
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, List, Optional

MARKER = ".branchops_backup_marker.json"   # proves a folder is a backup this script owns
LOCK = ".branchops_backup.lock"
TMP_SUFFIX = ".bo_tmp"
log = logging.getLogger("branchops.backup")


class SyncError(Exception):
    pass


@dataclass
class Stats:
    lane: str
    copied: int = 0
    updated: int = 0
    unchanged: int = 0
    deleted_files: int = 0
    deleted_dirs: int = 0
    skipped: int = 0
    errors: List[str] = field(default_factory=list)

    def line(self) -> str:
        return (f"[{self.lane}] new {self.copied}, updated {self.updated}, unchanged {self.unchanged}, "
                f"removed files {self.deleted_files}, removed folders {self.deleted_dirs}, "
                f"skipped {self.skipped}, errors {len(self.errors)}")


# ------------------------------------------------------------------ helpers
def _real(p: str | os.PathLike) -> Path:
    return Path(os.path.realpath(os.path.expanduser(str(p))))


def _is_within(child: Path, parent: Path) -> bool:
    try:
        child.relative_to(parent)
        return True
    except ValueError:
        return False


def _sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def _same_file(src: Path, dst: Path, verify: bool) -> bool:
    try:
        s, d = src.stat(), dst.stat()
    except OSError:
        return False
    if s.st_size != d.st_size:
        return False
    if verify:
        return _sha256(src) == _sha256(dst)
    # 2 s tolerance covers FAT/exFAT timestamp granularity
    return abs(s.st_mtime - d.st_mtime) <= 2.0


def _remove(path: Path) -> None:
    """Delete a file, symlink or whole folder tree (also read-only items on Windows)."""
    def _onerror(func, p, _exc):
        try:
            os.chmod(p, 0o700)
            func(p)
        except OSError:
            raise
    if path.is_symlink() or path.is_file():
        try:
            path.unlink()
        except PermissionError:
            os.chmod(path, 0o600)
            path.unlink()
    elif path.is_dir():
        shutil.rmtree(path, onerror=_onerror)


def _atomic_copy(src: Path, dst: Path) -> None:
    """Copy to a temp file next to the destination, then replace in one step."""
    tmp = dst.with_name(dst.name + "." + uuid.uuid4().hex[:8] + TMP_SUFFIX)
    try:
        shutil.copy2(src, tmp)
        os.replace(tmp, dst)
    finally:
        if tmp.exists():
            try:
                tmp.unlink()
            except OSError:
                pass


# ------------------------------------------------------------------ safety
def validate_lanes(lanes: Dict[str, Dict[str, str]]) -> Dict[str, tuple[Path, Path]]:
    """Resolve and check every lane. Raises SyncError if anything could mix or be unsafe."""
    if not lanes:
        raise SyncError("No lanes configured.")
    resolved: Dict[str, tuple[Path, Path]] = {}
    for name, cfg in lanes.items():
        if not cfg.get("source") or not cfg.get("target"):
            raise SyncError(f"Lane '{name}' needs both 'source' and 'target'.")
        src, dst = _real(cfg["source"]), _real(cfg["target"])
        if not src.is_dir():
            raise SyncError(f"Lane '{name}': source folder does not exist: {src}")
        if src == dst or _is_within(dst, src) or _is_within(src, dst):
            raise SyncError(f"Lane '{name}': source and target must be separate, non-nested folders.")
        if dst.parent == dst:
            raise SyncError(f"Lane '{name}': target cannot be a drive root: {dst}")
        resolved[name] = (src, dst)

    names = list(resolved)
    for i, a in enumerate(names):
        for b in names[i + 1:]:
            (sa, ta), (sb, tb) = resolved[a], resolved[b]
            pairs = [(ta, tb, "targets"), (sa, sb, "sources"), (ta, sb, "target/source"), (sa, tb, "source/target")]
            for x, y, what in pairs:
                if x == y or _is_within(x, y) or _is_within(y, x):
                    raise SyncError(f"Lanes '{a}' and '{b}' overlap ({what}: {x} <-> {y}). "
                                    f"Each lane needs its own separate folders so data never mixes.")
    return resolved


def _prepare_target(lane: str, src: Path, dst: Path, dry_run: bool) -> None:
    """Create the target, and protect users from mirroring onto an unrelated, non-empty folder."""
    marker = dst / MARKER
    if dst.exists() and not dst.is_dir():
        raise SyncError(f"Lane '{lane}': target exists and is not a folder: {dst}")
    if dst.exists():
        has_content = any(dst.iterdir())
        if has_content and not marker.exists():
            raise SyncError(
                f"Lane '{lane}': target folder is not empty and was not created by this backup tool: {dst}\n"
                f"Refusing to delete its contents. Use an empty folder (or an existing backup folder).")
        if marker.exists():
            try:
                owner = json.loads(marker.read_text(encoding="utf-8")).get("lane")
            except Exception:
                owner = None
            if owner and owner != lane:
                raise SyncError(f"Target {dst} belongs to lane '{owner}', not '{lane}'. Data must not mix.")
    if dry_run:
        return
    dst.mkdir(parents=True, exist_ok=True)
    if not marker.exists():
        marker.write_text(json.dumps({"lane": lane, "source": str(src), "created": time.strftime("%Y-%m-%d %H:%M:%S")}, indent=2),
                          encoding="utf-8")


class _Lock:
    def __init__(self, folder: Path, dry_run: bool):
        self.path = folder / LOCK
        self.on = not dry_run
        self.fd: Optional[int] = None

    def __enter__(self):
        if not self.on:
            return self
        try:
            self.fd = os.open(self.path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            os.write(self.fd, str(os.getpid()).encode())
        except FileExistsError:
            # stale lock (older than 6 h) is ignored; otherwise another run is active
            if time.time() - self.path.stat().st_mtime < 6 * 3600:
                raise SyncError(f"Another backup run is active for {self.path.parent} (lock file exists).")
            self.path.unlink()
            self.fd = os.open(self.path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        return self

    def __exit__(self, *a):
        if self.fd is not None:
            os.close(self.fd)
            try:
                self.path.unlink()
            except OSError:
                pass


# ------------------------------------------------------------------ core mirror
def mirror_lane(lane: str, source: str | os.PathLike, target: str | os.PathLike,
                dry_run: bool = False, verify: bool = False) -> Stats:
    """Make `target` an exact copy of `source` (one-way). Returns Stats. Source is read-only."""
    src, dst = validate_lanes({lane: {"source": str(source), "target": str(target)}})[lane]
    return _mirror(lane, src, dst, dry_run, verify)


def _mirror(lane: str, src: Path, dst: Path, dry_run: bool, verify: bool) -> Stats:
    st = Stats(lane)
    _prepare_target(lane, src, dst, dry_run)
    with _Lock(dst, dry_run):
        _sync_dir(src, dst, st, dry_run, verify, top=True)
    log.info(st.line() + (" (dry run - nothing changed)" if dry_run else ""))
    return st


def _sync_dir(src: Path, dst: Path, st: Stats, dry_run: bool, verify: bool, top: bool = False) -> None:
    # 1. list the source (the single source of truth)
    try:
        entries = {e.name: e for e in os.scandir(src)}
    except OSError as e:
        st.errors.append(f"cannot read {src}: {e}")
        return

    # 2. delete everything in the target that is no longer in the source (or changed type)
    if dst.exists():
        try:
            existing = list(os.scandir(dst))
        except OSError as e:
            st.errors.append(f"cannot read {dst}: {e}")
            existing = []
        for e in existing:
            if top and e.name in (MARKER, LOCK):
                continue
            s = entries.get(e.name)
            e_is_dir = e.is_dir(follow_symlinks=False)
            keep = False
            if s is not None and not s.is_symlink():
                keep = (s.is_dir() and e_is_dir) or (s.is_file() and e.is_file(follow_symlinks=False))
            if e.name.endswith(TMP_SUFFIX) or not keep:
                p = Path(e.path)
                try:
                    if e_is_dir:
                        st.deleted_dirs += 1
                    else:
                        st.deleted_files += 1
                    log.debug("remove %s", p)
                    if not dry_run:
                        _remove(p)
                except OSError as ex:
                    st.errors.append(f"cannot remove {p}: {ex}")

    if not dry_run:
        dst.mkdir(parents=True, exist_ok=True)

    # 3. copy / overwrite everything from the source
    for name, e in sorted(entries.items()):
        sp, dp = Path(e.path), dst / name
        if e.is_symlink() or name.endswith(TMP_SUFFIX):
            st.skipped += 1          # links and temp files are never followed or copied
            continue
        try:
            if e.is_dir():
                _sync_dir(sp, dp, st, dry_run, verify)
            elif e.is_file():
                if dp.exists() and _same_file(sp, dp, verify):
                    st.unchanged += 1
                    continue
                existed = dp.exists()
                log.debug("%s %s", "update" if existed else "copy", sp)
                if not dry_run:
                    _atomic_copy(sp, dp)
                st.updated += existed
                st.copied += (not existed)
            else:
                st.skipped += 1      # sockets, devices ...
        except OSError as ex:
            st.errors.append(f"{sp}: {ex}")


# ------------------------------------------------------------------ run all lanes
def run_all(config: dict, only: Optional[str] = None, dry_run: bool = False, verify: bool = False) -> List[Stats]:
    lanes = config.get("lanes", {})
    resolved = validate_lanes(lanes)            # checks ALL lanes first, so nothing runs if they could mix
    if only:
        if only not in resolved:
            raise SyncError(f"Unknown lane '{only}'. Available: {', '.join(resolved)}")
        resolved = {only: resolved[only]}
    return [_mirror(name, s, d, dry_run, verify) for name, (s, d) in resolved.items()]


def main(argv: Optional[List[str]] = None) -> int:
    ap = argparse.ArgumentParser(description="One-way local backup mirror (no server sync).")
    ap.add_argument("--config", default="backup_config.json", help="JSON file with the lanes")
    ap.add_argument("--lane", help="run only this lane (e.g. staff or license)")
    ap.add_argument("--dry-run", action="store_true", help="show what would change, change nothing")
    ap.add_argument("--verify", action="store_true", help="compare file contents (SHA-256), slower")
    ap.add_argument("-v", "--verbose", action="store_true")
    a = ap.parse_args(argv)
    logging.basicConfig(level=logging.DEBUG if a.verbose else logging.INFO, format="%(asctime)s %(message)s", datefmt="%H:%M:%S")
    try:
        cfg = json.loads(Path(a.config).read_text(encoding="utf-8"))
        results = run_all(cfg, a.lane, a.dry_run, a.verify)
    except (SyncError, OSError, ValueError) as e:
        log.error("%s", e)
        return 2
    for r in results:
        for err in r.errors:
            log.error("[%s] %s", r.lane, err)
    return 1 if any(r.errors for r in results) else 0


if __name__ == "__main__":
    sys.exit(main())
