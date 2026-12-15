# Medians of the measured rows in a HashPipeline raw CSV. Warmup rows are excluded, no rows are dropped.
#Requires -Version 7
param([Parameter(Mandatory)][string]$InputCsv, [string]$OutputCsv)
$ErrorActionPreference = 'Stop'
function Get-Median([double[]]$values) {
    $sorted = $values | Sort-Object
    $middle = [int][math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2 -eq 1) { $sorted[$middle] } else { ($sorted[$middle - 1] + $sorted[$middle]) / 2 }
}
$rows = @(Import-Csv -LiteralPath $InputCsv | Where-Object phase -eq 'measured')
$summary = foreach ($group in $rows | Group-Object { "$($_.case)|$($_.buffer_bytes)" } | Sort-Object Name) {
    $items = $group.Group
    $elapsed = [double[]]($items | ForEach-Object { [double]$_.elapsed_ms })
    $setup = [double[]]($items | ForEach-Object { [double]$_.setup_ms })
    $overlapped = [double[]]($items | ForEach-Object { [double]$_.overlapped_reads })
    $latency = [double[]]($items | Where-Object cancel_latency_ms | ForEach-Object { [double]$_.cancel_latency_ms })
    $outcomes = ($items | Group-Object outcome | ForEach-Object { "$($_.Name)=$($_.Count)" }) -join ' '
    [pscustomobject]@{
        case           = $items[0].case
        buffer_bytes   = [long]$items[0].buffer_bytes
        n              = $items.Count
        median_ms      = [math]::Round((Get-Median $elapsed), 4)
        min_ms         = [math]::Round(($elapsed | Measure-Object -Minimum).Minimum, 4)
        max_ms         = [math]::Round(($elapsed | Measure-Object -Maximum).Maximum, 4)
        median_setup   = [math]::Round((Get-Median $setup), 4)
        read_bytes     = [long]$items[0].read_bytes
        hash_bytes     = [long]$items[0].hash_bytes
        clone_bytes    = [long]$items[0].clone_bytes
        median_overlap = [math]::Round((Get-Median $overlapped), 1)
        median_cancel  = if ($latency.Count) { [math]::Round((Get-Median $latency), 4) } else { $null }
        matches        = (($items | Where-Object match -eq '1').Count)
        outcomes       = $outcomes
    }
}
if ($OutputCsv) { $summary | Export-Csv -LiteralPath $OutputCsv -Encoding utf8 } else { $summary | Format-Table -AutoSize }
