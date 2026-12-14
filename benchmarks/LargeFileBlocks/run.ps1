# Supply the pinned LayerPair plan and the extracted upstream generators.py.
param([Parameter(Mandatory)][string]$Plan, [Parameter(Mandatory)][string]$Generator)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$plan = (Resolve-Path -LiteralPath $Plan).Path
$generator = (Resolve-Path -LiteralPath $Generator).Path
$build = 'artifacts/blocks05/build'
foreach ($project in 'LayerPair','LargeFileBlocks') {
    dotnet build "benchmarks/$project" -c Release --artifacts-path $build -p:NuGetAudit=false -warnaserror --verbosity quiet
}
$pair = "$build/bin/LayerPair/release/LayerPair.dll"
$dll = "$build/bin/LargeFileBlocks/release/LargeFileBlocks.dll"
if ((Get-FileHash $generator).Hash -ne '4291BA7013CEA4F3E41D599B6021B4919D9C421595476488E5D6A1A2935FFDE5') { throw 'Generator changed' }
$id = [guid]::NewGuid().ToString('N')
$out = (New-Item -ItemType Directory "artifacts/blocks05/$id").FullName
Get-FileHash $plan,$generator,$dll,$pair,(Join-Path (Split-Path $pair) 'FuFuReFS*.dll') | Export-Csv "$out/hashes.csv"
fsutil fsinfo volumeinfo R: > "$out/volume.txt"
fsutil fsinfo refsinfo R: > "$out/refs.txt"
fsutil usn queryjournal R: > "$out/usn-before.txt"
$root = (New-Item -ItemType Directory "R:\blocks05-$id").FullName
$settings = @{}
foreach ($key in 'PAIR_CASES','PAIR_TIMINGS','PAIR_READ_CACHE','PAIR_COMPLETED','PAIR_FR1_PROBE','PAIR_BASH') {
    $settings[$key] = [Environment]::GetEnvironmentVariable($key)
}
try {
    @'
import sys, os
from pathlib import Path
sys.path.insert(0, str(Path(sys.argv[1]).resolve().parents[2]))
from shared.src import generators
g = vars(generators)
for n in [1048576, 104857600]:
    tree = Path(sys.argv[2]) / 'inputs' / f'large-file-{n}'
    for name, length in [('big', n), ('patch', 4096)]:
        g['generate_openssl_random_file'](tree/name, length, key_hex=g[name.upper()+'_KEY_HEX'], iv_hex=g[name.upper()+'_IV_HEX'])
        os.utime(tree/name, (0,0))
    os.utime(tree, (0,0))
'@ | python -B - $generator $root
    $env:PAIR_CASES='E1,E2,E3,E4,E5'
    $env:PAIR_TIMINGS='1'
    $env:PAIR_READ_CACHE='1'
    $env:PAIR_COMPLETED=$null
    $env:PAIR_FR1_PROBE='0'
    $env:PAIR_BASH='C:\Program Files\Git\bin\bash.exe'
    dotnet $pair workspace $root "$root/inputs" $plan > "$out/pair.jsonl"
    dotnet $dll $root $plan > "$out/blocks.csv"
} finally {
    foreach ($key in $settings.Keys) { [Environment]::SetEnvironmentVariable($key, $settings[$key]) }
    Remove-Item -LiteralPath $root -Recurse -Force
    fsutil usn queryjournal R: > "$out/usn-after.txt"
    Write-Output $out
}
