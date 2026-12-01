# Scaffold build for Valheaven version.dll (x64). Requires CMake + MSVC.
param(
    [string]$Config = 'RelWithDebInfo',
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Resolve-CMake {
    $cmd = Get-Command cmake -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $vs = & $vswhere -latest -products * -property installationPath
        if ($vs) {
            $candidate = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
            if (Test-Path -LiteralPath $candidate) { return $candidate }
        }
    }
    foreach ($p in @(
        'C:\Program Files\CMake\bin\cmake.exe',
        'C:\Program Files (x86)\CMake\bin\cmake.exe'
    )) {
        if (Test-Path -LiteralPath $p) { return $p }
    }
    throw 'cmake.exe not found. Install Visual Studio CMake tools or add cmake to PATH.'
}

$cmake = Resolve-CMake
& (Join-Path $PSScriptRoot 'Embed-Payload.ps1') -RepoRoot $RepoRoot

# version.dll and version.pdb save the folders they were built in, and the temp folder. Both would include your
# Windows username, so build in a folder outside your user folder, which is deleted afterward.
$work = Join-Path $env:ProgramData ('Valheaven-' + [guid]::NewGuid().ToString('N'))
$temp, $tmp = $env:TEMP, $env:TMP
try {
    New-Item -ItemType Directory -Path "$work\src", "$work\temp" | Out-Null
    Copy-Item -Path "$PSScriptRoot\*" -Include '*.c', '*.h', '*.rc', '*.def', '*.bin', 'CMakeLists.txt' -Destination "$work\src"
    $env:TEMP = $env:TMP = "$work\temp"

    # No -G: CMake picks the installed Visual Studio.
    & $cmake -S "$work\src" -B "$work\build" -A x64
    if ($LASTEXITCODE -ne 0) { throw "cmake configure failed: $LASTEXITCODE" }
    & $cmake --build "$work\build" --config $Config
    if ($LASTEXITCODE -ne 0) { throw "cmake build failed: $LASTEXITCODE" }

    foreach ($name in 'version.dll', 'version.pdb') {
        $target = Join-Path $RepoRoot $name
        Copy-Item -LiteralPath "$work\build\$Config\$name" -Destination $target -Force
        Write-Host "Ship artifact: $target"
    }
}
finally {
    $env:TEMP, $env:TMP = $temp, $tmp
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Continue }
}
