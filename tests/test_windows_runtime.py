"""Exercise the Windows CLI with generated frames, fake Win32 and no desktop.

No real input, hook, foreground change, process query or model connection.
"""

import asyncio
import ctypes
import sys
from ctypes import wintypes
from types import SimpleNamespace

import pytest
from PIL import Image

from brain_host import as_brain_host
from freefall import cli, decide, instant, providers, safety
from freefall.act import backend, executor, focus, focus_win, interrupt, windows
from freefall.act.events import OSEvent
from freefall.act.executor import Executor
from freefall.act.focus_win import WindowTarget, WindowsFrontApp
from freefall.capture import backends, displays
from freefall.clock import SessionClock
from freefall.commands import Command, parse_line
from freefall.decide.fake import FakeDecider
from freefall.providers.fake import FakeProvider
from freefall.safety.killswitch import KillSwitch
from freefall.types import DisplayGeometry

EDITOR, TERMINAL, OTHER_DOCUMENT = 0x100000123, 0x200000234, 0x300000345


class Desktop:
    front = EDITOR
    allow = True
    blocked = False
    image = r"C:\Users\Private\Editor.exe"
    down = set()
    partial = None

    def __init__(self):
        self.owners = {EDITOR: (10, 20), TERMINAL: (30, 40), OTHER_DOCUMENT: (10, 20)}
        self.activated = []
        self.sent = []
        self.handles = set()
        self.backend = windows.WindowsBackend.__new__(windows.WindowsBackend)
        self.backend._user32 = self

    def GetForegroundWindow(self):
        return self.front

    def GetWindowThreadProcessId(self, hwnd, pid):
        owner, tid = self.owners.get(hwnd, (0, 0))
        ctypes.cast(pid, ctypes.POINTER(wintypes.DWORD))[0] = owner
        return tid

    def IsWindowEnabled(self, hwnd):
        return not self.blocked

    def IsWindowVisible(self, hwnd):
        return True

    def IsIconic(self, hwnd):
        return False

    def SetForegroundWindow(self, hwnd):
        self.activated.append(hwnd)
        if self.allow:
            self.front = hwnd
        return self.allow

    def OpenProcess(self, rights, inherit, pid):
        assert rights == 0x1000 and not inherit
        self.handles.add(pid)
        return pid

    def QueryFullProcessImageNameW(self, handle, flags, buffer, size):
        if self.image is None:
            return False
        buffer.value = self.image if handle == 10 else r"C:\Windows\Terminal.exe"
        return True

    def CloseHandle(self, handle):
        self.handles.remove(handle)
        return True

    def MapVirtualKeyW(self, vk, mode):
        return 30

    def GetAsyncKeyState(self, vk):
        return 0x8000 if vk in self.down else 0

    def SendInput(self, count, array, size):
        assert size == ctypes.sizeof(windows.INPUT)
        records = ctypes.cast(array, ctypes.POINTER(windows.INPUT))[:count]
        self.sent.append((self.front, [(r.ki.wVk, r.ki.wScan, r.ki.dwFlags) for r in records]))
        return count if self.partial is None else self.partial


@pytest.fixture
def desktop(monkeypatch):
    as_brain_host(monkeypatch, "windows")
    d = Desktop()
    monkeypatch.setattr(focus_win, "_api", lambda: (d, d))
    monkeypatch.setattr(ctypes, "get_last_error", lambda: 0, raising=False)
    return d


@pytest.mark.parametrize("name", [None, "CredentialUIBroker.exe", "CONSENT.EXE", "logonui.exe", "fake\nname.exe"])
def test_unreadable_or_protected_window_cannot_be_adopted(desktop, name):
    desktop.image = name
    reader = WindowsFrontApp()
    assert reader.front_pid() is None
    assert not reader.activate(WindowTarget(EDITOR, 10, 20))
    assert not desktop.activated and not desktop.handles


def test_front_window_uses_pid_thread_and_handle_not_titles_or_paths(desktop):
    reader = WindowsFrontApp()
    target = reader.front_pid()
    assert target == WindowTarget(EDITOR, 10, 20)
    assert reader.bundle_id(target) == "Editor.exe" and reader.app_name(target) == "Editor"
    desktop.front = OTHER_DOCUMENT
    assert reader.front_pid() != target
    desktop.front = TERMINAL
    desktop.owners[EDITOR] = (10, 999)
    assert not reader.activate(target)
    desktop.owners[EDITOR] = (99, 20)
    assert not reader.activate(target)
    assert not desktop.activated and not desktop.handles


@pytest.mark.parametrize("case", ["approved", "declined", "activation refused", "owner changed", "no foreground"])
def test_cli_confirmation_rechecks_the_exact_editor(monkeypatch, tmp_path, capsys, desktop, case):
    # Exercise the real CLI entry point and planner, replacing all desktop
    # and model I/O before entering them.
    win = SimpleNamespace(platform="win32")
    for module in (cli, focus):
        monkeypatch.setattr(module, "sys", win)
    cfg = cli.Config(
        provider="ollama:test", decider="local", max_turns=1, data_dir=str(tmp_path), runs_dir=str(tmp_path)
    )
    monkeypatch.setattr(cli, "load_config", lambda *_: cfg)
    script = 'type "Да😀"\ndone "typed"\n'
    monkeypatch.setattr(providers, "get_provider", lambda *_: FakeProvider(script=script))
    monkeypatch.setattr(decide, "get_decider", lambda *_: FakeDecider({"risk": 4, "step_done": 1}))
    monkeypatch.setattr(backend, "make_input_backend", lambda live: desktop.backend)
    monkeypatch.setattr(displays, "pick_display", lambda _: DisplayGeometry(1, 0, 0, 64, 48))
    monkeypatch.setattr(displays, "cursor_position", lambda: (0, 0))
    capture = SimpleNamespace(name="fake", grab=lambda *_: Image.new("RGB", (64, 48)))
    monkeypatch.setattr(backends, "make_backend", lambda *_: capture)
    monkeypatch.setattr(interrupt.UserInputMonitor, "start", lambda self: self)
    monkeypatch.setattr(interrupt.UserInputMonitor, "stop", lambda self: None)

    asked = []

    async def confirm(cmd, verdict):
        asked.append(cmd.raw)
        assert not desktop.sent
        desktop.front = None if case == "no foreground" else TERMINAL
        desktop.allow = case != "activation refused"
        if case == "owner changed":
            desktop.owners[EDITOR] = (99, 20)
        return case != "declined"

    monkeypatch.setattr(safety, "terminal_confirm", confirm)
    status = cli.main(["run", "--text", "fill this field", "--live", "--yes-live"])
    out = capsys.readouterr().out
    assert asked == ['type "Да😀"'], out
    assert not desktop.handles
    if case == "approved":
        assert desktop.activated == [EDITOR] and status == 0, out
        assert [w for w, _ in desktop.sent] == [EDITOR] * 3
        assert [r[0][1] for _, r in desktop.sent] == [ord("Д"), ord("а"), 0xD83D]
        assert len(desktop.sent[-1][1]) == 4  # both UTF-16 surrogates together
    else:
        assert status == 1 and not desktop.sent, out
        if case == "declined":
            assert not desktop.activated
        else:
            assert "target app is not in front" in out


@pytest.mark.parametrize("why", ["switch", "modifier", "takeover", "stop", "same process"])
def test_typing_stops_during_the_first_gap_and_releases_held_keys(monkeypatch, desktop, why):
    ex = Executor(desktop.backend, SessionClock(), live=True)
    pauses = []
    ex.user_event_count = lambda: int(why == "takeover" and bool(pauses))

    async def pause(delay):
        if delay:
            pauses.append(delay)
            if why == "stop":
                ex.killswitch.trigger("Esc pressed twice")
            elif why == "switch":
                desktop.front = TERMINAL
            elif why == "same process":
                desktop.front = OTHER_DOCUMENT
            elif why == "modifier":
                desktop.down = {windows.VK_NAMES["rightshift"]}

    monkeypatch.setattr(executor, "asyncio", SimpleNamespace(sleep=pause))
    asyncio.run(ex.execute(parse_line("hold shift"), None))
    result = asyncio.run(ex.execute(parse_line('type "abc"'), None))
    assert pauses == [0.015] and result.error and not result.injected
    assert [e.text for e in result.events] == ["a"]
    assert len(desktop.sent) == 3  # Shift down, a down/up, Shift up
    assert desktop.sent[-1][1] == [(0xA0, 30, windows.KEYEVENTF_KEYUP)]
    assert not ex.held.keys


def test_crlf_across_a_chunk_boundary_only_posts_one_return(desktop):
    ex = Executor(desktop.backend, SessionClock(), live=True)
    desktop.backend.type_gap_s = 0
    cmd = Command("type", {"text": "я" * 19 + "\r\n😀"}, 'type "..."')
    result = asyncio.run(ex.execute(cmd, None))
    assert not result.error
    assert len(desktop.sent) == 21
    assert desktop.sent[-2][1] == [(13, 30, 0), (13, 30, 2)]
    assert len(desktop.sent[-1][1]) == 4


def test_partial_send_only_tries_to_release_the_dangling_key(desktop):
    desktop.partial = 1
    ex = Executor(desktop.backend, SessionClock(), live=True)
    result = asyncio.run(ex.execute(parse_line('type "AB"'), None))
    assert "SendInput failed" in result.error and not result.injected
    assert len(desktop.sent) == 2
    assert desktop.sent[1][1] == [(0, ord("A"), windows.KEYEVENTF_UNICODE | windows.KEYEVENTF_KEYUP)]


def test_stale_display_can_still_release_the_button(desktop):
    desktop.backend._virtual_screen = lambda: (0, 0, 0, 0)
    sent = []
    desktop.backend._dispatch = sent.extend
    with pytest.raises(ValueError, match="outside"):
        desktop.backend.post(OSEvent("mouse_down", 12, 34))
    desktop.backend.post(OSEvent("mouse_up", 12, 34))
    assert [r.mi.dwFlags for r in sent] == [windows.MOUSEEVENTF_LEFTUP]


def test_unavailable_key_does_not_press_the_first_modifier(desktop):
    ex = Executor(desktop.backend, SessionClock(), live=True)
    result = asyncio.run(ex.execute(parse_line("press ctrl+fn"), None))
    assert result.error and not desktop.sent


@pytest.mark.parametrize("cause", ["quit", "exception", "shutdown"])
def test_windows_hook_loss_stops_the_session_but_normal_shutdown_does_not(monkeypatch, cause):
    def run_hook(monitor):
        monitor._ready.set()
        if cause == "exception":
            raise OSError("lost hook")
        if cause == "shutdown":
            monitor.stop()

    monkeypatch.setattr(interrupt, "sys", SimpleNamespace(platform="win32"))
    module = SimpleNamespace(run_hook=run_hook, stop_hook=lambda _: None)
    monkeypatch.setitem(sys.modules, "freefall.act.interrupt_win", module)
    ks = KillSwitch()
    released = []
    monitor = interrupt.UserInputMonitor(ks, on_kill=lambda: released.append(True))
    monitor._run()
    if cause == "shutdown":
        assert not ks.stopped and not released and not monitor.error
    else:
        assert ks.stopped and released == [True] and ks.reason == monitor.error


@pytest.mark.parametrize(
    ("spoken", "line", "vk"),
    [
        ("press backspace", "press backspace", 0x08),
        ("press ctrl bksp", "press control+backspace", 0x08),
        ("press delete", "press forwarddelete", 0x2E),
        ("press shift + del", "press shift+forwarddelete", 0x2E),
        ("press ctrl++", "press control++", 0xBB),
    ],
)
def test_windows_instant_shortcuts_survive_the_wire_round_trip(desktop, spoken, line, vk):
    intent = instant.match(spoken, platform="windows")
    assert instant.plan(intent, 10, 10) == [line]
    command = parse_line(line)
    assert windows.VK_NAMES[command.args["keys"][-1]] == vk
    if spoken == "press shift + del":
        assert safety.SafetyGate(platform="windows").rule_check(command).action == "confirm"
