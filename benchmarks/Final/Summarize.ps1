param([string] $Directory = (Join-Path $PSScriptRoot 'results'), [switch] $Partial)
$ErrorActionPreference = 'Stop'
$invariant = [Globalization.CultureInfo]::InvariantCulture
$stages = [ordered]@{
    ready = @('ready')
    first100 = @('ready','read100')
    sequential = @('read100','remaining')
    startAll = @('ready','read100','remaining')
    parallelReread = @('parallelReread')
    write100 = @('write100')
    dispose = @('dispose')
    reset = @('reset')
    subtree = @('subtree')
    prepare = @('prepare')
    import = @('import')
}
function Get-FinalStats([int]$Files, [int]$Bytes, [int]$Width, [string]$Route, [string]$Stage, [double[]]$Samples) {
    [array]::Sort($Samples)
    $n = $Samples.Count
    $mid = [int][math]::Floor($n / 2)
    $value = if ($n % 2) {$Samples[$mid]} else {($Samples[$mid-1]+$Samples[$mid])/2}
    [pscustomobject]@{Files=$Files; Bytes=$Bytes; Width=$Width; Route=$Route; Stage=$Stage; N=$n;
        P50ms=[math]::Round($value,4); MinMs=[math]::Round($Samples[0],4); MaxMs=[math]::Round($Samples[-1],4)}
}
$inputs = Get-ChildItem -LiteralPath $Directory -File -Filter '*.csv' | Where-Object Name -Match '^\d+-\d+-\d+-'
if (!$inputs) { throw "No raw measurements in $Directory" }
$rows = foreach ($inputFile in $inputs) {
    $data = Import-Csv -LiteralPath $inputFile.FullName
    if (!$data -or $data[0].stage -ne 'seed') {throw "Invalid $inputFile"}
    foreach ($row in $data) {
        if (!$inputFile.Name.StartsWith("$($row.files)-$($row.bytes)-$($row.width)-") -or $row.hash -notmatch '^[A-F0-9]{64}$') {throw "Unexpected fixture $inputFile"}
        if ($row.engine -eq 'refs' -and $row.stage -in 'ready','prepare','reset') {
            $files = if ($row.stage -eq 'reset') {100} else {[long]$row.files}
            $shared = [long]$row.bytes - ([long]$row.bytes % 4096)
            if ([long]$row.cloned -ne $shared * $files -or [long]$row.copied -ne ([long]$row.bytes - $shared) * $files) { throw "Mismatch in clone counters $inputFile" }
            if ($row.stage -eq 'reset' -and $row.incremental -ne 'True') {throw "Incremental fallback $inputFile"}
        }
        if ($row.stage -in 'import','subtree' -and $row.engine -eq 'layer') {
            $row.engine = $inputFile.BaseName -replace '^\d+-\d+-\d+-','layer-' -replace '-\d+$',''
            if ($row.stage -eq 'import') { $row.round = ($inputFile.BaseName -split '-')[-1] }
        }
        if ($row.stage -ne 'seed') { $row }
    }
}
foreach ($group in $rows | Group-Object files,bytes,width) {
    if (@($group.Group.hash | Sort-Object -Unique).Count -ne 1) { throw "Different source contents for $($group.Name)" }
    $fixture = $group.Group[0]
    $routes = @($group.Group.engine | Sort-Object -Unique)
    if (!$Partial) {
        foreach ($route in 'refs','fuse','drive','ext4','unc') {
            if ($routes -notcontains $route) {throw "Missing $route for $($group.Name)"}
        }
    }
    foreach ($route in $routes) {
        $sets = @{}
        foreach ($r in $group.Group | Where-Object engine -eq $route) {
            if (!$sets.ContainsKey($r.stage)) { $sets[$r.stage] = @{} }
            $samples = $sets[$r.stage]
            if ($samples.ContainsKey($r.round)) {throw "Duplicate $route $($r.stage) $($r.round)"}
            $ms = [double]::Parse($r.ms,$invariant)
            if (![double]::IsFinite($ms) -or $ms -lt 0) {throw 'Invalid sample'}
            $samples[$r.round] = $ms
        }
        if (!$Partial) {
            $required = if ($route -like 'layer-*') { @('subtree') } else { @('ready','read100','remaining','parallelReread','write100','dispose') }
            if ($route -in 'refs','fuse') { $required += 'reset' }
            if ($route -eq 'refs') { $required += 'subtree','reuseWrite' }
            foreach ($key in $required) {
                if ($sets[$key].Count -ne 3 -or ($sets[$key].Keys | Sort-Object) -join ',' -ne '1,2,3') { throw "Missing round for $($group.Name) $route $key" }
            }
            if ($route -like 'layer-*' -and $sets.import.Count -notin 1,3) { throw 'Missing import' }
            if ($route -eq 'refs' -and $sets.prepare.Count -ne 1) {throw 'Missing initial index'}
        }
        foreach ($key in $stages.Keys) {
            $fields = $stages[$key]
            if (!$sets.ContainsKey($fields[0])) {continue}
            $times = foreach ($round in $sets[$fields[0]].Keys) {
                $sum = 0.0
                foreach ($field in $fields) {
                    if (!$sets.ContainsKey($field) -or !$sets[$field].ContainsKey($round)) {throw "Unpaired $route $key $field $round"}
                    $sum += $sets[$field][$round]
                }
                $sum
            }
            Get-FinalStats $fixture.files $fixture.bytes $fixture.width $route $key $times
        }
    }
}
