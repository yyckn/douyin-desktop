[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$dir=Join-Path $root '.tools\mpv'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$archive=Join-Path $dir 'lib.7z'
$hash='9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5'
if (!(Test-Path -LiteralPath $archive) -or (Get-FileHash $archive).Hash -ne $hash) {
    Invoke-WebRequest 'https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-dev-x86_64-20261210-git-afd386480c.7z' -OutFile $archive
}
if ((Get-FileHash $archive).Hash -ne $hash) { throw 'Invalid mpv SDK SHA256' }
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual Studio C++ x64 build tools and Windows SDK' }
$env:MPV_VCVARS=Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
Push-Location $dir
try {
    tar.exe -xf $archive
    if ($LASTEXITCODE) { throw 'Cannot extract mpv SDK' }
    $exports=Select-String -Path "$PSScriptRoot\MpvBridge.cpp" -Pattern '\b(mpv_[a-z_]+)\(' -AllMatches |
        ForEach-Object { $_.Matches } | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
    @('LIBRARY libmpv-2.dll','EXPORTS') + $exports | Set-Content mpv.def -Encoding ascii
    Copy-Item "$PSScriptRoot\MpvBridge.cpp" . -Force
    & $env:ComSpec /d /c 'call "%MPV_VCVARS%" >nul && lib /nologo /def:mpv.def /machine:x64 /out:mpv.lib && cl /nologo /std:c++17 /EHsc /O2 /MT /LD /Iinclude MpvBridge.cpp mpv.lib d3d11.lib dxgi.lib /link /OUT:DouyinMpv.dll'
    if ($LASTEXITCODE) { throw 'mpv bridge build failed' }
} finally {
    Pop-Location
    Remove-Item Env:MPV_VCVARS
}
