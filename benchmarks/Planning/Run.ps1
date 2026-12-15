[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('e1-usn', 'e2-clone', 'e3-buildcache', 'e4-refs', 'e5-footprint')][string] $Experiment,
    [Parameter(ValueFromRemainingArguments)][string[]] $Arguments,
    [switch] $NoBuild
)
# Builds benchmarks/Planning once and forwards the experiment and its options. Every experiment
# creates one unique ff-plan-* root below --parent and never touches the supplied repositories.
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Planning.csproj'
if (!$NoBuild) {
    & dotnet build $project -c Release -warnaserror
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
}
$tfm = ([xml][IO.File]::ReadAllText($project)).Project.PropertyGroup.TargetFramework
$client = Join-Path $PSScriptRoot "bin/Release/$tfm/Planning.dll"
if (!(Test-Path -LiteralPath $client)) { throw "Client not found: $client" }
& dotnet $client $Experiment @Arguments
exit $LASTEXITCODE
