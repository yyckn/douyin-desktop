param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$Tag,
    [ValidateSet("x64","x86","arm64")][string]$Arch="x64",
    [switch]$Preview
)
$ErrorActionPreference = 'Stop'
$Arch = $Arch.ToLowerInvariant()
$file = Get-Item -LiteralPath $Installer
if ($Tag -cnotmatch '^v?(\d+\.\d+\.\d+)(?:[-+][a-zA-Z0-9._-]+)?$' -or
    $file.Name -cne "Douyin_Desktop-Setup-v$($Matches[1])-$Arch.exe") { throw '版本标签和文件名不匹配。' }
$manifest = if ($Arch -eq 'x64') { 'update.json' } else { "update-$Arch.json" }
$data = [ordered]@{
    tag = $Tag
    preview = [bool]$Preview
    name = $file.Name
    size = $file.Length
    sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
$bytes = [Text.Encoding]::UTF8.GetBytes(($data | ConvertTo-Json -Compress))
$key = [Security.Cryptography.CngKey]::Open('yyckn.douyin-desktop.release.v1')
try {
    $signer = [Security.Cryptography.ECDsaCng]::new($key)
    $publicKey = (Get-Content "$PSScriptRoot/../App/UpdateKey.txt" -Raw).Trim()
    if ([Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cne $publicKey) { throw '更新公钥不匹配。' }
    $sig = $signer.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256)
    [ordered]@{payload=[Convert]::ToBase64String($bytes);signature=[Convert]::ToBase64String($sig)} |
        ConvertTo-Json -Compress | Set-Content (Join-Path $file.DirectoryName $manifest) -Encoding utf8NoBOM
} finally {
    if ($signer) { $signer.Dispose() }
    $key.Dispose()
}
