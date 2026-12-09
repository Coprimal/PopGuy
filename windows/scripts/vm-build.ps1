<#
.SYNOPSIS
    Builds the PopGuy Windows app inside the Windows VM (Windows PowerShell 5.1), instead of waiting for CI.

.DESCRIPTION
    Run by windows/scripts/vm-build.sh on the Mac, which first mirrors the sources to the shared
    Z:\Downloads\PopGuyBuild-src (windows\ plus the macos\ files the Windows projects link). This script mirrors
    them onto C:\Build\PopGuy\src (robocopy /MIR keeps the timestamps, so MSBuild stays incremental, and deletes
    removed files; bin and obj stay), then publishes the app per architecture exactly as the package job of
    .github/workflows/windows.yml does: an unpackaged, self-contained folder in C:\Build\PopGuy\app\<arch>, with
    popguy-edit.exe in its bin\ folder, checked like CI's "Check artifact contents" step. NuGet packages live in
    C:\Build\PopGuy\nuget. Builds on C:, never on Z:. Refuses to run while another PopGuy build
    (C:\Build\PopGuy\.lock) or another project's build runs in the VM.

.PARAMETER Arch
    arm64, x64 or both. x64 is cross-built on this ARM64 host (and runs emulated).

.PARAMETER Configuration
    Debug or Release, for PopGuy.exe. popguy-edit.exe is always Release, as CI ships it.

.PARAMETER Test
    Also run the PopGuy.Tests (without the NativeLLM category) and PopGuy.Platform.Tests tests.

.PARAMETER NoApp
    Skip the app publish and its folder check (with -Test: tests only).
#>
param(
    [ValidateSet('arm64', 'x64', 'both')] [string] $Arch = 'arm64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [switch] $Test,
    [switch] $NoApp
)

$ErrorActionPreference = 'Stop'
$source = 'Z:\Downloads\PopGuyBuild-src'
$root = 'C:\Build\PopGuy'
$src = Join-Path $root 'src'
$appRoot = Join-Path $root 'app'
$lock = Join-Path $root '.lock'
$sdkPin = '10.0.402'

$env:Path = "$env:Path;C:\Program Files\dotnet"
# With the trailing backslash, as NuGet's own default package root has one ($(NuGetPackageRoot) paths append to it).
$env:NUGET_PACKAGES = 'C:\Build\PopGuy\nuget\'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Invoke-Step([string] $name, [scriptblock] $block) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $global:LASTEXITCODE = 0
    & $block
    if ($global:LASTEXITCODE -ne 0) { throw "$name failed (exit $global:LASTEXITCODE)" }
    '==> {0}: {1:N1} s' -f $name, $sw.Elapsed.TotalSeconds
}

# The PE header's machine field (0xAA64 = ARM64, 0x8664 = x64), as windows.yml reads it.
function Get-PeMachine([string] $path) {
    $fs = [IO.File]::OpenRead($path)
    try {
        $br = New-Object IO.BinaryReader($fs)
        if ($br.ReadUInt16() -ne 0x5A4D) { throw "No MZ header: $path" }
        $fs.Position = 0x3C
        $fs.Position = $br.ReadInt32()
        if ($br.ReadUInt32() -ne 0x4550) { throw "No PE signature: $path" }
        return [int]$br.ReadUInt16()
    } finally { $fs.Dispose() }
}

function Invoke-Robocopy([string] $from, [string] $to, [string[]] $extra) {
    robocopy $from $to /MIR @extra /NFL /NDL /NJH /NJS /NP | Out-Null
    # robocopy: 0-7 = success (files copied, extra files removed...), 8 and up = failure.
    if ($LASTEXITCODE -ge 8) { throw "robocopy $from -> $to failed (exit $LASTEXITCODE)" }
    $global:LASTEXITCODE = 0
}

# Stops the PopGuy processes started from under $folder and waits until they have exited.
function Stop-AppUnder([string] $folder) {
    $prefix = $folder.TrimEnd('\') + '\'
    $procs = @(Get-Process -Name 'PopGuy' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) })
    if ($procs.Count -eq 0) { return }
    $procs | Stop-Process -Force
    $procs | Wait-Process -Timeout 30
    "==> stopped PopGuy ($($procs.Id -join ', '))"
}

# Fails unless $folder is a runnable unpackaged self-contained WinUI app for $a (the essentials of windows.yml's
# "Check artifact contents" step, without the embedded-manifest read).
function Test-AppFolder([string] $folder, [string] $a) {
    $expected = if ($a -eq 'arm64') { 0xAA64 } else { 0x8664 }
    $errors = @()

    foreach ($name in @('PopGuy.exe', 'Microsoft.WindowsAppRuntime.dll', 'Microsoft.ui.xaml.dll', 'bin\popguy-edit.exe')) {
        if (-not (Test-Path -LiteralPath (Join-Path $folder $name))) { $errors += "missing $name" }
    }
    foreach ($name in @('PopGuy.exe', 'Microsoft.ui.xaml.dll', 'bin\popguy-edit.exe')) {
        $path = Join-Path $folder $name
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $machine = Get-PeMachine $path
        if ($machine -ne $expected) { $errors += ('{0}: machine 0x{1:X4}, expected 0x{2:X4}' -f $name, $machine, $expected) }
    }

    # The llama.cpp natives, searched recursively: x64 splits them into avx/avx2/avx512/noavx folders.
    $native = Join-Path $folder "runtimes\win-$a\native"
    foreach ($name in @('llama.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-cpu.dll')) {
        $found = @(if (Test-Path -LiteralPath $native) { Get-ChildItem -LiteralPath $native -Recurse -File -Filter $name })
        if ($found.Count -eq 0) { $errors += "missing runtimes\win-$a\native\**\$name"; continue }
        foreach ($file in $found) {
            $machine = Get-PeMachine $file.FullName
            $rel = $file.FullName.Substring($folder.Length + 1)
            if ($machine -ne $expected) { $errors += ('{0}: machine 0x{1:X4}, expected 0x{2:X4}' -f $rel, $machine, $expected) }
        }
    }

    $pri = @(Get-ChildItem -LiteralPath $folder -File -Filter '*.pri')
    if ($pri.Count -eq 0) { $errors += 'no *.pri (resources.pri or PopGuy.pri)' }

    if ($errors) { throw "App folder check failed for ${a}: $($errors -join '; ')" }
}

# Refusals come before the lock and the try: they must not shut down another build's servers in finally.
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "dotnet not found: install .NET SDK $sdkPin machine-wide (the version windows.yml pins)"
}
$sdks = @(dotnet --list-sdks)
if (-not ($sdks | Where-Object { $_ -match ('^' + [regex]::Escape($sdkPin) + '\s') })) {
    throw "install .NET SDK $sdkPin machine-wide (the version windows.yml pins); installed: $($sdks -join '; ')"
}
$global:LASTEXITCODE = 0

# Lock: one PopGuy build at a time. A lock whose process is gone (or that can't be read) is stale and replaced.
New-Item -ItemType Directory -Force -Path $root | Out-Null
$me = Get-Process -Id $PID
$myLock = "$PID $($me.StartTime.ToString('o'))"
if (Test-Path -LiteralPath $lock) {
    $other = "$(Get-Content -LiteralPath $lock -Raw)".Trim() -split ' ', 2
    $otherPid = 0
    if ([int]::TryParse($other[0], [ref]$otherPid)) {
        $otherProc = Get-Process -Id $otherPid -ErrorAction SilentlyContinue
        if ($otherProc -and $otherProc.StartTime.ToString('o') -eq $other[1]) {
            throw "busy: another PopGuy build (PID $otherPid) is running"
        }
    }
    "==> replacing stale lock ($($other -join ' '))"
}
$foreign = @(Get-CimInstance Win32_Process | Where-Object {
        $_.Name -match '^(MSBuild|dotnet|VBCSCompiler|cargo|rustc|link)\.exe$' -and
        -not ($_.CommandLine -and $_.CommandLine.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0)
    })
if ($foreign.Count -gt 0) {
    throw "busy: foreign build process(es): $(($foreign | ForEach-Object { "$($_.Name) $($_.ProcessId)" }) -join ', ')"
}
Set-Content -LiteralPath $lock -Value $myLock -NoNewline

try {
    if (-not (Test-Path -LiteralPath $source)) { throw "No sources at ${source}: run windows/scripts/vm-build.sh on the Mac" }
    New-Item -ItemType Directory -Force -Path $src, $appRoot | Out-Null
    Invoke-Step 'mirror sources' { Invoke-Robocopy $source $src @('/XD', 'bin', 'obj') }
    # From windows\, so global.json applies and the projects' ..\..\..\macos\ links resolve inside src\.
    Set-Location (Join-Path $src 'windows')

    # No MSBuild node or shared compiler server outlives a call: the foreign-process check would refuse the next run.
    $msbuild = @('-nologo', '--nodeReuse:false', '-p:UseSharedCompilation=false')

    if (-not $NoApp) {
        $arches = if ($Arch -eq 'both') { @('arm64', 'x64') } else { @($Arch) }
        foreach ($a in $arches) {
            $platform = if ($a -eq 'arm64') { 'ARM64' } else { 'x64' }
            $app = Join-Path $appRoot $a

            # A fresh folder each time, so a file the app no longer ships does not linger; a PopGuy running from
            # it would lock its files.
            Stop-AppUnder $appRoot
            if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }

            Invoke-Step "publish PopGuy $a" {
                dotnet publish src/PopGuy.App/PopGuy.App.csproj @msbuild -c $Configuration -r "win-$a" `
                    "-p:Platform=$platform" -o $app
            }
            # popguy-edit.exe in bin\ (the folder Settings adds to the user PATH), built as windows.yml builds it.
            Invoke-Step "publish popguy-edit $a" {
                dotnet publish src/PopGuy.Edit/PopGuy.Edit.csproj @msbuild -c Release -r "win-$a" `
                    '-p:DebugType=none' -o (Join-Path $app 'bin')
            }

            Test-AppFolder $app $a
            "==> $a app OK: $app"
        }
    }

    if ($Test) {
        Invoke-Step 'PopGuy.Tests' {
            dotnet test tests/PopGuy.Tests/PopGuy.Tests.csproj @msbuild --filter 'Category!=NativeLLM'
        }
        Invoke-Step 'PopGuy.Platform.Tests' {
            dotnet test tests/PopGuy.Platform.Tests/PopGuy.Platform.Tests.csproj @msbuild
        }
    }
} finally {
    # No MSBuild or VBCSCompiler server is left behind for the next build (ours or another project's).
    try { dotnet build-server shutdown | Out-Null } catch { }
    $global:LASTEXITCODE = 0
    if ((Test-Path -LiteralPath $lock) -and (Get-Content -LiteralPath $lock -Raw) -eq $myLock) {
        Remove-Item -LiteralPath $lock -Force
    }
}
