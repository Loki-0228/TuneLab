# 编译并运行 TuneLab DAW Bridge 全链路端到端测试：
#   1. 编译原生 C++ VST3 测试宿主 e2e_vst3_host.dll
#   2. 编译基于真实 TuneLab AudioEngine + DawBridgeServer 的测试驱动
#   3. 运行 Disconnected -> Live (44.1kHz + 48kHz 重采样 + kOffline + Stopped) -> Post-Disconnect 全部断言
$ErrorActionPreference = 'Stop'

$testsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$bridgeRoot = Split-Path -Parent $testsDir
$repoRoot = Split-Path -Parent $bridgeRoot
$sdkRoot = Join-Path $repoRoot 'vst-bridge\third_party\vst3sdk'
$vst3Path = Join-Path $bridgeRoot 'vst3\out\TuneLabBridge.vst3\Contents\x86_64-win\TuneLabBridge.vst3'

if (-not (Test-Path -LiteralPath $vst3Path)) {
    throw "TuneLabBridge.vst3 not built yet: $vst3Path"
}

function Find-VcVars64 {
    $pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    $vswhere = Join-Path $pf86 'Microsoft Visual Studio\Installer\vswhere.exe'
    $installPath = @(& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath) | Where-Object { $_ } | Select-Object -First 1
    return Join-Path $installPath 'VC\Auxiliary\Build\vcvars64.bat'
}

$outDir = Join-Path $testsDir 'out'
$objDir = Join-Path $outDir 'obj'
New-Item -ItemType Directory -Force -Path $objDir | Out-Null

$hostDll = Join-Path $outDir 'e2e_vst3_host.dll'
$vcvars = Find-VcVars64

$hostSources = @(
    (Join-Path $sdkRoot 'pluginterfaces\base\conststringtable.cpp'),
    (Join-Path $sdkRoot 'pluginterfaces\base\coreiids.cpp'),
    (Join-Path $sdkRoot 'pluginterfaces\base\funknown.cpp'),
    (Join-Path $sdkRoot 'pluginterfaces\base\ustring.cpp'),
    (Join-Path $sdkRoot 'base\source\baseiids.cpp'),
    (Join-Path $sdkRoot 'base\source\fbuffer.cpp'),
    (Join-Path $sdkRoot 'base\source\fdebug.cpp'),
    (Join-Path $sdkRoot 'base\source\fobject.cpp'),
    (Join-Path $sdkRoot 'base\source\fstreamer.cpp'),
    (Join-Path $sdkRoot 'base\source\fstring.cpp'),
    (Join-Path $sdkRoot 'base\source\updatehandler.cpp'),
    (Join-Path $sdkRoot 'base\thread\source\flock.cpp'),
    (Join-Path $sdkRoot 'public.sdk\source\common\commoniids.cpp'),
    (Join-Path $sdkRoot 'public.sdk\source\common\commonstringconvert.cpp'),
    (Join-Path $sdkRoot 'public.sdk\source\common\memorystream.cpp'),
    (Join-Path $sdkRoot 'public.sdk\source\vst\vstinitiids.cpp'),
    (Join-Path $sdkRoot 'public.sdk\source\vst\utility\stringconvert.cpp'),
    (Join-Path $sdkRoot 'public.sdk\source\vst\hosting\hostclasses.cpp'),
    (Join-Path $sdkRoot 'public.sdk\source\vst\hosting\pluginterfacesupport.cpp'),
    (Join-Path $sdkRoot 'public.sdk\source\vst\hosting\parameterchanges.cpp'),
    (Join-Path $testsDir 'e2e_vst3_host.cpp')
)

$rspPath = Join-Path $outDir '_host.rsp'
$rsp = New-Object System.Collections.Generic.List[string]
$rsp.Add('/nologo /std:c++17 /EHsc /utf-8 /W3 /MP /LD /O2 /MT /DNDEBUG')
$rsp.Add('/DWIN32 /D_WINDOWS /DUNICODE /D_UNICODE /DNOMINMAX /D_CRT_SECURE_NO_WARNINGS')
$rsp.Add('/I"' + $sdkRoot + '"')
$rsp.Add('/Fo"' + $objDir + '\\"')
$rsp.Add('/Fe"' + $hostDll + '"')
foreach ($s in $hostSources) { $rsp.Add('"' + $s + '"') }
$rsp.Add('/link user32.lib ole32.lib')
Set-Content -LiteralPath $rspPath -Value $rsp -Encoding ascii

$batPath = Join-Path $outDir '_build_host.bat'
Set-Content -LiteralPath $batPath -Encoding ascii -Value @(
    '@echo off',
    "call `"$vcvars`" >nul",
    'if errorlevel 1 exit /b 1',
    "cl @`"$rspPath`"",
    'exit /b %errorlevel%'
)

Write-Output '=== Step 1: Building C++ VST3 E2E Host DLL ==='
& cmd.exe /c $batPath
if ($LASTEXITCODE -ne 0) { throw "Failed to build e2e_vst3_host.dll (exit $LASTEXITCODE)" }

Write-Output '=== Step 2: Building TuneLab ServerRunner ==='
$runnerProj = Join-Path $testsDir 'ServerRunner\TuneLab.Tests.csproj'
& dotnet build $runnerProj -c Debug --no-restore --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "Failed to build ServerRunner" }

$runnerDll = Join-Path $testsDir 'ServerRunner\bin\Debug\net8.0\TuneLab.Tests.dll'

Write-Output '=== Step 3: Running Full E2E Suite ==='
& dotnet $runnerDll $hostDll $vst3Path
if ($LASTEXITCODE -ne 0) { throw "E2E suite failed with exit code $LASTEXITCODE" }
