[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version = '0.1.0',
    [string] $FFmpegDirectory,
    [string] $LibVlcDirectory,
    [string] $NoticesDirectory,
    [string] $IsccPath,
    [string] $ChineseLanguageFile,
    [switch] $PublishOnly
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'

function Get-InputDirectory([string] $Path, [string] $Name) {
    if (-not $Path -or -not (Test-Path -LiteralPath $Path -PathType Container)) {
        throw "$Name must name an existing directory."
    }

    return (Resolve-Path -LiteralPath $Path).Path
}

function Get-RequiredFile([string] $Directory, [string] $Name) {
    $file = Join-Path $Directory $Name
    if (-not (Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
        throw "Missing or empty release asset '$file'."
    }

    return $file
}

function Assert-X64Binary([string] $Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw "'$Path' is not a Windows executable." }
        $reader.BaseStream.Position = 0x3C
        $reader.BaseStream.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw "'$Path' is not an x64 Windows executable."
        }
    }
    finally { $reader.Dispose() }
}

function Assert-LgplFfmpeg([string] $Path) {
    Assert-X64Binary $Path
    $build = & $Path -buildconf 2>&1 | ForEach-Object { $_.ToString() }
    if ($LASTEXITCODE -ne 0) { throw "Could not read build configuration for '$Path'." }
    $configuration = $build -join [Environment]::NewLine
    if ($configuration -notmatch '(?m)^\s*--enable-shared\s*$' -or
        $configuration -match '(?m)^\s*--enable-(gpl|nonfree|version3)\s*$') {
        throw "'$Path' must be a shared LGPL 2.1 FFmpeg build."
    }
}

if (-not $PublishOnly) {
    $FFmpegDirectory = Get-InputDirectory $FFmpegDirectory 'FFmpegDirectory'
    $LibVlcDirectory = Get-InputDirectory $LibVlcDirectory 'LibVlcDirectory'
    $NoticesDirectory = Get-InputDirectory $NoticesDirectory 'NoticesDirectory'
    $ffmpeg = Get-RequiredFile $FFmpegDirectory 'ffmpeg.exe'
    $ffprobe = Get-RequiredFile $FFmpegDirectory 'ffprobe.exe'
    Assert-LgplFfmpeg $ffmpeg
    Assert-LgplFfmpeg $ffprobe
    $ffmpegLibraries = @(Get-ChildItem -LiteralPath $FFmpegDirectory -File -Filter '*.dll')
    if ($ffmpegLibraries.Count -eq 0) { throw 'FFmpeg shared libraries are missing.' }
    Assert-X64Binary (Get-RequiredFile $LibVlcDirectory 'libvlc.dll')
    Assert-X64Binary (Get-RequiredFile $LibVlcDirectory 'libvlccore.dll')
    foreach ($plugin in @('codec', 'demux', 'audio_output', 'video_output')) {
        $pluginDirectory = Get-InputDirectory (Join-Path $LibVlcDirectory "plugins/$plugin") "libVLC $plugin plugins"
        if (-not (Get-ChildItem -LiteralPath $pluginDirectory -File -Filter '*.dll' | Select-Object -First 1)) {
            throw "No libVLC plugins found in '$pluginDirectory'."
        }
    }
    foreach ($notice in @('THIRD-PARTY-NOTICES.txt', 'FFmpeg-LICENSE.txt', 'libVLC-LICENSE.txt', 'TMDB-LOGO.png')) {
        $null = Get-RequiredFile $NoticesDirectory $notice
    }
    if (-not $IsccPath) {
        $compiler = Get-Command ISCC.exe -ErrorAction SilentlyContinue
        if ($compiler) { $IsccPath = $compiler.Source }
    }
    if (-not $IsccPath) {
        $IsccPath = Join-Path $env:LOCALAPPDATA 'Programs/Inno Setup 6/ISCC.exe'
    }
    if (-not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
        throw 'Supply -IsccPath pointing to the Inno Setup 6 compiler.'
    }
    $IsccPath = (Resolve-Path -LiteralPath $IsccPath).Path
    if (-not $ChineseLanguageFile) {
        $ChineseLanguageFile = Join-Path (Split-Path -Parent $IsccPath) 'Languages/ChineseSimplified.isl'
    }
    if (-not (Test-Path -LiteralPath $ChineseLanguageFile -PathType Leaf)) {
        throw 'Supply -ChineseLanguageFile with ChineseSimplified.isl for the installed Inno Setup version.'
    }
    $ChineseLanguageFile = (Resolve-Path -LiteralPath $ChineseLanguageFile).Path
}

$artifactRoot = Join-Path $repository 'artifacts'
$stamp = [Guid]::NewGuid().ToString('N')
$staging = Join-Path $artifactRoot "publish/$Version-$stamp"
$project = Join-Path $repository 'src/SeaShelf.App/SeaShelf.App.csproj'
$bundledVlc = if ($PublishOnly) { 'true' } else { 'false' }
& dotnet publish $project --configuration Release --runtime win-x64 --self-contained true --output $staging `
    "-p:Version=$Version" "-p:VlcWindowsX64Enabled=$bundledVlc" '-p:VlcWindowsX86Enabled=false' '-p:VlcWindowsArm64Enabled=false'
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
Assert-X64Binary (Get-RequiredFile $staging 'SeaShelf.exe')
$null = Get-RequiredFile $staging 'coreclr.dll'

if ($PublishOnly) {
    if ($FFmpegDirectory) {
        $FFmpegDirectory = Get-InputDirectory $FFmpegDirectory 'FFmpegDirectory'
        $developmentFfmpeg = Get-RequiredFile $FFmpegDirectory 'ffmpeg.exe'
        $developmentFfprobe = Get-RequiredFile $FFmpegDirectory 'ffprobe.exe'
        Assert-X64Binary $developmentFfmpeg
        Assert-X64Binary $developmentFfprobe
        $ffmpegTarget = New-Item -ItemType Directory -Path (Join-Path $staging 'ffmpeg') -Force
        $developmentLibraries = @(Get-ChildItem -LiteralPath $FFmpegDirectory -File -Filter '*.dll' |
            Select-Object -ExpandProperty FullName)
        $developmentFiles = @($developmentFfmpeg, $developmentFfprobe) + $developmentLibraries
        Copy-Item -LiteralPath $developmentFiles -Destination $ffmpegTarget.FullName
        Write-Warning 'Development publish contains the supplied FFmpeg build; it has not passed release-license validation.'
    }
    Write-Output "Self-contained development publish: $staging"
    return
}

$ffmpegTarget = New-Item -ItemType Directory -Path (Join-Path $staging 'ffmpeg')
Copy-Item -LiteralPath (@($ffmpeg, $ffprobe) + $ffmpegLibraries.FullName) -Destination $ffmpegTarget.FullName
$vlcTarget = New-Item -ItemType Directory -Path (Join-Path $staging 'libvlc/win-x64') -Force
$vlcAssets = @(
    Get-ChildItem -LiteralPath $LibVlcDirectory -File -Filter '*.dll'
    Get-ChildItem -LiteralPath $LibVlcDirectory -Directory | Where-Object Name -in @('plugins', 'lua', 'hrtfs')
)
Copy-Item -LiteralPath $vlcAssets.FullName -Destination $vlcTarget.FullName -Recurse
$noticesTarget = New-Item -ItemType Directory -Path (Join-Path $staging 'notices')
Get-ChildItem -LiteralPath $NoticesDirectory | Copy-Item -Destination $noticesTarget.FullName -Recurse
Copy-Item -LiteralPath (Join-Path $repository 'installer/TMDB-Attribution.txt') -Destination $noticesTarget.FullName

$output = Join-Path $artifactRoot "setup/$Version-$stamp"
$installer = Join-Path $repository 'installer/SeaShelf.iss'
& $IsccPath "/DAppVersion=$Version" "/DStageDir=$staging" "/DLanguageFile=$ChineseLanguageFile" "/O$output" $installer
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE." }
$setup = Get-RequiredFile $output "SeaShelf-Setup-$Version.exe"
if ((Get-Item -LiteralPath $setup).Length -gt 350MB) {
    Write-Warning 'Setup exceeds the 350 MiB package target.'
}
Get-Item -LiteralPath $setup
