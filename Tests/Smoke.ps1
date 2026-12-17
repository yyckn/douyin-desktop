$ErrorActionPreference="Stop"
Push-Location (Join-Path $PSScriptRoot "..")
try {
if (!(Test-Path .tools/Smoke)) {New-Item -ItemType Directory .tools/Smoke | Out-Null}
if (Test-Path -LiteralPath .tools/Smoke/Home.cs) { Remove-Item -LiteralPath .tools/Smoke/Home.cs }
Get-ChildItem App | Where-Object Name -notin @('bin','obj') | Copy-Item -Destination .tools/Smoke -Recurse -Force
Copy-Item Tests/Smoke.cs .tools/Smoke/Smoke.cs
Copy-Item LICENSE,NOTICE -Destination .tools -Force
if (Get-Command ffmpeg.exe -ErrorAction SilentlyContinue) {
    New-Item -ItemType Directory -Path .tools/sample-video -Force | Out-Null
    ffmpeg.exe -hide_banner -loglevel error -y -f lavfi -i testsrc2=s=320x180:r=30:d=6 -f lavfi -i anullsrc=r=48000:cl=stereo -shortest -c:a aac -pix_fmt yuv420p -c:v libx264 .tools/sample-video/clip.mp4
    if ($LASTEXITCODE) {throw 'Unable to generate local sample'}
}
(Get-Content .tools/Smoke/App.xaml.cs -Raw).Replace('Main.Activate();','Main.Activate(); Main.AppWindow.Hide(); Main.Check();').Replace('Main = new MainWindow();','try { Main = new MainWindow(); } catch(Exception ex) { File.AppendAllText("ui-test.log",ex.ToString()); Exit();return; }').Replace('MyDouyin.WinUI','MyDouyin.Test').Replace('Report(e.Exception);','File.AppendAllText("ui-test.log",e.Exception.ToString());') | Set-Content .tools/Smoke/App.xaml.cs
(Get-Content .tools/Smoke/Api.cs -Raw).Replace('start.Environment["MYDOUYIN_PROFILE"]', 'start.Environment["LOCALAPPDATA"]=Path.GetFullPath("anonymous-test");start.Environment["MYDOUYIN_PROFILE"]') | Set-Content .tools/Smoke/Api.cs
dotnet build .tools/Smoke -v:q *> .tools/smoke.log
if($LASTEXITCODE -ne 0){ Get-Content .tools/smoke.log -First 12;throw "Smoke test build failed" }
$exe=(Get-Item .tools/Smoke/bin/Debug/*/win-x64/MyDouyin.exe).FullName
Copy-Item Core/core.exe (Split-Path $exe) -Force
$testData=Join-Path $env:LOCALAPPDATA "MyDouyin.Test"
New-Item -ItemType Directory -Force $testData | Out-Null
'{"StartPage":"Picks","StartPageVersion":1}' | Set-Content (Join-Path $testData "settings.json") -Encoding utf8
"Running" | Set-Content .tools/ui-test.log
$p=Start-Process -FilePath $exe -WindowStyle Hidden -WorkingDirectory "$PWD/.tools" -PassThru
$p.WaitForExit(165000)
$p.ExitCode
Get-Content .tools/ui-test.log
if (!$p.HasExited -or $p.ExitCode -ne 0 -or (Get-Content .tools/ui-test.log -Tail 1) -notmatch '^\d{2}:\d{2}:\d{2} OK$') {throw "UI test failed"}
} finally {Pop-Location}
