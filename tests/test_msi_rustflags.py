"""The MSI build's remapping flags are temporary, even when Cargo fails."""

import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

SCRIPT = Path("clients/windows/packaging/build-msi.ps1")


@pytest.mark.skipif(sys.platform != "win32" and not shutil.which("pwsh"), reason="needs PowerShell")
@pytest.mark.parametrize("original", [None, "-C debuginfo=2"])
@pytest.mark.parametrize("outcome", ["success", "failure", "throw"])
def test_msi_restores_rustflags(tmp_path, original, outcome):
    (tmp_path / "LICENSE").write_text("test", encoding="ascii")
    script = tmp_path / SCRIPT
    script.parent.mkdir(parents=True)
    shutil.copyfile(Path(__file__).resolve().parents[1] / SCRIPT, script)
    client = tmp_path / "clients/target/release/freefall-windows.exe"
    client.parent.mkdir(parents=True)
    client.write_bytes(b"fixture")
    env = dict(os.environ, CARGO_OUTCOME=outcome)
    if original is None:
        env.pop("RUSTFLAGS", None)
    else:
        env["RUSTFLAGS"] = original

    if original is None:
        env.pop("CARGO_ENCODED_RUSTFLAGS", None)
    else:
        env["CARGO_ENCODED_RUSTFLAGS"] = "-C\x1fdebuginfo=1"

    command = r"""
    $ErrorActionPreference = 'Stop'
    $before = $env:RUSTFLAGS
    $encoded = $env:CARGO_ENCODED_RUSTFLAGS
    function cargo {
        $global:observed = $env:CARGO_ENCODED_RUSTFLAGS
        if ($env:CARGO_OUTCOME -eq 'throw') { throw 'cannot start cargo' }
        $global:LASTEXITCODE = if ($env:CARGO_OUTCOME -eq 'failure') { 1 } else { 0 }
        $exe = Join-Path (Get-Location) 'clients\target\release\freefall-windows.exe'
        @{ reason = 'compiler-artifact'; target = @{ name = 'freefall-windows' }; executable = $exe } |
            ConvertTo-Json -Compress
    }
    function dotnet { throw 'stopped before publish' }
    $expected = @{ success = 'stopped before publish'; failure = 'cargo build failed'; throw = 'cannot start cargo' }
    try {
        & .\clients\windows\packaging\build-msi.ps1 -ClientOnly
    } catch {
        if ($_.Exception.Message -ne $expected[$env:CARGO_OUTCOME]) { throw }
        if (($observed -split [char]31).Length -ne 2 -or $observed -notlike '*--remap-path-prefix=*=freefall*--remap-path-prefix=*=cargo*') {
            throw 'missing remapping flags'
        }
        if ($before -cne $env:RUSTFLAGS) { throw 'RUSTFLAGS changed' }
        if ($encoded -cne $env:CARGO_ENCODED_RUSTFLAGS) { throw 'CARGO_ENCODED_RUSTFLAGS changed' }
        exit 0
    }
    exit 1
    """
    subprocess.run(
        [shutil.which("pwsh") or "powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
        cwd=tmp_path,
        env=env,
        timeout=30,
        check=True,
    )
