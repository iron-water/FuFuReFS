# Reconstruct the previous uncommitted library without touching the user's worktree.
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$relative = 'artifacts/scale-' + [guid]::NewGuid().ToString('N')
$temp = Join-Path $repo $relative
$copy = New-Item -ItemType Directory -Path (Join-Path $temp 'original')
Copy-Item "$repo/src/FuFuReFS/*.cs", "$repo/src/FuFuReFS/FuFuReFS.csproj" -Destination $copy
Push-Location $temp
try {
    # The baseline uses LF, including on Windows. Normalize checkouts made with autocrlf.
    foreach ($source in Get-ChildItem -Path 'original/*.cs') {
        [IO.File]::WriteAllText($source.FullName, [IO.File]::ReadAllText($source.FullName).Replace("`r`n", "`n"))
    }
    git -C $repo -c core.autocrlf=false apply --no-index "--directory=$relative/original" -p1 "$PSScriptRoot/restore-baseline.patch"
    if ($LASTEXITCODE -ne 0) { throw 'Baseline patch does not match this source revision' }
    $expected = Import-Csv -LiteralPath "$PSScriptRoot/results/baseline.csv"
    if (@(Get-ChildItem 'original/*.cs').Count -ne $expected.Count) { throw 'Unexpected source set' }
    foreach ($source in $expected) {
        if ((Get-FileHash "original/$($source.Name)").Hash -ne $source.Hash) { throw "Mismatched source $($source.Name)" }
    }
    dotnet build original/FuFuReFS.csproj -c Release -warnaserror -o lib
    if ($LASTEXITCODE -ne 0) { throw 'Baseline library build failed' }
    dotnet build $PSScriptRoot -c Release -warnaserror "-p:Baseline=$temp/lib/FuFuReFS.dll" -o client
    if ($LASTEXITCODE -ne 0) { throw 'Baseline client build failed' }
    Write-Host "Verified baseline client in $temp/client/Scale.dll"
}
finally { Pop-Location }
