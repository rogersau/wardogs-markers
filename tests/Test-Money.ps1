# Run an end-to-end wallet scan on a deterministic HUD with credits, a debit,
# a hidden HUD, a legitimate zero, and a single bad frame.
param([string]$Scanner)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot
if (!$Scanner) {
    dotnet build "$repo/src" -c Release
    if ($LASTEXITCODE) {throw 'Build failed'}
    $Scanner=(Resolve-Path "$repo/src/bin/Release/net*/WardogsMarkers.dll").Path
}
Add-Type -AssemblyName System.Drawing
$out=New-Item -Type Directory (Join-Path ([IO.Path]::GetTempPath()) ("WardogsMoney-"+[guid]::NewGuid().ToString('N')))
$font=[Drawing.Font]::new('Bahnschrift',19,[Drawing.GraphicsUnit]::Pixel)
$format=[Drawing.StringFormat]::new()
$format.Alignment=[Drawing.StringAlignment]::Far
$format.LineAlignment=[Drawing.StringAlignment]::Center
$wallet=@('')*6 + @('$12,000')*12 + @('$99,999') + @('$12,000')*6 + @('$13,500')*12 + @('')*24 + @('$13,500')*9 + @('$10,250')*12 + @('$0')*12 + @('-$100')*12 + @('menu')*18 + @('lobby')*18
try {
    for($i=0;$i -lt $wallet.Count;$i++){
        $bmp=[Drawing.Bitmap]::new(1920,1080)
        $g=[Drawing.Graphics]::FromImage($bmp)
        try {
            $g.Clear([Drawing.Color]::FromArgb(70,75,80))
            $g.TextRenderingHint=[Drawing.Text.TextRenderingHint]::AntiAliasGridFit
            if($wallet[$i] -eq 'menu'){
                $g.DrawRectangle([Drawing.Pens]::Silver,1680,14,100,35)
                $g.DrawRectangle([Drawing.Pens]::Silver,1789,14,82,35)
                $g.DrawString('$8,765',$font,[Drawing.Brushes]::White,[Drawing.PointF]::new(1773,32),$format)
                $g.DrawString('164',$font,[Drawing.Brushes]::White,[Drawing.PointF]::new(1864,32),$format)
            } elseif($wallet[$i] -eq 'lobby') {
                $g.DrawRectangle([Drawing.Pens]::Silver,1558,14,99,35)
                $g.DrawRectangle([Drawing.Pens]::Silver,1663,14,46,35)
                $g.DrawRectangle([Drawing.Pens]::Silver,1714,14,70,35)
                $g.DrawRectangle([Drawing.Pens]::Silver,1789,14,82,35)
                $g.DrawString('$4,321',$font,[Drawing.Brushes]::White,[Drawing.PointF]::new(1650,32),$format)
                $g.DrawString('14',$font,[Drawing.Brushes]::White,[Drawing.PointF]::new(1777,32),$format)
                $g.DrawString('86',$font,[Drawing.Brushes]::White,[Drawing.PointF]::new(1864,32),$format)
            } elseif($wallet[$i]){
                $g.DrawString('-$5,100',$font,[Drawing.Brushes]::White,[Drawing.PointF]::new(1770,35),$format)
                $g.DrawString($wallet[$i],$font,[Drawing.Brushes]::White,[Drawing.PointF]::new(1892,35),$format)
            }
            $bmp.Save((Join-Path $out ('f{0:D3}.png' -f $i)),[Drawing.Imaging.ImageFormat]::Png)
        } finally {$g.Dispose(); $bmp.Dispose()}
    }
} finally {$format.Dispose();$font.Dispose()}
$video=Join-Path $out 'wallet.mp4'
& ffmpeg -v error -framerate 6 -i "$out/f%03d.png" -c:v libx264 -preset ultrafast -pix_fmt yuv420p $video
if ($LASTEXITCODE){throw 'Encode failed'}
# The decoder maps both gameplay and menu crops back to 1080p coordinates.
foreach ($height in 1080,1440) {
    $inputVideo = $video
    if ($height -eq 1440) {
        $inputVideo = Join-Path $out 'wallet-1440.mp4'
        & ffmpeg -v error -i $video -vf scale=2560:1440 -c:v libx264 -preset ultrafast -crf 13 $inputVideo
        if ($LASTEXITCODE) { throw '1440p fixture encode failed' }
    }
    $results = Join-Path $out "results-$height"
    $options = @('--scan','--fps','6','--out',$results,$inputVideo)
    if ($Scanner.EndsWith('.dll')) { & dotnet $Scanner @options | Out-Host }
    else { & $Scanner @options | Out-Host }
    if ($LASTEXITCODE) { throw 'Scan failed' }
    $stem = [IO.Path]::GetFileNameWithoutExtension($inputVideo)
    $points = @(Import-Csv "$results/money/$stem.csv")
    $values = $points.balance -join ','
    if ($values -ne '12000,13500,13500,10250,0,-100,8765,4321' -or $points[-1].net_change -ne '-7679' -or $points[3].change -ne '-3250') {
        throw "Unexpected ${height}p money timeline [$values]. See $out"
    }
    if (@(Import-Csv "$results/$stem.csv").Count -ne 0) { throw 'Wallet was counted as a kill' }
}
"Passed wallet opening, credit, debit, zero, negative, menu token and gold exclusion, hidden HUD, one-frame noise and kills-only export. $out"

# Exercise the selective decoder: two disposable B pictures between references,
# a scan grid which includes some of those pictures, and several keyframe groups.
$reordered = Join-Path $out 'wallet-b-frames.mp4'
& ffmpeg -v error -i $video -vf 'fps=30' -c:v libx264 -pix_fmt yuv420p -preset veryfast -threads 2 -g 91 -bf 2 -b_strategy 0 -b-pyramid none -sc_threshold 0 $reordered
if ($LASTEXITCODE) { throw 'Selective AVC fixture encode failed' }
# Pad to 4 bytes below a 4 KiB page boundary so mapped-view slack cannot break box parsing.
$fileLength = (Get-Item $reordered).Length
$pad = ((4092 - ($fileLength % 4096)) + 4096) % 4096
if ($pad -lt 8) { $pad += 4096 }
$free = New-Object byte[] $pad
$sizeBytes = [BitConverter]::GetBytes([uint32]$pad); [Array]::Reverse($sizeBytes)
[Array]::Copy($sizeBytes, 0, $free, 0, 4)
[Text.Encoding]::ASCII.GetBytes('free', 0, 4, $free, 4) | Out-Null
$fs = [IO.File]::Open($reordered, [IO.FileMode]::Append, [IO.FileAccess]::Write)
try { $fs.Write($free, 0, $free.Length) } finally { $fs.Dispose() }
foreach ($device in 'cpu','auto') {
    $options = @('--scan','--device',$device,'--all-events','--out',(Join-Path $out "b-$device"),$reordered)
    $summary = if ($Scanner.EndsWith('.dll')) { & dotnet $Scanner @options } else { & $Scanner @options | Out-String }
    if ($LASTEXITCODE) { throw "Selective AVC $device scan failed" }
    if ($device -eq 'auto' -and ($summary -join ' ') -notmatch 'CPU \(selective AVC\)') {
        throw "Selective AVC fixture did not use the optimized decoder: $summary"
    }
}
foreach ($export in 'wallet-b-frames.csv','wallet-b-frames.srt','money/wallet-b-frames.csv') {
    if ((Get-FileHash "$out/b-cpu/$export").Hash -ne (Get-FileHash "$out/b-auto/$export").Hash) {
        throw "Selective AVC changed $export. See $out"
    }
}
"Passed exact event, marker and wallet export parity with selective AVC decoding. $out"
