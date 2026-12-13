param([string] $Directory = (Join-Path $PSScriptRoot 'results'))
$ErrorActionPreference = 'Stop'
$culture = [Globalization.CultureInfo]::InvariantCulture
function Get-ScaleStats([string]$RunName,[int]$Files,[string]$Stage,[double[]]$Samples) {
    [Array]::Sort($Samples)
    $n = $Samples.Count
    $lo = [int][Math]::Floor(($n-1)/2)
    $hi = [int][Math]::Floor($n/2)
    [pscustomobject]@{
        Run = $RunName; Files = $Files; Stage = $Stage; Samples = $n
        MedianMs = [Math]::Round(($Samples[$lo]+$Samples[$hi])/2,4)
        MinMs = $Samples[0]; MaxMs = $Samples[-1]
        P95Ms = if($n -ge 20){ $Samples[[int][Math]::Ceiling($n*0.95)-1] }
        P99Ms = if($n -ge 100){ $Samples[[int][Math]::Ceiling($n*0.99)-1] }
    }
}
foreach($file in Get-ChildItem -LiteralPath $Directory -Filter '*.csv' -File | Sort-Object Name){
    if ($file.BaseName -in 'baseline','summary') { continue }
    $data = Import-Csv -LiteralPath $file.FullName
    if(!$data -or !$data[0].stage) { throw "Invalid CSV $file" }
    foreach ($test in $data | Group-Object files) {
        $n = [int]$test.Name
        $sets = @{}
        foreach($r in $test.Group){
            $s = $r.stage
            if(!$sets.ContainsKey($s)){ $sets[$s] = @{} }
            if($sets[$s].ContainsKey($r.round)){throw "Duplicate $file $n $s $($r.round)"}
            $sets[$s][$r.round] = [double]::Parse($r.ms,$culture)
            if ($s -eq 'clone' -and (([long]$r.copied + [long]$r.cloned) -ne ([long]$n * [long]$r.bytes))){ throw "Incorrect byte count $file $n" }
        }
        $ready = if($sets.ContainsKey('mount')){ @('fork','mount') }else{ @('clone') }
        $metrics = @{
            ready = @($ready)
            start100 = @($ready) + 'read100'
            startAll = @($ready) + 'read100' + 'readRest'
            exportAll = @('export','nativeRead')
            cloneDelete = @('clone','delete')
        }
        foreach($name in $metrics.Keys){
            $fields = $metrics[$name]
            if (!$sets.ContainsKey($fields[-1]) -or !$sets.ContainsKey($fields[0])) { continue }
            $sets[$name] = @{}
            foreach($r in $sets[$fields[-1]].Keys){
                $sum = 0.0
                foreach($field in $fields){
                    if (!$sets[$field].ContainsKey($r)){ throw "Unpaired $file $n $field $r" }
                    $sum += $sets[$field][$r]
                }
                $sets[$name][$r] = [Math]::Round($sum,4)
            }
        }
        foreach($s in $sets.Keys | Sort-Object){ Get-ScaleStats $file.BaseName $n $s @($sets[$s].Values) }
    }
}
