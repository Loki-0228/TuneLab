# 安装 TuneLabBridge.vst3 到系统标准 VST3 目录（或自定义目录）
#
# 用法：
#   pwsh -File daw-bridge/vst3/install.ps1
#   pwsh -File daw-bridge/vst3/install.ps1 -TargetDir "D:\VST3"
param(
    [string]$TargetDir = "$env:CommonProgramFiles\VST3"
)

$ErrorActionPreference = 'Stop'
$vst3Dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcBundle = Join-Path $vst3Dir 'out\TuneLabBridge.vst3'

if (-not (Test-Path -LiteralPath (Join-Path $srcBundle 'Contents\x86_64-win\TuneLabBridge.vst3'))) {
    Write-Output 'Built VST3 bundle not found; running build.ps1 first...'
    & pwsh -File (Join-Path $vst3Dir 'build.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'build.ps1 failed' }
}

$destBundle = Join-Path $TargetDir 'TuneLabBridge.vst3'
New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
if (Test-Path -LiteralPath $destBundle) {
    Remove-Item -LiteralPath $destBundle -Recurse -Force
}
Copy-Item -LiteralPath $srcBundle -Destination $destBundle -Recurse -Force
Write-Output "Installed VST3 bundle to: $destBundle"
