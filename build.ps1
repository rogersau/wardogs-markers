$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src/WardogsScanner.csproj'
$output = Join-Path $PSScriptRoot 'dist/portable'
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('wardogs-bundle-' + [guid]::NewGuid().ToString('N')))
try {
    # Pin the same decoder locally and in CI. Its upstream README identifies
    # the exact source revision and build options included in our notices.
    $archive = Join-Path $work 'ffmpeg.7z'
    curl.exe --fail --location --retry 3 --silent --show-error --output $archive https://github.com/GyanD/codexffmpeg/releases/download/7.1.1/ffmpeg-7.1.1-essentials_build.7z
    if ($LASTEXITCODE) { throw 'FFmpeg download failed' }
    if ((Get-FileHash $archive).Hash -ne '92216e5b6b9e4e4163875a9d474ba32f1f2af625151c0e02011bf4a7daf5a959') { throw 'FFmpeg checksum mismatch' }
    tar.exe -xf $archive -C $work
    if ($LASTEXITCODE) { throw 'FFmpeg extraction failed' }
    $upstream = Join-Path $work 'ffmpeg-7.1.1-essentials_build'
    $stage = New-Item -ItemType Directory -Path (Join-Path $work 'bundle')
    dotnet build $project -c Release -r win-x64 --self-contained true
    if ($LASTEXITCODE) { throw 'Build failed' }
    $notices = New-Item -ItemType Directory -Path (Join-Path $stage 'notices')
    Copy-Item -LiteralPath "$upstream/bin/ffmpeg.exe","$upstream/bin/ffprobe.exe" -Destination $stage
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
    $zip = Join-Path $output 'WardogsScanner-win-x64.zip'
    Compress-Archive -LiteralPath "$output/WardogsScanner.exe" -DestinationPath $zip -CompressionLevel Optimal -Force
    Get-Item "$output/WardogsScanner.exe",$zip | Select-Object FullName,Length
} finally {
    $path = [IO.Path]::GetFullPath($work.FullName)
    if ((Split-Path $path -Parent) -eq [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') -and $work.Name -match '^wardogs-bundle-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
