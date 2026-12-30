using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace ServerPlugin;

/// <summary>
/// A store in front of the cluster's store that takes writes on this node's own disk first and sends
/// them on in the background (SE-2282). A backup is taken whether or not the storage can be reached:
/// on a region host the link to the main host can be down, and a large backup takes seconds to
/// cross it. The queue is a folder of the node's data root, so it survives a node restart, and it
/// is bounded: when it is full a backup is refused and taken again at a later scan. Uploads go in
/// order and are safe to repeat, as a backup's key is taken only once. Only a storage out of reach
/// makes the queue wait: a write the storage will never take, or one this disk no longer holds whole,
/// is set aside with a warning, so it does not hold up the ones behind it. Reads and deletes go
/// straight to the store.
/// </summary>
public sealed class QueuedGridBackupStore : IGridBackupStore, IDisposable
{
    private const string Meta = "item.json";
    private const string Data = "data.bin";
    private const string Unfinished = ".tmp-";

    // Writes set aside, in the queue's folder, and how many of them stay there
    private const string AsideFolder = "set-aside";
    private const int KeptAside = 5;

    // Tries of a write the storage answers with an error that can pass, such as an upload it lost in a
    // restart
    private const int MaxFailures = 3;
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(15);

    private sealed class Item
    {
        // "backup" or "record"
        public string Kind { get; set; }
        public string Key { get; set; }
        public string RecordKind { get; set; }
        public BackupInfo Info { get; set; }

        // The size of the data file, 0 in a write queued before this was kept
        public long Bytes { get; set; }
    }

    private readonly IGridBackupStore inner;
    private readonly string folder;
    private readonly Func<long> maxBytes;
    private readonly Action<string, Exception> log;
    private readonly SemaphoreSlim wake = new SemaphoreSlim(0);
    private readonly CancellationTokenSource stop = new CancellationTokenSource();
    private readonly object sync = new object();
    private long queuedBytes;
    private int queued;
    private long sequence;
    private bool stuck;

    // The write at the head of the queue and how often it failed, and writes that could not be moved away
    private string trying;
    private int failures;
    private readonly HashSet<string> passed = new HashSet<string>();

    /// <summary>A backup reached the store: its key. Called on a worker.</summary>
    public event Action<string> BackupUploaded;

    /// <param name="folder">On this node's disk, never a RAM disk: it holds whole backups</param>
    /// <param name="maxBytes">The most the queue may hold</param>
    /// <param name="log">A line for the log, with what failed when something did</param>
    public QueuedGridBackupStore(
        IGridBackupStore inner,
        string folder,
        Func<long> maxBytes,
        Action<string, Exception> log,
        TimeSpan? retry = null
    )
    {
        this.inner = inner;
        this.folder = folder;
        this.maxBytes = maxBytes;
        this.log = log;
        retryAfter = retry ?? Retry;
        Directory.CreateDirectory(folder);
        foreach (var dir in new DirectoryInfo(folder).GetDirectories())
        {
            // A write that a stop cut short was never acknowledged
            if (dir.Name.StartsWith(Unfinished))
            {
                dir.Delete(true);
                continue;
            }
            if (!IsQueued(dir.Name))
                continue;
            queued++;
            queuedBytes += SizeOf(dir);
        }
        if (queued > 0)
            log?.Invoke(
                $"Backup upload queue: {queued} left from before, {queuedBytes >> 20} MiB",
                null
            );
        Task.Run(Drain);
    }

    private readonly TimeSpan retryAfter;

    public string Location => inner.Location;

    /// <summary>Where the queued writes are, on this node's disk</summary>
    public string Folder => folder;

    /// <summary>Writes waiting to reach the store, and their size on disk</summary>
    public (int Count, long Bytes) Pending
    {
        get
        {
            lock (sync)
                return (queued, queuedBytes);
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        wake.Release();
    }

    /// <summary>
    /// For a node that stops: tries the storage now instead of at the next retry and waits until the
    /// queue is empty, at most this long. False when writes stay behind on this node's disk; the next
    /// start of the node sends them.
    /// </summary>
    public bool Flush(TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        wake.Release();
        while (Pending.Count > 0 && DateTime.UtcNow < until)
            Thread.Sleep(50);
        return Pending.Count == 0;
    }

    private void Enqueue(Item item, byte[] data)
    {
        item.Bytes = data.Length;
        string name;
        lock (sync)
        {
            if (queuedBytes + data.Length > maxBytes())
                throw new IOException(
                    $"The backup upload queue is full ({queuedBytes >> 20} MiB in {queued} writes): the storage has not been reachable"
                );
            // Time first, so the folder's order is the order of the writes, also after a restart
            name =
                $"{DateTime.UtcNow.Ticks:D20}-{Interlocked.Increment(ref sequence):D6}-{Guid.NewGuid():N}";
        }

        var unfinished = Path.Combine(folder, Unfinished + name);
        Directory.CreateDirectory(unfinished);
        File.WriteAllBytes(Path.Combine(unfinished, Data), data);
        File.WriteAllText(Path.Combine(unfinished, Meta), Json.Write(item));
        // The rename is the acknowledgement: before it nothing is queued, after it the write is
        Directory.Move(unfinished, Path.Combine(folder, name));
        lock (sync)
        {
            queued++;
            queuedBytes += data.Length + Json.Write(item).Length;
        }
        wake.Release();
    }

    public Task<bool> Put(string key, byte[] backup, BackupInfo info)
    {
        Enqueue(
            new Item
            {
                Kind = "backup",
                Key = key,
                Info = info,
            },
            backup
        );
        return Task.FromResult(true);
    }

    public Task PutRecord(string kind, string name, object record)
    {
        Enqueue(
            new Item
            {
                Kind = "record",
                Key = name,
                RecordKind = kind,
            },
            Encoding.UTF8.GetBytes(Json.Write(record))
        );
        return Task.CompletedTask;
    }

    private async Task Drain()
    {
        while (!stop.IsCancellationRequested)
        {
            DirectoryInfo next = null;
            string error = null;
            Exception cause = null;
            Item item = null;
            try
            {
                next = new DirectoryInfo(folder)
                    .GetDirectories()
                    .Where(dir => IsQueued(dir.Name) && !passed.Contains(dir.Name))
                    .OrderBy(dir => dir.Name, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (next == null)
                {
                    await wake.WaitAsync(stop.Token).ContinueWith(_ => { }).ConfigureAwait(false);
                    continue;
                }

                if (next.Name != trying)
                    (trying, failures) = (next.Name, 0);
                byte[] data = null;
                JToken record = null;
                try
                {
                    (item, data, record) = ReadQueued(next);
                }
                catch (Exception e)
                    when (e is IOException
                        || e is InvalidDataException
                        || e is UnauthorizedAccessException
                        || e is Newtonsoft.Json.JsonException
                    )
                {
                    error = $"the write {next.Name} is not readable";
                    cause = e;
                }

                if (error == null)
                {
                    if (record == null)
                    {
                        // False: the key is taken, by this same write when its answer was lost before
                        await inner.Put(item.Key, data, item.Info).ConfigureAwait(false);
                        BackupUploaded?.Invoke(item.Key);
                    }
                    else
                        await inner
                            .PutRecord(item.RecordKind, item.Key, record)
                            .ConfigureAwait(false);

                    long size = SizeOf(next);
                    next.Delete(true);
                    if (Left(size) && stuck)
                    {
                        log?.Invoke("Backup upload queue: all sent", null);
                        stuck = false;
                    }
                    continue;
                }
            }
            catch (Exception e) when (e is BackupRefusedException || e is ArgumentException)
            {
                error = $"the storage refuses {item?.Key}";
                cause = e;
            }
            catch (Exception e)
                when (next != null && !(e is IOException) && ++failures >= MaxFailures)
            {
                error = $"{item?.Key} failed {failures} times";
                cause = e;
            }
            catch (Exception e)
            {
                // The storage is not reachable: the queue keeps everything and tries again
                if (!stuck)
                    log?.Invoke(
                        $"Backup upload queue: the storage is not reachable, {Pending.Count} writes wait on this node's disk",
                        e
                    );
                stuck = true;
                // Until the next try, or sooner when a new write or a flush wakes the queue
                await wake.WaitAsync(retryAfter, stop.Token)
                    .ContinueWith(_ => { })
                    .ConfigureAwait(false);
                continue;
            }

            SetAside(next, error, cause);
        }
    }

    private static (Item Item, byte[] Data, JToken Record) ReadQueued(DirectoryInfo dir)
    {
        // A host that lost power can leave files that are empty or cut short: they are not synced
        var item = Json.Read<Item>(File.ReadAllText(Path.Combine(dir.FullName, Meta)));
        if (string.IsNullOrEmpty(item?.Key))
            throw new InvalidDataException($"{Meta} is empty");
        var data = File.ReadAllBytes(Path.Combine(dir.FullName, Data));
        if (data.Length == 0 || item.Bytes != 0 && item.Bytes != data.Length)
            throw new InvalidDataException($"{Data} has {data.Length} of {item.Bytes} bytes");
        return (
            item,
            data,
            item.Kind == "backup" ? null : JToken.Parse(Encoding.UTF8.GetString(data))
        );
    }

    // A write that can never be sent must not block the ones behind it
    private void SetAside(DirectoryInfo dir, string error, Exception cause)
    {
        long size = 0;
        var kept = Path.Combine(folder, AsideFolder);
        try
        {
            size = SizeOf(dir);
            Directory.CreateDirectory(kept);
            Directory.Move(dir.FullName, Path.Combine(kept, dir.Name));
            foreach (
                var old in new DirectoryInfo(kept)
                    .GetDirectories()
                    .OrderByDescending(d => d.Name, StringComparer.Ordinal)
                    .Skip(KeptAside)
            )
                old.Delete(true);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            // It stays where it is, and this process does not try it again
            passed.Add(dir.Name);
            log?.Invoke($"Backup upload queue: {dir.Name} can't be moved to {kept}", e);
        }
        if (Left(size))
            stuck = false;
        log?.Invoke($"Backup upload queue: {error} ({size >> 10} KiB), set aside in {kept}", cause);
    }

    // One write less in the queue; true when it was the last one
    private bool Left(long size)
    {
        lock (sync)
        {
            queued--;
            queuedBytes = Math.Max(0, queuedBytes - size);
            return queued == 0;
        }
    }

    private static bool IsQueued(string name) =>
        name != AsideFolder && !name.StartsWith(Unfinished);

    private static long SizeOf(DirectoryInfo dir) => dir.GetFiles().Sum(file => file.Length);

    public Task<byte[]> Get(string key) => inner.Get(key);

    public Task Delete(string key) => inner.Delete(key);

    public Task<IReadOnlyList<string>> Folders(string folder) => inner.Folders(folder);

    public Task<IReadOnlyList<BackupEntry>> Backups(string folder, bool withInfo) =>
        inner.Backups(folder, withInfo);

    public Task<IReadOnlyList<(long Owner, long Grid)>> Markers() => inner.Markers();

    public Task<IReadOnlyList<long>> GridsOf(long identityId) => inner.GridsOf(identityId);

    public Task<IReadOnlyList<T>> Records<T>(string kind)
        where T : class => inner.Records<T>(kind);

    public Task<int> Sweep(DateTime cutoff) => inner.Sweep(cutoff);
}
