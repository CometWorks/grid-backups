#if PLUGIN_SDK_1_2
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk.Storage;

namespace ServerPlugin;

/// <summary>
/// The cluster's backup store, on PluginSdk's SharedStore (SE-2282): the same backups from every
/// host through the cluster's storage service, or the shared directory of a cluster on one host.
/// The keys are the files of the file backend, so backups taken before are served as they are.
/// Listings come from the service's index: a folder's backups, an owner's grids and the sweep cost
/// a far node one round trip each and never walk a directory. A storage that cannot be reached
/// throws an IOException instead of blocking.
/// </summary>
public sealed class SharedGridBackupStore : IGridBackupStore
{
    private const string OwnersFolder = ".owners";

    // Reads of side files and records in flight at once. They share one connection, so many at once
    // cost a far node one round trip instead of one each.
    private const int Parallel = 64;

    // Deletes per batch of a sweep
    private const int SweepBatch = 200;

    private readonly SharedStore store;
    private readonly string root;

    // Records read before, by key: a record is written once, so its time tells whether it is the same
    private readonly ConcurrentDictionary<string, (DateTime Written, object Record)> records =
        new ConcurrentDictionary<string, (DateTime, object)>();

    /// <param name="folder">The backup root below the plugin's shared data, "GridBackups"</param>
    public SharedGridBackupStore(SharedStore store, string folder, string location)
    {
        this.store = store;
        root = folder + "/";
        Location = location;
    }

    public string Location { get; }

    private string K(string key)
    {
        if (key.Split('/').Any(part => part.Length == 0 || part == "." || part == ".."))
            throw new ArgumentException("Invalid backup key: " + key);
        return root + key;
    }

    private static string Sidecar(string key) => Path.ChangeExtension(key, ".json");

    // Longest file name of the file systems the service keeps the entries on
    private const int MaxNameBytes = 255;

    // The SDK puts the plugin's own folder before every key and counts it
    private static readonly int PluginPrefixBytes = Encoding.UTF8.GetByteCount(
        $"plugins/{PluginStorage.FolderName(GridBackupService.PluginId)}/"
    );

    // The service reports a name its file system refuses like a storage out of reach (SE-3047), so
    // what can never be written is recognized here
    private string Writable(string key)
    {
        var full = K(key);
        if (!SharedStore.ValidKey(full))
            throw new BackupRefusedException("The storage does not take such a name");
        if (full.Split('/').Any(part => Encoding.UTF8.GetByteCount(part) > MaxNameBytes))
            throw new BackupRefusedException($"A name in the key is over {MaxNameBytes} bytes");
        if (PluginPrefixBytes + Encoding.UTF8.GetByteCount(full) > SharedStore.MaxKeyBytes)
            throw new BackupRefusedException($"The key is over {SharedStore.MaxKeyBytes} bytes");
        return full;
    }

    // Invalid is not for good, as the names are checked before: the service also answers it for an upload
    // it lost in a restart. The queue tries such a write a few times.
    private static Exception Failed(string what, StoreCode code, string detail = null) =>
        code switch
        {
            StoreCode.TooLarge => new BackupRefusedException($"Too large for the storage ({what})"),
            StoreCode.Invalid => new InvalidOperationException(
                $"The storage did not accept the {what}{(detail == null ? "" : ": " + detail)}"
            ),
            _ => Unreachable(what, code, detail),
        };

    private static IOException Unreachable(string what, StoreCode code, string detail = null) =>
        new IOException(
            $"Backup storage failed ({what}: {code}{(detail == null ? "" : " " + detail)})"
        );

    public async Task<bool> Put(string key, byte[] backup, BackupInfo info)
    {
        // The backup first, refused when its key is taken; then its side file and its owner markers. The
        // service applies them in this order, so a backup never has a side file of another one.
        var full = Writable(key);
        var ops = new List<StoreOp>();
        if (backup.Length > SharedStore.MaxRecordBytes)
        {
            var staged = await store
                .StageAsync(full, new MemoryStream(backup))
                .ConfigureAwait(false);
            if (!staged.Ok)
                throw Failed("upload", staged.Code);
            ops.Add(StoreOp.Commit(staged, StoreCondition.Absent));
        }
        else
            ops.Add(StoreOp.Put(full, backup, StoreCondition.Absent));
        if (info != null)
        {
            ops.Add(
                StoreOp.Put(
                    K(Sidecar(key)),
                    Encoding.UTF8.GetBytes(Json.Write(info)),
                    StoreCondition.Any
                )
            );
            foreach (var owner in info.OwnerIdentityIds ?? new List<long>())
                ops.Add(
                    StoreOp.Put(
                        K($"{OwnersFolder}/{owner}/{info.GridId}"),
                        Array.Empty<byte>(),
                        StoreCondition.Any
                    )
                );
        }

        var result = await store.BatchAsync(ops).ConfigureAwait(false);
        if (result.Ok)
            return true;
        if (result.Code == StoreCode.Conflict && result.FailedOp == 0)
            return false;
        throw Failed("write", result.Code, result.Detail);
    }

    public async Task<byte[]> Get(string key)
    {
        var buffer = new MemoryStream();
        var read = await store.DownloadAsync(K(key), buffer).ConfigureAwait(false);
        if (read.Code == StoreCode.NotFound)
            return null;
        if (!read.Ok)
            throw Unreachable("download", read.Code);
        return buffer.ToArray();
    }

    public async Task Delete(string key)
    {
        // With the binary copy the game may have left beside a backup taken by an older version
        var result = await store
            .BatchAsync(
                new[]
                {
                    StoreOp.Delete(K(key), StoreCondition.Any),
                    StoreOp.Delete(K(Sidecar(key)), StoreCondition.Any),
                    StoreOp.Delete(K(key + "B5"), StoreCondition.Any),
                }
            )
            .ConfigureAwait(false);
        if (!result.Ok)
            throw Unreachable("delete", result.Code);
    }

    private async Task<IReadOnlyList<StoreEntry>> List(string folder, bool shallow)
    {
        var prefix = folder == "" ? root : K(folder) + "/";
        var listing = await store.ListAsync(prefix, shallow).ConfigureAwait(false);
        if (!listing.Ok)
            throw Unreachable("listing", listing.Code);
        return listing.Entries;
    }

    private static string NameOf(string key) => key.Substring(key.LastIndexOf('/') + 1);

    public async Task<IReadOnlyList<string>> Folders(string folder) =>
        (await List(folder, shallow: true).ConfigureAwait(false))
            .Where(entry => entry.IsFolder)
            .Select(entry => NameOf(entry.Key))
            .Where(name => !name.StartsWith("."))
            .ToList();

    public async Task<IReadOnlyList<BackupEntry>> Backups(string folder, bool withInfo)
    {
        var listed = await List(folder, shallow: true).ConfigureAwait(false);
        var sidecars = new HashSet<string>(
            listed.Where(e => e.Key.EndsWith(".json", StringComparison.Ordinal)).Select(e => e.Key)
        );
        var entries = listed
            .Where(e => !e.IsFolder && e.Key.EndsWith(".sbc", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.ModifiedUtc)
            .Select(e => new BackupEntry
            {
                Key = e.Key.Substring(root.Length),
                WrittenUtc = e.ModifiedUtc,
                Bytes = e.Size,
            })
            .ToList();
        if (withInfo)
            await GridBackupService
                .Each(
                    Parallel,
                    entries.Where(entry => sidecars.Contains(root + Sidecar(entry.Key))),
                    async entry =>
                        entry.Info = await ReadJson<BackupInfo>(root + Sidecar(entry.Key))
                )
                .ConfigureAwait(false);
        return entries;
    }

    public async Task<IReadOnlyList<long>> GridsOf(long identityId) =>
        (await List($"{OwnersFolder}/{identityId}", shallow: true).ConfigureAwait(false))
            .Select(entry => long.TryParse(NameOf(entry.Key), out var id) ? id : 0)
            .Where(id => id != 0)
            .ToList();

    public async Task<IReadOnlyList<(long Owner, long Grid)>> Markers() =>
        (await List(OwnersFolder, shallow: false).ConfigureAwait(false))
            .Select(entry => entry.Key.Split('/'))
            .Select(parts =>
                (
                    long.TryParse(parts[^2], out var owner) ? owner : 0,
                    long.TryParse(parts[^1], out var grid) ? grid : 0
                )
            )
            .Where(marker => marker.Item2 != 0)
            .ToList();

    private static string RecordFolder(string kind) =>
        kind switch
        {
            "losses" => GridBackupService.LossesFolder,
            "restored" => GridBackupService.RestoredFolder,
            _ => throw new ArgumentException("Unknown record kind: " + kind),
        };

    public async Task PutRecord(string kind, string name, object record)
    {
        var key = Writable($"{RecordFolder(kind)}/{Path.GetFileName(name)}.json");
        var put = await store
            .PutAsync(key, Encoding.UTF8.GetBytes(Json.Write(record)), StoreCondition.Any)
            .ConfigureAwait(false);
        if (!put.Ok)
            throw Failed("record", put.Code);
    }

    public async Task<IReadOnlyList<T>> Records<T>(string kind)
        where T : class
    {
        var listed = (await List(RecordFolder(kind), shallow: true).ConfigureAwait(false))
            .Where(e => !e.IsFolder && e.Key.EndsWith(".json", StringComparison.Ordinal))
            .ToList();
        // Only records not read before cost a call each
        await GridBackupService
            .Each(
                Parallel,
                listed.Where(e =>
                    !records.TryGetValue(e.Key, out var known) || known.Written != e.ModifiedUtc
                ),
                async e => records[e.Key] = (e.ModifiedUtc, await ReadJson<T>(e.Key))
            )
            .ConfigureAwait(false);
        var present = new HashSet<string>(listed.Select(e => e.Key));
        foreach (var gone in records.Keys.Where(k => k.StartsWith(root + RecordFolder(kind) + "/")))
            if (!present.Contains(gone))
                records.TryRemove(gone, out _);
        return listed
            .Select(e => records.TryGetValue(e.Key, out var known) ? known.Record as T : null)
            .Where(record => record != null)
            .ToList();
    }

    // Null when the entry is gone or is not this JSON: retention may delete it at any time
    private async Task<T> ReadJson<T>(string fullKey)
        where T : class
    {
        var read = await store.GetAsync(fullKey).ConfigureAwait(false);
        if (read.Code == StoreCode.NotFound)
            return null;
        if (!read.Ok)
            throw Unreachable("read", read.Code);
        try
        {
            return Json.Read<T>(Encoding.UTF8.GetString(read.Data));
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    public async Task<int> Sweep(DateTime cutoff)
    {
        // One listing of everything, from the index
        var all = await List("", shallow: false).ConfigureAwait(false);
        var keys = new HashSet<string>(all.Select(e => e.Key));
        var doomed = new List<string>();
        var count = 0;
        foreach (var entry in all.Where(e => e.ModifiedUtc < cutoff))
        {
            var relative = entry.Key.Substring(root.Length);
            var top = relative.Substring(0, Math.Max(0, relative.IndexOf('/')));
            // Not what a folder of the file backend's unfinished writes may still hold
            if (
                entry.Key.EndsWith(".sbc", StringComparison.OrdinalIgnoreCase)
                && !relative.Split('/').Any(part => part.StartsWith("."))
            )
            {
                count++;
                doomed.Add(entry.Key);
                foreach (var beside in new[] { Sidecar(entry.Key), entry.Key + "B5" })
                    if (keys.Contains(beside))
                        doomed.Add(beside);
            }
            // The loss log and the restore records follow the backups' retention
            else if (
                (top == GridBackupService.LossesFolder || top == GridBackupService.RestoredFolder)
                && entry.Key.EndsWith(".json", StringComparison.Ordinal)
            )
                doomed.Add(entry.Key);
        }

        for (var at = 0; at < doomed.Count; at += SweepBatch)
        {
            var result = await store
                .BatchAsync(
                    doomed
                        .Skip(at)
                        .Take(SweepBatch)
                        .Select(key => StoreOp.Delete(key, StoreCondition.Any))
                        .ToList()
                )
                .ConfigureAwait(false);
            if (!result.Ok)
                throw Unreachable("sweep", result.Code);
        }
        return count;
    }
}
#endif
