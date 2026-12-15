# Builds the standalone project into artifacts/next06/hashpipeline and runs one round on a private R: tree.
#Requires -Version 7
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$build = 'artifacts/next06/hashpipeline/build'
dotnet build benchmarks/HashPipeline -c Release --artifacts-path $build -p:NuGetAudit=false -warnaserror --verbosity quiet
$dll = "$build/bin/HashPipeline/release/HashPipeline.dll"
$id = [guid]::NewGuid().ToString('N')
$out = (New-Item -ItemType Directory "artifacts/next06/hashpipeline/$id").FullName
Get-FileHash $dll | Export-Csv "$out/hashes.csv"
fsutil fsinfo volumeinfo R: > "$out/volume.txt"
fsutil fsinfo refsinfo R: > "$out/refs.txt"
dotnet --info > "$out/dotnet.txt"
Get-ChildItem Env: | Where-Object Name -match '^(DOTNET|COMPlus)' | Format-Table -AutoSize | Out-File "$out/env.txt"
$root = "R:\hashpipeline-$id"
try {
    dotnet $dll $root "$out/pipeline.csv" | Tee-Object -FilePath "$out/run.log"
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    Write-Output $out
}
