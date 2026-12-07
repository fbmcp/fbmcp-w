# Copyright (c) 2026 Ioannis Brant-Ioannidis
# SPDX-License-Identifier: MIT
#
# Windows x64 version of scripts/package.sh: artifacts\fbmcp-w-<version>-windows-x64.zip and its .sha256.
# Run scripts\build-native.ps1 first, in a Developer PowerShell for VS 2022 (NativeAOT needs the MSVC linker).
#
# NOT YET VERIFIED: fbme and fbmp have not compiled their Windows code yet (docs/features/deployment.md).
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$rid = 'win-x64'
if (-not (Test-Path (Join-Path $root "native\$rid\versions.json"))) { throw 'run scripts\build-native.ps1 first' }

$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$name = "fbmcp-w-$version-windows-x64"
$artifacts = Join-Path $root 'artifacts'
$stage = Join-Path $artifacts "stage\$name"
$publish = Join-Path $artifacts "publish\$rid"
Remove-Item -Recurse -Force $stage, $publish -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stage | Out-Null

if ($env:FBMCP_SKIP_TESTS -ne '1') {
    Write-Host '==> tests'
    & dotnet test (Join-Path $root 'fbmcp-w.slnx') -c Release | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'tests failed' }
}

Write-Host '==> publish (NativeAOT)'
$keyInfo = (& node (Join-Path $root 'scripts\harden.mjs') --print-pubkey | ConvertFrom-Json)
if ($LASTEXITCODE -ne 0) { throw 'harden --print-pubkey failed' }
& dotnet publish (Join-Path $root 'src\Fbmcp.Cli') -c Release -r $rid -p:FbmcpAot=true `
    -p:FbmcpIntegrityEnforce=true "-p:FbmcpIntegrityKeyId=$($keyInfo.kid)" "-p:FbmcpIntegrityPublicKeyHex=$($keyInfo.publicKeyHex)" `
    -p:CopyOutputSymbolsToPublishDirectory=false -p:PublishDocumentationFiles=false -p:PublishReferencesDocumentationFiles=false `
    -o $publish | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

Write-Host '==> stage'
Copy-Item (Join-Path $publish 'fbmcp.exe') $stage
$native = Join-Path $stage "runtimes\$rid\native"
New-Item -ItemType Directory -Force -Path $native, (Join-Path $stage 'schema'), (Join-Path $stage 'api') | Out-Null
Copy-Item (Join-Path $publish "runtimes\$rid\native\*.dll") $native
Copy-Item (Join-Path $root 'docs\schema\*.json') (Join-Path $stage 'schema')
Copy-Item (Join-Path $root 'docs\api\openapi.yaml') (Join-Path $stage 'api')
Copy-Item -Recurse (Join-Path $root 'examples') (Join-Path $stage 'examples')
Get-ChildItem -Recurse (Join-Path $stage 'examples') -Filter *.json | ForEach-Object {
    (Get-Content $_.FullName -Raw).Replace('"../../docs/schema/', '"../../schema/').Replace('"../docs/schema/', '"../schema/') |
        Set-Content -NoNewline -Encoding utf8NoBOM $_.FullName
}
Copy-Item (Join-Path $root 'LICENSE'), (Join-Path $root 'README.md') $stage

Write-Host '==> harden & sign'
& node (Join-Path $root 'scripts\harden.mjs') --dir $stage --version $version
if ($LASTEXITCODE -ne 0) { throw 'harden failed' }
& node (Join-Path $root 'scripts\verify-dist.mjs') --dir $stage
if ($LASTEXITCODE -ne 0) { throw 'verify-dist failed' }

Write-Host '==> smoke test'
& (Join-Path $stage 'fbmcp.exe') version | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'the packaged fbmcp.exe does not start' }

Write-Host '==> archive'
Get-ChildItem -Recurse -File $stage | Where-Object Name -ne 'SHA256SUMS' | Sort-Object FullName | ForEach-Object {
    "$((Get-FileHash -Algorithm SHA256 $_.FullName).Hash.ToLowerInvariant())  ./$([IO.Path]::GetRelativePath($stage, $_.FullName).Replace('\', '/'))"
} | Set-Content -Encoding utf8NoBOM (Join-Path $stage 'SHA256SUMS')
$zip = Join-Path $artifacts "$name.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path $stage -DestinationPath $zip
"$((Get-FileHash -Algorithm SHA256 $zip).Hash.ToLowerInvariant())  $name.zip" | Set-Content -Encoding utf8NoBOM "$zip.sha256"
Write-Host "artifacts\$name.zip"
