# Optional companion for a detached Linux drive run. Point FF_HANDOFF at this same private directory in WSL.
param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$Client,
      [int]$Files=300000, [int]$Bytes=1024, [int]$Width=100, [int]$Rounds=3,
      [string]$Drive='R:\', [string]$Runtime='10.0.16', [int]$WaitSeconds=7200)
$ErrorActionPreference='Stop'
$timer = [Diagnostics.Stopwatch]::StartNew()
foreach ($round in 1..$Rounds) {
    $key = Join-Path (Resolve-Path -LiteralPath $Directory).Path "$Files-$Bytes-$round"
    if (Test-Path -LiteralPath "$key.done") {continue}
    while (!(Test-Path -LiteralPath "$key.ready")) {
        if (Test-Path -LiteralPath (Join-Path $Directory 'failed')) {throw 'Linux job failed'}
        if ($timer.Elapsed.TotalSeconds -ge $WaitSeconds) {Write-Host "Awaiting round $round"; return}
        Start-Sleep -Seconds 3
    }
    $token, $digest = [IO.File]::ReadAllLines("$key.ready")
    if ($token -cnotmatch '^[0-9a-f]{32}$' -or $digest -cnotmatch '^[0-9A-F]{64}$') {throw 'Invalid handoff'}
    $target = Join-Path $Drive "ff-duel-$token/out"
    & dotnet --fx-version $Runtime $Client consumer $target $Files $Bytes $round $Width drive $digest $token > "$key.reply"
    if ($LASTEXITCODE -ne 0) {throw "Windows read failed $key"}
    Move-Item -LiteralPath "$key.reply" -Destination "$key.done"
    Write-Host "Verified $Files files in round $round"
}
