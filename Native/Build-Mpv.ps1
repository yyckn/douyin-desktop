[CmdletBinding()]
param([ValidateSet("x64","x86","arm64")][string]$Arch="x64")
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$Arch=$Arch.ToLowerInvariant()
$arm=$Arch -eq 'arm64'
$dir=Join-Path $root $(if($Arch -eq 'x64'){'.tools\mpv'}else{".tools\mpv-$Arch"})
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$archive=Join-Path $dir 'lib.7z'
$hash='9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5'
$target='x86_64'
if ($Arch -eq 'x86') {
    $target='i686'
    $hash='4beccad6cfb402316774601f17a7b5627571545175fbb1af4e6407e1428850ee'
} elseif ($arm) {
    $target='aarch64'
    $hash='2d6c2be4386b90a7f93340df0382272b16769849e1002a055a85dbc7a31786d9'
}
if (!(Test-Path -LiteralPath $archive) -or (Get-FileHash $archive).Hash -ne $hash) {
    Invoke-WebRequest "https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-dev-$target-20261210-git-afd386480c.7z" -OutFile $archive
}
if ((Get-FileHash $archive).Hash -ne $hash) { throw 'Invalid mpv SDK SHA256' }
$setup=''
if ($env:VSCMD_ARG_TGT_ARCH -ne $Arch) {
    $vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $component=if($arm){'Microsoft.VisualStudio.Component.VC.Tools.ARM64'}else{'Microsoft.VisualStudio.Component.VC.Tools.x86.x64'}
    $vs=& $vswhere -latest -products '*' -requires $component -property installationPath
    if (!$vs) { throw "Install Visual Studio C++ $Arch build tools and Windows SDK" }
    $vcvars=if($Arch -eq 'x64'){'vcvars64.bat'}else{"vcvarsamd64_$Arch.bat"}
    $env:MPV_VCVARS=Join-Path $vs "VC\Auxiliary\Build\$vcvars"
    $setup='call "%MPV_VCVARS%" >nul && '
}
Push-Location $dir
try {
    if ($Arch -ne 'x64' -and (Get-Command 7z.exe -ErrorAction SilentlyContinue)) { & 7z.exe x -y $archive | Out-Null }
    else { tar.exe -xf $archive }
    if ($LASTEXITCODE) { throw 'Cannot extract mpv SDK' }
    $exports=Select-String -Path "$PSScriptRoot\MpvBridge.cpp" -Pattern '\b(mpv_[a-z_]+)\(' -AllMatches |
        ForEach-Object { $_.Matches } | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
    @('LIBRARY libmpv-2.dll','EXPORTS') + $exports | Set-Content mpv.def -Encoding ascii
    Copy-Item "$PSScriptRoot\MpvBridge.cpp" . -Force
    & $env:ComSpec /d /c ($setup + "lib /nologo /def:mpv.def /machine:$Arch /out:mpv.lib && cl /nologo /std:c++17 /EHsc /O2 /MT /LD /Iinclude MpvBridge.cpp mpv.lib d3d11.lib dxgi.lib user32.lib /link /OUT:DouyinMpv.dll")
    if ($LASTEXITCODE) { throw 'mpv bridge build failed' }
} finally {
    Pop-Location
    if ($setup) { Remove-Item Env:MPV_VCVARS }
}
