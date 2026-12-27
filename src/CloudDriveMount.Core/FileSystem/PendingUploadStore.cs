using System.Collections.Concurrent;
using System.Text.Json;
using CloudDriveMount.Core.Providers;

namespace CloudDriveMount.Core.FileSystem;

/// <summary>A file whose upload failed. Its data stays on this PC until an upload succeeds.</summary>
internal sealed class PendingUpload
{
    public required string VirtualPath { get; init; }
    public required string DataPath { get; init; }
    public required ulong Size { get; init; }
    public required DateTime CreationTimeUtc { get; init; }
    public required DateTime LastWriteTimeUtc { get; init; }
    public required DateTime FailedUtc { get; init; }

    internal string? MetadataPath { get; set; }
    internal int Attempts { get; set; }
    internal DateTime NextAttemptUtc { get; set; }
    internal CancellationTokenSource Cancellation { get; } = new();
    /// <summary>Held while a background attempt is reading the data file.</summary>
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    public CloudItemInfo ToItem() => new(
        VirtualPathHelper.GetFileName(VirtualPath), VirtualPath, false, Size, CreationTimeUtc, LastWriteTimeUtc, LastWriteTimeUtc);
}

/// <summary>Keeps the data of failed uploads on disk, so that retries survive a disconnect, restart, or crash.</summary>
internal sealed class PendingUploadStore
{
    private readonly string _directory;
    private readonly ConcurrentDictionary<string, PendingUpload> _entries = new(StringComparer.OrdinalIgnoreCase);

    public PendingUploadStore(string directory, TimeSpan firstRetryDelay)
    {
        _directory = directory;
        if (!Directory.Exists(directory))
            return;

        foreach (var metadataPath in Directory.GetFiles(directory, "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<PendingUpload>(File.ReadAllText(metadataPath));
                if (entry == null || !File.Exists(entry.DataPath))
                    continue;
                entry.MetadataPath = metadataPath;
                entry.NextAttemptUtc = DateTime.UtcNow + firstRetryDelay;
                // If a crash left two versions of one file, keep the newer one active
                _entries.AddOrUpdate(entry.VirtualPath, entry, (_, other) => other.FailedUtc >= entry.FailedUtc ? other : entry);
            }
            catch
            {
                // Leave unreadable entries on disk for manual recovery
            }
        }
    }

    public static string DefaultDirectory(Guid driveId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CloudDriveMount", "PendingUploads", driveId.ToString("N"));

    public IReadOnlyList<PendingUpload> Entries => _entries.Values.ToList();

    public PendingUpload? Find(string virtualPath) => _entries.GetValueOrDefault(virtualPath);

    /// <summary>Takes ownership of a closed staging file. If it cannot be moved, it is used where it is.</summary>
    public PendingUpload Add(string virtualPath, string stagingPath, DateTime creationUtc, DateTime lastWriteUtc, TimeSpan retryDelay)
    {
        var dataPath = stagingPath;
        try
        {
            Directory.CreateDirectory(_directory);
            var target = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".data");
            File.Move(stagingPath, target);
            dataPath = target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return Register(virtualPath, dataPath, creationUtc, lastWriteUtc, DateTime.UtcNow, retryDelay);
    }

    private PendingUpload Register(string virtualPath, string dataPath, DateTime creationUtc, DateTime lastWriteUtc, DateTime failedUtc, TimeSpan retryDelay)
    {
        var entry = new PendingUpload
        {
            VirtualPath = virtualPath,
            DataPath = dataPath,
            Size = (ulong)new System.IO.FileInfo(dataPath).Length,
            CreationTimeUtc = creationUtc,
            LastWriteTimeUtc = lastWriteUtc,
            FailedUtc = failedUtc,
            NextAttemptUtc = DateTime.UtcNow + retryDelay
        };

        try
        {
            Directory.CreateDirectory(_directory);
            var metadataPath = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(metadataPath, JsonSerializer.Serialize(entry));
            entry.MetadataPath = metadataPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still retried while the drive stays mounted
        }

        _entries[virtualPath] = entry;
        return entry;
    }

    /// <summary>Stops background attempts for a path and hands over its entry. The files stay on disk.</summary>
    public PendingUpload? Take(string virtualPath)
    {
        if (!_entries.TryRemove(virtualPath, out var entry))
            return null;
        entry.Cancellation.Cancel();
        entry.Gate.Wait();
        entry.Gate.Release();
        return entry;
    }

    public void Move(PendingUpload taken, string newVirtualPath, TimeSpan retryDelay)
    {
        Register(newVirtualPath, taken.DataPath, taken.CreationTimeUtc, taken.LastWriteTimeUtc, taken.FailedUtc, retryDelay);
        TryDelete(taken.MetadataPath);
    }

    public bool TryRemove(PendingUpload entry) =>
        _entries.TryRemove(new KeyValuePair<string, PendingUpload>(entry.VirtualPath, entry));

    public static void DeleteFiles(PendingUpload? entry)
    {
        if (entry == null)
            return;
        TryDelete(entry.MetadataPath);
        TryDelete(entry.DataPath);
    }

    private static void TryDelete(string? path)
    {
        try { if (path != null) File.Delete(path); }
        catch { }
    }
}
