# Copyright (c) 2026 Ioannis Brant-Ioannidis
# SPDX-License-Identifier: MIT
#
# Windows x64 version of scripts/build-native.sh. Builds fbme.dll, fbmp.dll and fbmdr.dll
# from the sibling repos into native\win-x64\, plus abi.json, versions.json and the test plugin.
#
# Run it in a "Developer PowerShell for VS 2022" (cl.exe on PATH), with CMake 3.24+:
#   scripts\build-native.ps1
#   $env:FBMCP_SRC = 'D:\src'; scripts\build-native.ps1
#
# Optional, through vcpkg (VCPKG_ROOT or VCPKG_INSTALLATION_ROOT), triplet x64-windows-static-md:
#   pcre2  -> regex filters in fbmp, linked statically
#   curl   -> the http reporter in fbmdr, linked statically
# Without them fbmp has no regex filters and fbmdr no http reporter; the script warns.
#
# NOT YET VERIFIED: fbme and fbmp have not compiled their Windows code yet (docs/features/deployment.md).
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$src = if ($env:FBMCP_SRC) { $env:FBMCP_SRC } else { Split-Path -Parent $root }
if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
    throw 'cl.exe is not on PATH: run this script in a Developer PowerShell for VS 2022.'
}
if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Only Windows x64 is supported.'
}

$rid = 'win-x64'
$out = Join-Path $root "native\$rid"
$work = Join-Path $root 'native\build'
New-Item -ItemType Directory -Force -Path (Join-Path $out 'test-plugins') | Out-Null

$triplet = 'x64-windows-static-md'
# The first vcpkg that has the triplet installed. VCPKG_ROOT can name another vcpkg than the one the
# packages went to: a Developer PowerShell (and CI's msvc-dev-cmd) sets it to Visual Studio's own copy.
$roots = @($env:VCPKG_ROOT, $env:VCPKG_INSTALLATION_ROOT) | Where-Object { $_ }
$vcpkg = $roots | Where-Object { Test-Path (Join-Path $_ "installed\$triplet") } | Select-Object -First 1
if (-not $vcpkg) { $vcpkg = $roots | Select-Object -First 1 }
$toolchain = @()
if ($vcpkg) {
    $toolchain = @("-DCMAKE_TOOLCHAIN_FILE=$vcpkg\scripts\buildsystems\vcpkg.cmake", "-DVCPKG_TARGET_TRIPLET=$triplet")
}
$installed = if ($vcpkg) { Join-Path $vcpkg "installed\$triplet" } else { $null }

function Build([string]$name, [string[]]$options) {
    Write-Host "==> $name"
    & cmake -S (Join-Path $src $name) -B (Join-Path $work $name) -A x64 @toolchain @options | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "cmake configure of $name failed" }
    & cmake --build (Join-Path $work $name) --config Release --parallel | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "cmake build of $name failed" }
}

$pcre = @('-DFBMP_WITH_PCRE2=OFF')
if ($installed -and (Test-Path "$installed\lib\pcre2-8.lib")) {
    $pcre = @('-DFBMP_WITH_PCRE2=ON', '-DFBMP_PCRE2_STATIC=ON', "-DFBMP_PCRE2_LIBRARY=$installed\lib\pcre2-8.lib", "-DFBMP_PCRE2_INCLUDE=$installed\include")
} else {
    Write-Warning 'PCRE2 not found in vcpkg (pcre2:x64-windows-static-md): fbmp is built without regex filters.'
}
$curl = @('-DFBMDR_CURL=OFF')
if ($installed -and (Test-Path "$installed\lib\libcurl.lib")) {
    $curl = @('-DFBMDR_CURL=ON')
} else {
    Write-Warning 'curl not found in vcpkg (curl:x64-windows-static-md): fbmdr is built without the http reporter.'
}

Build 'fbme' @('-DFBME_BUILD_TESTS=OFF', '-DFBME_BUILD_BENCH=OFF', '-DFBME_BUILD_SHARED=ON')
Build 'fbmp' (@('-DFBMP_BUILD_TESTS=OFF', '-DFBMP_BUILD_BENCH=OFF', '-DFBMP_BUILD_SHARED=ON') + $pcre)
Build 'fbmdr' (@('-DFBMDR_BUILD_TESTS=OFF', '-DFBMDR_BUILD_BENCH=OFF', '-DFBMDR_BUILD_TOOLS=OFF', '-DFBMDR_NATIVE=OFF') + $curl)

$libs = @{}
foreach ($lib in 'fbme', 'fbmp', 'fbmdr') {
    $dll = Get-ChildItem -Recurse -Path (Join-Path $work $lib) -Filter "$lib.dll" | Where-Object { $_.FullName -match '\\Release\\' } | Select-Object -First 1
    if (-not $dll) { throw "$lib.dll not found" }
    Copy-Item $dll.FullName (Join-Path $out "$lib.dll") -Force
    $implib = Get-ChildItem -Recurse -Path (Join-Path $work $lib) -Filter "$lib.lib" | Where-Object { $_.FullName -match '\\Release\\' } | Select-Object -First 1
    $libs[$lib] = $implib.FullName
}

$includes = @("/I$src\fbme\include", "/I$src\fbmp\include", "/I$src\fbmdr\include", "/I$work\fbme", "/I$work\fbmp")
Push-Location $work
try {
    & cl.exe /nologo /std:c11 @includes (Join-Path $root 'scripts\abi_probe.c') /Fe:abi_probe.exe | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'abi_probe failed to build' }
    & .\abi_probe.exe | Set-Content -Encoding utf8NoBOM (Join-Path $out 'abi.json')

    & cl.exe /nologo /std:c11 @includes (Join-Path $root 'scripts\version_probe.c') $libs['fbme'] $libs['fbmp'] $libs['fbmdr'] /Fe:version_probe.exe | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'version_probe failed to build' }
    $env:PATH = "$out;$env:PATH"
    & .\version_probe.exe | Set-Content -Encoding utf8NoBOM (Join-Path $out 'versions.json')

    & cl.exe /nologo /std:c++20 /EHsc /O2 /LD "/I$src\fbmp\include" "$src\fbmp\examples\plugin_colon\colon_plugin.cc" /Fe:(Join-Path $out 'test-plugins\fbmp_colon.dll') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'the test plugin failed to build' }
} finally {
    Pop-Location
}

Write-Host "native libraries in ${out}: $(Get-Content (Join-Path $out 'versions.json'))"
