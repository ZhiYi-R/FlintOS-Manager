using System.Buffers.Binary;
using System.Text;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Services;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.Protocols;

internal sealed class FlintHidFileSystem : ICalculatorFileSystem
{
    private readonly FlintHidClient _client;
    private readonly HidDeviceDescriptor _device;
    private bool _disposed;

    internal FlintHidFileSystem(
        FlintHidClient client,
        HidDeviceDescriptor device,
        string rootLabel,
        long totalBytes,
        long freeBytes,
        bool isReadOnly)
    {
        _client = client;
        _device = device;
        RootLabel = rootLabel;
        TotalBytes = totalBytes;
        FreeBytes = freeBytes;
        IsReadOnly = isReadOnly;
    }

    public string RootLabel { get; }
    public string MountPath => "fhid://";
    public long TotalBytes { get; }
    public long FreeBytes { get; }
    public bool IsReadOnly { get; }

    public async Task<IReadOnlyList<RemoteFileEntry>> ListAsync(string relativePath, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        string remote = Canonicalize(relativePath, allowRoot: true);
        return await _client.UseAsync(_device, s =>
        {
            var entries = new List<RemoteFileEntry>();
            uint cursor = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                byte[] path = Encoding.UTF8.GetBytes(remote);
                byte[] body = new byte[4 + path.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), cursor);
                path.CopyTo(body.AsSpan(4));
                byte[] response = FlintHidClient.Rpc(s, FlintHidWire.Command.FileList, body, ct);
                if (response.Length < 4) throw new InvalidDataException("Short FHID FileList response.");
                uint next = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(0, 4));
                if (next == 0xFFFFFFFFU)
                {
                    if (response.Length != 4) throw new InvalidDataException("Invalid FHID FileList EOF length.");
                    break;
                }
                if (next <= cursor || response.Length < 9) throw new InvalidDataException("FHID FileList cursor is not monotonic.");
                byte kind = response[4];
                if (kind > 1) throw new InvalidDataException($"Invalid FHID FileList entry kind {kind}.");
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(5, 4));
                string name = new UTF8Encoding(false, true).GetString(response, 9, response.Length - 9);
                ValidateRemoteName(name);
                string child = remote == "/" ? "/" + name : remote + "/" + name;
                entries.Add(new RemoteFileEntry(name, TrimLeadingSlash(child), kind == 1, size, null));
                cursor = next;
            }
            return (IReadOnlyList<RemoteFileEntry>)entries
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }, ct).ConfigureAwait(false);
    }

    public async Task DownloadAsync(
        string relativePath,
        string localDestinationPath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        string remote = Canonicalize(relativePath, allowRoot: false);
        string? parent = Path.GetDirectoryName(localDestinationPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        string partial = localDestinationPath + "." + Guid.NewGuid().ToString("N") + ".partial";
        bool ownsPartial = false;
        try
        {
            await _client.UseAsync(_device, s =>
            {
                using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsPartial = true;
                    FlintHidClient.Download(
                        s,
                        FlintHidResource.File,
                        0,
                        0,
                        Encoding.UTF8.GetBytes(remote),
                        output,
                        null,
                        progress,
                        ct);
                }
                return true;
            }, ct).ConfigureAwait(false);
            File.Move(partial, localDestinationPath, overwrite: true);
            ownsPartial = false;
        }
        catch
        {
            if (ownsPartial) TryDelete(partial);
            throw;
        }
    }

    public async Task UploadAsync(
        string localSourcePath,
        string targetDirectoryRelativePath,
        IProgress<FlashOperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly();
        string name = Path.GetFileName(localSourcePath);
        ValidateRemoteName(name);
        string dir = Canonicalize(targetDirectoryRelativePath, allowRoot: true);
        string remote = Canonicalize(dir == "/" ? "/" + name : dir + "/" + name, allowRoot: false);
        var info = new FileInfo(localSourcePath);
        if (!info.Exists) throw new FileNotFoundException("Local source file not found.", localSourcePath);
        if (info.Length > uint.MaxValue)
        {
            throw new InvalidDataException("FHID file upload size must be at most 4 GiB-1.");
        }
        await _client.UseAsync(_device, s =>
        {
            using var input = new FileStream(localSourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            FlintHidClient.Upload(
                s,
                FlintHidResource.File,
                0,
                Encoding.UTF8.GetBytes(remote),
                input,
                (uint)info.Length,
                boot: false,
                progress,
                ct);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task CreateDirectoryAsync(string relativePath, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly();
        await MutateAsync(1, Canonicalize(relativePath, false), null, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string relativePath, bool recursive, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly();
        await MutateAsync((byte)(recursive ? 3 : 2), Canonicalize(relativePath, false), null, ct).ConfigureAwait(false);
    }

    public async Task RenameAsync(string relativePath, string newName, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ThrowIfReadOnly();
        ValidateRemoteName(newName);
        string source = Canonicalize(relativePath, false);
        int slash = source.LastIndexOf('/');
        string parent = slash <= 0 ? "/" : source[..slash];
        string target = Canonicalize(parent == "/" ? "/" + newName : parent + "/" + newName, allowRoot: false);
        await MutateAsync(4, source, target, ct).ConfigureAwait(false);
    }

    public Task EjectAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    private async Task MutateAsync(byte op, string remote, string? target, CancellationToken ct)
    {
        byte[] path = Encoding.UTF8.GetBytes(remote);
        byte[] tail = target == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(target);
        byte[] body = new byte[3 + path.Length + tail.Length];
        body[0] = op;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(1, 2), (ushort)path.Length);
        path.CopyTo(body.AsSpan(3));
        tail.CopyTo(body.AsSpan(3 + path.Length));
        await _client.UseAsync(_device, s =>
        {
            FlintHidClient.Rpc(s, FlintHidWire.Command.FileMutate, body, ct);
            return true;
        }, ct).ConfigureAwait(false);
    }

    internal static string Canonicalize(string relativePath, bool allowRoot)
    {
        if (relativePath == null) throw new ArgumentNullException(nameof(relativePath));
        string value = relativePath.Replace('\\', '/');
        if (value.Length == 0 || value == ".") value = "/";
        if (value.StartsWith('/')) value = value[1..];
        if (value.Length == 0)
        {
            if (allowRoot) return "/";
            throw new ArgumentException("Root is not a valid file path.", nameof(relativePath));
        }
        if (value.EndsWith('/')) throw new ArgumentException("Remote path must not end in a slash.", nameof(relativePath));
        var parts = value.Split('/', StringSplitOptions.None);
        foreach (string part in parts)
        {
            ValidateRemoteName(part);
        }
        string canonical = "/" + string.Join('/', parts);
        byte[] utf8 = Encoding.UTF8.GetBytes(canonical);
        if (utf8.Length > 255) throw new ArgumentException("Remote path exceeds 255 UTF-8 bytes.", nameof(relativePath));
        return canonical;
    }

    internal static void ValidateRemoteName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." ||
            name.IndexOfAny(new[] { '/', '\\', ':', '\0' }) >= 0 ||
            name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => c < 0x20 || c == 0x7F))
        {
            throw new InvalidDataException($"Invalid remote file name '{name}'.");
        }
        var strict = new UTF8Encoding(false, true);
        _ = strict.GetBytes(name);
    }

    private static string TrimLeadingSlash(string path) => path.StartsWith('/') ? path[1..] : path;

    private void ThrowIfReadOnly()
    {
        if (IsReadOnly) throw new InvalidOperationException("This FHID file system is read-only.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
