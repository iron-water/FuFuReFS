# CI helpers

## `Resolve-RefsRoot.ps1`

Preflight for the native ReFS CI workflow. It inspects only the path it is given. It never formats, mounts or provisions a volume, and it does not write anywhere except one uniquely named probe directory that it removes in `finally`.

It fails unless the path:

- exists as a directory on a local drive letter (no UNC or provider path);
- resolves through reparse points back to the same local fixed volume;
- is on a ReFS volume, not the system volume, with at least 1 GiB free;
- accepts a small write probe.

Usage:

```powershell
$root = ./scripts/ci/Resolve-RefsRoot.ps1 -Path R:\ci
dotnet run --project tests/FuFuReFS.Tests -c Release -- --refs $root
dotnet run --project tests/FuFuReFS.Store.Tests -c Release -- --refs $root
```

## Self-hosted ReFS runner

The `Test ReFS` workflow (`.github/workflows/refs.yml`) needs a Windows self-hosted runner with the custom label `refs` in addition to the default `self-hosted` and `windows` labels. Give it a dedicated local ReFS volume; do not point the root at the system volume.

Configure an existing directory on that volume as the repository variable `FUFUREFS_REFS_ROOT` (for example `R:\ci`), or pass `refs_root` when running the workflow manually. Until a root is configured the job stays skipped.

The workflow runs only for pushes to `main` and manual dispatches. It is never triggered by pull requests, so fork code cannot reach the self-hosted runner. It checks out with `persist-credentials: false`.

The tests create their own random child directories under the configured root and clean them up. Unrelated files and volumes are not touched.
