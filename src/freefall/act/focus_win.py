"""The CLI's Windows foreground window, not just an app name or a PID.

An editor can have several windows. After a prompt only the same HWND,
still owned by the same process and GUI thread, may receive the approved
line. Ask Windows once; never launch a replacement or override a refusal.
"""

from __future__ import annotations

import ctypes
import ntpath
from ctypes import wintypes
from typing import NamedTuple

PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
# Never adopt a Windows sign-in, elevation or credentials prompt after a click.
_PROTECTED = frozenset({"consent.exe", "credentialuibroker.exe", "logonui.exe", "lockapp.exe", "winlogon.exe"})


class WindowTarget(NamedTuple):
    hwnd: int
    pid: int
    tid: int


def bind_foreground(user32) -> None:
    # HWND and HANDLE are pointer-sized, unlike ctypes' default c_int.
    user32.GetForegroundWindow.argtypes = []
    user32.GetForegroundWindow.restype = wintypes.HWND
    user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
    user32.GetWindowThreadProcessId.restype = wintypes.DWORD


def _api():
    user32 = ctypes.WinDLL("user32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    bind_foreground(user32)
    for fn in (user32.IsWindowEnabled, user32.IsWindowVisible, user32.IsIconic, user32.SetForegroundWindow):
        fn.argtypes = [wintypes.HWND]
        fn.restype = wintypes.BOOL
    kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.QueryFullProcessImageNameW.argtypes = [
        wintypes.HANDLE,
        wintypes.DWORD,
        wintypes.LPWSTR,
        ctypes.POINTER(wintypes.DWORD),
    ]
    kernel32.QueryFullProcessImageNameW.restype = wintypes.BOOL
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel32.CloseHandle.restype = wintypes.BOOL
    return user32, kernel32


def _owner(user32, hwnd: int) -> WindowTarget | None:
    if not hwnd:
        return None
    pid = wintypes.DWORD()
    tid = user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return WindowTarget(hwnd, pid.value, tid) if tid and pid.value else None


def foreground(user32) -> WindowTarget | None:
    """Window identity only, including while typing. No titles or field contents."""
    hwnd = user32.GetForegroundWindow()
    owner = _owner(user32, hwnd)
    return owner if owner and user32.GetForegroundWindow() == hwnd else None


class WindowsFrontApp:
    def __init__(self) -> None:
        self._user32, self._kernel32 = _api()

    def _usable(self, target: WindowTarget) -> bool:
        u = self._user32
        return bool(
            _owner(u, target.hwnd) == target
            and u.IsWindowVisible(target.hwnd)
            and u.IsWindowEnabled(target.hwnd)
            and not u.IsIconic(target.hwnd)
        )

    def front_pid(self) -> WindowTarget | None:
        target = foreground(self._user32)
        if not target or not self._usable(target) or not self.bundle_id(target):
            return None
        return target if foreground(self._user32) == target else None

    def activate(self, target: WindowTarget) -> bool:
        # SetForegroundWindow can legitimately refuse. The caller also reads
        # the foreground window back before it lets the line through.
        return bool(self.bundle_id(target) and self._usable(target) and self._user32.SetForegroundWindow(target.hwnd))

    def open_app(self, target: WindowTarget) -> bool:
        return False  # no fallback: opening an executable could create a different window

    def bundle_id(self, target: WindowTarget) -> str | None:
        """Executable basename only; never expose a local path to the log or prompt."""
        if _owner(self._user32, target.hwnd) != target:
            return None
        k = self._kernel32
        handle = k.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, target.pid)
        if not handle:
            return None
        try:
            buf = ctypes.create_unicode_buffer(32768)
            size = wintypes.DWORD(len(buf))
            if not k.QueryFullProcessImageNameW(handle, 0, buf, ctypes.byref(size)):
                return None
            name = ntpath.basename(buf.value)
            if not name.isprintable() or not name.lower().endswith(".exe") or name.lower() in _PROTECTED:
                return None
            return name
        finally:
            k.CloseHandle(handle)

    def app_name(self, target: WindowTarget) -> str | None:
        name = self.bundle_id(target)
        return name[:-4][:60] if name else None
