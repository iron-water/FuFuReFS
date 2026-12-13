<#
.SYNOPSIS
Verifies an explicitly configured directory as a safe root for native ReFS tests.

.DESCRIPTION
The native CI path must never guess a volume, format, mount or repurpose the system
volume. This helper only inspects and probes the caller-supplied path:

- it must exist as a directory on a local drive letter (no UNC or provider path);
- every path segment is resolved through reparse points and must stay on that same
  local fixed volume;
- the system volume is rejected;
- the volume must be ReFS and report at least MinimumFreeBytes free;
- a uniquely named probe directory is created and removed to prove write access.

Nothing else on the volume is created, modified or deleted. On success the resolved
real path is written to the output stream, so callers can capture it and pass it to
the test executables as --refs <path>. Progress messages go to the host stream only.

.EXAMPLE
pwsh -NoProfile -File scripts/ci/Resolve-RefsRoot.ps1 -Path 'R:\ci'

.EXAMPLE
$root = ./scripts/ci/Resolve-RefsRoot.ps1 -Path R:\ci
dotnet run --project tests/FuFuReFS.Tests -c Release -- --refs $root
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Path,
    [long] $MinimumFreeBytes = 1GB
)
$ErrorActionPreference = 'Stop'

if (!$IsWindows) { throw 'ReFS tests require Windows.' }
if (!$Path -or !$Path.Trim()) { throw 'Specify an existing directory on a real ReFS volume, for example R:\ci.' }

$full = (Resolve-Path -LiteralPath $Path -ErrorAction Stop).Path
if (!(Test-Path -LiteralPath $full -PathType Container)) { throw "Not a directory: $full" }

$driveRoot = [IO.Path]::GetPathRoot($full)
if ($driveRoot -notmatch '^[A-Za-z]:\\$') { throw "Use a local drive-letter path, not a UNC or provider path: $full" }

# Resolve every segment so a junction or symlink cannot redirect writes to another volume.
$real = $driveRoot
foreach ($segment in $full.Substring($driveRoot.Length).Split([IO.Path]::DirectorySeparatorChar, [StringSplitOptions]::RemoveEmptyEntries)) {
    $real = Join-Path $real $segment
    $item = Get-Item -LiteralPath $real -Force -ErrorAction Stop
    while ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        try { $target = $item.ResolveLinkTarget($true) }
        catch { throw "Cannot resolve reparse point $($item.FullName): $($_.Exception.Message)" }
        if ($null -eq $target) { throw "Cannot resolve reparse point: $($item.FullName)" }
        $real = $target.FullName
        $item = $target
    }
}

$realDriveRoot = [IO.Path]::GetPathRoot($real)
if ($realDriveRoot -notmatch '^[A-Za-z]:\\$' -or
    ![StringComparer]::OrdinalIgnoreCase.Equals($realDriveRoot, $driveRoot)) {
    throw "Refusing a root that resolves outside its own volume: $full -> $real"
}

$drive = [IO.DriveInfo]::new($realDriveRoot)
if (!$drive.IsReady) { throw "Volume is not ready: $realDriveRoot" }
if ($drive.DriveType -ne [IO.DriveType]::Fixed) {
    throw "Use a local fixed volume; $realDriveRoot reports $($drive.DriveType)."
}
if ($drive.DriveFormat -ne 'ReFS') {
    throw "Expected ReFS at $realDriveRoot but found $($drive.DriveFormat). No volume is formatted, mounted or replaced by this helper."
}

$systemRoots = foreach ($candidate in @(
    $env:SystemDrive,
    [IO.Path]::GetPathRoot($env:windir),
    [IO.Path]::GetPathRoot([Environment]::GetFolderPath('System')))) {
    if ($candidate) { [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($candidate)) }
}
$systemRoots = @($systemRoots | Select-Object -Unique)
if ($systemRoots -contains $realDriveRoot) {
    throw "Refusing the system volume $realDriveRoot; configure a dedicated ReFS root instead."
}

if ($drive.AvailableFreeSpace -lt $MinimumFreeBytes) {
    throw ('ReFS volume {0} has {1:N1} GiB free; at least {2:N1} GiB is required.' -f
        $realDriveRoot, ($drive.AvailableFreeSpace / 1GB), ($MinimumFreeBytes / 1GB))
}

$probe = Join-Path $real ('.fufurefs-ci-' + [Guid]::NewGuid().ToString('N'))
try {
    [IO.Directory]::CreateDirectory($probe) | Out-Null
    $probeFile = Join-Path $probe 'probe.bin'
    [IO.File]::WriteAllBytes($probeFile, [byte[]](0x46, 0x75, 0x46, 0x75))
    if ((Get-Item -LiteralPath $probeFile -Force).Length -ne 4) { throw 'Write probe did not persist.' }
}
finally {
    if (Test-Path -LiteralPath $probe) { Remove-Item -LiteralPath $probe -Recurse -Force }
}

Write-Host ('ReFS root verified: {0} ({1}, {2:N1} GiB free)' -f
    $real, $drive.DriveFormat, ($drive.AvailableFreeSpace / 1GB))
Write-Output $real
