# End-to-end coverage of the reward-feed vocabulary using generated HUD rows.
# Outputs stay under a unique temp directory for inspection.
param([string]$Scanner)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
if (!$Scanner) {
    dotnet build "$repo/src" -c Release
    if ($LASTEXITCODE) { throw 'Build failed' }
    $Scanner = (Resolve-Path "$repo/src/bin/Release/net*/WardogsMarkers.dll").Path
}
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("WardogsTest-" + [guid]::NewGuid().ToString('N')))
Add-Type -AssemblyName System.Drawing
$labels = @(Get-Content "$repo/src/events.txt" | Where-Object { $_ -and !$_.StartsWith('[') }) + @('FIELD TEST AWARD','FORWARD POSITION','KILL','KILL')
$font = [Drawing.Font]::new('Segoe UI', 13, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
$format = [Drawing.StringFormat]::new()
$format.Alignment = [Drawing.StringAlignment]::Far
$format.LineAlignment = [Drawing.StringAlignment]::Center
try {
    for ($i=0; $i -lt $labels.Count; $i+=3) {
        $frame = [Drawing.Bitmap]::new(1920,1080)
        $g = [Drawing.Graphics]::FromImage($frame)
        try {
            $g.Clear([Drawing.Color]::FromArgb(43,57,66))
            $g.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
            for ($row=0; $row -lt 3 -and $i+$row -lt $labels.Count; $row++) {
                $line=$labels[$i+$row] + '   +$160'
                $g.DrawString($line,$font,[Drawing.Brushes]::White,[Drawing.PointF]::new(1875,(69+21*$row)),$format)
            }
            $frame.Save((Join-Path $work ('frame{0:D3}.png' -f [int]($i/3))),[Drawing.Imaging.ImageFormat]::Png)
        } finally { $g.Dispose(); $frame.Dispose() }
    }
} finally { $format.Dispose(); $font.Dispose() }
$video=Join-Path $work 'catalogue.mkv'
& ffmpeg -hide_banner -loglevel error -framerate 1/2 -i "$work/frame%03d.png" -f lavfi -i 'anullsrc=r=48000:cl=stereo' -map 0:v -map 1:a -map 1:a -c:v libx264 -preset ultrafast -pix_fmt yuv420p -r 12 -c:a aac -shortest $video
if ($LASTEXITCODE) { throw 'Fixture encode failed' }
function Invoke-Scanner([string[]]$Options, [string]$Decoder = 'CPU') {
    $summary = if ($Scanner.EndsWith('.dll')) { & dotnet $Scanner @Options }
               else { & $Scanner @Options | Out-String }
    if ($LASTEXITCODE) { throw "Scanner failed ($LASTEXITCODE)" }
    if (($summary -join ' ') -notlike "*| $Decoder |*") { throw "Missing $Decoder scan summary on stdout: $summary" }
    $summary | Out-Host
}
Invoke-Scanner @('--scan','--all-events','--highlights','--out',$work.FullName,$video)
$events = @(Import-Csv "$work/catalogue.csv")
$missing = @($labels | Sort-Object -Unique | Where-Object { $_ -notin $events.types })
$extra = @($events.types | Where-Object { $_ -notin $labels })
# Compare multiplicity independently of alphabetical order.
$wrong = @()
foreach ($group in ($labels | Group-Object)) {
    if (@($events | Where-Object types -eq $group.Name).Count -ne $group.Count) { $wrong += $group.Name }
}
$tracks = @(& ffprobe -v error -select_streams a -show_entries stream=index -of csv=p=0 "$work/catalogue_highlights.mp4")
if ($tracks.Count -ne 2) { throw "Lost audio tracks in $work" }
if ((Get-Content "$work/catalogue.srt" -Raw) -notmatch 'START OF RECORDING') { throw 'Missing SRT origin' }
if ($missing.Count -or $extra.Count -or $wrong.Count) { throw "Missing [$missing], extra [$extra], wrong counts [$wrong]. See $work" }
"Passed $($labels.Count) rows, unknown label, repeated labels, SRT and two audio tracks. $work"


$timeline = Join-Path $work 'steam.json'
@{ entries = @(
    @{type='event';time='5000';title='Killed by';description='Recorded death'},
    @{type='event';time='6000';title='Double Kill';description='Recorded multikill'},
    @{type='event';time='7000';title='Revived';duration='500'},
    @{type='event';time='500000';title='Out of range'},
    @{type='gamemode';time='0';mode=3}
)} | ConvertTo-Json -Depth 4 | Set-Content $timeline
$default = Join-Path $work 'default'
Invoke-Scanner @('--scan','--highlights','--out',$default,'--steam',$timeline,'--offset','-1',$video)
$selected = @(Import-Csv "$default/catalogue.csv")
$moneyFile = Join-Path $default 'money/catalogue.csv'
if (!(Test-Path -LiteralPath $moneyFile) -or @(Import-Csv $moneyFile).Count) { throw 'Reward-only video produced a wallet balance or missing CSV' }
$killTypes = @()
foreach ($line in (Get-Content "$repo/src/events.txt")) {
    if ($line -eq '[Kills]') { continue }
    if ($line.StartsWith('[')) { break }
    if ($line) { $killTypes += $line }
}
$wrong = @($selected | Where-Object { $_.types -notin ($killTypes + 'Double Kill') })
if ($wrong.Count -or $selected.Count -ne $killTypes.Count+3) { throw 'Kills-only default or repeat count failed' }
$double = @($selected | Where-Object source -eq 'Steam timeline')
if ($double.Count -ne 1 -or $double[0].start_seconds -ne '5') { throw 'Steam alignment or selection failed' }
$cutAudio = @(& ffprobe -v error -select_streams a -show_entries stream=index -of csv=p=0 "$default/catalogue_highlights.mp4")
$cutDuration = [double](& ffprobe -v error -show_entries format=duration -of csv=p=0 "$default/catalogue_highlights.mp4")
if ($cutAudio.Count -ne 2 -or $cutDuration -gt 60 -or $cutDuration -lt 20) { throw 'Multi-cut reel duration or audio count failed' }
$more = Join-Path $work 'more'
Invoke-Scanner @('--scan','--highlights','--out',$more,'--group','Medical','--event','CONTROL ZONE PRESENCE',$video)
$moreRows = @(Import-Csv "$more/catalogue.csv")
if ('HEALED TEAMMATE' -notin $moreRows.types -or 'CONTROL ZONE PRESENCE' -notin $moreRows.types -or 'KILL ASSIST' -in $moreRows.types) {
    throw 'Group and individual event selection failed'
}
'Passed kills-only default, Steam clock alignment and group/individual selection.'

# One MP4 exercises disposable B pictures, nonuniform timestamps, an edit
# offset, and parameter sets repeated in sync samples like a Steam recording.
$avc = Join-Path $work 'catalogue-avc.mp4'
& ffmpeg -hide_banner -loglevel error -i $video -map 0:v:0 -vf "fps=30,select='not(eq(mod(n,7),4))'" -fps_mode vfr -c:v libx264 -preset veryfast -pix_fmt yuv420p -threads 2 -g 91 -bf 2 -b_strategy 0 -b-pyramid none -sc_threshold 0 -x264-params repeat-headers=1 $avc
if ($LASTEXITCODE) { throw 'VFR AVC fixture encode failed' }
foreach ($rate in 1, 3, 6) {
    foreach ($mode in 'cpu','auto') {
        $expected = if ($mode -eq 'auto') { 'CPU (selective AVC)' } else { 'CPU' }
        Invoke-Scanner @('--scan','--all-events','--fps',$rate,'--device',$mode,'--out',"$work/vfr-$rate-$mode",$avc) $expected
    }
    $vfrRows = @(Import-Csv "$work/vfr-$rate-auto/catalogue-avc.csv")
    if ($vfrRows.Count -eq 0 -or ($rate -ge 3 -and $vfrRows.Count -ne $labels.Count)) {
        throw "Unexpected event count for VFR AVC at $rate fps. See $work"
    }
    foreach ($file in 'catalogue-avc.csv','catalogue-avc.srt','money/catalogue-avc.csv') {
        if ((Get-FileHash "$work/vfr-$rate-cpu/$file").Hash -ne (Get-FileHash "$work/vfr-$rate-auto/$file").Hash) {
            throw "Selective AVC changed $file at $rate fps. See $work"
        }
    }
}
'Passed all three scan settings with matching nonempty AVC event and marker exports.'
