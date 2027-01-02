[CmdletBinding()]
param([switch]$SkipTests, [switch]$Zip, [switch]$WithMpv, [ValidateSet("x64","x86","arm64")][string]$Arch="x64")
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (-not (Get-Command dotnet.exe -ErrorAction SilentlyContinue)) { throw '请安装 .NET 10 或更高版本的 SDK。' }
    $localGo = Join-Path $PSScriptRoot '.tools\go\bin\go.exe'
    if (Test-Path $localGo) { $go = $localGo }
    elseif (Get-Command go.exe -ErrorAction SilentlyContinue) { $go = (Get-Command go.exe).Source }
    else {
        New-Item -Path .tools -ItemType Directory -Force | Out-Null
        $archive=Join-Path $PSScriptRoot '.tools\go1.27.3.zip'
        Invoke-WebRequest -Uri 'https://go.dev/dl/go1.27.3.windows-amd64.zip' -OutFile $archive -UseBasicParsing
        if ((Get-FileHash $archive -Algorithm SHA256).Hash -ne 'F26081F438319757F8A1B46D7D0B2C5EC7583D4038E485E0AA725CFDE7885FFF') {
            throw 'Go 工具链校验未通过。'
        }
        tar.exe -xf $archive -C .tools
        if ($LASTEXITCODE) { throw 'Go 工具链解压失败。' }
        $go=$localGo
    }
    $Arch=$Arch.ToLowerInvariant()
    $folder=if($Arch -eq 'x64'){'MyDouyin'}else{"MyDouyin-$Arch"}
    $output=Join-Path $PSScriptRoot "dist\$folder"
    $binary=Join-Path $PSScriptRoot "Core\core.exe"
    if($Arch -ne 'x64'){
        $binary=Join-Path $PSScriptRoot ".tools\$Arch\core.exe"
        New-Item -Force -ItemType Directory (Split-Path $binary) | Out-Null
    }
    $previousArch=$env:GOARCH
    $previousCgo=$env:CGO_ENABLED
    Push-Location Core
    try {
        if (-not $SkipTests) {
            & $go test -short ./...
            if ($LASTEXITCODE) { throw 'Go 核心测试未通过。' }
        }
        $env:GOARCH=@{x64='amd64';x86='386';arm64='arm64'}[$Arch]
        $env:CGO_ENABLED='0'
        & $go build -trimpath -ldflags '-s -w' -o $binary .
        if ($LASTEXITCODE) { throw 'Go 核心编译失败。' }
    } finally {
        $env:GOARCH=$previousArch
        $env:CGO_ENABLED=$previousCgo
        Pop-Location
    }
    $platform=@()
    if ($Arch -ne 'x64') {
        $target=if ($Arch -eq 'arm64') { 'ARM64' } else { 'x86' }
        $platform=@("-p:Platform=$target","-p:PlatformTarget=$target")
    }
    dotnet publish App\MyDouyin.csproj -c Release -r "win-$Arch" @platform --self-contained false -p:DebugSymbols=false -p:DebugType=None -o $output
    if ($LASTEXITCODE) {throw 'WinUI 3 发布失败。'}
    Copy-Item $binary -Destination $output -Force
    foreach ($name in 'MyDouyin.exe','core.exe','MyDouyin.pri','App.xbf','MainWindow.xbf','MessagesView.xbf','PlayerView.xbf','Assets\MyDouyin.ico','LICENSE','NOTICE') {
        if (!(Test-Path -LiteralPath (Join-Path $output $name))) { throw "发布目录缺少 $name" }
    }
    foreach ($name in 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll') {
        if (Test-Path -LiteralPath (Join-Path $output $name)) { throw "发布目录仍含旧版 .NET 运行时文件 $name" }
    }
    if ($WithMpv) {
        & "$PSScriptRoot\Native\Build-Mpv.ps1" -Arch $Arch
        $mpv=if($Arch -eq 'x64'){'.tools\mpv'}else{".tools\mpv-$Arch"}
        Copy-Item "$mpv\DouyinMpv.dll","$mpv\libmpv-2.dll" -Destination $output -Force
        if ($Arch -eq 'x86') { Copy-Item 'Native\DouyinScRGB.glsl' -Destination $output -Force }
    } else {
        foreach ($name in 'DouyinMpv.dll','libmpv-2.dll','DouyinScRGB.glsl') {
            $stale=Join-Path $output $name
            if(Test-Path -LiteralPath $stale) { Remove-Item -LiteralPath $stale }
        }
    }
    if ($Zip) {
        tar.exe -a -c -f "dist\MyDouyin-win-$Arch.zip" -C dist $folder
        if ($LASTEXITCODE) { throw '生成压缩包失败。' }
        Get-FileHash ".\dist\MyDouyin-win-$Arch.zip"
    }
    Write-Output (Join-Path $output 'MyDouyin.exe')
} finally { Pop-Location }
