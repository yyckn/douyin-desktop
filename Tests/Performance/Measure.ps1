# Offline WinUI benchmark. Test boundaries live exclusively in a throwaway build.
param(
    [Parameter(Mandatory)][string]$Output,
    [string]$Source=(Join-Path $PSScriptRoot '../..'),
    [string]$Go='go.exe',
    [string]$Mpv,
    [ValidateRange(1,30)][int]$Runs=3,
    [switch]$Reuse,
    [switch]$NoPictures,
    [switch]$Stress,
    [switch]$Hdr,
    [switch]$WindowsEngine,
    [switch]$Feed,
    [string]$Label='run',
    [ValidateSet('x64','x86','arm64')][string]$Arch='x64'
)
$ErrorActionPreference='Stop'
$Source=(Resolve-Path $Source).Path
$Output=[IO.Path]::GetFullPath($Output)
if ($Label -notmatch '^[a-zA-Z0-9_-]+$'){throw 'Invalid label'}
if(!$Reuse -and (Test-Path -LiteralPath $Output)){throw 'Choose a new temporary output directory.'}
New-Item -ItemType Directory -Path $Output -Force | Out-Null
function Patch([string]$name,[string]$match,[string]$replacement) {
    $target=Join-Path $Output $name
    $text=[IO.File]::ReadAllText($target)
    if(!$text.Contains($match)){throw "Stale test hook: $match"}
    [IO.File]::WriteAllText($target,$text.Replace($match,$replacement))
}
if(!$Reuse){
    foreach($sub in 'App','Core'){
        $to=Join-Path $Output $sub
        New-Item $to -ItemType Directory | Out-Null
        Get-ChildItem -LiteralPath "$Source/$sub" | Where-Object Name -NotIn 'bin','obj','core.exe' |
            Copy-Item -Destination $to -Recurse
    }
    Copy-Item "$Source/LICENSE","$Source/NOTICE" $Output
    Copy-Item "$PSScriptRoot/Scenario.cs" "$Output/App/Scenario.cs"
    if((Test-Path "$PSScriptRoot/Checks.cs") -and (Test-Path "$Source/App/JsonFrames.cs")){
        Copy-Item "$PSScriptRoot/Checks.cs","$PSScriptRoot/MediaChecks.cs","$PSScriptRoot/MoreChecks.cs","$PSScriptRoot/Frames.cs","$PSScriptRoot/ReplyQualityChecks.cs","$PSScriptRoot/RotationChecks.cs" "$Output/App"
    }
    Copy-Item "$PSScriptRoot/Fixture.go.txt" "$Output/Core/perf_fixture.go"
    Copy-Item "$PSScriptRoot/HdrFixture.go.txt" "$Output/Core/perf_hdr_fixture.go"
    Patch Core/main.go 's.dispatch(ctx, m.Method, m.Args)' 'fixture(m.Method, m.Args)'
    Patch App/App.xaml.cs 'Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyDouyin.WinUI")' 'Path.GetFullPath("Sandbox")'
    Patch App/App.xaml.cs 'Main.Activate();' 'Main.Activate(); Main.AppWindow.Hide(); Main.RunMeasurements();'
    Patch App/App.xaml.cs 'Main.RegisterDownloads();' '// no OS registration in tests'
    Patch App/App.xaml.cs 'MainWindow.QueueDownloadAction();' '// no download actions in tests'
    Patch App/Api.cs 'start.Environment["MYDOUYIN_PROFILE"] = Profile;' 'start.Environment["LOCALAPPDATA"]=App.Folder; start.Environment["MYDOUYIN_PROFILE"] = Profile;'
    $Arch=$Arch.ToLowerInvariant()
    $previousArch=$env:GOARCH
    Push-Location "$Output/Core"
    try{
        $env:GOARCH=@{x64='amd64';x86='386';arm64='arm64'}[$Arch]
        & $Go build -trimpath -ldflags '-s -w' -o core.exe . *> "$Output/go.txt"
        if($LASTEXITCODE){Get-Content "$Output/go.txt" -Tail 15;throw 'Go test fixture build failed'}
    } finally {
        $env:GOARCH=$previousArch
        Pop-Location
    }
    $platform=if ($Arch -eq 'arm64') {'ARM64'} else {$Arch}
    & dotnet publish "$Output/App/MyDouyin.csproj" -c Release -r "win-$Arch" -p:Platform=$platform -p:PlatformTarget=$platform --self-contained false -p:NuGetAudit=false -p:DebugSymbols=false -p:DebugType=None -o "$Output/bin" *> "$Output/build.txt"
    if($LASTEXITCODE){Get-Content "$Output/build.txt" -Tail 15;throw 'WinUI test build failed'}
    if($Mpv){
        Copy-Item "$Mpv/DouyinMpv.dll","$Mpv/libmpv-2.dll" "$Output/bin"
        if($Arch -eq 'x86'){Copy-Item "$Source/Native/DouyinScRGB.glsl" "$Output/bin"}
    }
    if(Get-Command ffmpeg.exe -ErrorAction SilentlyContinue){
        & ffmpeg.exe -loglevel error -f lavfi -i testsrc2=s=320x180:r=30:d=8 -c:v libx264 -pix_fmt yuv420p -threads 2 "$Output/bin/test.mp4" `
            -frames:v 1 -threads 1 "$Output/bin/landscape.png" -vf transpose=1 -frames:v 1 -threads 1 "$Output/bin/portrait.png"
        if($LASTEXITCODE){throw 'Video fixture generation failed'}
    }
    Set-Content "$Output/isolated.txt" 'offline-fixture'
}
if(!(Test-Path "$Output/isolated.txt") -or (Get-Content "$Output/isolated.txt" -Raw).Trim() -ne 'offline-fixture'){
    throw 'Not an isolated test build.'
}
if ($Stress -and ($Feed -or !(Test-Path "$Output/App/Checks.cs"))){
    throw 'Stress requires a current, instrumented Picks build.'
}
if ($Hdr) {
    if (!$Stress -or !(Test-Path "$Output/bin/test.mp4")) { throw 'HDR requires -Stress and ffmpeg with libx265.' }
    foreach ($clip in @(
        @('pq','3840x2160','colorprim=9:transfer=16:colormatrix=9:hdr10=1:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,50):max-cll=1000,400'),
        @('hlg','720x1280','colorprim=9:transfer=18:colormatrix=9'),
        @('hlg1080','1080x1920','colorprim=9:transfer=18:colormatrix=9'),
        @('hlg4k','2160x3840','colorprim=9:transfer=18:colormatrix=9'),
        @('sdr10','1920x1080','colorprim=1:transfer=1:colormatrix=1')
    )) {
        $file="$Output/bin/test-$($clip[0]).mp4"
        if (Test-Path $file) {continue}
        & ffmpeg.exe -nostdin -loglevel error -f lavfi -i "testsrc2=s=$($clip[1]):r=6:d=5" -pix_fmt yuv420p10le -c:v libx265 -preset ultrafast -tag:v hvc1 -x265-params "log-level=error:pools=2:frame-threads=2:repeat-headers=1:$($clip[2])" $file
        if ($LASTEXITCODE) {throw "Failed to generate $file"}
    }
}
for($n=1;$n -le $Runs;$n++){
    $folder=Join-Path $Output "$Label-$n"
    New-Item "$folder/Sandbox" -ItemType Directory | Out-Null
    '{"StartPage":"Picks","StartPageVersion":1,"Theme":2,"CheckUpdates":false,"SilentUpdates":false,"UpdateSettingsVersion":1,"StackedNavigation":true}' | Set-Content "$folder/Sandbox/settings.json" -Encoding utf8
    if ($WindowsEngine) {
        $settings="$folder/Sandbox/settings.json"
        (Get-Content $settings -Raw).Replace('"Theme":2','"Theme":2,"UseMpv":false') | Set-Content $settings -Encoding utf8
    }
    if($Feed){
        if (!(Test-Path "$Output/bin/test.mp4")) { throw 'Install ffmpeg before building to measure the feed.' }
        $settings="$folder/Sandbox/settings.json"
        (Get-Content $settings -Raw).Replace('"Picks"','"Feed"') | Set-Content $settings -Encoding utf8
        Set-Content "$folder/feed" 'yes'
    }
    if(!$NoPictures -and $n -eq 1){Set-Content "$folder/screens" 'yes'}
    if($Stress){Set-Content "$folder/stress" 'yes'}
    if($Hdr){Set-Content "$folder/hdr-checks" 'yes'}
    $p=Start-Process -FilePath "$Output/bin/MyDouyin.exe" -WindowStyle Hidden -WorkingDirectory $folder -PassThru
    if(!$p.WaitForExit(120000)){
        $p.Kill($true)
        throw "Timed out ($folder)"
    }
    if($p.ExitCode -ne 0 -or !(Test-Path "$folder/results.json") -or (Test-Path "$folder/Sandbox/last-error.txt")){
        Get-Content "$folder/trace.txt","$folder/Sandbox/last-error.txt","$folder/error.txt" -ErrorAction SilentlyContinue | Select-Object -Last 15
        throw "Failed: $folder, exit=$($p.ExitCode)"
    }
    if ($Stress) {
        $check = Get-Content "$folder/results.json" -Raw | ConvertFrom-Json
        if ($check.extraSuites -ne 8 -or $check.panelsRetained -ne 0 -or $check.workerRestart -ne 1 -or
            $check.messageBodies -ne 8 -or $check.messageScrollChecks -lt 12 -or
            ($Hdr -and ($check.qualityTracks -ne 7 -or $check.hdrVariants -ne 1)) -or
            ($Hdr -and !$WindowsEngine -and (Test-Path "$Output/bin/DouyinMpv.dll") -and $check.bufferedHdr -ne 4) -or
            ((Test-Path "$Output/bin/test.mp4") -and ($check.replyAccess -ne 3 -or $check.guestRestrictions -ne 5 -or $check.guestThreadRows -ne 8 -or
                $check.pictureTurns -ne 8 -or $check.rotationRestored -ne 1 -or $check.rotationExpired -ne 1 -or $check.albumTurn -ne 1)) -or
            ((Test-Path "$Output/bin/test.mp4") -and $check.messagePlayback -ne 1)) {
            throw "Incomplete stress coverage or retained panels: $folder"
        }
    }
    "$Label-$n exit=$($p.ExitCode) "+(Get-Content "$folder/results.json" -Raw)
}
