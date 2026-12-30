using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk.Clustering;
using PluginSdk.Storage;
using ServerPlugin;
using VRage.Game;
using Xunit;

namespace GridBackups.Tests;

// SE-2282: the store of a cluster with a storage service, on PluginSdk's SharedStore, and the upload
// queue in front of it. The service here is the SDK's file backend on a shared root, registered as the
// provider a cluster node registers for the real service.
public sealed class SharedStoreTests : IDisposable
{
    private const string PluginId = GridBackupService.PluginId;
    private readonly Rig rig = new();
    private readonly string root;
    private readonly ISharedStoreProvider service;

    public SharedStoreTests()
    {
        PluginCluster.BindOwner(PluginId, typeof(Plugin).Assembly);
        Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", "node-1");
        Environment.SetEnvironmentVariable(PluginStorage.SharedRootVariable, rig.Sub("shared"));
        Environment.SetEnvironmentVariable("CLUSTER_DATA_ROOT", rig.Sub("node-data"));
        root = rig.Sub("shared", "plugins", PluginStorage.FolderName(PluginId), "GridBackups");
        Environment.SetEnvironmentVariable("CLUSTER_STORAGE", "test");
        service = (ISharedStoreProvider)
            Activator.CreateInstance(
                typeof(PluginStorage).Assembly.GetType("PluginSdk.Storage.LocalSharedStore"),
                rig.Sub("shared")
            );
        Assert.True(PluginStorage.RegisterStoreProvider(service));
    }

    public void Dispose()
    {
        (rig.Service.Store as IDisposable)?.Dispose();
        PluginStorage.UnregisterStoreProvider(service);
        Environment.SetEnvironmentVariable("CLUSTER_STORAGE", null);
        Environment.SetEnvironmentVariable("CLUSTER_DATA_ROOT", null);
        rig.Dispose();
    }

    private QueuedGridBackupStore Queue => (QueuedGridBackupStore)rig.Service.Store;

    private IGridBackupStore Shared =>
        (IGridBackupStore)
            typeof(QueuedGridBackupStore)
                .GetField("inner", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(Queue);

    private static BackupInfo Info(long grid, params long[] owners) =>
        new BackupInfo
        {
            GridId = grid,
            Name = "Ship",
            OwnerIdentityIds = owners.ToList(),
            TakenUtc = DateTime.UtcNow,
            Blocks = 8,
        };

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static async Task Until(Func<bool> done, string what)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task SharedStoreAndFileStoreAreTheSameFiles()
    {
        var shared = Shared;
        Assert.True(
            await shared.Put("7/Ship_1/2026_12_05_10_00_00_a.sbc", Bytes("<one/>"), Info(1, 7, 8))
        );
        // A blob over the record limit goes the upload way
        var big = new byte[SharedStore.MaxRecordBytes + 10];
        new Random(1).NextBytes(big);
        Assert.True(await shared.Put("7/Ship_1/2026_12_05_11_00_00_b.sbc", big, Info(1, 7)));
        Assert.False(
            await shared.Put("7/Ship_1/2026_12_05_11_00_00_b.sbc", Bytes("other"), Info(1, 9))
        );

        // The layout of the file backend: backup, side file, owner markers
        Assert.Equal(
            "<one/>",
            File.ReadAllText(Path.Combine(root, "7", "Ship_1", "2026_12_05_10_00_00_a.sbc"))
        );
        Assert.True(File.Exists(Path.Combine(root, "7", "Ship_1", "2026_12_05_10_00_00_a.json")));
        Assert.True(File.Exists(Path.Combine(root, ".owners", "8", "1")));
        Assert.False(
            File.Exists(Path.Combine(root, ".owners", "9", "1")),
            "a refused put writes nothing"
        );

        var files = new FileGridBackupStore(root);
        Assert.True(
            await files.Put("8/Other_2/2026_12_05_12_00_00_c.sbc", Bytes("<two/>"), Info(2, 8))
        );

        foreach (IGridBackupStore store in new[] { shared, files })
        {
            Assert.Equal(new[] { "7", "8" }, (await store.Folders("")).OrderBy(n => n));
            Assert.Equal(new[] { "Ship_1" }, await store.Folders("7"));
            var backups = await store.Backups("7/Ship_1", withInfo: true);
            Assert.Equal(2, backups.Count);
            Assert.Equal("2026_12_05_11_00_00_b.sbc", backups[0].Name);
            Assert.Equal(big.Length, backups[0].Bytes);
            Assert.All(backups, backup => Assert.Equal(1, backup.Info.GridId));
            Assert.Null((await store.Backups("7/Ship_1", withInfo: false))[0].Info);
            Assert.Empty(await store.Backups("7/Nothing_9", withInfo: true));
            Assert.Equal(new long[] { 1, 2 }, (await store.GridsOf(8)).OrderBy(id => id));
            Assert.Empty(await store.GridsOf(99));
            Assert.Equal(big, await store.Get("7/Ship_1/2026_12_05_11_00_00_b.sbc"));
            Assert.Null(await store.Get("7/Ship_1/none.sbc"));
        }

        // After a root listing the folders and backups come from one snapshot of the index for a few
        // seconds: the same answers, without a call per folder
        var walked = new List<string>();
        foreach (string owner in await shared.Folders(""))
        foreach (string grid in await shared.Folders(owner))
            walked.AddRange(
                (await shared.Backups(owner + "/" + grid, withInfo: true)).Select(b =>
                    b.Key + "#" + b.Info.GridId
                )
            );
        Assert.Equal(
            new[]
            {
                "7/Ship_1/2026_12_05_10_00_00_a.sbc#1",
                "7/Ship_1/2026_12_05_11_00_00_b.sbc#1",
                "8/Other_2/2026_12_05_12_00_00_c.sbc#2",
            },
            walked.OrderBy(k => k)
        );
        Assert.Equal(new long[] { 1, 2 }, (await shared.GridsOf(8)).OrderBy(id => id));

        // A fresh listing sees past the snapshot: the retention counts a backup right
        // after it was stored
        Assert.True(
            await shared.Put("8/Other_2/2026_12_05_13_00_00_d.sbc", new byte[] { 1 }, null)
        );
        Assert.Equal(2, (await shared.Backups("8/Other_2", withInfo: false)).Count);
        await shared.Delete("8/Other_2/2026_12_05_13_00_00_d.sbc");
        Assert.Single(await shared.Backups("8/Other_2", withInfo: false));

        // A delete takes the side file and the binary copy an older version's load left
        File.WriteAllText(
            Path.Combine(root, "7", "Ship_1", "2026_12_05_10_00_00_a.sbcB5"),
            "cache"
        );
        await shared.Delete("7/Ship_1/2026_12_05_10_00_00_a.sbc");
        await shared.Delete("7/Ship_1/2026_12_05_10_00_00_a.sbc");
        Assert.Equal(
            new[] { "2026_12_05_11_00_00_b.json", "2026_12_05_11_00_00_b.sbc" },
            Directory
                .GetFiles(Path.Combine(root, "7", "Ship_1"))
                .Select(Path.GetFileName)
                .OrderBy(n => n)
        );
        await Assert.ThrowsAsync<ArgumentException>(() => shared.Get("../escape.sbc"));
    }

    private sealed class Loss
    {
        public long GridId { get; set; }
    }

    [Fact]
    public async Task RecordsAndTheSweep()
    {
        var shared = Shared;
        await shared.Put("7/Ship_1/old.sbc", Bytes("<old/>"), Info(1, 7));
        await shared.Put("7/Ship_1/new.sbc", Bytes("<new/>"), Info(1, 7));
        foreach (int n in new[] { 1, 2, 3 })
            await shared.PutRecord("losses", "loss-" + n, new Loss { GridId = n });
        await shared.PutRecord("restored", "r-1", new Loss { GridId = 9 });
        Assert.Equal(
            new long[] { 1, 2, 3 },
            (await shared.Records<Loss>("losses")).Select(l => l.GridId).OrderBy(id => id)
        );
        Assert.Single(await shared.Records<Loss>("restored"));
        await Assert.ThrowsAsync<ArgumentException>(() => shared.Records<Loss>("other"));

        var past = DateTime.UtcNow.AddDays(-30);
        string grid = Path.Combine(root, "7", "Ship_1");
        File.WriteAllText(Path.Combine(grid, "old.sbcB5"), "cache");
        foreach (string name in new[] { "old.sbc", "old.json", "old.sbcB5" })
            File.SetLastWriteTimeUtc(Path.Combine(grid, name), past);
        File.SetLastWriteTimeUtc(Path.Combine(root, ".losses", "loss-2.json"), past);
        // What a file store's unfinished write may have left is not a backup
        Directory.CreateDirectory(Path.Combine(grid, ".pending"));
        File.WriteAllText(Path.Combine(grid, ".pending", "x.sbc"), "half");
        File.SetLastWriteTimeUtc(Path.Combine(grid, ".pending", "x.sbc"), past);

        Assert.Equal(1, await shared.Sweep(DateTime.UtcNow.AddDays(-10)));
        Assert.Equal(
            new[] { ".pending", "new.json", "new.sbc" },
            Directory.GetFileSystemEntries(grid).Select(Path.GetFileName).OrderBy(n => n)
        );
        Assert.Equal(
            new long[] { 1, 3 },
            (await shared.Records<Loss>("losses")).Select(l => l.GridId).OrderBy(id => id)
        );
        Assert.True(
            File.Exists(Path.Combine(root, ".owners", "7", "1")),
            "the index keeps its markers"
        );
        Assert.Equal(0, await shared.Sweep(DateTime.UtcNow.AddDays(-10)));
    }

    [Fact]
    public async Task TheServicesStoreQueuesAndSends()
    {
        Assert.True(await Queue.Put("7/Ship_1/a.sbc", Bytes("<one/>"), Info(1, 7)));
        await Queue.PutRecord("losses", "loss-1", new Loss { GridId = 1 });
        await Until(() => Queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal("<one/>", File.ReadAllText(Path.Combine(root, "7", "Ship_1", "a.sbc")));
        Assert.Single(await Queue.Records<Loss>("losses"));
        Assert.Empty(Directory.GetDirectories(rig.Sub("node-data", "GridBackupsUploadQueue")));
        Assert.Equal("storage service test, GridBackups", Queue.Location);
    }

    // A store that can be cut off, as the storage service across a region link
    private sealed class Flaky : IGridBackupStore
    {
        public volatile bool Down;
        public string Refused;

        // Answers "invalid" to this key so many times
        public string Invalid;
        public int InvalidTimes;
        public readonly List<string> Puts = new();
        public readonly List<string> Records_ = new();
        public string Location => "flaky";

        private void Reach()
        {
            if (Down)
                throw new IOException("Backup storage failed (write: Unavailable)");
        }

        public Task<bool> Put(string key, byte[] backup, BackupInfo info)
        {
            Reach();
            if (key == Refused)
                throw new BackupRefusedException("Too large for the storage (upload)");
            if (key == Invalid && InvalidTimes-- > 0)
                throw new InvalidOperationException("unknown upload");
            lock (Puts)
            {
                if (Puts.Contains(key))
                    return Task.FromResult(false);
                Puts.Add(key);
            }
            return Task.FromResult(true);
        }

        public Task PutRecord(string kind, string name, object record)
        {
            Reach();
            lock (Puts)
                Records_.Add(kind + "/" + name + "=" + Json.Write(record));
            return Task.CompletedTask;
        }

        public Task<byte[]> Get(string key) => throw new NotSupportedException();

        public Task Delete(string key) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> Folders(string folder) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BackupEntry>> Backups(string folder, bool withInfo) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<(long Owner, long Grid)>> Markers() =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<long>> GridsOf(long identityId) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<T>> Records<T>(string kind)
            where T : class => throw new NotSupportedException();

        public Task<int> Sweep(DateTime cutoff) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AStoppingNodeSendsItsQueueWithoutWaitingForTheNextRetry()
    {
        var inner = new Flaky { Down = true };
        var log = new List<string>();
        // A retry far away: only the flush can send in time
        var queue = new QueuedGridBackupStore(
            inner,
            rig.Sub("stop-queue"),
            () => 1_000_000,
            (line, _) =>
            {
                lock (log)
                    log.Add(line);
            },
            TimeSpan.FromMinutes(5)
        );
        Assert.True(await queue.Put("7/Ship_1/a.sbc", new byte[10], Info(1, 7)));
        await Until(() => log.Any(line => line.Contains("not reachable")), "the queue to notice");

        // Storage still down: the stop gives up after its limit and the write stays on disk
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(queue.Flush(TimeSpan.FromMilliseconds(300)));
        Assert.InRange(watch.ElapsedMilliseconds, 250, 3000);
        Assert.Equal(1, queue.Pending.Count);

        inner.Down = false;
        watch.Restart();
        Assert.True(queue.Flush(TimeSpan.FromSeconds(10)));
        Assert.True(watch.ElapsedMilliseconds < 3000, "the flush tries at once");
        Assert.Equal(new[] { "7/Ship_1/a.sbc" }, inner.Puts);
        queue.Dispose();
    }

    private QueuedGridBackupStore NewQueue(
        IGridBackupStore inner,
        string folder,
        long max,
        List<string> log,
        List<string> uploaded
    )
    {
        var queue = new QueuedGridBackupStore(
            inner,
            folder,
            () => max,
            (line, _) =>
            {
                lock (log)
                    log.Add(line);
            },
            TimeSpan.FromMilliseconds(50)
        );
        queue.BackupUploaded += key =>
        {
            lock (uploaded)
                uploaded.Add(key);
            return Task.CompletedTask;
        };
        return queue;
    }

    [Fact]
    public async Task BackupsTakenWhileTheStorageIsDownSurviveARestartAndArriveInOrder()
    {
        var inner = new Flaky { Down = true };
        var log = new List<string>();
        var uploaded = new List<string>();
        string folder = rig.Sub("queue");
        var payload = new byte[300_000];

        var queue = NewQueue(inner, folder, 1_000_000, log, uploaded);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await queue.Put("7/Ship_1/a.sbc", payload, Info(1, 7)));
        Assert.True(await queue.Put("7/Ship_1/b.sbc", payload, Info(1, 7)));
        await queue.PutRecord("losses", "loss-1", new Loss { GridId = 1 });
        Assert.True(await queue.Put("7/Ship_1/c.sbc", payload, Info(1, 7)));
        Assert.True(watch.ElapsedMilliseconds < 1000, "a put does not wait for the storage");
        // The bound: a fourth backup does not fit, and nothing of it stays behind
        var full = await Assert.ThrowsAsync<IOException>(() =>
            queue.Put("7/Ship_1/d.sbc", payload, Info(1, 7))
        );
        Assert.Contains("queue is full", full.Message);
        Assert.Equal(4, queue.Pending.Count);
        Assert.InRange(queue.Pending.Bytes, 900_000, 1_000_000);
        await Until(() => log.Any(line => line.Contains("not reachable")), "the queue to notice");
        Assert.Empty(inner.Puts);

        // The node stops and starts again: a new queue on the same folder, with a write a stop cut short
        queue.Dispose();
        Directory.CreateDirectory(Path.Combine(folder, ".tmp-half"));
        File.WriteAllText(Path.Combine(folder, ".tmp-half", "data.bin"), "half");
        queue = NewQueue(inner, folder, 1_000_000, log, uploaded);
        Assert.Equal(4, queue.Pending.Count);
        Assert.False(Directory.Exists(Path.Combine(folder, ".tmp-half")));
        Assert.Contains(log, line => line.Contains("4 left from before"));

        // The link is back, after the restarted queue has found it down too
        await Until(
            () => log.Count(line => line.Contains("not reachable")) == 2,
            "the second notice"
        );
        inner.Down = false;
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal(new[] { "7/Ship_1/a.sbc", "7/Ship_1/b.sbc", "7/Ship_1/c.sbc" }, inner.Puts);
        Assert.Equal(new[] { "7/Ship_1/a.sbc", "7/Ship_1/b.sbc", "7/Ship_1/c.sbc" }, uploaded);
        Assert.Equal(new[] { "losses/loss-1={\"gridId\":1}" }, inner.Records_);
        Assert.Equal(0, queue.Pending.Bytes);
        Assert.Empty(Directory.GetDirectories(folder));
        // Said once by each start of the node, not once per try
        Assert.Equal(2, log.Count(line => line.Contains("not reachable")));
        Assert.Contains(log, line => line.Contains("all sent"));

        // A backup whose upload had landed before its answer was lost is sent again and is not an error
        Assert.True(await queue.Put("7/Ship_1/a.sbc", payload, Info(1, 7)));
        await Until(() => queue.Pending.Count == 0, "the repeat to drain");
        Assert.Equal(3, inner.Puts.Count);
        queue.Dispose();
    }

    [Fact]
    public async Task ARefusedBackupIsSetAsideAndTheOnesBehindItArrive()
    {
        var inner = new Flaky { Refused = "7/Ship_1/a.sbc" };
        var log = new List<string>();
        var uploaded = new List<string>();
        string folder = rig.Sub("refused-queue");
        var queue = NewQueue(inner, folder, 1_000_000, log, uploaded);
        Assert.True(await queue.Put("7/Ship_1/a.sbc", new byte[2048], Info(1, 7)));
        Assert.True(await queue.Put("7/Ship_2/b.sbc", new byte[10], Info(2, 7)));
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal(new[] { "7/Ship_2/b.sbc" }, inner.Puts);
        Assert.Equal(new[] { "7/Ship_2/b.sbc" }, uploaded);
        Assert.Equal(0, queue.Pending.Bytes);
        Assert.Single(Directory.GetDirectories(Path.Combine(folder, "set-aside")));
        Assert.Contains(log, line => line.Contains("refuses 7/Ship_1/a.sbc (2 KiB)"));
        Assert.DoesNotContain(log, line => line.Contains("not reachable"));
        queue.Dispose();
    }

    // A store a round trip away, with what was in flight at once
    private sealed class Far : IGridBackupStore
    {
        public volatile bool Down;
        public int Now;
        public int Most;
        public int MostWhileDown;
        public long BytesNow;
        public long MostBytes;
        public int LostAnswers;
        public readonly List<string> Arrived = new();
        public readonly HashSet<string> FoldersNow = new();
        public string Overlap;

        public string Location => "far";

        public async Task<bool> Put(string key, byte[] backup, BackupInfo info)
        {
            var folder = key.Substring(0, key.LastIndexOf('/'));
            var cut = Down;
            lock (Arrived)
            {
                if (!FoldersNow.Add(folder))
                    Overlap ??= folder;
                Most = Math.Max(Most, ++Now);
                if (cut)
                    MostWhileDown = Math.Max(MostWhileDown, Now);
                MostBytes = Math.Max(MostBytes, BytesNow += backup.Length);
            }
            await Task.Delay(50);
            lock (Arrived)
            {
                Now--;
                BytesNow -= backup.Length;
                FoldersNow.Remove(folder);
                if (cut)
                    throw new IOException("Backup storage failed (write: Unavailable)");
                var taken = Arrived.Contains(key);
                if (!taken)
                    Arrived.Add(key);
                if (Down)
                {
                    // It has landed, but the link is gone before the answer
                    LostAnswers++;
                    throw new IOException("Backup storage failed (write: Timeout)");
                }
                return !taken;
            }
        }

        public Task PutRecord(string kind, string name, object record) => Task.CompletedTask;

        public Task<byte[]> Get(string key) => throw new NotSupportedException();

        public Task Delete(string key) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> Folders(string folder) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BackupEntry>> Backups(string folder, bool withInfo) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<(long Owner, long Grid)>> Markers() =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<long>> GridsOf(long identityId) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<T>> Records<T>(string kind)
            where T : class => throw new NotSupportedException();

        public Task<int> Sweep(DateTime cutoff) => throw new NotSupportedException();
    }

    // One link of a given speed that all calls share, first in first out, in a tenth of the real time:
    // the storage answers after 22 ms, and what takes over 500 ms has timed out, but still lands
    private sealed class SlowLink(double bytesPerSecond) : IGridBackupStore
    {
        private readonly System.Diagnostics.Stopwatch watch =
            System.Diagnostics.Stopwatch.StartNew();
        private double free;
        public double Rate = bytesPerSecond;
        public int Timeouts;
        public int Now;
        public int Most;
        public readonly HashSet<string> Landed = new();

        public string Location => "slow";

        public async Task<bool> Put(string key, byte[] backup, BackupInfo info)
        {
            double took;
            bool first;
            lock (Landed)
            {
                Most = Math.Max(Most, ++Now);
                var now = watch.Elapsed.TotalSeconds;
                free = Math.Max(now, free) + backup.Length / Rate;
                took = free - now + 0.022;
                first = Landed.Add(key);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(took, 0.5)));
            lock (Landed)
            {
                Now--;
                if (took <= 0.5)
                    return first;
                Timeouts++;
            }
            throw new IOException("Backup storage failed (write: Timeout)");
        }

        public Task PutRecord(string kind, string name, object record) => Task.CompletedTask;

        public Task<byte[]> Get(string key) => throw new NotSupportedException();

        public Task Delete(string key) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> Folders(string folder) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BackupEntry>> Backups(string folder, bool withInfo) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<(long Owner, long Grid)>> Markers() =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<long>> GridsOf(long identityId) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<T>> Records<T>(string kind)
            where T : class => throw new NotSupportedException();

        public Task<int> Sweep(DateTime cutoff) => throw new NotSupportedException();
    }

    // Small backups first, which must not open the way for a burst of large ones
    [Theory]
    [InlineData(3, 1, 1)]
    [InlineData(100, 4, 8)]
    public async Task ASlowLinkIsSentNoMoreThanItCanAnswerInTime(int mbit, int least, int most)
    {
        var link = new SlowLink(mbit * 1e6 / 8 * 10);
        var queue = new QueuedGridBackupStore(
            link,
            rig.Sub("slow-queue"),
            () => 500_000_000,
            (_, _) => { },
            TimeSpan.FromSeconds(1.5),
            TimeSpan.FromSeconds(0.5)
        );
        for (var n = 0; n < 40; n++)
            await queue.Put($"7/Ship_{n}/a.sbc", new byte[2_500], Info(n, 7));
        for (var n = 0; n < 12; n++)
            await queue.Put($"7/Large_{n}/a.sbc", new byte[900_000], Info(100 + n, 7));
        await Until(() => link.Landed.Count >= 42, "the first large ones");
        lock (link.Landed)
            link.Most = 0;
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal(0, link.Timeouts);
        Assert.Equal(52, link.Landed.Count);
        Assert.InRange(link.Most, least, most);
        queue.Dispose();
    }

    [Fact]
    public async Task ALinkThatSlowsDownIsSentOneAtATimeAfterATimeout()
    {
        var link = new SlowLink(100e6 / 8 * 10);
        var queue = new QueuedGridBackupStore(
            link,
            rig.Sub("slower-queue"),
            () => 500_000_000,
            (_, _) => { },
            TimeSpan.FromSeconds(1.5),
            TimeSpan.FromSeconds(0.5)
        );
        for (var n = 0; n < 30; n++)
            await queue.Put($"7/Large_{n}/a.sbc", new byte[900_000], Info(100 + n, 7));
        await Until(() => link.Landed.Count >= 12, "the fast part");
        lock (link.Landed)
            link.Rate = 3e6 / 8 * 10;
        await Until(() => link.Timeouts > 0 && link.Now == 0, "the timeouts");
        var burst = link.Timeouts;
        Assert.InRange(burst, 1, 8);
        lock (link.Landed)
            link.Most = 0;
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal(burst, link.Timeouts);
        Assert.Equal(1, link.Most);
        Assert.Equal(30, link.Landed.Count);
        queue.Dispose();
    }

    private static async Task<List<string>> PutRound(
        QueuedGridBackupStore queue,
        int ships,
        int bytes
    )
    {
        var keys = new List<string>();
        foreach (var file in new[] { "daily", "one", "two" })
            for (var n = 0; n < ships; n++)
            {
                keys.Add($"7/Ship_{n}/{file}.sbc");
                Assert.True(await queue.Put(keys[^1], new byte[bytes], Info(n, 7)));
            }
        return keys;
    }

    private static void SameFilesInOrderPerShip(List<string> put, List<string> arrived)
    {
        Assert.Equal(put.OrderBy(key => key), arrived.OrderBy(key => key));
        foreach (var ship in put.GroupBy(key => key.Split('/')[1]))
            Assert.Equal(ship, arrived.Where(key => key.Split('/')[1] == ship.Key));
    }

    [Fact]
    public async Task AFewUploadsGoAtOnceAndThoseOfAShipInOrder()
    {
        var far = new Far();
        var queue = NewQueue(far, rig.Sub("far-queue"), 100_000_000, new(), new());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var put = await PutRound(queue, 40, 10);
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        // One after the other takes 120 x 50 ms
        Assert.InRange(watch.ElapsedMilliseconds, 0, 3000);
        Assert.Equal(8, far.Most);
        Assert.Null(far.Overlap);
        SameFilesInOrderPerShip(put, far.Arrived);
        Assert.Equal(0, queue.Pending.Bytes);
        queue.Dispose();
    }

    [Theory]
    [InlineData(1_000_000, 4_000_000)]
    [InlineData(6_000_000, 6_000_000)]
    public async Task UploadsAtOnceAreBoundInBytes(int bytes, int most)
    {
        var far = new Far();
        var queue = NewQueue(far, rig.Sub("large-queue"), 500_000_000, new(), new());
        await PutRound(queue, 8, bytes);
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        Assert.InRange(far.MostBytes, bytes, most);
        Assert.Equal(24, far.Arrived.Count);
        queue.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACutLinkLeavesTheSameFilesInTheSameOrder(bool restart)
    {
        var far = new Far();
        var log = new List<string>();
        var folder = rig.Sub("cut-queue");
        var queue = NewQueue(far, folder, 100_000_000, log, new());
        var put = await PutRound(queue, 40, 10);
        await Until(() => far.Arrived.Count >= 20, "the first uploads");
        far.Down = true;
        await Until(() => far.Now == 0 && log.Count > 0, "the queue to notice");
        await Task.Delay(300);
        Assert.InRange(far.LostAnswers, 1, 8);
        var waiting = queue.Pending.Count;
        Assert.InRange(waiting, 1, 119);
        if (restart)
        {
            queue.Dispose();
            await Task.Delay(200);
            queue = NewQueue(far, folder, 100_000_000, log, new());
            Assert.Equal(waiting, queue.Pending.Count);
            await Task.Delay(200);
        }
        // Only the first tries of a cut or a start go together, then one at a time
        lock (far.Arrived)
            far.MostWhileDown = 0;
        await Task.Delay(400);
        Assert.Equal(1, far.MostWhileDown);

        far.Down = false;
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        SameFilesInOrderPerShip(put, far.Arrived);
        Assert.Null(far.Overlap);
        Assert.Equal(0, queue.Pending.Bytes);
        Assert.Empty(Directory.GetDirectories(folder));
        Assert.Equal(restart ? 2 : 1, log.Count(line => line.Contains("not reachable")));
        await Until(() => log.Any(line => line.Contains("all sent")), "the notice");
        queue.Dispose();
    }

    [Theory]
    [InlineData("7/.~Ship_1/a.sbc")]
    [InlineData(".~Bob_7/Ship_1/a.sbc")]
    public async Task ANameTheStorageRefusesDoesNotBlockTheQueue(string refused)
    {
        Assert.True(await Queue.Put(refused, Bytes("x"), Info(1, 7)));
        for (var n = 2; n < 5; n++)
            Assert.True(await Queue.Put($"7/Ship_{n}/a.sbc", Bytes("x"), Info(n, 7)));
        await Until(() => Queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal(
            new[] { "Ship_2", "Ship_3", "Ship_4" },
            (await Queue.Folders("7")).OrderBy(name => name)
        );
        Assert.Single(Directory.GetDirectories(Path.Combine(Queue.Folder, "set-aside")));
    }

    [Theory]
    [InlineData(".~Ship")]
    [InlineData(".Ship")]
    public async Task AShipWhoseNameStartsWithADotIsStoredListedAndSwept(string name)
    {
        var folder = (string)Rig.Call(typeof(GridBackupService), "GridFolderName", name, 1L);
        Assert.True(await Queue.Put($"7/{folder}/a.sbc", Bytes("x"), Info(1, 7)));
        await Until(() => Queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal(new[] { folder }, await Queue.Folders("7"));
        Assert.Single(await Queue.Backups("7/" + folder, false));
        Assert.Equal(1, await Queue.Sweep(DateTime.UtcNow.AddDays(1)));
    }

    [Theory]
    [InlineData("item.json", 0)]
    [InlineData("item.json", 20)]
    [InlineData("data.bin", 0)]
    [InlineData("data.bin", 20)]
    [InlineData("item.json", -1)]
    [InlineData("data.bin", -1)]
    public async Task AQueueFileAPowerLossBrokeDoesNotBlockTheQueue(string file, int length)
    {
        var inner = new Flaky { Down = true };
        var log = new List<string>();
        var uploaded = new List<string>();
        string folder = rig.Sub("broken-queue");
        var queue = NewQueue(inner, folder, 1_000_000, log, uploaded);
        Assert.True(await queue.Put("7/Ship_1/a.sbc", new byte[2048], Info(1, 7)));
        Assert.True(await queue.Put("7/Ship_2/b.sbc", new byte[10], Info(2, 7)));
        queue.Dispose();
        await Task.Delay(200);
        var first = Directory
            .GetDirectories(folder)
            .OrderBy(d => d, StringComparer.Ordinal)
            .First();
        if (length < 0)
            File.Delete(Path.Combine(first, file));
        else
            using (var stream = File.OpenWrite(Path.Combine(first, file)))
                stream.SetLength(length);

        inner.Down = false;
        queue = NewQueue(inner, folder, 1_000_000, log, uploaded);
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal(new[] { "7/Ship_2/b.sbc" }, inner.Puts);
        Assert.Equal(0, queue.Pending.Bytes);
        var aside = Path.Combine(folder, "set-aside", Path.GetFileName(first));
        Assert.True(Directory.Exists(aside));
        Assert.Contains(log, line => line.Contains("not readable") && line.Contains("set-aside"));
        queue.Dispose();

        // What was set aside is not queued again at the next start
        queue = NewQueue(inner, folder, 1_000_000, log, uploaded);
        Assert.Equal(0, queue.Pending.Count);
        Assert.True(Directory.Exists(aside));
        queue.Dispose();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(100, false)]
    public async Task AnUploadTheServiceLostIsSentAgainButNotForever(int times, bool arrives)
    {
        var inner = new Flaky { Invalid = "7/Ship_1/a.sbc", InvalidTimes = times };
        var log = new List<string>();
        var uploaded = new List<string>();
        var queue = NewQueue(inner, rig.Sub("lost-upload"), 1_000_000, log, uploaded);
        Assert.True(await queue.Put("7/Ship_1/a.sbc", new byte[10], Info(1, 7)));
        Assert.True(await queue.Put("7/Ship_2/b.sbc", new byte[10], Info(2, 7)));
        await Until(() => queue.Pending.Count == 0, "the queue to drain");
        Assert.Equal(
            arrives ? new[] { "7/Ship_1/a.sbc", "7/Ship_2/b.sbc" } : new[] { "7/Ship_2/b.sbc" },
            inner.Puts.OrderBy(key => key)
        );
        Assert.Equal(!arrives, log.Any(line => line.Contains("failed 3 times")));
        queue.Dispose();
    }

    [Fact]
    public async Task OnlyTheNewestWritesSetAsideAreKept()
    {
        for (var n = 0; n < 8; n++)
            Assert.True(await Queue.Put($"7/.~Ship_{n}/a.sbc", Bytes("x"), Info(n, 7)));
        await Until(() => Queue.Pending.Count == 0, "the queue to drain");
        var aside = Path.Combine(Queue.Folder, "set-aside");
        await Until(() => Directory.GetDirectories(aside).Length == 5, "the old ones to go");
        Assert.Contains(
            Directory.GetFiles(aside, "item.json", SearchOption.AllDirectories),
            file => File.ReadAllText(file).Contains(".~Ship_7/")
        );
    }

    [Fact]
    public async Task AStopWaitsForBackupsThatHaveNoSlotYet()
    {
        var slots = (SemaphoreSlim)
            typeof(GridBackupService)
                .GetField("backupSlots", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(rig.Service);
        while (slots.CurrentCount > 0)
            await slots.WaitAsync();
        var reason = Enum.ToObject(
            typeof(GridBackupService).GetNestedType("BackupReason", BindingFlags.NonPublic),
            3
        );
        for (var n = 1; n <= 10; n++)
            Assert.True(
                (bool)
                    rig.Call(
                        "BackupLater",
                        7L,
                        new List<MyObjectBuilder_CubeGrid>
                        {
                            new() { EntityId = n, DisplayName = ".~Ship" },
                        },
                        reason,
                        false
                    )
            );
        int Running() =>
            (int)
                typeof(GridBackupService)
                    .GetField("runningBackups", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(rig.Service);
        Assert.Equal(10, Running());
        var free = Task.Run(async () =>
        {
            await Task.Delay(300);
            slots.Release(4);
        });
        // The game's serializer doesn't work here, so that they are written is for a cluster test
        rig.Service.Stop();
        Assert.Equal(0, Running());
        await free;
    }

    [Fact]
    public async Task NamesTheStorageCannotWriteAreRefusedForGood()
    {
        var info = Info(1, 7);
        // 90 CJK characters are 270 bytes, a file name holds 255
        await Assert.ThrowsAsync<BackupRefusedException>(() =>
            Shared.Put($"7/{new string('\u8239', 90)}_1/a.sbc", Bytes("x"), info)
        );
        // Every name fits, the whole key with the plugin's folder is over 512 bytes
        await Assert.ThrowsAsync<BackupRefusedException>(() =>
            Shared.Put($"{new string('p', 220)}/{new string('g', 220)}/a.sbc", Bytes("x"), info)
        );
        await Assert.ThrowsAsync<BackupRefusedException>(() =>
            Shared.Put("7/.~Ship_1/a.sbc", Bytes("x"), info)
        );
        Assert.True(await Shared.Put($"7/{new string('\u8239', 60)}_1/a.sbc", Bytes("x"), info));
    }

    // The service, with the prefixes it was asked to list
    public class Listings : DispatchProxy
    {
        public ISharedStoreProvider Inner;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Asked = new();

        protected override object Invoke(MethodInfo method, object[] args)
        {
            var answer = method.Invoke(Inner, args);
            if (method.Name == nameof(ISharedStoreProvider.ListAsync))
            {
                Asked.Enqueue((string)args[0]);
                return Late((Task<StoreListing>)answer);
            }
            return answer is Task<StoreResult> result ? Late(result) : answer;
        }

        // The round trip to a storage far away
        public TimeSpan RoundTrip;

        private async Task<T> Late<T>(Task<T> answer)
        {
            await Task.Delay(RoundTrip);
            return await answer;
        }
    }

    [Fact]
    public async Task ARoundOfBackupsListsOnlyTheShipsOwnFolders()
    {
        var shared = Shared;
        for (var n = 0; n < 40; n++)
            Assert.True(await shared.Put($"7/Ship_{n}/a.sbc", Bytes("x"), Info(n, 7)));

        var proxy = DispatchProxy.Create<ISharedStoreProvider, Listings>();
        var listings = (Listings)(object)proxy;
        listings.Inner = service;
        PluginStorage.UnregisterStoreProvider(service);
        Assert.True(PluginStorage.RegisterStoreProvider(proxy));
        try
        {
            // What a backup and its retention ask, 40 ships at the same moment
            await Task.WhenAll(
                Enumerable
                    .Range(0, 40)
                    .Select(n =>
                        Task.Run(async () =>
                        {
                            var folder = $"7/Ship_{n}";
                            Assert.Single(await shared.Backups(folder, false));
                            Assert.True(
                                await shared.Put(folder + "/b.sbc", Bytes("x"), Info(n, 7))
                            );
                            Assert.Equal(2, (await shared.Backups(folder, false)).Count);
                        })
                    )
            );
            Assert.Equal(80, listings.Asked.Count);
            Assert.All(listings.Asked, prefix => Assert.Contains("/7/Ship_", prefix));
        }
        finally
        {
            PluginStorage.UnregisterStoreProvider(proxy);
            PluginStorage.RegisterStoreProvider(service);
        }
    }

    private static string[] Shown(IEnumerable<BackupGridEntry> grids) =>
        grids.Select(grid => $"{grid.OwnerIdentityId}:{grid.Folder}").ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AListHasOnlyShipsWithABackupTheOwnerIsIn(bool files)
    {
        var shared = Shared;
        var service = rig.Service;
        if (files)
        {
            Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", null);
            Environment.SetEnvironmentVariable("CLUSTER_STORAGE", null);
            service = new GridBackupService(rig.Plugin);
            Assert.IsType<FileGridBackupStore>(service.Store);
        }
        var store = files ? service.Store : shared;

        await store.Put("7/Own_1/a.sbc", Bytes("x"), Info(1, 7));
        await store.Put("77/Neighbor_2/a.sbc", Bytes("x"), Info(2, 77));
        await store.Put("8/Shared_3/a.sbc", Bytes("x"), Info(3, 8, 7));
        // 7 owned this one once. Its backups from then are gone, the marker is not
        await store.Put("8/Sold_4/old.sbc", Bytes("x"), Info(4, 8, 7));
        await store.Put("8/Sold_4/new.sbc", Bytes("x"), Info(4, 8));
        await store.Delete("8/Sold_4/old.sbc");
        Assert.Contains(4, await store.GridsOf(7));
        // Renamed, both folders are its own
        await store.Put("7/Renamed_1/a.sbc", Bytes("x"), Info(1, 7));
        // First 7's, later shared: an old folder of its own and a newer one under 8
        await store.Put("7/Moved_6/a.sbc", Bytes("x"), Info(6, 7));
        await store.Put("8/Moved_6/b.sbc", Bytes("x"), Info(6, 8, 7));
        // The folder of an owner this server doesn't know
        await store.Put("999/Wreck_5/a.sbc", Bytes("x"), Info(5, 999, 8));

        Assert.Equal(
            new[] { "7:7/Moved_6", "7:8/Moved_6", "7:7/Own_1", "7:7/Renamed_1", "7:8/Shared_3" },
            Shown(service.ListBackedUpGrids(new long[] { 7 }))
        );
        Assert.Equal(
            new[] { "77:77/Neighbor_2" },
            Shown(service.ListBackedUpGrids(new long[] { 77 }))
        );
        Assert.Equal(
            new[] { "8:8/Moved_6", "8:8/Shared_3", "8:8/Sold_4", "8:999/Wreck_5" },
            Shown(service.ListBackedUpGrids(new long[] { 8 }))
        );
        Assert.Empty(service.ListBackupFiles(new long[] { 7 }, "Sold"));
        Assert.Single(service.ListBackupFiles(new long[] { 7 }, "Shared"));

        // Every ship once, under the owner its folder names
        var everyone = new long[] { 7, 8, 77 };
        Assert.Equal(
            new[]
            {
                "77:77/Neighbor_2",
                "7:7/Moved_6",
                "7:7/Own_1",
                "7:7/Renamed_1",
                "8:8/Moved_6",
                "8:8/Shared_3",
                "8:8/Sold_4",
                "8:999/Wreck_5",
            },
            Shown(service.FindBackedUpGrids(everyone, "*")).OrderBy(x => x, StringComparer.Ordinal)
        );
        Assert.Equal(new[] { "8:8/Sold_4" }, Shown(service.FindBackedUpGrids(everyone, "sold")));
        Assert.Empty(service.FindBackedUpGrids(new long[] { 7 }, "4"));

        // An owner folder that is new since the last command, and one that is gone
        await store.Put("5/New_7/a.sbc", Bytes("x"), Info(7, 5));
        await store.Delete("77/Neighbor_2/a.sbc");
        Assert.Equal(
            new[] { "5:5/New_7" },
            Shown(service.FindBackedUpGrids(new long[] { 5, 77 }, "*"))
        );
    }

    [Fact]
    public async Task ListAndFindTakeAFewRoundTripsHoweverManyShipsThereAre()
    {
        var shared = Shared;
        for (var owner = 1; owner <= 200; owner++)
        for (var ship = 1; ship <= 5; ship++)
        {
            var id = owner * 100 + ship;
            await shared.Put($"{owner}/Ship_{id}/a.sbc", Bytes("x"), Info(id, owner));
        }
        await shared.Put("2/Shared_9999/a.sbc", Bytes("x"), Info(9999, 2, 1));

        var proxy = DispatchProxy.Create<ISharedStoreProvider, Listings>();
        var listings = (Listings)(object)proxy;
        listings.Inner = service;
        listings.RoundTrip = TimeSpan.FromMilliseconds(220);
        PluginStorage.UnregisterStoreProvider(service);
        Assert.True(PluginStorage.RegisterStoreProvider(proxy));
        try
        {
            var owners = Enumerable.Range(1, 200).Select(id => (long)id).ToList();
            // One after the other these would be more than 200 round trips, 44 s
            var limit = TimeSpan.FromSeconds(2);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(6, rig.Service.ListBackedUpGrids(new long[] { 1 }).Count);
            Assert.InRange(watch.Elapsed, TimeSpan.Zero, limit);
            watch.Restart();
            Assert.Single(rig.Service.FindBackedUpGrids(owners, "10003"));
            Assert.InRange(watch.Elapsed, TimeSpan.Zero, limit);
        }
        finally
        {
            PluginStorage.UnregisterStoreProvider(proxy);
            PluginStorage.RegisterStoreProvider(service);
        }
    }
}
