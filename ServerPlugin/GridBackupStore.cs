using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ServerPlugin;

// One backup in the store: its key, when it was written, its size and its side file
public sealed class BackupEntry
{
    public string Key { get; set; }
    public DateTime WrittenUtc { get; set; }
    public long Bytes { get; set; }

    // Null when not asked for, or for a backup taken before the index existed
    public BackupInfo Info { get; set; }

    public string Name => Key.Substring(Key.LastIndexOf('/') + 1);
}

/// <summary>The store will never take this write, however often it is sent (SE-3047).</summary>
public sealed class BackupRefusedException : Exception
{
    public BackupRefusedException(string message)
        : base(message) { }
}

/// <summary>
/// Where the backups live (SE-2279). Keys are '/' separated paths below the backup root:
/// <c>&lt;owner folder&gt;/&lt;grid folder&gt;/&lt;name&gt;.sbc</c>, the backupId of the companion
/// operations. A backup is written once and never changed, so no call needs a lock: a key that is
/// taken is refused, a delete of a missing key does nothing. The file backend still has a lock per grid
/// folder (LockGrid), which the processes sharing the directory take around one backup of a grid: its
/// minimum delay, its write and its retention cleanup. The owner index finds a grid for every
/// big owner of a backup, not only the one whose folder holds it. Records are the loss log and the
/// restore records, JSON, one per event. The file backend is the shared directory (or the server's
/// own folder); the cluster's storage service (SE-2282) is the other. Every call can take network
/// round trips, so none runs on the game thread.
/// </summary>
public interface IGridBackupStore
{
    string Location { get; }

    /// <summary>The backup, its side file and its owners in the index; false when the key is taken.</summary>
    Task<bool> Put(string key, byte[] backup, BackupInfo info);

    /// <summary>The backup's bytes, null when it is gone.</summary>
    Task<byte[]> Get(string key);

    /// <summary>The backup and its side file; the index keeps its markers (a grid may have more backups).</summary>
    Task Delete(string key);

    /// <summary>The folders in a folder: "" lists the owner folders, an owner folder its grid folders.</summary>
    Task<IReadOnlyList<string>> Folders(string folder);

    /// <summary>The backups in a grid folder, newest first, with their side files when withInfo.</summary>
    Task<IReadOnlyList<BackupEntry>> Backups(string folder, bool withInfo);

    /// <summary>The grid ids the index has for this identity.</summary>
    Task<IReadOnlyList<long>> GridsOf(long identityId);

    /// <summary>The whole index: every identity and grid id it has.</summary>
    Task<IReadOnlyList<(long Owner, long Grid)>> Markers();

    /// <summary>A loss or restore record (kind "losses" or "restored").</summary>
    Task PutRecord(string kind, string name, object record);

    Task<IReadOnlyList<T>> Records<T>(string kind)
        where T : class;

    /// <summary>Deletes backups and records written before cutoff. The World Authority's, hourly.</summary>
    Task<int> Sweep(DateTime cutoff);
}

public sealed class FileGridBackupStore : IGridBackupStore
{
    private const string OwnersFolder = ".owners";
    private const string PendingFolder = ".pending";

    public FileGridBackupStore(string root)
    {
        Location = root;
        Directory.CreateDirectory(root);
    }

    public string Location { get; }

    private string PathOf(string key)
    {
        var parts = key.Split('/');
        if (parts.Any(part => part.Length == 0 || part == "." || part == ".."))
            throw new ArgumentException("Invalid backup key: " + key);
        return Path.Combine(new[] { Location }.Concat(parts).ToArray());
    }

    private static string SidecarPath(string path) => Path.ChangeExtension(path, ".json");

    /// <summary>
    /// The grid folder's lock across the processes that share the directory: a record lock on the first
    /// byte of .backup.lock. Waits up to 5 s for another holder, then throws IOException.
    /// </summary>
    public IDisposable LockGrid(string folder)
    {
        var directory = PathOf(folder);
        Directory.CreateDirectory(directory);
        var stream = new FileStream(
            Path.Combine(directory, ".backup.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite
        );
        var wait = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                try
                {
                    stream.Lock(0, 1);
                    return stream;
                }
                catch (IOException) when (wait.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Thread.Sleep(25);
                }
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public Task<bool> Put(string key, byte[] backup, BackupInfo info)
    {
        var path = PathOf(key);
        var directory = Path.GetDirectoryName(path);
        var pending = Path.Combine(directory, PendingFolder);
        Directory.CreateDirectory(pending);
        var temporary = Path.Combine(pending, Guid.NewGuid().ToString("N") + ".sbc");
        try
        {
            File.WriteAllBytes(temporary, backup);
            try
            {
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                return Task.FromResult(false);
            }
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }

        // After the move, so a refused put leaves the side file of the backup that holds the key
        if (info != null)
            Json.WriteFile(SidecarPath(path), info);
        foreach (var owner in info?.OwnerIdentityIds ?? new List<long>())
        {
            var folder = Path.Combine(Location, OwnersFolder, owner.ToString());
            var marker = Path.Combine(folder, info.GridId.ToString());
            if (File.Exists(marker))
                continue;
            Directory.CreateDirectory(folder);
            File.WriteAllText(marker, string.Empty);
        }
        return Task.FromResult(true);
    }

    public Task<byte[]> Get(string key)
    {
        var path = PathOf(key);
        try
        {
            return Task.FromResult(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<byte[]>(null);
        }
    }

    public Task Delete(string key)
    {
        var path = PathOf(key);
        File.Delete(path);
        File.Delete(SidecarPath(path));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> Folders(string folder)
    {
        var dir = new DirectoryInfo(folder == "" ? Location : PathOf(folder));
        IReadOnlyList<string> names = dir.Exists
            ? dir.GetDirectories().Select(d => d.Name).Where(n => !n.StartsWith(".")).ToList()
            : new List<string>();
        return Task.FromResult(names);
    }

    public Task<IReadOnlyList<BackupEntry>> Backups(string folder, bool withInfo)
    {
        var dir = new DirectoryInfo(PathOf(folder));
        IReadOnlyList<BackupEntry> entries = dir.Exists
            ? dir.GetFiles("*.sbc", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => new BackupEntry
                {
                    Key = folder + "/" + file.Name,
                    WrittenUtc = file.LastWriteTimeUtc,
                    Bytes = file.Length,
                    Info =
                        withInfo && File.Exists(SidecarPath(file.FullName))
                            ? Json.ReadFile<BackupInfo>(SidecarPath(file.FullName))
                            : null,
                })
                .ToList()
            : new List<BackupEntry>();
        return Task.FromResult(entries);
    }

    public Task<IReadOnlyList<long>> GridsOf(long identityId)
    {
        var markers = new DirectoryInfo(
            Path.Combine(Location, OwnersFolder, identityId.ToString())
        );
        IReadOnlyList<long> ids = markers.Exists
            ? markers
                .GetFiles()
                .Select(marker => long.TryParse(marker.Name, out var id) ? id : 0)
                .Where(id => id != 0)
                .ToList()
            : new List<long>();
        return Task.FromResult(ids);
    }

    public async Task<IReadOnlyList<(long Owner, long Grid)>> Markers()
    {
        var owners = new DirectoryInfo(Path.Combine(Location, OwnersFolder));
        var markers = new List<(long, long)>();
        if (owners.Exists)
            foreach (var folder in owners.GetDirectories())
                if (long.TryParse(folder.Name, out var owner))
                    foreach (var grid in await GridsOf(owner).ConfigureAwait(false))
                        markers.Add((owner, grid));
        return markers;
    }

    private string RecordFolder(string kind) =>
        kind switch
        {
            "losses" => Path.Combine(Location, GridBackupService.LossesFolder),
            "restored" => Path.Combine(Location, GridBackupService.RestoredFolder),
            _ => throw new ArgumentException("Unknown record kind: " + kind),
        };

    public Task PutRecord(string kind, string name, object record)
    {
        var folder = RecordFolder(kind);
        Directory.CreateDirectory(folder);
        Json.WriteFile(Path.Combine(folder, Path.GetFileName(name) + ".json"), record);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<T>> Records<T>(string kind)
        where T : class
    {
        var dir = new DirectoryInfo(RecordFolder(kind));
        IReadOnlyList<T> records = dir.Exists
            ? dir.GetFiles("*.json")
                .Select(file => Json.ReadFile<T>(file.FullName))
                .Where(record => record != null)
                .ToList()
            : new List<T>();
        return Task.FromResult(records);
    }

    public Task<int> Sweep(DateTime cutoff)
    {
        var deleted = 0;
        foreach (
            var file in new DirectoryInfo(Location).GetFiles("*.sbc", SearchOption.AllDirectories)
        )
        {
            if (file.Directory?.Name == PendingFolder || file.LastWriteTimeUtc >= cutoff)
                continue;
            try
            {
                file.Delete();
                File.Delete(SidecarPath(file.FullName));
                deleted++;
            }
            catch (IOException) { }
        }

        // The loss log and the restore records follow the backups' retention
        foreach (var kind in new[] { "losses", "restored" })
        {
            var dir = new DirectoryInfo(RecordFolder(kind));
            if (!dir.Exists)
                continue;
            foreach (var file in dir.GetFiles("*.json"))
                try
                {
                    if (file.LastWriteTimeUtc < cutoff)
                        file.Delete();
                }
                catch (IOException) { }
        }
        return Task.FromResult(deleted);
    }
}
