[CmdletBinding()]
param([switch]$WithMpv, [switch]$MpvTest, [string]$ReleaseTag, [switch]$Preview,
      [string]$TileCertificateThumbprint, [ValidateSet("x64","x86","arm64")][string]$Arch="x64")

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$Arch=$Arch.ToLowerInvariant()
$published = Join-Path $root $(if ($Arch -eq "x64") { "dist\MyDouyin" } else { "dist\MyDouyin-$Arch" })
$outputDir = Join-Path $root 'dist'
$components=@('DouyinMpv.dll','libmpv-2.dll')
if ($Arch -eq 'x86') { $components+='DouyinScRGB.glsl' }
foreach ($component in $components) {
    if ((Test-Path -LiteralPath (Join-Path $published $component) -PathType Leaf) -ne ($WithMpv -or $MpvTest)) {
        throw '播放器组件与打包选项不匹配。双引擎版请在构建和打包时均指定 -WithMpv。仅原生版请重新运行 build.ps1。'
    }
}
if ($Arch -eq 'x86' -and ($WithMpv -or $MpvTest) -and
    (Get-FileHash "$published\DouyinScRGB.glsl").Hash -ne (Get-FileHash "$root\Native\DouyinScRGB.glsl").Hash) {
    throw 'x86 HDR 着色器与源码不匹配，请重新构建。'
}
if ($MpvTest) {
    $outputDir = Join-Path $outputDir 'libmpv-test'
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
}
foreach ($file in 'MyDouyin.exe', 'core.exe', 'MyDouyin.pri', 'MainWindow.xbf', 'PlayerView.xbf', 'SwipePreview.xbf', 'SharePanel.xbf', 'QRCoder.dll', 'Assets\MyDouyin.ico', 'LICENSE', 'NOTICE',
                  'MyDouyin.VisualElementsManifest.xml', 'Assets\Logo.png', 'Assets\Tile70x70.png', 'Assets\Tile150x150.png') {
    if (!(Test-Path -LiteralPath (Join-Path $published $file) -PathType Leaf)) {
        throw "发布文件缺少 $file。请先运行 build.ps1。"
    }
}

# Reject native components from the wrong build before creating an installer.
$machine=@{x64=0x8664;x86=0x014c;arm64=0xaa64}[$Arch]
$native=@('MyDouyin.exe','MyDouyin.dll','RestartAgent.exe','core.exe','Microsoft.ui.xaml.dll','WebView2Loader.dll','Microsoft.Graphics.Canvas.dll')
if ($WithMpv -or $MpvTest) { $native+='DouyinMpv.dll','libmpv-2.dll' }
foreach ($name in $native) {
    $reader=[IO.BinaryReader]::new([IO.File]::OpenRead((Join-Path $published $name)))
    try {
        $reader.BaseStream.Position=0x3c
        $reader.BaseStream.Position=$reader.ReadInt32()+4
        if ($reader.ReadUInt16() -ne $machine) { throw "$name 不匹配目标架构 $Arch" }
    } finally { $reader.Dispose() }
}

$toolsDir = Join-Path $root '.tools'
$compiler = Join-Path $toolsDir 'nsis-3.13\makensis.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) {
    New-Item -ItemType Directory -Path $toolsDir -Force | Out-Null
    $archive = Join-Path $toolsDir 'nsis-3.13.zip'
    if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
        $url = 'https://downloads.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip'
        Invoke-WebRequest -Uri $url -OutFile $archive
    }
    $expectedHash = 'BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8'
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expectedHash) {
        throw 'NSIS 工具包 SHA-256 校验未通过。'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $toolsDir -Force
}

$app = Get-Item -LiteralPath (Join-Path $published 'MyDouyin.exe')
$version = '{0}.{1}.{2}.{3}' -f $app.VersionInfo.FileMajorPart, $app.VersionInfo.FileMinorPart,
    $app.VersionInfo.FileBuildPart, $app.VersionInfo.FilePrivatePart
$packageVersion = ([version]$version).ToString(3)
$files = @(Get-ChildItem -LiteralPath $published -File -Recurse -Force)
$directories = Get-ChildItem -LiteralPath $published -Directory -Recurse -Force |
    Sort-Object { $_.FullName.Length } -Descending
$sizeKiB = [math]::Ceiling(($files | Measure-Object -Property Length -Sum).Sum / 1KB)
$buildDir = Join-Path $toolsDir ('installer-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $buildDir | Out-Null
$uninstallList = Join-Path $buildDir 'uninstall-files.nsh'
$installerName = "Douyin_Desktop-Setup-v$packageVersion-$Arch.exe"
$stagedInstaller = Join-Path $buildDir $installerName
$tilePackage = Join-Path $buildDir 'StartTiles.msix'
$destination = Join-Path $outputDir $installerName

try {
    if ($TileCertificateThumbprint) {
        & "$PSScriptRoot\Build-StartTiles.ps1" -Published $published -Output $tilePackage -CertificateThumbprint $TileCertificateThumbprint
    }
    # Delete only packaged paths so uninstall preserves any user-created files.
    $commands = @(
        foreach ($file in $files) {
            $path = [IO.Path]::GetRelativePath($published, $file.FullName).Replace('$', '$$')
            'Delete "$INSTDIR\{0}"' -f $path
        }
        foreach ($directory in $directories) {
            $path = [IO.Path]::GetRelativePath($published, $directory.FullName).Replace('$', '$$')
            'RMDir "$INSTDIR\{0}"' -f $path
        }
    )
    Set-Content -LiteralPath $uninstallList -Value $commands -Encoding utf8BOM
    $arguments = @(
        '/V2'
        '/INPUTCHARSET'
        'UTF8'
        "/DPUBLISH_DIR=$published"
        "/DAPP_ARCH=$Arch"
        "/DENV_ARCH=$($Arch.ToUpperInvariant())"
        if ($Arch -eq "arm64") { "/DARM64_BUILD" }
        if ($Arch -eq "x86") { "/DX86_BUILD" }
        "/DFILE_VERSION=$version"
        "/DSIZE_KIB=$sizeKiB"
        "/DOUTPUT_FILE=$stagedInstaller"
        "/DUNINSTALL_LIST=$uninstallList"
        if ($TileCertificateThumbprint) { "/DTILE_PACKAGE=$tilePackage" }
        (Join-Path $PSScriptRoot 'MyDouyin.nsi')
    )
    & $compiler @arguments
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $stagedInstaller -PathType Leaf)) {
        throw 'EXE 安装包生成失败。'
    }
    Move-Item -LiteralPath $stagedInstaller -Destination $destination -Force
    if (!$MpvTest) {
        if ([Security.Cryptography.CngKey]::Exists('yyckn.douyin-desktop.release.v1')) {
            if (!$ReleaseTag) { $ReleaseTag = $packageVersion }
            & "$PSScriptRoot/Sign-Update.ps1" -Installer $destination -Arch $Arch -Tag $ReleaseTag -Preview:$Preview
        } else {
            Write-Warning '本机没有发布密钥。本次未生成 update.json，请勿上传旧清单。'
        }
    }
    Get-FileHash -LiteralPath $destination -Algorithm SHA256
}
finally {
    foreach ($file in $uninstallList, $stagedInstaller, $tilePackage) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    [IO.Directory]::Delete($buildDir)
}
