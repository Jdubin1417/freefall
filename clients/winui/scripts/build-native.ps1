# Builds the Rust client library the WinUI app loads (clients/windows-ffi)
# for one architecture and puts it where Freefall.App.csproj picks it up:
# clients\winui\native\<rid>\freefall_windows_ffi.dll
#
#   powershell -ExecutionPolicy Bypass -File clients\winui\scripts\build-native.ps1 [-Arch arm64|x64] [-Configuration Release|Debug]
#
# Needs rustup with the matching MSVC target and the Visual Studio C++ build
# tools for that architecture. Dependencies are pinned: cargo runs --locked.
param(
    [ValidateSet("arm64", "x64", "")] [string] $Arch = "",
    [ValidateSet("Release", "Debug")] [string] $Configuration = "Release"
)
$ErrorActionPreference = "Stop"
if (-not $Arch) {
    $Arch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq "Arm64") { "arm64" } else { "x64" }
}
$triple = @{ arm64 = "aarch64-pc-windows-msvc"; x64 = "x86_64-pc-windows-msvc" }[$Arch]
$rid = "win-$Arch"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..\..")
$manifest = Join-Path $root "clients\Cargo.toml"
# Short target folder: long checkout paths break the MSVC linker (see clients/windows/README.md).
if (-not $env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR = Join-Path $env:LOCALAPPDATA "freefall-cargo" }

$cargoArgs = @("build", "--locked", "--manifest-path", $manifest, "-p", "freefall-windows-ffi", "--target", $triple)
if ($Configuration -eq "Release") { $cargoArgs += "--release" }
# The C runtime linked in (a clean Windows has no Visual C++ runtime), and no
# build-machine path in the binary: neither the checkout nor the cargo home
# (dependency sources). Encoded flags: the paths may hold spaces.
$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $HOME ".cargo" }
$sep = [char]0x1f
$env:CARGO_ENCODED_RUSTFLAGS = "-Ctarget-feature=+crt-static$sep--remap-path-prefix=$root=freefall$sep--remap-path-prefix=$cargoHome=cargo"
Write-Host "cargo $($cargoArgs -join ' ')"
& cargo @cargoArgs
if ($LASTEXITCODE -ne 0) { throw "cargo build failed ($LASTEXITCODE)" }

$profile = if ($Configuration -eq "Release") { "release" } else { "debug" }
$dll = Join-Path $env:CARGO_TARGET_DIR "$triple\$profile\freefall_windows_ffi.dll"
$out = Join-Path $root "clients\winui\native\$rid"
New-Item -ItemType Directory -Force -Path $out | Out-Null
Copy-Item $dll $out -Force
Write-Host "freefall_windows_ffi.dll -> $out"
