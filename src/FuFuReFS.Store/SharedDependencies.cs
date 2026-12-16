using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS.Store;

/// <summary>How a declared dependency is materialized inside a workspace.</summary>
public enum SharedDependencyAccess
{
    /// <summary>
    /// A Windows junction from the workspace to the declared source. Zero copy and zero write cost, but it is only a
    /// naming contract: the filesystem does not make the source read-only, so a write through the junction modifies the
    /// original directory. Use only for immutable inputs, caches and toolchains treated as read-only by the caller.
    /// </summary>
    ReadOnly,

    /// <summary>
    /// A private clone of the declared source. Block cloning is used when both sides are on the same ReFS volume;
    /// otherwise files are physically copied. Writes stay inside the workspace. Links are handled by
    /// <see cref="ReFS.CloneDirectory(string, string, CloneOptions?, System.Threading.CancellationToken)"/>: internal
    /// absolute links are remapped to the clone and external links stay external.
    /// </summary>
    Writable
}

/// <summary>
/// One explicitly declared dependency. Create instances with <see cref="SharedDependencies.ReadOnly(string, string)"/> or
/// <see cref="SharedDependencies.Writable(string, string)"/> so names and sources are validated at declaration time.
/// </summary>
public sealed record SharedDependency
{
    internal SharedDependency(string name, string source, SharedDependencyAccess access)
    {
        Name = name;
        Source = source;
        Access = access;
    }

    /// <summary>Single directory name created at the workspace root.</summary>
    public string Name { get; }

    /// <summary>Normalized absolute source directory. Never modified or deleted by this library.</summary>
    public string Source { get; }

    /// <summary>Read-only junction or private writable clone.</summary>
    public SharedDependencyAccess Access { get; }

    public override string ToString() => $"{Name} -> {Source} ({Access})";
}

/// <summary>Factories and mount entry points for declared shared dependencies.</summary>
/// <remarks>
/// <para><b>Usage</b></para>
/// <code>
/// var dependencies = SharedDependencies.Declare(
///     SharedDependencies.ReadOnly("node_modules", @"D:\cache\node_modules"),
///     SharedDependencies.Writable("tools", @"D:\deps\tools"));
///
/// using var mounts = dependencies.MountAll(workspace.Root);
/// // workspace.Root/node_modules is now a junction to the declared source.
/// // workspace.Root/tools is a private clone; writes cannot reach D:\deps\tools.
///
/// // Mounting an undeclared name throws InvalidOperationException:
/// // dependencies.Mount(workspace.Root, "src");
/// </code>
/// <para><b>Behavior and limits</b></para>
/// <list type="bullet">
/// <item>Only declarations from the supplied <see cref="SharedDependencySet"/> can be mounted. Name, source and access
/// must match exactly; an undeclared name or a declaration with a different source is rejected before any filesystem
/// change.</item>
/// <item>Workspace root and source must be real directories: no symbolic link or junction may appear in any path
/// component. This prevents a junction from escaping through a linked ancestor. Source and workspace must not overlap.
/// The destination is always <c>workspaceRoot\name</c>; names are single components, so path traversal is impossible.</item>
/// <item>An existing destination is never replaced. It is accepted only when it is already a junction to the same
/// declared source in read-only mode (idempotent remount). A real directory, file, symlink, or junction to another
/// target causes <see cref="IOException"/>. This is what keeps a user's existing directory safe.</item>
/// <item>The source directory is read-only from this library's point of view: it is never sealed, chmodded, renamed,
/// deleted, or written. Junction cleanup deletes only the reparse point after verifying its tag and target. Writable
/// cleanup deletes only the private clone that this mount created.</item>
/// <item>Read-only mounting uses NTFS/ReFS junctions and is Windows-only. On other systems use writable clones, or create
/// the platform's own link outside this helper.</item>
/// <item>These checks are for a trusted caller, not a security boundary. Paths are checked before use; concurrent
/// replacement of a checked path is not detected. Do not share a workspace with an untrusted process while mounting.</item>
/// <item>Writable dependencies are cloned with <see cref="CloneMode.Auto"/>: same-volume ReFS block clones when the
/// source and destination qualify, otherwise a full physical copy. Every writable dependency costs one full tree copy,
/// so keep large dependencies read-only or mount them once per workspace.</item>
/// </list>
/// </remarks>
public static class SharedDependencies
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    internal static bool IsDeviceName(string name)
    {
        int dot = name.IndexOf('.');
        return ReservedNames.Contains((dot < 0 ? name : name[..dot]).TrimEnd(' '));
    }

    /// <summary>Declares a read-only shared dependency mounted as a Windows junction.</summary>
    public static SharedDependency ReadOnly(string name, string source) =>
        new(ValidateName(name), NormalizeExistingDirectory(source, nameof(source)), SharedDependencyAccess.ReadOnly);

    /// <summary>Declares a writable dependency that is materialized as a private clone.</summary>
    public static SharedDependency Writable(string name, string source) =>
        new(ValidateName(name), NormalizeExistingDirectory(source, nameof(source)), SharedDependencyAccess.Writable);

    /// <summary>Freezes a set of declarations. Duplicate names, including case-only differences on Windows, are rejected.</summary>
    public static SharedDependencySet Declare(params SharedDependency[] dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        return new SharedDependencySet(dependencies);
    }

    /// <summary>
    /// Mounts one dependency from <paramref name="declared"/>. The declaration must match by name, source and access;
    /// otherwise the call fails before touching the workspace.
    /// </summary>
    public static DependencyMount Mount(string workspaceRoot, SharedDependency declaration, SharedDependencySet declared,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(declared);
        if (!declared.TryGet(declaration.Name, out var registered) ||
            registered.Access != declaration.Access ||
            !SamePath(registered.Source, NormalizePath(declaration.Source)))
            throw new InvalidOperationException(
                $"Dependency '{declaration.Name}' was not declared with this source and access.");

        var root = ValidateWorkspace(workspaceRoot);
        var source = NormalizeExistingDirectory(declaration.Source, nameof(declaration));
        if (Overlaps(root, source))
            throw new IOException("The workspace and its dependency source must not overlap: " + source);

        var destination = Path.Combine(root, declaration.Name);
        if (SamePath(root, destination) || !IsUnder(destination, root))
            throw new IOException("The dependency destination escapes the workspace: " + destination);
        cancellationToken.ThrowIfCancellationRequested();

        if (PathExists(destination))
        {
            if (declaration.Access == SharedDependencyAccess.ReadOnly && TryReadJunctionTarget(destination, out var target) &&
                SamePath(target, source))
                return new DependencyMount(root, declaration, destination, created: false);
            throw new IOException(
                $"The dependency destination already exists and is not a junction to the declared source: {destination}");
        }

        if (declaration.Access == SharedDependencyAccess.ReadOnly)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Read-only shared dependencies use Windows junctions. Use a writable clone on this platform.");
            try
            {
                CreateJunction(destination, source);
            }
            catch (Win32Exception ex)
            {
                throw new IOException("Could not create a dependency junction at " + destination + ".", ex);
            }
            if (!TryReadJunctionTarget(destination, out var createdTarget) || !SamePath(createdTarget, source))
            {
                RemoveJunctionIfOurs(destination, source);
                throw new IOException("The dependency junction did not resolve to the declared source: " + destination);
            }
        }
        else
        {
            // Auto uses block cloning on a qualifying same-volume ReFS pair and falls back to a physical copy.
            // CloneDirectory removes its own partial output on failure or cancellation.
            ReFS.CloneDirectory(source, destination, new CloneOptions { Mode = CloneMode.Auto }, cancellationToken);
        }

        return new DependencyMount(root, declaration, destination, created: true);
    }

    /// <summary>Mounts every declared dependency in declaration order. On failure, removes only the entries created by this call.</summary>
    public static DependencyMountSet MountAll(string workspaceRoot, SharedDependencySet declared,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(declared);
        var mounts = new List<DependencyMount>(declared.Count);
        try
        {
            foreach (var dependency in declared.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                mounts.Add(Mount(workspaceRoot, dependency, declared, cancellationToken));
            }
            return new DependencyMountSet(mounts);
        }
        catch
        {
            for (int i = mounts.Count - 1; i >= 0; i--) mounts[i].Rollback();
            throw;
        }
    }

    private static string ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name is "." or "..")
            throw new ArgumentException("A dependency name must be a directory name, not a traversal.", nameof(name));
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
            throw new ArgumentException("A dependency name must be a single directory name.", nameof(name));
        if (name != name.Trim())
            throw new ArgumentException("A dependency name must not start or end with whitespace.", nameof(name));

        if (OperatingSystem.IsWindows())
        {
            if (name.EndsWith('.') || name.EndsWith(' '))
                throw new ArgumentException("Windows dependency names must not end with a dot or a space.", nameof(name));
            if (IsDeviceName(name))
                throw new ArgumentException("Windows reserved names cannot be dependency names: " + name, nameof(name));
        }
        return name;
    }

    private static string NormalizeExistingDirectory(string source, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source, parameterName);
        if (!Path.IsPathFullyQualified(source))
            throw new ArgumentException("A dependency source must be an absolute path.", parameterName);
        var full = NormalizePath(source);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Dependency source does not exist: " + full);
        EnsureNoLinks(full, "Dependency sources");
        return full;
    }

    private static string ValidateWorkspace(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var root = NormalizePath(workspaceRoot);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Workspace does not exist: " + root);
        EnsureNoLinks(root, "Workspaces");
        return root;
    }

    private static void EnsureNoLinks(string path, string description)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"{description} must not pass through a symbolic link or junction: {current}");
        }
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SamePath(string left, string right) => PathComparer.Equals(left, right);

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool IsUnder(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != "." && !Path.IsPathRooted(relative) &&
            relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool Overlaps(string left, string right) =>
        SamePath(left, right) || IsUnder(left, right) || IsUnder(right, left);

    private static bool PathExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static bool IsUnderPath(string path, string root) => IsUnder(path, root);

    internal static bool RemoveJunctionIfOurs(string path, string expectedSource)
    {
        if (!TryReadJunctionTarget(path, out var target) || !SamePath(target, expectedSource)) return false;
        try
        {
            // Directory.Delete on a junction removes the reparse point, never the target's contents.
            Directory.Delete(path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static bool TryReadJunctionTarget(string path, out string target)
    {
        target = "";
        try
        {
            var attributes = File.GetAttributes(path);
            if (!attributes.HasFlag(FileAttributes.Directory) || !attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
            if (ReadReparseTag(path) != ReparseTagMountPoint) return false;
            var link = new DirectoryInfo(path).LinkTarget;
            if (link is null) return false;
            target = NormalizeLinkTarget(path, link);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (Win32Exception) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static void CreateJunction(string path, string target)
    {
        var full = Path.GetFullPath(target);
        var raw = full.StartsWith(@"\\?\", StringComparison.Ordinal) ? @"\??\" + full[4..]
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\??\UNC\" + full[2..]
            : @"\??\" + full;
        var substitute = System.Text.Encoding.Unicode.GetBytes(raw);
        var display = System.Text.Encoding.Unicode.GetBytes(full);
        var data = new byte[20 + substitute.Length + display.Length];
        BitConverter.GetBytes(ReparseTagMountPoint).CopyTo(data, 0);
        void Set(int index, int value) => BitConverter.GetBytes(checked((ushort)value)).CopyTo(data, index);
        Set(4, data.Length - 8);
        Set(10, substitute.Length);
        Set(12, substitute.Length + 2);
        Set(14, display.Length);
        substitute.CopyTo(data, 16);
        display.CopyTo(data, 18 + substitute.Length);

        // CreateDirectoryW is exclusive: never turn an existing caller directory into a reparse point.
        if (!CreateDirectoryW(ToLongPath(path), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            using var handle = OpenReparsePoint(ToLongPath(path), genericWrite: true);
            if (!DeviceIoControl(handle, FsctlSetReparsePoint, data, data.Length, null, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        catch
        {
            try { Directory.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static uint ReadReparseTag(string path)
    {
        using var handle = OpenReparsePoint(ToLongPath(path), genericWrite: false);
        var data = new byte[16 * 1024];
        if (!DeviceIoControl(handle, FsctlGetReparsePoint, null, 0, data, data.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (returned < 8) throw new IOException("Invalid reparse data: " + path);
        return BitConverter.ToUInt32(data, 0);
    }

    private static SafeFileHandle OpenReparsePoint(string path, bool genericWrite)
    {
        var handle = CreateFileW(path, genericWrite ? GenericWrite : 0, FileShareReadWriteDelete, IntPtr.Zero,
            OpenExisting, FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return handle;
    }

    private static string ToLongPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..]
        : @"\\?\" + path;

    private static string NormalizeLinkTarget(string linkPath, string target)
    {
        if (target.StartsWith(@"\??\", StringComparison.Ordinal))
            target = target[4..].StartsWith(@"UNC\", StringComparison.Ordinal)
                ? @"\\" + target[8..]
                : target[4..];
        else if (target.StartsWith(@"\\?\", StringComparison.Ordinal))
            target = target[4..];
        return NormalizePath(Path.GetFullPath(target, Path.GetDirectoryName(linkPath)!));
    }

    private const uint ReparseTagMountPoint = 0xA0000003;
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const uint GenericWrite = 0x40000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileShareReadWriteDelete = 0x00000007;
    private const uint OpenExisting = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr securityAttributes,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode,
        byte[]? input, int inputSize, byte[]? output, int outputSize, out int returned, IntPtr overlapped);
}

/// <summary>An immutable, validated set of dependency declarations. Mounting anything outside this set is rejected.</summary>
public sealed class SharedDependencySet : IReadOnlyCollection<SharedDependency>
{
    private readonly Dictionary<string, SharedDependency> byName;
    private readonly SharedDependency[] items;

    internal SharedDependencySet(IEnumerable<SharedDependency> dependencies)
    {
        byName = new Dictionary<string, SharedDependency>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        var ordered = new List<SharedDependency>();
        foreach (var dependency in dependencies)
        {
            ArgumentNullException.ThrowIfNull(dependency, nameof(dependencies));
            if (!byName.TryAdd(dependency.Name, dependency))
                throw new ArgumentException("Duplicate dependency name: " + dependency.Name, nameof(dependencies));
            ordered.Add(dependency);
        }
        items = [.. ordered];
    }

    /// <summary>Declarations in their original order.</summary>
    public IReadOnlyList<SharedDependency> Items => items;

    public int Count => items.Length;

    /// <summary>True when <paramref name="name"/> was declared.</summary>
    public bool Contains(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return byName.ContainsKey(name);
    }

    /// <summary>Returns the declaration for <paramref name="name"/>. Undeclared names throw.</summary>
    public SharedDependency this[string name]
    {
        get
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            return byName.TryGetValue(name, out var dependency)
                ? dependency
                : throw new InvalidOperationException("Dependency was not declared: " + name);
        }
    }

    /// <summary>Mounts one declared dependency at its workspace name.</summary>
    public DependencyMount Mount(string workspaceRoot, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!byName.TryGetValue(name, out var dependency))
            throw new InvalidOperationException("Dependency was not declared: " + name);
        return SharedDependencies.Mount(workspaceRoot, dependency, this, cancellationToken);
    }

    /// <summary>Mounts one declared dependency into <paramref name="workspace"/>.</summary>
    public DependencyMount Mount(Workspace workspace, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return Mount(workspace.Root, name, cancellationToken);
    }

    /// <summary>Mounts every declaration. On failure, only entries created by this call are removed.</summary>
    public DependencyMountSet MountAll(string workspaceRoot, CancellationToken cancellationToken = default) =>
        SharedDependencies.MountAll(workspaceRoot, this, cancellationToken);

    /// <summary>Mounts every declaration into <paramref name="workspace"/>.</summary>
    public DependencyMountSet MountAll(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return SharedDependencies.MountAll(workspace.Root, this, cancellationToken);
    }

    internal bool TryGet(string name, out SharedDependency dependency) => byName.TryGetValue(name, out dependency!);

    public IEnumerator<SharedDependency> GetEnumerator() => ((IEnumerable<SharedDependency>)items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// One materialized dependency. Holds no open handles and never owns <see cref="Source"/>.
/// </summary>
public sealed class DependencyMount : IDisposable
{
    private readonly string workspaceRoot;
    private readonly SharedDependency dependency;

    internal DependencyMount(string workspaceRoot, SharedDependency dependency, string path, bool created)
    {
        this.workspaceRoot = workspaceRoot;
        this.dependency = dependency;
        Path = path;
        Created = created;
    }

    /// <summary>Declared name, also the directory name below the workspace root.</summary>
    public string Name => dependency.Name;

    /// <summary>Declared absolute source directory. Never written or deleted by this object.</summary>
    public string Source => dependency.Source;

    /// <summary>Absolute mount path inside the workspace.</summary>
    public string Path { get; }

    /// <summary>Read-only junction or writable clone.</summary>
    public SharedDependencyAccess Access => dependency.Access;

    /// <summary>True when this mount created the entry; false for an idempotent remount of an existing junction.</summary>
    public bool Created { get; }

    /// <summary>True when the mount is currently a junction to <see cref="Source"/>.</summary>
    public bool IsJunction => SharedDependencies.TryReadJunctionTarget(Path, out var target) &&
        string.Equals(target, Source, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>True when the mount path exists.</summary>
    public bool IsMounted
    {
        get
        {
            try
            {
                _ = File.GetAttributes(Path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }

    /// <summary>
    /// Removes the entry only when this mount created it: a verified junction to the declared source, or the private
    /// writable clone. Never recurses into a junction and never touches <see cref="Source"/>.
    /// </summary>
    public bool Remove()
    {
        if (!Created) return false;
        var expected = System.IO.Path.Combine(workspaceRoot, dependency.Name);
        if (!string.Equals(expected, Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;
        if (!SharedDependencies.IsUnderPath(Path, workspaceRoot)) return false;

        if (Access == SharedDependencyAccess.ReadOnly)
            return SharedDependencies.RemoveJunctionIfOurs(Path, Source);

        // Writable clones are real directories. Refuse to delete a link that replaced the clone.
        if (SharedDependencies.TryReadJunctionTarget(Path, out _)) return false;
        try
        {
            ReFS.DeleteDirectory(Path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Removes a created read-only junction. Writable clones are left in place because the workspace owns their content;
    /// call <see cref="Remove"/> explicitly or destroy the workspace. Never throws.
    /// </summary>
    public void Dispose()
    {
        if (Access == SharedDependencyAccess.ReadOnly) Remove();
    }

    internal bool Rollback() => Remove();
}

/// <summary>The mounts created by one <see cref="SharedDependencies.MountAll(string, SharedDependencySet, CancellationToken)"/> call.</summary>
public sealed class DependencyMountSet : IReadOnlyList<DependencyMount>, IDisposable
{
    private readonly DependencyMount[] mounts;

    internal DependencyMountSet(IEnumerable<DependencyMount> mounts) => this.mounts = [.. mounts];

    public int Count => mounts.Length;

    public DependencyMount this[int index] => mounts[index];

    /// <summary>Finds a mount by declared name.</summary>
    public DependencyMount? Find(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        foreach (var mount in mounts)
            if (string.Equals(mount.Name, name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return mount;
        return null;
    }

    /// <summary>Disposes every mount. Removes created junctions; writable clones remain in the workspace.</summary>
    public void Dispose()
    {
        for (int i = mounts.Length - 1; i >= 0; i--)
        {
            try { mounts[i].Dispose(); }
            catch { /* Dispose is best effort and must not hide the caller's exception. */ }
        }
    }

    public IEnumerator<DependencyMount> GetEnumerator() => ((IEnumerable<DependencyMount>)mounts).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
