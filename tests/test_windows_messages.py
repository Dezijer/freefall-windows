"""Windows startup diagnostics, tested without a network or speech model."""

import asyncio
import io
from types import SimpleNamespace

import pytest

from freefall import cli, platforms
from freefall.config import Config
from freefall.server.session import Session
from brain_host import as_brain_host


@pytest.fixture
def windows(monkeypatch):
    as_brain_host(monkeypatch, "windows")
    monkeypatch.setattr(cli, "local_platform", platforms.local_platform)


def test_windows_startup_uses_powershell_and_does_not_print_keys(windows, monkeypatch):
    cfg = Config(provider="openrouter:x/y", decider="local", stt="whisper-local")
    monkeypatch.delenv("OPENROUTER_API_KEY", raising=False)
    monkeypatch.delenv("FREEFALL_APP_KEYS", raising=False)
    notes = "\n".join(cli.serve_notes(cfg))
    assert "$env:OPENROUTER_API_KEY" in notes and "PowerShell" in notes
    assert "audio stays on this PC" in notes
    assert "export " not in notes and "Freefall.app" not in notes
    monkeypatch.setenv("OPENROUTER_API_KEY", "test-key-never-show")
    monkeypatch.setenv("FREEFALL_APP_KEYS", "OPENROUTER_API_KEY")
    notes = "\n".join(cli.serve_notes(cfg))
    assert "uses OPENROUTER_API_KEY, from Freefall" in notes
    assert "Keychain" not in notes and "test-key-never-show" not in notes


def test_bundled_windows_brain_redirected_output_survives_non_latin_paths(windows, monkeypatch):
    out, err = (io.TextIOWrapper(io.BytesIO(), encoding="cp1252", write_through=True) for _ in range(2))
    monkeypatch.setattr(cli, "sys", SimpleNamespace(stdout=out, stderr=err))
    monkeypatch.delenv("FREEFALL_EXIT_WITH_APP", raising=False)
    cli._windows_app_streams()
    assert out.encoding == err.encoding == "cp1252"  # no change to unrelated pipes
    monkeypatch.setenv("FREEFALL_EXIT_WITH_APP", "1")
    cli._windows_app_streams()
    for stream in (out, err):
        text = "Путь к папке: документы 🗂"
        stream.write(text)
        assert stream.buffer.getvalue().decode("utf-8") == text


@pytest.mark.parametrize(
    "base", ["http://user:my-secret@127.0.0.1:8178/v1", "http://[bad]/my-secret", "ftp://127.0.0.1/my-secret"]
)
def test_windows_invalid_speech_url_never_prints_credentials(windows, monkeypatch, base):
    monkeypatch.setenv("FREEFALL_WHISPER_LOCAL_BASE_URL", base)
    cfg = Config(stt="whisper-local", provider="fake:demo")
    status, fix = cli.voice_check(cfg)
    assert "REFUSED" in status and fix
    assert "my-secret" not in "\n".join([status, fix, *cli.serve_notes(cfg)])


def test_windows_local_voice_refusal_identifies_the_pc_without_streaming(windows, tmp_path):
    async def down(_):
        return "not running"

    cfg = Config(stt="whisper-local", live_provider="gemini-live:test", data_dir=str(tmp_path))
    line, fix = cli.voice_check(cfg, probe=down)
    assert "this PC" in line and "this PC" in fix and "whisper-server" in fix

    async def run():
        session = Session(cfg)
        session.platform = "windows"
        try:
            with pytest.raises(ValueError, match="voice stays on this PC"):
                await session.live_start()
            assert session.live is None
        finally:
            await session.close()

    asyncio.run(run())
