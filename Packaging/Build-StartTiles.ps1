[CmdletBinding()]
param(
    [string]$Published = (Join-Path $PSScriptRoot '..\dist\MyDouyin'),
    [string]$Output = (Join-Path $PSScriptRoot '..\dist\StartTiles.msix'),
    [string]$CertificateThumbprint
)
$ErrorActionPreference = 'Stop'
$sdk = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Directory |
    Where-Object { $_.Name -like '10.0.*' -and (Test-Path "$($_.FullName)\x64\makeappx.exe") } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (!$sdk) { throw '构建磁贴身份包需要 Windows 10 或 11 SDK。' }
$tools = Join-Path $sdk.FullName 'x64'
$exe = Get-Item -LiteralPath (Join-Path $Published 'MyDouyin.exe')
$manifest = [xml](Get-Content -Raw -Encoding utf8 "$PSScriptRoot\StartTiles\AppxManifest.xml")
$identity = $manifest.Package.Identity
$identity.Version = $exe.VersionInfo.FileVersion
$app = $manifest.Package.Applications.Application
$desktop = ([xml](Get-Content -Raw "$PSScriptRoot\..\App\app.manifest")).assembly.msix
if ($identity.Name -cne $desktop.packageName -or $identity.Publisher -cne $desktop.publisher -or
    $app.Id -cne $desktop.applicationId -or $app.Executable -cne $exe.Name) {
    throw '应用与磁贴身份包的标识不匹配。'
}
$stage = Join-Path $PSScriptRoot ("..\.tools\tiles-" + [guid]::NewGuid().ToString('N'))
$assets = New-Item -ItemType Directory -Path (Join-Path $stage 'Assets') -Force
$package = "$stage.msix"
$xmlFile = Join-Path $stage 'AppxManifest.xml'
try {
    $manifest.Save($xmlFile)
    $visual = $app.VisualElements
    $tile = $visual.DefaultTile
    $images = $manifest.Package.Properties.Logo, $visual.Square44x44Logo, $visual.Square150x150Logo,
        $tile.Square71x71Logo, $tile.Wide310x150Logo, $tile.Square310x310Logo
    foreach ($path in ($images | Select-Object -Unique)) {
        Copy-Item -LiteralPath (Join-Path $Published $path) -Destination $assets.FullName
    }
    # The executable stays in the NSIS install directory. MakeAppx /nv permits external content.
    & "$tools\MakeAppx.exe" pack /o /nv /d $stage /p $package
    if ($LASTEXITCODE) { throw '磁贴身份包生成失败。' }
    if ($CertificateThumbprint) {
        & "$tools\SignTool.exe" sign /fd SHA256 /sha1 $CertificateThumbprint $package
        if ($LASTEXITCODE) { throw '磁贴身份包签名失败。' }
        & "$tools\SignTool.exe" verify /pa $package
        if ($LASTEXITCODE) { throw '磁贴身份包签名验证失败。' }
    } else {
        Write-Warning '未签名的磁贴身份包仅供构建检查，正式安装需要受信任的代码签名证书。'
    }
    Move-Item -LiteralPath $package -Destination $Output -Force
} finally {
    if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package }
    foreach ($file in (Get-ChildItem -LiteralPath $assets.FullName -File)) { Remove-Item -LiteralPath $file.FullName }
    if (Test-Path -LiteralPath $xmlFile) { Remove-Item -LiteralPath $xmlFile }
    [IO.Directory]::Delete($assets.FullName)
    [IO.Directory]::Delete($stage)
}
