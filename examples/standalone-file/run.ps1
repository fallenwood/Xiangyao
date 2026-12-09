#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Push-Location $PSScriptRoot
try {
    $publishDir = '../../.build/examples/standalone-file'
    dotnet publish ../../src/Xiangyao/Xiangyao.csproj -c Release -f net11.0 --no-self-contained -p:UseSatoriGC=false -o $publishDir
    dotnet (Join-Path $publishDir 'Xiangyao.dll') --provider File
} finally {
    Pop-Location
}
