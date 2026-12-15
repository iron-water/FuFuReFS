[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('refs','layer')][string] $Engine,
    [Parameter(Mandatory)][string] $Client,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][int] $Files,
    [int] $Bytes = 1024, [int] $Rounds = 3, [int] $Width = 100,
    [string] $Root = 'R:\', [string] $Distro = 'Ubuntu-26.04',
    [string] $LinuxParent, [string] $Cli, [string] $Routes = 'fuse,ext4,unc,drive',
    [int] $First = 1, [string] $WindowsRuntime, [string] $LinuxRuntime,
    [switch] $Reuse, [int] $Threshold = 0
)
$ErrorActionPreference = 'Stop'
# Use the client's runtimeconfig on each host unless the caller pins a runtime.
$runtime = if ($Engine -eq 'refs') { $WindowsRuntime } else { $LinuxRuntime }
$runtimeArgs = @()
if ($runtime) { $runtimeArgs = @('--fx-version', $runtime) }
$Client = (Resolve-Path -LiteralPath $Client).Path
$Root = (Resolve-Path -LiteralPath $Root).Path
if ($Engine -eq 'layer') {
    if (!$Cli -or !$Cli.StartsWith('/') -or $Routes -notmatch '^(ext4|fuse|unc|drive)(,(ext4|fuse|unc|drive))*$') {throw 'Specify an absolute Linux CLI path and valid routes'}
    if (!$LinuxParent) {
        $LinuxParent = wsl.exe -d $Distro --exec printenv HOME
        if ($LASTEXITCODE -ne 0 -or !$LinuxParent) { throw 'Specify a Linux parent directory with -LinuxParent' }
        $LinuxParent = $LinuxParent.Trim()
    }
    $id = $Routes.Replace(',', '-') + "-$First"
} else { $id = $Engine }
if ($Reuse -and $Engine -eq 'layer' -and $Routes -ne 'fuse') { throw 'Use -Routes fuse for workspace reuse' }
if ($Threshold -ne 0 -and $Engine -ne 'refs') {throw 'SmallFileBytes only applies to refs'}
if ($Reuse) { $id += '-reuse' }
if ($Threshold) { $id += "-threshold$Threshold" }
$dir = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$key = Join-Path $dir "$Files-$Bytes-$Width-$id"
if ((Test-Path "$key.csv") -or (Test-Path "$key.partial")) {throw "Existing output $key"}
if ($Engine -eq 'refs') {
    $oldReuse, $oldThreshold = $env:FF_REUSE, $env:FF_THRESHOLD
    try {
        $env:FF_REUSE = [int]$Reuse.IsPresent
        $env:FF_THRESHOLD = $Threshold
        & dotnet @runtimeArgs $Client refs $Root $Files $Bytes $Rounds $Width > "$key.partial" 2> "$key.log"
    } finally { $env:FF_REUSE = $oldReuse; $env:FF_THRESHOLD = $oldThreshold }
} else {
    function Get-WSLBenchmarkPath([string]$WindowsPath) {
        $unix = wsl.exe -d $Distro -- wslpath -u $WindowsPath.Replace('\','/')
        if ($LASTEXITCODE -ne 0 -or !$unix) { throw "WSL could not resolve $WindowsPath" }
        return $unix.Trim()
    }
    $linuxClient = Get-WSLBenchmarkPath $Client
    $drive = Get-WSLBenchmarkPath $Root
    $bin = $Cli.Substring(0,$Cli.LastIndexOf('/'))
    $dotnet = wsl.exe -d $Distro -- bash -lc 'command -v dotnet'
    if ($LASTEXITCODE -ne 0 -or !$dotnet) {throw 'WSL dotnet not found'}
    & wsl.exe -d $Distro -- env "PATH=${bin}:/usr/local/bin:/usr/bin:/bin" "FF_WIN_RUNTIME=$WindowsRuntime" "FF_FIRST_ROUND=$First" "FF_REUSE=$([int]$Reuse.IsPresent)" $dotnet @runtimeArgs $linuxClient layer $LinuxParent $Files $Bytes $Rounds $Width $Cli $Routes $drive > "$key.partial" 2> "$key.log"
}
if ($LASTEXITCODE -ne 0) {throw "Run failed ($LASTEXITCODE). See $key.log and the partial file."}
$rows = Import-Csv -LiteralPath "$key.partial"
$stage = if ($Reuse) {'reset'} else {'ready'}
if (!$rows -or $rows[0].stage -ne 'seed' -or @($rows | Where-Object stage -eq $stage).Count -ne $Rounds * $(if ($Engine -eq 'layer') {$Routes.Split(',').Count} else {1})) {throw "Incomplete $key"}
Move-Item -LiteralPath "$key.partial" -Destination "$key.csv"
Write-Host "$(Get-Date -Format o) finished $key.csv ($($rows.Count) samples)"
