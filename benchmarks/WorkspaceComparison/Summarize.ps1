param([string]$Results = (Join-Path $PSScriptRoot 'results'))

# Sum related stages within each iteration before computing medians. Import is a single sample.
$ErrorActionPreference = 'Stop'
$rows = Import-Csv -LiteralPath (Join-Path $Results 'refs.csv'), (Join-Path $Results 'layerfs.csv')
foreach ($tree in ($rows | Group-Object engine, files, bytesPerFile)) {
    $runs = @{}
    foreach ($row in $tree.Group) {
        $iteration = [int]$row.iteration
        if (-not $runs.ContainsKey($iteration)) { $runs[$iteration] = @{} }
        $runs[$iteration].Add($row.stage, [double]$row.ms)
    }
    $isLayer = $tree.Group[0].engine -eq 'layerfs'
    foreach ($iteration in 0..5) {
        $t = $runs[$iteration]
        if (!$t -or $t.Count -ne $runs[0].Count) { throw "Incomplete iteration $iteration in $($tree.Name)" }
        foreach ($key in $runs[0].Keys) {
            if (-not $t.ContainsKey($key)) { throw "Missing $key in $($tree.Name)" }
        }
    }
    foreach ($iteration in 1..5) {
        $t = $runs[$iteration]
        $t.ready = if ($isLayer) { $t.fork + $t.mount } else { $t.clone }
        $t.read = $t.first + $t.next99 + $t.rest
        $t.start1 = $t.ready + $t.first
        $t.startUpTo100 = $t.start1 + $t.next99
        $t.startAll = $t.ready + $t.read
        $t.nativeAll = $t.nativeRead + $(if ($isLayer) { $t.export } else { $t.physical })
    }
    foreach ($key in ($runs[1].Keys | Sort-Object)) {
        $v = 1..5 | ForEach-Object { $runs[$_][$key] } | Sort-Object
        [PSCustomObject]@{
            Tree = $tree.Name
            Stage = $key
            MedianMs = [math]::Round($v[2], 3)
            MinMs = [math]::Round($v[0], 3)
            MaxMs = [math]::Round($v[4], 3)
        }
    }
}
