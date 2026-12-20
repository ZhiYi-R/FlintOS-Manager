using FlintOS.Manager.Core.Models;

namespace FlintOS.Manager.Core.Services;

public interface ICalculatorFileSystem : IAsyncDisposable
{
    string RootLabel { get; }
    string MountPath { get; }
    long TotalBytes { get; }
    long FreeBytes { get; }
    bool IsReadOnly { get; }

    Task<IReadOnlyList<RemoteFileEntry>> ListAsync(string relativePath, CancellationToken ct = default);
    Task DownloadAsync(string relativePath, string localDestinationPath, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default);
    Task UploadAsync(string localSourcePath, string targetDirectoryRelativePath, IProgress<FlashOperationProgress>? progress = null, CancellationToken ct = default);
    Task CreateDirectoryAsync(string relativePath, CancellationToken ct = default);
    Task DeleteAsync(string relativePath, bool recursive, CancellationToken ct = default);
    Task RenameAsync(string relativePath, string newName, CancellationToken ct = default);
    Task EjectAsync(CancellationToken ct = default);
}
