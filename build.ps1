[CmdletBinding()]
param(
    [string]$Ffmpeg = (Get-Command ffmpeg.exe -ErrorAction Stop).Source,
    [string]$Ffprobe = (Get-Command ffprobe.exe -ErrorAction Stop).Source
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src/WardogsScanner.csproj'
$output = Join-Path $PSScriptRoot 'dist/portable'
$stage = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('wardogs-bundle-' + [guid]::NewGuid().ToString('N')))
try {
    dotnet build $project -c Release -r win-x64 --self-contained true
    if ($LASTEXITCODE) { throw 'Build failed' }
    $notices = New-Item -ItemType Directory -Path (Join-Path $stage 'notices')
    Copy-Item -LiteralPath $Ffmpeg -Destination "$stage/ffmpeg.exe"
    Copy-Item -LiteralPath $Ffprobe -Destination "$stage/ffprobe.exe"
    $upstream = Split-Path (Split-Path $Ffmpeg)
    foreach ($file in 'LICENSE','README.txt') {
        Copy-Item -LiteralPath "$upstream/$file" -Destination "$notices/FFmpeg-$file"
    }
    $assets = Get-Content "$PSScriptRoot/src/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
    $deps = Get-Content (Resolve-Path "$PSScriptRoot/src/bin/Release/net*/win-x64/WardogsScanner.deps.json") -Raw | ConvertFrom-Json -AsHashtable
    foreach ($key in $deps.libraries.Keys.Where({ $_.StartsWith('runtimepack.') })) {
        $package = $key.Substring('runtimepack.'.Length).ToLowerInvariant()
        foreach ($root in $assets.packageFolders.Keys) {
            foreach ($name in 'LICENSE','LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') {
                $file = Join-Path $root "$package/$name"
                if (Test-Path -LiteralPath $file) {
                    Copy-Item -LiteralPath $file -Destination (Join-Path $notices ($package.Replace('/','-')+'-'+$name))
                }
            }
        }
    }
    dotnet publish $project -c Release -r win-x64 --self-contained true --no-restore -o $output "-p:BundleSupportDir=$($stage.FullName)" -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE) { throw 'Publish failed' }
    Get-Item "$output/WardogsScanner.exe" | Select-Object FullName,Length
} finally {
    $path = [IO.Path]::GetFullPath($stage.FullName)
    if ((Split-Path $path -Parent) -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and $stage.Name -match '^wardogs-bundle-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
