[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $repository 'SeaShelf.sln'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE."
    }
}

Invoke-DotNet restore $solution
Invoke-DotNet build $solution --configuration $Configuration --no-restore -warnaserror
Invoke-DotNet test $solution --configuration $Configuration --no-build --no-restore
Invoke-DotNet format $solution --verify-no-changes --no-restore
