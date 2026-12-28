"""Read-only checks for a sandboxed test run. Never overwrite a concurrent save."""
from __future__ import annotations

from contextlib import contextmanager
import hashlib
import os
from pathlib import Path


def player_prefs(registry):
    """Distinguish a missing HKCU key from an empty key, preserving value types."""
    def snapshot(key):
        subkeys, count, _ = registry.QueryInfoKey(key)
        values = {}
        children = {}
        for i in range(count):
            name, data, kind = registry.EnumValue(key, i)
            values[name] = (kind, data)
        for i in range(subkeys):
            name = registry.EnumKey(key, i)
            with registry.OpenKey(key, name) as child:
                children[name] = snapshot(child)
        return values, children

    try:
        root = registry.OpenKey(registry.HKEY_CURRENT_USER, r"Software\rose-engine\SIGNALIS")
    except FileNotFoundError:
        return None
    with root:
        return snapshot(root)


def tree_snapshot(root: Path):
    if not root.exists():
        return None
    hashes = {}
    for entry in root.rglob("*"):
        if entry.is_dir():
            hashes[entry.relative_to(root)] = None
        elif entry.is_file():
            with entry.open("rb") as stream:
                hashes[entry.relative_to(root)] = hashlib.file_digest(stream, "sha256").digest()
    return hashes


def _known_local_low() -> Path:
    import ctypes
    from uuid import UUID

    # FOLDERID_LocalAppDataLow, with Windows GUID byte order.
    folder = UUID("A520A1A4-1780-4FF6-BD18-167343C5AF16").bytes_le
    get_path = ctypes.windll.shell32.SHGetKnownFolderPath
    get_path.argtypes = (ctypes.c_void_p, ctypes.c_ulong, ctypes.c_void_p,
                         ctypes.POINTER(ctypes.c_wchar_p))
    get_path.restype = ctypes.c_long
    value = ctypes.c_wchar_p()
    try:
        if get_path(folder, 0, None, ctypes.byref(value)) != 0 or not value.value:
            raise OSError("Could not resolve LocalAppDataLow")
        return Path(value.value)
    finally:
        ctypes.windll.ole32.CoTaskMemFree(value)


def local_low() -> Path:
    try:
        return _known_local_low()
    except (AttributeError, OSError):
        return Path(os.environ.get("USERPROFILE") or Path.home()) / "AppData" / "LocalLow"


@contextmanager
def verify_read_only(game: Path):
    """Check the install (including SIGNALIS_Data/save), LocalLow and PlayerPrefs."""
    import winreg

    local = local_low() / "rose-engine" / "SIGNALIS"

    def snapshot():
        return {"installation": tree_snapshot(game), "LocalLow": tree_snapshot(local),
                "PlayerPrefs": player_prefs(winreg)}

    before = snapshot()
    try:
        yield
    finally:
        changed = [key for key, value in snapshot().items() if before[key] != value]
        if changed:
            raise RuntimeError("Read-only check failed for " + ", ".join(changed))
