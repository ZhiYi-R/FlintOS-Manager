using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;

namespace FlintOS.Manager.Devices.Transport;

public sealed class MountedDirectoryFileSystem : ICalculatorFileSystem
{
    private readonly string _rootFullPath;
    private readonly string? _blockDevicePath;
    private readonly bool _unmountOnDispose;
    private bool _disposed;

    public string RootLabel { get; }
    public string MountPath => _rootFullPath;
    public bool IsReadOnly => false;

    public long TotalBytes
    {
        get
        {
            try
            {
                return new DriveInfo(_rootFullPath).TotalSize;
            }
            catch
            {
                return 0;
            }
        }
    }

    public long FreeBytes
    {
        get
        {
            try
            {
                return new DriveInfo(_rootFullPath).AvailableFreeSpace;
            }
            catch
            {
                return 0;
            }
        }
    }

    public MountedDirectoryFileSystem(
        string mountPath,
        string rootLabel = "FlintOS",
        string? blockDevicePath = null,
        bool unmountOnDispose = false)
    {
        _rootFullPath = Path.GetFullPath(mountPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(_rootFullPath))
        {
            _rootFullPath = Path.DirectorySeparatorChar.ToString();
        }
        RootLabel = rootLabel;
        _blockDevicePath = blockDevicePath;
        _unmountOnDispose = unmountOnDispose;
    }

    public static async Task<MountedDirectoryFileSystem> OpenBlockDeviceAsync(
        string blockDevicePath,
        string? existingMountPoint,
        string rootLabel,
        CancellationToken ct = default)
    {
        if (OperatingSystem.IsLinux())
        {
            bool mountedByUs = string.IsNullOrEmpty(existingMountPoint);
            string mount = mountedByUs
                ? await BlockDeviceHelper.MountLinuxDeviceAsync(blockDevicePath, ct).ConfigureAwait(false)
                : existingMountPoint!;
            return new MountedDirectoryFileSystem(mount, rootLabel, blockDevicePath, unmountOnDispose: mountedByUs);
        }

        if (OperatingSystem.IsMacOS())
        {
            bool mountedByUs = string.IsNullOrEmpty(existingMountPoint);
            string mount = mountedByUs
                ? await BlockDeviceHelper.MountMacOsDeviceAsync(blockDevicePath, ct).ConfigureAwait(false)
                : existingMountPoint!;
            return new MountedDirectoryFileSystem(mount, rootLabel, blockDevicePath, unmountOnDispose: mountedByUs);
        }

        return new MountedDirectoryFileSystem(existingMountPoint ?? blockDevicePath, rootLabel, blockDevicePath, unmountOnDispose: false);
    }

    public Task<IReadOnlyList<RemoteFileEntry>> ListAsync(string relativePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string full = ResolveContainedPath(relativePath);
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"Directory not found: {relativePath}");
        }

        var entries = new List<RemoteFileEntry>();
        foreach (string dir in Directory.EnumerateDirectories(full))
        {
            ct.ThrowIfCancellationRequested();
            var info = new DirectoryInfo(dir);
            entries.Add(new RemoteFileEntry(
                info.Name,
                ToRelativePath(info.FullName),
                IsDirectory: true,
                SizeBytes: 0,
                LastModified: info.LastWriteTimeUtc));
        }

        foreach (string file in Directory.EnumerateFiles(full))
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            entries.Add(new RemoteFileEntry(
                info.Name,
                ToRelativePath(info.FullName),
                IsDirectory: false,
                SizeBytes: info.Length,
                LastModified: info.LastWriteTimeUtc));
        }

        IReadOnlyList<RemoteFileEntry> ordered = entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return Task.FromResult(ordered);
    }

    public async Task DownloadAsync(
        string relativePath,
        string localDestinationPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        string source = ResolveContainedPath(relativePath);
        if (!File.Exists(source))
        {
            throw new FileNotFoundException($"Remote file not found: {relativePath}", source);
        }

        string? parent = Path.GetDirectoryName(localDestinationPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        await CopyWithProgressAsync(source, localDestinationPath, "Download", progress, ct).ConfigureAwait(false);
    }

    public async Task UploadAsync(
        string localSourcePath,
        string targetDirectoryRelativePath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(localSourcePath))
        {
            throw new FileNotFoundException("Local source file not found.", localSourcePath);
        }

        string dir = ResolveContainedPath(targetDirectoryRelativePath);
        Directory.CreateDirectory(dir);
        string dest = ResolveContainedPath(CombineRelative(targetDirectoryRelativePath, Path.GetFileName(localSourcePath)));
        await CopyWithProgressAsync(localSourcePath, dest, "Upload", progress, ct).ConfigureAwait(false);
    }

    public Task CreateDirectoryAsync(string relativePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string full = ResolveContainedPath(relativePath);
        Directory.CreateDirectory(full);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string relativePath, bool recursive, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string full = ResolveContainedPath(relativePath);
        if (IsRootPath(full))
        {
            throw new InvalidOperationException("Cannot delete the filesystem root directory.");
        }

        if (Directory.Exists(full))
        {
            Directory.Delete(full, recursive);
        }
        else if (File.Exists(full))
        {
            File.Delete(full);
        }
        return Task.CompletedTask;
    }

    public Task RenameAsync(string relativePath, string newName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(newName) ||
            newName.Contains('/') ||
            newName.Contains('\\') ||
            newName is "." or "..")
        {
            throw new ArgumentException("Invalid target name.", nameof(newName));
        }

        string source = ResolveContainedPath(relativePath);
        if (IsRootPath(source))
        {
            throw new InvalidOperationException("Cannot rename the filesystem root directory.");
        }

        string? parent = Path.GetDirectoryName(source);
        if (string.IsNullOrEmpty(parent))
        {
            throw new InvalidOperationException("Invalid parent directory.");
        }

        string dest = Path.GetFullPath(Path.Combine(parent, newName));
        EnsureContained(dest);

        if (Directory.Exists(source))
        {
            Directory.Move(source, dest);
        }
        else if (File.Exists(source))
        {
            File.Move(source, dest, overwrite: false);
        }
        else
        {
            throw new FileNotFoundException($"Path not found: {relativePath}", source);
        }
        return Task.CompletedTask;
    }

    public async Task EjectAsync(CancellationToken ct = default)
    {
        if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(_blockDevicePath))
        {
            await BlockDeviceHelper.UnmountLinuxDeviceAsync(_blockDevicePath, ct).ConfigureAwait(false);
        }
        else if (OperatingSystem.IsMacOS())
        {
            await BlockDeviceHelper.EjectMacOsDeviceAsync(_blockDevicePath ?? _rootFullPath, ct).ConfigureAwait(false);
        }
        else if (OperatingSystem.IsWindows())
        {
            await Task.Run(() => WindowsVolumeHelper.EjectWindowsVolume(_rootFullPath), ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_unmountOnDispose && !string.IsNullOrEmpty(_blockDevicePath))
        {
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    await BlockDeviceHelper.UnmountLinuxDeviceAsync(_blockDevicePath, CancellationToken.None).ConfigureAwait(false);
                }
                else if (OperatingSystem.IsMacOS())
                {
                    await BlockDeviceHelper.UnmountMacOsDeviceAsync(_blockDevicePath, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                // Ignore unmount errors during cleanup.
            }
        }
    }

    public string ResolveContainedPath(string relativePath)
    {
        string normalized = (relativePath ?? string.Empty)
            .Replace('\\', '/')
            .TrimStart('/');

        string combined = string.IsNullOrEmpty(normalized)
            ? _rootFullPath
            : Path.Combine(_rootFullPath, normalized.Replace('/', Path.DirectorySeparatorChar));

        string full = Path.GetFullPath(combined);
        EnsureContained(full);
        return full;
    }

    private void EnsureContained(string fullPath)
    {
        string prefix = _rootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? _rootFullPath
            : _rootFullPath + Path.DirectorySeparatorChar;

        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(fullPath, _rootFullPath, cmp) && !fullPath.StartsWith(prefix, cmp))
        {
            throw new UnauthorizedAccessException($"Path escapes calculator root: {fullPath}");
        }
    }

    private bool IsRootPath(string fullPath) =>
        string.Equals(
            fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            _rootFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private string ToRelativePath(string fullPath) =>
        Path.GetRelativePath(_rootFullPath, fullPath).Replace(Path.DirectorySeparatorChar, '/');

    private static string CombineRelative(string dir, string name) =>
        string.IsNullOrWhiteSpace(dir) || dir == "/"
            ? name
            : $"{dir.TrimEnd('/')}/{name}";

    private static async Task CopyWithProgressAsync(
        string source,
        string destination,
        string stage,
        IProgress<FlashOperationProgress>? progress,
        CancellationToken ct)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        long total = input.Length;
        long done = 0;
        byte[] buffer = new byte[65536];
        var sw = System.Diagnostics.Stopwatch.StartNew();

        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            done += read;
            double speed = sw.Elapsed.TotalSeconds > 0.05 ? done / sw.Elapsed.TotalSeconds : 0;
            progress?.Report(new FlashOperationProgress(stage, done, total, 0, 0, speed, null, Path.GetFileName(source)));
        }

        await output.FlushAsync(ct).ConfigureAwait(false);
    }
}
