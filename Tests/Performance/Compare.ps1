# Interleave two isolated Release builds and keep every raw sample for review.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Before,
    [Parameter(Mandatory)][string]$After,
    [Parameter(Mandatory)][string]$Report,
    [ValidateRange(1,30)][int]$Pairs=7,
    [ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$Label='pair',
    [switch]$WindowsEngine,
    [switch]$Feed
)
$ErrorActionPreference='Stop'
$Before=(Resolve-Path -LiteralPath $Before).Path
$After=(Resolve-Path -LiteralPath $After).Path
if ($Before -eq $After) { throw 'Use different directories.' }
$Report=[IO.Path]::GetFullPath($Report)
if(Test-Path -LiteralPath $Report){throw 'Use a new report directory.'}
foreach ($asset in 'test.mp4','libmpv-2.dll','DouyinMpv.dll') {
    $left = Join-Path $Before "bin/$asset"
    $right = Join-Path $After "bin/$asset"
    if (!(Test-Path -LiteralPath $left) -and !(Test-Path -LiteralPath $right)) { continue }
    if ((Get-FileHash -LiteralPath $left).Hash -ne (Get-FileHash -LiteralPath $right).Hash) {
        throw "Mismatched test asset: $asset"
    }
}
New-Item -ItemType Directory -Path $Report | Out-Null
$records = @()
foreach($i in 1..$Pairs) {
    $order=if($i%2){'before','after'}else{'after','before'}
    foreach($side in $order){
        $build=if($side -eq 'before'){$Before}else{$After}
        $key="$Label$i"
        $data=[ordered]@{ Pair=$i; Side=$side; At=(Get-Date).ToString('o') }
        $options=@()
        if($WindowsEngine){$options+='-WindowsEngine'}
        if($Feed){$options+='-Feed'}
        & pwsh -NoProfile -File "$PSScriptRoot/Measure.ps1" -Reuse -Output $build -Label $key -NoPictures -Runs 1 @options *> "$Report/$side-$i.log"
        if($LASTEXITCODE) {Get-Content "$Report/$side-$i.log" -Tail 10; throw "$side $i failed"}
        $result = Get-Content -Raw -LiteralPath "$build/$key-1/results.json" | ConvertFrom-Json -AsHashtable
        foreach ($k in $result.Keys) { $data[$k]=$result[$k] }
        $records += [pscustomobject]$data
        $records | Export-Csv -Encoding utf8BOM "$Report/samples.csv"
        "$side $i activate=$($data.activateMs) exit=0"
    }
}
foreach($k in 'width','height','scale') {
    if(@($records.$k|Sort-Object -Unique).Length -ne 1){throw "Inconsistent $k"}
}
function Median([double[]]$values) {
    if($values.Count -ne $Pairs){throw 'Incomplete data'}
    $v=@($values|Sort-Object)
    ($v[[int][math]::Floor(($Pairs-1)/2)]+$v[[int][math]::Floor($Pairs/2)])/2
}
$summary=foreach ($key in $result.Keys) {
    $old=($records|Where-Object Side -eq before).$key
    $new=($records|Where-Object Side -eq after).$key
    $a=Median $old
    $b=Median $new
    [pscustomobject]@{
        Metric=$key; Before=$a; After=$b
        PercentChange=if($a){[Math]::Round(($b/$a-1)*100,3)}
        BeforeMin=($old|Measure-Object -Minimum).Minimum; BeforeMax=($old|Measure-Object -Maximum).Maximum
        AfterMin=($new|Measure-Object -Minimum).Minimum; AfterMax=($new|Measure-Object -Maximum).Maximum
    }
}
$summary | Export-Csv -Encoding utf8BOM "$Report/summary.csv"
