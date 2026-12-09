#!/usr/bin/env python3
"""
Branch Ops Tracker - local one-way FILE backup into real folders.

    <Backup_Root>/Staff/<Staff Name>/...        every uploaded file of that staff member
    <Backup_Root>/Licenses/<Branch Name>/...    only the license files of that branch

* Fully local and independent of the sync server: no network code, no server calls, and it
  never writes to the source.
* Real files and folders. No JSON dump (the app's own record/summary files are only
  READ to learn names and branches; they are not copied).
* Dynamic: whatever files/sub-folders exist for a staff member (Civil ID, Passport,
  Visa, Photo, any extra document field you add later) are mirrored. No fixed list.
* Strict one-way overwrite: added / edited / replaced files overwrite the backup copy;
  anything deleted in the source is deleted from the backup (no stale leftovers).
* Isolation: Staff files only ever go to Staff/<that person>/, license files only to
  Licenses/<that branch>/. Nothing outside Staff/ and Licenses/ in the backup root is
  ever touched, and the source is read-only.
* No prompts: it just runs. Safe to schedule (Task Scheduler / cron).

SOURCE: the folder that the app itself writes real files into (Settings -> Backup folder /
"Sync to folder"). It contains "Staff Tracker" and "License Tracker" folders (the script
also finds them one or two levels deeper, e.g. inside "Branch Ops Tracker").
The uploads live inside the browser, so this folder is how they reach the disk.

USAGE
    python branchops_folder_backup.py --source "D:/BranchOpsExport" --backup "E:/Backup_Root"
    python branchops_folder_backup.py --source ... --backup ... --dry-run
    python branchops_folder_backup.py --source ... --backup ... --verify      # compare SHA-256
    python branchops_folder_backup.py --source ... --backup ... --staff-src X --license-src Y

    from branchops_folder_backup import backup_all
    result = backup_all(source, backup_root)          # returns a dict of counters

Exit code: 0 ok, 1 finished with file errors, 2 refused / could not start.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import logging
import logging.handlers
import os
import re
import shutil
import sys
import time
import uuid
from pathlib import Path
from typing import Dict, List, Optional, Tuple

MARKER = ".branchops_backup_marker.json"
LOCK = ".branchops_backup.lock"
LOGFILE = "backup_sync.log"
TMP = ".bo_tmp"
STAFF_DIR, LIC_DIR = "Staff", "Licenses"
UNASSIGNED = "_Unassigned"
# bookkeeping files written by the app: read for names/branches, never copied
META_NAMES = {"staff_record.json", "staff_summary.csv", "licenses.json", "licenses.csv"}

log = logging.getLogger("branchops.folderbackup")


class BackupError(Exception):
    pass


# ----------------------------------------------------------------- names
_BAD = re.compile(r'[\\/:*?"<>|\x00-\x1f]+')
_RESERVED = {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1, 10)), *(f"LPT{i}" for i in range(1, 10))}


def sanitize(name: object, fallback: str = "Unnamed", limit: int = 100) -> str:
    """Make one path component safe on Windows, macOS and Linux (keeps Arabic/Unicode letters)."""
    s = _BAD.sub("_", str(name if name is not None else "")).strip().strip(".").strip()
    s = re.sub(r"\s+", " ", s)
    if not s:
        s = fallback
    if s.split(".")[0].upper() in _RESERVED:
        s = "_" + s
    if len(s) > limit:                       # keep the extension when shortening a file name
        stem, ext = os.path.splitext(s)
        s = stem[: max(1, limit - len(ext))].rstrip() + ext
    return s


def app_clean(v: object, fallback: str) -> str:
    """Same cleaning the app uses when it names files (so license files can be matched back)."""
    s = re.sub(r'[\\/:*?"<>|\x00-\x1f]+', "_", str(v if v not in (None, "") else fallback)).strip()
    return s or fallback


# ----------------------------------------------------------------- file helpers
def _sha(p: Path) -> str:
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for c in iter(lambda: f.read(1 << 20), b""):
            h.update(c)
    return h.hexdigest()


def _same(src: Path, dst: Path, verify: bool) -> bool:
    try:
        a, b = src.stat(), dst.stat()
    except OSError:
        return False
    if a.st_size != b.st_size:
        return False
    return _sha(src) == _sha(dst) if verify else abs(a.st_mtime - b.st_mtime) <= 2.0


def _rm(p: Path) -> None:
    def onerr(fn, path, _e):
        os.chmod(path, 0o700)
        fn(path)
    if p.is_symlink() or p.is_file():
        try:
            p.unlink()
        except PermissionError:
            os.chmod(p, 0o600)
            p.unlink()
    elif p.is_dir():
        shutil.rmtree(p, onerror=onerr)


def _copy(src: Path, dst: Path) -> None:
    """Write beside the destination, then replace in one step (never leaves half a file)."""
    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp = dst.with_name(dst.name + "." + uuid.uuid4().hex[:8] + TMP)
    try:
        shutil.copy2(src, tmp)
        os.replace(tmp, dst)
    finally:
        if tmp.exists():
            try:
                tmp.unlink()
            except OSError:
                pass


def _walk_files(root: Path) -> List[Path]:
    """All regular files below root (links are not followed)."""
    out: List[Path] = []
    for dp, dns, fns in os.walk(root, followlinks=False):
        dns[:] = sorted(d for d in dns if not os.path.islink(os.path.join(dp, d)))
        for fn in sorted(fns):
            p = Path(dp) / fn
            if not p.is_symlink() and not fn.endswith(TMP):
                out.append(p)
    return out


def _read_json(p: Path):
    try:
        return json.loads(p.read_text(encoding="utf-8-sig"))
    except Exception:
        return None


# ----------------------------------------------------------------- locate source folders
def find_sources(source: Path, staff_src: Optional[Path], lic_src: Optional[Path]) -> Tuple[Optional[Path], Optional[Path]]:
    def find(name: str) -> Optional[Path]:
        for depth_glob in (name, f"*/{name}", f"*/*/{name}"):
            for c in sorted(source.glob(depth_glob)):
                if c.is_dir():
                    return c
        return None
    return (staff_src or find("Staff Tracker"), lic_src or find("License Tracker"))


# ----------------------------------------------------------------- build the desired backup (plan)
Plan = Dict[str, Path]          # relative path inside Staff/ or Licenses/  ->  source file


def _unique(rel: str, taken: Dict[str, str], src: Path) -> str:
    """Case-insensitive uniqueness (Windows/macOS are case-insensitive)."""
    key = rel.lower()
    if key not in taken or taken[key] == str(src):
        taken[key] = str(src)
        return rel
    stem, ext = os.path.splitext(rel)
    n = 2
    while f"{stem}_{n}{ext}".lower() in taken:
        n += 1
    rel = f"{stem}_{n}{ext}"
    taken[rel.lower()] = str(src)
    return rel


def plan_staff(staff_src: Path) -> Plan:
    """Staff/<name>/<every file the staff member has, including sub-folders & new fields>."""
    plan: Plan = {}
    taken: Dict[str, str] = {}
    folders = sorted(d for d in staff_src.iterdir() if d.is_dir() and not d.is_symlink())
    owners: Dict[str, str] = {}              # sanitized folder -> source folder
    for d in folders:
        rec = _read_json(d / "staff_record.json") or {}
        base = sanitize(rec.get("name") or d.name, fallback=f"Staff_{rec.get('id', d.name)}")
        sid = sanitize(rec.get("id"), fallback="") if rec.get("id") not in (None, "") else ""
        folder = base
        if folder.lower() in owners and owners[folder.lower()] != str(d):      # two people, same name
            folder = f"{base}_{sid or sanitize(d.name)}"
            n = 2
            while folder.lower() in owners:
                folder, n = f"{base}_{sid or 'x'}_{n}", n + 1
        owners[folder.lower()] = str(d)
        for f in _walk_files(d):
            relparts = f.relative_to(d).parts
            if len(relparts) == 1 and relparts[0].lower() in META_NAMES:
                continue                                   # app bookkeeping, not an upload
            rel = "/".join([folder] + [sanitize(p, "File") for p in relparts])
            plan[_unique(rel, taken, f)] = f
        if not any(k.startswith(folder + "/") for k in plan):     # staff with no uploads still get a folder
            plan.setdefault(folder + "/", d)                      # marker handled in apply
    return plan


def plan_licenses(lic_src: Path) -> Plan:
    """Licenses/<branch>/<that branch's files>. Only license files; nothing from Staff."""
    plan: Plan = {}
    taken: Dict[str, str] = {}
    records = _read_json(lic_src / "licenses.json")
    records = records if isinstance(records, list) else []
    by_stem: Dict[str, str] = {}
    for r in records:
        if not isinstance(r, dict):
            continue
        branch = r.get("branch") or "Branch"
        stem = app_clean(f"{branch}_{r.get('type') or 'License'}_{r.get('number') or r.get('id')}", "License").lower()
        by_stem[stem] = sanitize(r.get("branch"), fallback=UNASSIGNED)
    for f in _walk_files(lic_src):
        rel_parts = f.relative_to(lic_src).parts
        if len(rel_parts) == 1:                              # flat file written by the app
            if rel_parts[0].lower() in META_NAMES:
                continue
            stem = os.path.splitext(rel_parts[0])[0].lower()
            branch = by_stem.get(stem)
            if branch is None:
                # fall back to the "<branch>_<type>_<number>" naming convention
                branch = sanitize(rel_parts[0].split("_", 1)[0], UNASSIGNED) if "_" in rel_parts[0] else UNASSIGNED
                log.warning("license file not in licenses.json, filed under '%s': %s", branch, rel_parts[0])
            rel = f"{branch}/{sanitize(rel_parts[0], 'File')}"
        else:                                                # already a <branch>/... layout
            rel = "/".join(sanitize(p, "File") for p in rel_parts)
        plan[_unique(rel, taken, f)] = f
    return plan


# ----------------------------------------------------------------- apply a plan to ONE lane folder
def apply_plan(lane: str, plan: Plan, target: Path, dry: bool, verify: bool, c: dict) -> None:
    """Make `target` equal the plan. Only touches files inside `target`."""
    target_str = str(target.resolve()) if target.exists() else str(target)
    want_files = {k for k in plan if not k.endswith("/")}
    want_dirs = {k.rstrip("/") for k in plan if k.endswith("/")}
    for k in want_files:                                    # every parent folder of a wanted file is wanted
        parts = k.split("/")
        for i in range(1, len(parts)):
            want_dirs.add("/".join(parts[:i]))
    want_lc_files = {k.lower() for k in want_files}
    want_lc_dirs = {k.lower() for k in want_dirs}

    # 1) remove everything in the backup lane that the source no longer has
    if target.exists():
        for dp, dns, fns in os.walk(target, topdown=False, followlinks=False):
            for fn in fns:
                p = Path(dp) / fn
                rel = p.relative_to(target).as_posix()
                if rel.lower() not in want_lc_files:
                    log.info("[%s] remove file   %s", lane, rel)
                    c["removed_files"] += 1
                    if not dry:
                        try:
                            _rm(p)
                        except OSError as e:
                            c["errors"].append(f"remove {p}: {e}")
            for dn in dns:
                p = Path(dp) / dn
                rel = p.relative_to(target).as_posix()
                if rel.lower() not in want_lc_dirs or p.is_symlink():
                    log.info("[%s] remove folder %s", lane, rel)
                    c["removed_dirs"] += 1
                    if not dry:
                        try:
                            _rm(p)
                        except OSError as e:
                            c["errors"].append(f"remove {p}: {e}")
        # a file where the source now has a folder (or the reverse)
        for d in sorted(want_dirs):
            p = target / d
            if p.exists() and not p.is_dir() and not dry:
                _rm(p)

    # 2) create folders, copy / overwrite files
    if not dry:
        target.mkdir(parents=True, exist_ok=True)
        for d in sorted(want_dirs):
            (target / d).mkdir(parents=True, exist_ok=True)
    for rel in sorted(want_files):
        src, dst = plan[rel], target / rel
        try:
            if dst.is_dir() and not dry:
                _rm(dst)
            if dst.exists() and _same(src, dst, verify):
                c["unchanged"] += 1
                continue
            existed = dst.exists()
            log.info("[%s] %s %s", lane, "overwrite" if existed else "add      ", rel)
            if not dry:
                _copy(src, dst)
            c["overwritten" if existed else "added"] += 1
        except OSError as e:
            c["errors"].append(f"{src} -> {dst}: {e}")
            log.error("[%s] FAILED %s: %s", lane, rel, e)


# ----------------------------------------------------------------- safety, lock, logging
class _Lock:
    def __init__(self, root: Path, dry: bool):
        self.p, self.dry, self.fd = root / LOCK, dry, None

    def __enter__(self):
        if self.dry:
            return self
        try:
            self.fd = os.open(self.p, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        except FileExistsError:
            if time.time() - self.p.stat().st_mtime < 6 * 3600:
                raise BackupError("Another backup run is still active (lock file present).")
            self.p.unlink()
            self.fd = os.open(self.p, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        os.write(self.fd, str(os.getpid()).encode())
        return self

    def __exit__(self, *a):
        if self.fd is not None:
            os.close(self.fd)
            try:
                self.p.unlink()
            except OSError:
                pass


def _setup_logging(root: Optional[Path], verbose: bool) -> None:
    log.setLevel(logging.DEBUG if verbose else logging.INFO)
    if log.handlers:
        return
    fmt = logging.Formatter("%(asctime)s %(levelname)-7s %(message)s", "%Y-%m-%d %H:%M:%S")
    sh = logging.StreamHandler(sys.stdout)
    sh.setFormatter(fmt)
    log.addHandler(sh)
    if root is not None and root.is_dir():
        fh = logging.handlers.RotatingFileHandler(root / LOGFILE, maxBytes=1_000_000, backupCount=3, encoding="utf-8")
        fh.setFormatter(fmt)
        log.addHandler(fh)


def _check_paths(source: Path, backup: Path) -> None:
    s, b = source.resolve(), backup.resolve()
    if not s.is_dir():
        raise BackupError(f"Source folder not found: {s}")
    if s == b or b in s.parents or s in b.parents:
        raise BackupError("Source and backup must be separate, non-nested folders.")
    if b.parent == b:
        raise BackupError("The backup root cannot be a drive root.")


# ----------------------------------------------------------------- public entry point
def backup_all(source: str, backup_root: str, staff_src: Optional[str] = None, license_src: Optional[str] = None,
               dry_run: bool = False, verify: bool = False, allow_empty: bool = False, verbose: bool = False) -> dict:
    source_p, root = Path(os.path.expanduser(source)), Path(os.path.expanduser(backup_root))
    _check_paths(source_p, root)
    if not dry_run:
        root.mkdir(parents=True, exist_ok=True)
    _setup_logging(root if root.exists() else None, verbose)
    t0 = time.time()

    s_src, l_src = find_sources(source_p, Path(staff_src) if staff_src else None, Path(license_src) if license_src else None)
    if s_src is None and l_src is None:
        raise BackupError(f"No 'Staff Tracker' or 'License Tracker' folder found under {source_p}. "
                          "Run the app's folder backup first, or pass --staff-src / --license-src.")

    staff_t, lic_t = root / STAFF_DIR, root / LIC_DIR
    marker = root / MARKER
    if not marker.exists() and not dry_run:
        for t in (staff_t, lic_t):
            if t.exists() and any(t.iterdir()):
                raise BackupError(f"'{t}' already has content that this tool did not create. "
                                  "Use an empty backup folder (or delete that folder yourself first).")

    result = {"added": 0, "overwritten": 0, "unchanged": 0, "removed_files": 0, "removed_dirs": 0, "errors": []}
    with _Lock(root, dry_run):
        if not dry_run and not marker.exists():
            marker.write_text(json.dumps({"tool": "branchops_folder_backup", "source": str(source_p),
                                          "created": time.strftime("%Y-%m-%d %H:%M:%S")}, indent=2), encoding="utf-8")
        log.info("Backup started%s: %s -> %s", " (DRY RUN)" if dry_run else "", source_p, root)
        for lane, src, planner, tgt in (("Staff", s_src, plan_staff, staff_t), ("Licenses", l_src, plan_licenses, lic_t)):
            if src is None:
                log.warning("[%s] no source folder found - this lane is skipped and left untouched", lane)
                continue
            try:
                plan = planner(src)
            except OSError as e:
                result["errors"].append(f"[{lane}] cannot read source {src}: {e}")
                log.error("[%s] cannot read source: %s", lane, e)
                continue
            has_target = tgt.exists() and any(tgt.rglob("*"))
            if not plan and has_target and not allow_empty:
                msg = (f"[{lane}] source has no files but the backup does - refusing to wipe it "
                       f"(is the source drive connected?). Use --allow-empty if this is intended.")
                result["errors"].append(msg)
                log.error(msg)
                continue
            c = {"added": 0, "overwritten": 0, "unchanged": 0, "removed_files": 0, "removed_dirs": 0, "errors": []}
            apply_plan(lane, plan, tgt, dry_run, verify, c)
            log.info("[%s] added %d, overwritten %d, unchanged %d, removed %d file(s) + %d folder(s), errors %d",
                     lane, c["added"], c["overwritten"], c["unchanged"], c["removed_files"], c["removed_dirs"], len(c["errors"]))
            for k in ("added", "overwritten", "unchanged", "removed_files", "removed_dirs"):
                result[k] += c[k]
            result["errors"] += c["errors"]
    log.info("Backup finished in %.1fs - %s", time.time() - t0,
             "OK" if not result["errors"] else f"{len(result['errors'])} problem(s), see log")
    return result


def main(argv: Optional[List[str]] = None) -> int:
    ap = argparse.ArgumentParser(description="One-way local file backup into real Staff/ and Licenses/ folders.")
    ap.add_argument("--source", required=True, help="folder written by the app (contains 'Staff Tracker' / 'License Tracker')")
    ap.add_argument("--backup", required=True, help="Backup_Root (gets Staff/ and Licenses/)")
    ap.add_argument("--staff-src", help="explicit 'Staff Tracker' folder")
    ap.add_argument("--license-src", help="explicit 'License Tracker' folder")
    ap.add_argument("--dry-run", action="store_true", help="log what would change; change nothing")
    ap.add_argument("--verify", action="store_true", help="compare contents (SHA-256) instead of size + time")
    ap.add_argument("--allow-empty", action="store_true", help="allow wiping a lane whose source is empty")
    ap.add_argument("-v", "--verbose", action="store_true")
    a = ap.parse_args(argv)
    try:
        r = backup_all(a.source, a.backup, a.staff_src, a.license_src, a.dry_run, a.verify, a.allow_empty, a.verbose)
    except (BackupError, OSError) as e:
        _setup_logging(None, False)
        log.error("%s", e)
        return 2
    return 1 if r["errors"] else 0


if __name__ == "__main__":
    sys.exit(main())
