using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// is bounded: when it is full a backup is refused and taken again at a later scan. A few uploads go
/// at once, because each costs a far node several round trips, but those of one grid go in order. They
/// are safe to repeat, as a backup's key is taken only once. Only a storage out of reach makes the
/// queue wait: a write the storage will never take, or one this disk no longer holds whole, is set
/// aside with a warning, so it does not hold up the ones behind it. Reads and deletes go straight to
/// the store.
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

    // Uploads at once, and the most bytes they may have together unless it is a single one
    private const int Senders = 8;
    private const long MaxSending = 4 << 20;

    // The uploads share the link, and the storage has to answer each within 5 s, or it is sent again. So
    // the bytes sent at once start low, go up to twice what has arrived in FastPart of that time, and
    // down when an upload takes SlowPart of it. After a failure one goes at a time until FastInARow
    // were fast.
    private const long FirstSending = 64 << 10;
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(5);
    private const double FastPart = 0.3;
    private const double SlowPart = 0.5;
    private const int FastInARow = 3;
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

    // A write in the queue: its folder's name, its size on disk and what it must stay in order with
    private sealed class Entry
    {
        public string Name;
        public long Size;
        public string Lane;
        public int Failures;

        // The bytes on the link when it was sent, its own included
        public long SentWith;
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

    // Not being sent now, the oldest first; the lanes and bytes of those that are. All under sync.
    private readonly List<Entry> waiting = new List<Entry>();
    private readonly HashSet<string> busy = new HashSet<string>();
    private long sending;

    // The bytes that may be sent at once now, 0 after a failure, and the fast uploads since
    private long window = FirstSending;
    private int fastInARow;

    // The last try did not reach the storage; and the log says so, until the queue is empty again
    private bool down;
    private bool toldDown;
    private readonly object asideLock = new object();

    /// <summary>
    /// A backup reached the store: its key. Called on a worker, for one backup of a grid at a time; the
    /// grid's next backup is sent when the task has ended.
    /// </summary>
    public event Func<string, Task> BackupUploaded;

    /// <param name="folder">On this node's disk, never a RAM disk: it holds whole backups</param>
    /// <param name="maxBytes">The most the queue may hold</param>
    /// <param name="log">A line for the log, with what failed when something did</param>
    /// <param name="retry">Between tries of a storage out of reach</param>
    /// <param name="answerLimit">The time the storage has to answer a write</param>
    public QueuedGridBackupStore(
        IGridBackupStore inner,
        string folder,
        Func<long> maxBytes,
        Action<string, Exception> log,
        TimeSpan? retry = null,
        TimeSpan? answerLimit = null
    )
    {
        this.inner = inner;
        this.folder = folder;
        this.maxBytes = maxBytes;
        this.log = log;
        retryAfter = retry ?? Retry;
        this.answerLimit = answerLimit ?? AnswerLimit;
        Directory.CreateDirectory(folder);
        foreach (
            var dir in new DirectoryInfo(folder)
                .GetDirectories()
                .OrderBy(dir => dir.Name, StringComparer.Ordinal)
        )
        {
            // A write that a stop cut short was never acknowledged
            if (dir.Name.StartsWith(Unfinished))
            {
                dir.Delete(true);
                continue;
            }
            if (!IsQueued(dir.Name))
                continue;
            var entry = new Entry
            {
                Name = dir.Name,
                Size = dir.GetFiles().Sum(file => file.Length),
            };
            waiting.Add(entry);
            queued++;
            queuedBytes += entry.Size;
        }
        if (queued > 0)
            log?.Invoke(
                $"Backup upload queue: {queued} left from before, {queuedBytes >> 20} MiB",
                null
            );
        for (var n = 0; n < Senders; n++)
            Task.Run(Send);
    }

    private readonly TimeSpan retryAfter;
    private readonly TimeSpan answerLimit;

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
    }

    /// <summary>
    /// For a node that stops: tries the storage now instead of at the next retry and waits until the
    /// queue is empty, at most this long. False when writes stay behind on this node's disk; the next
    /// start of the node sends them.
    /// </summary>
    public bool Flush(TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        Wake(1);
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
        var meta = Encoding.UTF8.GetBytes(Json.Write(item));
        File.WriteAllBytes(Path.Combine(unfinished, Meta), meta);
        // The rename is the acknowledgement: before it nothing is queued, after it the write is
        Directory.Move(unfinished, Path.Combine(folder, name));
        var entry = new Entry
        {
            Name = name,
            Size = data.Length + meta.Length,
            Lane = LaneOf(item),
        };
        lock (sync)
        {
            AddWaiting(entry);
            queued++;
            queuedBytes += entry.Size;
        }
        Wake(1);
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

    // One of the senders: takes the next write it may send until there is none
    private async Task Send()
    {
        while (!stop.IsCancellationRequested)
        {
            var next = Take();
            if (next == null)
                await wake.WaitAsync(stop.Token).ContinueWith(_ => { }).ConfigureAwait(false);
            else if (!await Send(next).ConfigureAwait(false))
                // Until the next try, or sooner when a new write or a flush wakes the queue
                await wake.WaitAsync(retryAfter, stop.Token)
                    .ContinueWith(_ => { })
                    .ConfigureAwait(false);
        }
    }

    // By name, so by time, as after a restart. Under sync.
    private void AddWaiting(Entry entry)
    {
        var at = waiting.Count;
        while (at > 0 && string.CompareOrdinal(waiting[at - 1].Name, entry.Name) > 0)
            at--;
        waiting.Insert(at, entry);
    }

    // The oldest write whose lane is free, null when none may go now
    private Entry Take()
    {
        lock (sync)
        {
            // A storage out of reach is tried with one write at a time
            if (down && busy.Count > 0)
                return null;
            for (var at = 0; at < waiting.Count; at++)
            {
                var entry = waiting[at];
                if (sending > 0 && sending + entry.Size > window)
                    return null;
                entry.Lane ??= ReadLane(entry);
                if (!busy.Add(entry.Lane))
                    continue;
                waiting.RemoveAt(at);
                sending += entry.Size;
                entry.SentWith = sending;
                return entry;
            }
            return null;
        }
    }

    // False when the storage is not reachable: the write is back in the queue
    private async Task<bool> Send(Entry entry)
    {
        var dir = new DirectoryInfo(Path.Combine(folder, entry.Name));
        Item item = null;
        try
        {
            byte[] data = null;
            JToken record = null;
            try
            {
                (item, data, record) = ReadQueued(dir);
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                SetAside(entry, $"the write {entry.Name} is not readable", e);
                return true;
            }

            var watch = Stopwatch.StartNew();
            if (record == null)
            {
                // False: the key is taken, by this same write when its answer was lost before
                await inner.Put(item.Key, data, item.Info).ConfigureAwait(false);
                Arrived(entry, watch.Elapsed);
                if (BackupUploaded != null)
                    await BackupUploaded(item.Key).ConfigureAwait(false);
            }
            else
            {
                await inner.PutRecord(item.RecordKind, item.Key, record).ConfigureAwait(false);
                Arrived(entry, watch.Elapsed);
            }
            dir.Delete(true);
            Done(entry, reached: true);
            return true;
        }
        catch (Exception e) when (e is BackupRefusedException || e is ArgumentException)
        {
            SetAside(entry, $"the storage refuses {item?.Key}", e);
            return true;
        }
        catch (Exception e) when (!(e is IOException) && ++entry.Failures >= MaxFailures)
        {
            SetAside(entry, $"{item?.Key} failed {entry.Failures} times", e);
            return true;
        }
        catch (Exception e)
        {
            bool first;
            lock (sync)
            {
                AddWaiting(entry);
                busy.Remove(entry.Lane);
                sending -= entry.Size;
                down = true;
                window = 0;
                fastInARow = 0;
                first = !toldDown;
                toldDown = true;
            }
            // The queue keeps everything and tries again
            if (first)
                log?.Invoke(
                    $"Backup upload queue: the storage is not reachable, {Pending.Count} writes wait on this node's disk",
                    e
                );
            return false;
        }
    }

    // Sets what may be sent at once by the time an upload took
    private void Arrived(Entry entry, TimeSpan took)
    {
        lock (sync)
        {
            if (took.TotalSeconds < answerLimit.TotalSeconds * FastPart)
            {
                fastInARow++;
                if (window > 0 || fastInARow >= FastInARow)
                    window = Math.Min(MaxSending, Math.Max(window, 2 * entry.SentWith));
                return;
            }
            fastInARow = 0;
            if (took.TotalSeconds > answerLimit.TotalSeconds * SlowPart)
                window = Math.Min(window, entry.SentWith / 2);
        }
    }

    // The write has left the queue: sent, when the storage was reached, or set aside
    private void Done(Entry entry, bool reached)
    {
        bool allSent;
        lock (sync)
        {
            busy.Remove(entry.Lane);
            sending -= entry.Size;
            queued--;
            queuedBytes -= entry.Size;
            if (reached)
                down = false;
            allSent = reached && toldDown && queued == 0;
            if (queued == 0)
            {
                toldDown = false;
                // The link may be another one by the next round
                window = FirstSending;
            }
        }
        if (allSent)
            log?.Invoke("Backup upload queue: all sent", null);
        Wake(Senders);
    }

    private void Wake(int senders)
    {
        lock (sync)
        {
            var more = Math.Min(senders, Senders - wake.CurrentCount);
            if (more > 0)
                wake.Release(more);
        }
    }

    // Writes in the same lane go one after the other: the backups of a grid, as the retention keeps the
    // newest by the time they arrive, and the writes of a record
    private static string LaneOf(Item item) =>
        item.Kind == "backup"
            ? item.Key.Substring(0, Math.Max(0, item.Key.LastIndexOf('/')))
            : $"{item.RecordKind}:{item.Key}";

    // Of a write from before the start. One that is not readable has a lane of its own until it is set aside.
    private string ReadLane(Entry entry)
    {
        try
        {
            return LaneOf(ReadItem(Path.Combine(folder, entry.Name)));
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            return entry.Name;
        }
    }

    private static bool IsUnreadable(Exception e) =>
        e is IOException
        || e is InvalidDataException
        || e is UnauthorizedAccessException
        || e is Newtonsoft.Json.JsonException;

    private static Item ReadItem(string dir)
    {
        var item = Json.Read<Item>(File.ReadAllText(Path.Combine(dir, Meta)));
        if (string.IsNullOrEmpty(item?.Key))
            throw new InvalidDataException($"{Meta} is empty");
        return item;
    }

    private static (Item Item, byte[] Data, JToken Record) ReadQueued(DirectoryInfo dir)
    {
        // A host that lost power can leave files that are empty or cut short: they are not synced
        var item = ReadItem(dir.FullName);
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
    private void SetAside(Entry entry, string error, Exception cause)
    {
        var kept = Path.Combine(folder, AsideFolder);
        try
        {
            lock (asideLock)
            {
                Directory.CreateDirectory(kept);
                Directory.Move(Path.Combine(folder, entry.Name), Path.Combine(kept, entry.Name));
                foreach (
                    var old in new DirectoryInfo(kept)
                        .GetDirectories()
                        .OrderByDescending(d => d.Name, StringComparer.Ordinal)
                        .Skip(KeptAside)
                )
                    old.Delete(true);
            }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            // It stays where it is, and this process does not try it again
            log?.Invoke($"Backup upload queue: {entry.Name} can't be moved to {kept}", e);
        }
        log?.Invoke(
            $"Backup upload queue: {error} ({entry.Size >> 10} KiB), set aside in {kept}",
            cause
        );
        Done(entry, reached: false);
    }

    private static bool IsQueued(string name) =>
        name != AsideFolder && !name.StartsWith(Unfinished);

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
