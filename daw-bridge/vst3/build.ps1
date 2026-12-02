# 构建 64 位 Windows VST3 插件：TuneLabBridge.vst3
# 复用仓库中的 Steinberg VST3 SDK（vst-bridge/third_party/vst3sdk）与 MSVC x64 工具链。
#
# 用法：
#   pwsh -File daw-bridge/vst3/build.ps1
#   pwsh -File daw-bridge/vst3/build.ps1 -Debug
param(
    [switch]$Debug
)

$ErrorActionPreference = 'Stop'
$vst3Dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent (Split-Path -Parent $vst3Dir)
$sdkRoot = Join-Path $repoRoot 'vst-bridge\third_party\vst3sdk'

if (-not (Test-Path -LiteralPath (Join-Path $sdkRoot 'pluginterfaces\vst\ivstaudioprocessor.h'))) {
    throw "VST3 SDK not found at: $sdkRoot"
}

function Find-VcVars64 {
    $candidates = @()
    $pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    if ($pf86) { $candidates += (Join-Path $pf86 'Microsoft Visual Studio\Installer\vswhere.exe') }
    if ($env:ProgramFiles) { $candidates += (Join-Path $env:ProgramFiles 'Microsoft Visual Studio\Installer\vswhere.exe') }
    $vswhere = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $vswhere) {
        throw 'vswhere.exe not found. Install Visual Studio 2022 with C++ desktop workload.'
    }
    $installPath = @(& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath) | Where-Object { $_ } | Select-Object -First 1
    if (-not $installPath) {
        throw 'MSVC x64 toolset not found via vswhere.'
    }
    $vcvars = Join-Path $installPath 'VC\Auxiliary\Build\vcvars64.bat'
    if (-not (Test-Path -LiteralPath $vcvars)) {
        throw "vcvars64.bat not found: $vcvars"
    }
    return $vcvars
}

$vcvars = Find-VcVars64
Write-Output "vcvars64: $vcvars"

$outDir = Join-Path $vst3Dir 'out'
$objDir = Join-Path $outDir 'obj'
$bundleBinDir = Join-Path $outDir 'TuneLabBridge.vst3\Contents\x86_64-win'
New-Item -ItemType Directory -Force -Path $objDir, $bundleBinDir | Out-Null

$sdkSources = @(
    'pluginterfaces\base\conststringtable.cpp',
    'pluginterfaces\base\coreiids.cpp',
    'pluginterfaces\base\funknown.cpp',
    'pluginterfaces\base\ustring.cpp',
    'base\source\baseiids.cpp',
    'base\source\fbuffer.cpp',
    'base\source\fdebug.cpp',
    'base\source\fdynlib.cpp',
    'base\source\fobject.cpp',
    'base\source\fstreamer.cpp',
    'base\source\fstring.cpp',
    'base\source\updatehandler.cpp',
    'base\thread\source\flock.cpp',
    'public.sdk\source\common\commoniids.cpp',
    'public.sdk\source\common\memorystream.cpp',
    'public.sdk\source\common\pluginview.cpp',
    'public.sdk\source\common\threadchecker_win32.cpp',
    'public.sdk\source\main\dllmain.cpp',
    'public.sdk\source\main\moduleinit.cpp',
    'public.sdk\source\main\pluginfactory.cpp',
    'public.sdk\source\vst\vstaudioeffect.cpp',
    'public.sdk\source\vst\vstbus.cpp',
    'public.sdk\source\vst\vstcomponent.cpp',
    'public.sdk\source\vst\vstcomponentbase.cpp',
    'public.sdk\source\vst\vsteditcontroller.cpp',
    'public.sdk\source\vst\vstinitiids.cpp',
    'public.sdk\source\vst\vstparameters.cpp'
) | ForEach-Object { Join-Path $sdkRoot $_ }

$pluginSources = @(
    'src\ipc_client.cpp',
    'src\processor.cpp',
    'src\controller.cpp',
    'src\factory.cpp'
) | ForEach-Object { Join-Path $vst3Dir $_ }

$allSources = $sdkSources + $pluginSources
foreach ($s in $allSources) {
    if (-not (Test-Path -LiteralPath $s)) {
        throw "Missing source file: $s"
    }
}

$outDll = Join-Path $bundleBinDir 'TuneLabBridge.vst3'
$defFile = Join-Path $vst3Dir 'src\exports.def'
$exportsTxt = Join-Path $outDir 'TuneLabBridge.exports.txt'

$optFlags = if ($Debug) { '/Od /Zi /MTd /DDEVELOPMENT=1' } else { '/O2 /MT /DRELEASE=1 /DNDEBUG' }

$rspPath = Join-Path $outDir '_compile.rsp'
$rspLines = New-Object System.Collections.Generic.List[string]
$rspLines.Add('/nologo /std:c++17 /EHsc /utf-8 /W3 /MP /LD')
$rspLines.Add($optFlags)
$rspLines.Add('/DWIN32 /D_WINDOWS /DUNICODE /D_UNICODE /DNOMINMAX /D_CRT_SECURE_NO_WARNINGS /DSMTG_MODULE_IS_BUNDLE=1')
$rspLines.Add('/I"' + $sdkRoot + '"')
$rspLines.Add('/I"' + (Join-Path $vst3Dir 'src') + '"')
$rspLines.Add('/Fo"' + $objDir + '\\"')
$rspLines.Add('/Fe"' + $outDll + '"')
foreach ($s in $allSources) {
    $rspLines.Add('"' + $s + '"')
}
$rspLines.Add('/link /DEF:"' + $defFile + '" user32.lib gdi32.lib ole32.lib')
Set-Content -LiteralPath $rspPath -Value $rspLines -Encoding ascii

$batPath = Join-Path $outDir '_build.bat'
$batLines = @(
    '@echo off',
    "call `"$vcvars`" >nul",
    'if errorlevel 1 exit /b 1',
    "cl @`"$rspPath`"",
    'if errorlevel 1 exit /b 10',
    "dumpbin /nologo /exports `"$outDll`" > `"$exportsTxt`"",
    'if errorlevel 1 exit /b 11',
    "findstr /C:`"GetPluginFactory`" `"$exportsTxt`" >nul",
    'if errorlevel 1 exit /b 12',
    'exit /b 0'
)
Set-Content -LiteralPath $batPath -Value $batLines -Encoding ascii

& cmd.exe /c $batPath
if ($LASTEXITCODE -ne 0) {
    throw "VST3 build failed with exit code $LASTEXITCODE"
}

$size = (Get-Item -LiteralPath $outDll).Length
Write-Output ""
Write-Output "Built VST3 bundle successfully:"
Write-Output "  $outDll ($size bytes)"
