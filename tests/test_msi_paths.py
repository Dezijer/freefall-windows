"""Exercise the MSI client stage without a compiler, downloads or Windows."""

import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest
from test_check_msi import pe

REPO = Path(__file__).resolve().parents[1]
SCRIPT = Path("clients/windows/packaging/build-msi.ps1")
# build-msi.ps1 runs this on the client it built, so the fake checkout needs it.
CHECK_MSI = Path("scripts/ci/check_msi.py")


@pytest.mark.skipif(sys.platform != "win32" and not shutil.which("pwsh"), reason="needs PowerShell")
@pytest.mark.parametrize(
    ("checkout", "problem", "expected"),
    [
        ("plain", "", ""),
        ("work [2026]", "", ""),
        ("missing", "missing", "expected one Windows client from cargo, got 0"),
        ("duplicate", "duplicate", "expected one Windows client from cargo, got 2"),
        ("vcrt", "vcrt", "the client needs a Visual C++ runtime DLL (see above)"),
        ("failed", "failed", "dotnet publish failed"),
        ("incomplete", "incomplete", "incomplete self-contained desktop: missing coreclr.dll"),
    ],
)
def test_msi_uses_actual_artifacts_and_literal_paths(tmp_path, checkout, problem, expected):
    root = tmp_path / checkout
    script = root / SCRIPT
    script.parent.mkdir(parents=True)
    shutil.copyfile(REPO / SCRIPT, script)
    (root / CHECK_MSI).parent.mkdir(parents=True)
    shutil.copyfile(REPO / CHECK_MSI, root / CHECK_MSI)
    (root / "LICENSE").write_text("fixture", encoding="ascii")
    # A previous local build at the old hard-coded location must not ship.
    stale_exe = root / "clients/target/release/freefall-windows.exe"
    stale_exe.parent.mkdir(parents=True)
    stale_exe.write_bytes(b"wrong")
    exe = tmp_path / "target [custom]/release/freefall-windows.exe"
    exe.parent.mkdir(parents=True)
    client = pe(["KERNEL32.dll", "VCRUNTIME140.dll"] if problem == "vcrt" else ["KERNEL32.dll"])
    exe.write_bytes(client)
    stage = script.parent / "out/stage"
    stage.mkdir(parents=True)
    stale = stage / "stale.txt"
    stale.touch()

    command = r"""
    $ErrorActionPreference = 'Stop'
    function cargo {
        $global:LASTEXITCODE = 0
        if ($args -notcontains '--message-format=json-render-diagnostics') { throw 'no cargo JSON request' }
        if ($args -notcontains '--locked') { throw 'missing lock' }
        '{"reason":"compiler-artifact","target":{"name":"unrelated"},"executable":null}'
        $msg = @{reason='compiler-artifact'; target=@{name='freefall-windows'}; executable=$env:CLIENT} |
            ConvertTo-Json -Compress
        if ($env:PROBLEM -ne 'missing') { $msg }
        if ($env:PROBLEM -eq 'duplicate') { $msg }
        '{"reason":"build-finished","success":true}'
    }
    function dotnet {
        $global:LASTEXITCODE = if ($env:PROBLEM -eq 'failed') { 1 } else { 0 }
        if ($args[0] -ne 'publish' -or $args -notcontains 'win-x64') { throw 'wrong publish target' }
        $dir = $args[$args.IndexOf('--output') + 1]
        [IO.Directory]::CreateDirectory($dir) | Out-Null
        foreach ($name in 'Freefall.Desktop.exe', 'Freefall.Desktop.dll', 'Freefall.Desktop.runtimeconfig.json',
            'Freefall.Desktop.deps.json', 'defaults.toml', 'coreclr.dll', 'hostfxr.dll', 'PresentationFramework.dll') {
            if ($env:PROBLEM -eq 'incomplete' -and $name -eq 'coreclr.dll') { continue }
            [IO.File]::WriteAllText((Join-Path $dir $name), 'desktop')
        }
    }
    function Invoke-WebRequest { throw 'client-only build tried to download Python' }
    $script = Join-Path $env:CHECKOUT 'clients\windows\packaging\build-msi.ps1'
    $before = (Get-Location).Path
    try {
        & $script -ClientOnly -HostPython $env:TEST_PYTHON
        if ($env:EXPECTED) { throw 'invalid build succeeded' }
    } catch {
        if (-not $env:EXPECTED -or $_.Exception.Message -ne $env:EXPECTED) { throw }
    }
    if ($before -ne (Get-Location).Path) { throw 'working directory changed' }
    exit 0
    """
    subprocess.run(
        [shutil.which("pwsh") or "powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
        cwd=tmp_path,
        env={
            **os.environ,
            "CHECKOUT": str(root),
            "CLIENT": str(exe),
            "PROBLEM": problem,
            "EXPECTED": expected,
            "TEST_PYTHON": sys.executable,
        },
        check=True,
        timeout=30,
    )
    assert not stale.exists()
    if not problem:
        assert (stage / "bin" / exe.name).read_bytes() == client
        assert (stage / "desktop/Freefall.Desktop.exe").read_bytes() == b"desktop"
        assert not list(stage.parent.glob("*.msi"))
