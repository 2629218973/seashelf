[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $SourceDirectory,
    [Parameter(Mandatory)]
    [string] $ToolchainDirectory,
    [ValidateRange(1, 64)]
    [int] $Jobs = 8
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $SourceDirectory).Path.Replace('\', '/')
$toolchain = (Resolve-Path -LiteralPath $ToolchainDirectory).Path
$tools = Join-Path $toolchain 'bin'
foreach ($file in @("$source/configure", "$source/COPYING.LGPLv2.1", "$tools/sh.exe", "$tools/make.exe", "$tools/gcc.exe")) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
        throw "Missing '$file'. Supply an extracted official FFmpeg source release and x64 w64devkit."
    }
}

$scratch = Join-Path $env:TEMP ('SeaShelf-FFmpeg-' + [Guid]::NewGuid().ToString('N'))
$sourceBuild = New-Item -ItemType Directory -Path (Join-Path $scratch 'build') -Force
$install = (Join-Path $scratch 'install').Replace('\', '/')
$previousPath = $env:PATH

Push-Location -LiteralPath $sourceBuild.FullName
try {
    $env:PATH = "$tools;$previousPath"
    & "$tools/sh.exe" "$source/configure" "--prefix=$install" --target-os=mingw32 --arch=x86_64 `
        --disable-gpl --disable-version3 --disable-nonfree --disable-autodetect --enable-shared --disable-static `
        --disable-x86asm --disable-debug --disable-doc --disable-network --disable-ffplay --enable-small
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg configure failed with exit code $LASTEXITCODE." }
    & "$tools/make.exe" "-j$Jobs"
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg build failed with exit code $LASTEXITCODE." }
    & "$tools/make.exe" install
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg install failed with exit code $LASTEXITCODE." }

    Write-Output "FFmpeg binaries: $install/bin"
    Write-Output "Corresponding source: $source"
    Write-Output "Build configuration: $sourceBuild/ffbuild/config.log"
}
finally {
    $env:PATH = $previousPath
    Pop-Location
}
