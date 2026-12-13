param([string] $Directory = (Join-Path $PSScriptRoot 'reuse'))
$ErrorActionPreference = 'Stop'
$inputs = Get-ChildItem -LiteralPath $Directory -Filter '*-reuse.csv'
if (!$inputs) { throw 'No reuse tests' }
foreach ($file in $inputs) {
    $rows = Import-Csv -LiteralPath $file.FullName
    $prep = @($rows | Where-Object stage -eq 'prepare')
    if ($prep.Count -ne 1 -or @($rows.hash | Sort-Object -Unique).Count -ne 1) {throw "Invalid input $file"}
    $engine = $prep[0].engine
    $sets = @{}
    foreach ($row in $rows | Where-Object { $_.stage -in 'reuseWrite','reset','check100' }) {
        if ($engine -eq 'refs' -and $row.stage -eq 'reset' -and ($row.incremental -ne 'True' -or
            [long]$row.cloned+[long]$row.copied -ne 100*[long]$row.bytes)) {throw "Invalid reset $file"}
        if (!$sets.ContainsKey($row.round)) { $sets[$row.round] = @{} }
        $sets[$row.round].Add($row.stage,[double]::Parse($row.ms,[Globalization.CultureInfo]::InvariantCulture))
    }
    if ($sets.Count -ne 100) {throw "Expected 100 rounds in $file"}
    foreach ($stage in 'reuseWrite','reset','check100','cycle') {
        [double[]] $values = foreach ($n in 1..100) {
            $r = $sets["$n"]
            if ($r.Count -ne 3) { throw "Incomplete round $n in $file" }
            if ($stage -eq 'cycle') {$r.reuseWrite+$r.reset+$r.check100} else {$r[$stage]}
        }
        [array]::Sort($values)
        [pscustomobject]@{Engine=$engine; Files=$prep[0].files; Bytes=$prep[0].bytes; Metric=$stage;
            N=$values.Count; P50ms=[math]::Round(($values[49]+$values[50])/2,4); P95ms=$values[94]; P99ms=$values[98]; MaxMs=$values[99]}
    }
}
