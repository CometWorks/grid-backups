using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk;
using PluginSdk.Clustering;
using PluginSdk.Storage;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Game;
using VRage.Groups;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Utils;

namespace ServerPlugin;

public sealed partial class GridBackupService
{
    private const string DailyPrefix = "daily";
    public const string PluginId = "9AC2F6A8-B8A7-4250-8814-BADE62C5CF3C";
    private readonly Plugin plugin;
    private readonly object stateLock = new object();
    private readonly ConcurrentDictionary<string, object> gridLocks =
        new ConcurrentDictionary<string, object>();
    private readonly ConcurrentDictionary<long, byte> queuedGrids =
        new ConcurrentDictionary<long, byte>();
    private readonly Dictionary<long, GridState> states = new Dictionary<long, GridState>();

    // Daily backups this process has written, by key
    private readonly ConcurrentDictionary<string, byte> dailies =
        new ConcurrentDictionary<string, byte>();

    // Backups serialized and stored at once. A scan can find hundreds of grids due; without a limit each
    // takes a pool thread and asks the storage at the same moment (SE-3047).
    private const int ParallelBackups = 4;
    private readonly SemaphoreSlim backupSlots = new SemaphoreSlim(ParallelBackups);
    private DateTime nextScanUtc = DateTime.MinValue;
    private int runningBackups;
    private DateTime lastCleanupUtc = DateTime.MinValue;
    private bool unloadHooked;

    public GridBackupService(Plugin plugin)
    {
        this.plugin = plugin;
    }

    private GridBackupsConfig Config => plugin.Config;

    // The backup root as a folder, by folder name: resolved, and made, once. A plain server's store is
    // there. In a cluster it is in the shared directory, which only the hosts of that directory have;
    // the cluster's store does not go through it.
    private readonly object rootLock = new object();
    private (string Folder, bool Quasar, string Path) root;

    // A plain server's folder keeps a leading dot, or its backups would seem gone; the storage service
    // does not take one
    private string BackupFolder =>
        PluginCluster.IsClusterProcess && StorageService != null
            ? SanitizeSegment(Config.BackupFolderName, "GridBackups")
            : SafeFileName(Config.BackupFolderName, "GridBackups");

    public string BackupRoot
    {
        get
        {
            var folder = BackupFolder;
            lock (rootLock)
            {
                var quasar = Config.UseQuasarConfigFolder;
                if (root.Folder == folder && root.Quasar == quasar && root.Path != null)
                    return root.Path;
                var parent =
                    PluginCluster.IsClusterProcess ? PluginStorage.GetSharedDirectory(PluginId)
                    : quasar ? ResolveQuasarConfigRoot()
                    : MyFileSystem.UserDataPath;
                var path = Path.Combine(parent, folder);
                Directory.CreateDirectory(path);
                root = (folder, quasar, path);
                return path;
            }
        }
    }

    /// <summary>
    /// Whether a cluster process has somewhere to keep backups: the cluster's storage service or a
    /// shared directory. Without either the plugin stays off rather than keep backups only this node sees.
    /// </summary>
    public static bool ClusterStorageConfigured =>
        PluginStorage.Root != null || StorageService != null;

    /// <summary>
    /// The address of the cluster's storage service, null without one. The service is reached through
    /// the Plugin SDK's shared store (contract 1.2); a cluster without it keeps the shared directory.
    /// </summary>
    public static string StorageService
    {
        get
        {
            var service = Environment.GetEnvironmentVariable("CLUSTER_STORAGE");
            return string.IsNullOrWhiteSpace(service) ? null : service;
        }
    }

    private IGridBackupStore store;
    private string storeFolder;

    /// <summary>
    /// The store: a plain server's folder, a cluster's shared directory, or with the cluster's storage
    /// service the shared store behind an upload queue on this node's disk (SE-2282). Making it touches
    /// no network and, with the service, no shared storage.
    /// </summary>
    public IGridBackupStore Store
    {
        get
        {
            var service = PluginCluster.IsClusterProcess ? StorageService : null;
            if (service == null)
            {
                var path = BackupRoot;
                lock (rootLock)
                {
                    if (store?.Location != path)
                        store = new FileGridBackupStore(path);
                    return store;
                }
            }

#if PLUGIN_SDK_1_2
            var folder = BackupFolder;
            lock (rootLock)
            {
                if (store != null && storeFolder == folder)
                    return store;
                (store as IDisposable)?.Dispose();
                var shared = new SharedGridBackupStore(
                    PluginStorage.GetSharedStore(PluginId),
                    folder,
                    $"storage service {service}, {folder}"
                );
                var queue = new QueuedGridBackupStore(
                    shared,
                    Path.Combine(
                        Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT")
                            ?? MyFileSystem.UserDataPath,
                        "GridBackupsUploadQueue"
                    ),
                    () => (long)Config.UploadQueueMegabytes << 20,
                    (line, error) =>
                    {
                        if (error == null)
                            plugin.Log.Info(line);
                        else
                            plugin.Log.Warning(line, new { error = error.Message });
                    }
                );
                // Retention of the grid's folder once its new backup is there
                queue.BackupUploaded += async key =>
                {
                    try
                    {
                        await CleanUpDirectory(shared, key.Substring(0, key.LastIndexOf('/')))
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        plugin.Log.Warning(
                            "Backup retention failed",
                            new { key, error = ex.Message }
                        );
                    }
                };
                storeFolder = folder;
                return store = queue;
            }
#else
            throw new InvalidOperationException(
                "This cluster has a storage service, which Grid Backups reaches through Plugin SDK contract 1.2: update Magnetar to 2.4.3.13 or later."
            );
#endif
        }
    }

    // Blocks a worker on a store call; never called on the game thread
    internal static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    internal static void Wait(Task task) => task.GetAwaiter().GetResult();

    // The process that deletes backups past DeleteBackupsOlderThanDays. In a cluster with a Gateway
    // that is the World Authority alone, which runs next to the shared storage, rather than every node
    // walking every backup of the cluster each hour. Nodes that only share a storage root have no
    // World Authority, so each of them sweeps, as before.
    private static readonly Lazy<bool> Sweeper = new Lazy<bool>(SweepsHere);

    internal static bool SweepsHere() =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY"))
        || string.Equals(
            Environment.GetEnvironmentVariable("CLUSTER_NODE_ROLE"),
            "WA",
            StringComparison.OrdinalIgnoreCase
        );

    private int sweeping;

    public void Update()
    {
        if (!Config.Enabled || MySession.Static == null)
            return;

        if (!unloadHooked)
        {
            unloadHooked = true;
            MySession.OnUnloading += Stop;
            ServerControl.Terminating += _ => Stop();
        }

        var now = DateTime.UtcNow;
        if (
            (now - lastCleanupUtc).TotalHours >= 1
            && Sweeper.Value
            && Interlocked.CompareExchange(ref sweeping, 1, 0) == 0
        )
            Task.Run(() =>
            {
                try
                {
                    CleanupOldBackupsIfDue();
                }
                catch (Exception ex)
                {
                    plugin.Log.Error("Deleting old backups failed", ex);
                }
                finally
                {
                    Volatile.Write(ref sweeping, 0);
                }
            });

        if (now < nextScanUtc)
            return;

        nextScanUtc = now.AddSeconds(Math.Max(1, Config.ScanIntervalSeconds));
        // A node that starts takes no backups yet, but notes what it loses
        if (NodeHold(now) is null or NodeStarting)
            ScanAndQueue(now);
    }

    public bool StartManualBackup()
    {
        var now = DateTime.UtcNow;
        if (MySession.Static == null || NodeHold(now) != null)
            return false;

        foreach (var group in EnumerateBackupGroups())
            if (GridHold(group.PrimaryEntityId, now) == null)
                QueueBackup(group, BackupReason.Manual, force: true);

        return true;
    }

    public bool BackupBeforeConcealment(
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        long ownerIdentity
    )
    {
        if (
            grids == null
            || grids.Count == 0
            || !AcceptsBeforeConcealment(ownerIdentity, grids.Sum(g => g.CubeBlocks?.Count ?? 0))
            || HoldNow(grids.OrderByDescending(g => g.CubeBlocks?.Count ?? 0).First().EntityId)
        )
            return false;

        return BackupLater(
            ownerIdentity,
            grids,
            BackupReason.BeforeConcealment,
            respectMinDelay: true
        );
    }

    // The hooks' backups: the caller, which can be the game thread, has built the object builders;
    // serializing and storing them is a worker's. True when the backup was taken on.
    private bool BackupLater(
        long ownerIdentity,
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        BackupReason reason,
        bool respectMinDelay
    )
    {
        var primary = grids.OrderByDescending(g => g.CubeBlocks?.Count ?? 0).First().EntityId;
        if (respectMinDelay && !MinDelayElapsed(primary))
            return false;
        // A caller that asks regardless of the time since the last backup gets every backup it asks for
        if (respectMinDelay && !queuedGrids.TryAdd(primary, 0))
            return false;
        Interlocked.Increment(ref runningBackups);
        Task.Run(async () =>
        {
            await backupSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                BackupBuilders(ownerIdentity, grids, reason, respectMinDelay);
            }
            finally
            {
                backupSlots.Release();
                if (respectMinDelay)
                    queuedGrids.TryRemove(primary, out _);
                Interlocked.Decrement(ref runningBackups);
            }
        });
        return true;
    }

    // Cheap enough for the update thread: no object builders. Answers whether
    // BackupBeforeConcealment would back up this grid group now, so the caller
    // builds the object builders only for a backup that gets written.
    public bool WouldBackupBeforeConcealment(IReadOnlyList<MyCubeGrid> grids)
    {
        var biggest = grids?.OrderByDescending(g => g.BlocksCount).FirstOrDefault();
        return biggest != null
            && AcceptsBeforeConcealment(GetOwnerIdentityId(biggest), grids.Sum(g => g.BlocksCount))
            && MinDelayElapsed(biggest.EntityId)
            && !HoldNow(biggest.EntityId);
    }

    // Whether the cluster holds backups of this grid right now; game thread
    private bool HoldNow(long entityId)
    {
        var now = DateTime.UtcNow;
        return NodeHold(now) != null || GridHold(entityId, now) != null;
    }

    // The candidate filters of the scans, for a whole group: its owner is the
    // big owner of its biggest grid, as Concealment passes it
    private bool AcceptsBeforeConcealment(long ownerIdentity, int blockCount)
    {
        if (!Config.Enabled || !Config.BackupBeforeConcealment)
            return false;

        if (blockCount < Config.MinBlocksForBackup)
            return false;

        return IsBackupOwner(ownerIdentity);
    }

    public bool BackupExternalBuilders(
        IReadOnlyList<MyObjectBuilder_CubeGrid> grids,
        long ownerIdentity,
        bool respectMinDelay
    )
    {
        if (!Config.Enabled || grids == null || grids.Count == 0)
            return false;

        return BackupLater(ownerIdentity, grids, BackupReason.Manual, respectMinDelay);
    }

    public string GetStatus()
    {
        lock (stateLock)
            return $"root={Store.Location}, tracked={states.Count}, running={runningBackups}, nextScanUtc={nextScanUtc:O}"
                + (nodeHold == null ? "" : $", hold={nodeHold}");
    }

    private void ScanAndQueue(DateTime now)
    {
        var seen = new HashSet<long>();

        foreach (var group in EnumerateBackupGroups())
        {
            if (group.Grids.Count == 0)
                continue;

            var key = group.PrimaryEntityId;
            seen.Add(key);
            var blockCount = group.BlockCount;
            if (blockCount >= Config.MinBlocksForBackup && group.OwnerIdentityId != 0)
                plugin.Losses?.Track(group.Grids.First(g => g.EntityId == key));
            if (GridHold(key, now) != null)
                continue;
            plugin.Losses?.Settled(key);

            BackupReason reason;
            lock (stateLock)
            {
                if (!states.TryGetValue(key, out var state))
                {
                    state = new GridState(now, blockCount);
                    states[key] = state;
                }

                if (state.LastObservedBlockCount != blockCount)
                {
                    state.LastObservedBlockCount = blockCount;
                    state.LastChangedUtc = now;
                }

                reason = GetBackupReason(state, blockCount, now);
            }

            if (reason == BackupReason.None)
                continue;

            QueueBackup(group, reason, force: reason == BackupReason.MaxTime);
        }

        lock (stateLock)
        {
            foreach (var key in states.Keys.ToArray())
                if (!seen.Contains(key))
                    states.Remove(key);
        }

        plugin.Losses?.Prune(now, seen);
    }

    private BackupReason GetBackupReason(GridState state, int blockCount, DateTime now)
    {
        if (state.LastBackupUtc == DateTime.MinValue)
            return BackupReason.Initial;

        var sinceLast = now - state.LastBackupUtc;

        if (
            Config.MaxMinutesSinceLastSave > 0
            && sinceLast.TotalMinutes >= Config.MaxMinutesSinceLastSave
        )
            return BackupReason.MaxTime;

        if (
            Config.MinMinutesSinceLastSave > 0
            && sinceLast.TotalMinutes < Config.MinMinutesSinceLastSave
        )
            return BackupReason.None;

        if (
            Config.MaxBlockCountChange > 0
            && Math.Abs(blockCount - state.LastBackupBlockCount) >= Config.MaxBlockCountChange
        )
            return BackupReason.BlockCountChange;

        if (
            Config.BackupIfSteady
            && (now - state.LastChangedUtc).TotalSeconds >= Config.SteadySeconds
        )
            return BackupReason.Steady;

        return BackupReason.None;
    }

    private bool QueueBackup(BackupGroup group, BackupReason reason, bool force)
    {
        if (group.BlockCount < Config.MinBlocksForBackup)
            return false;

        if (!force && !MinDelayElapsed(group.PrimaryEntityId))
            return false;

        if (!queuedGrids.TryAdd(group.PrimaryEntityId, 0))
            return false;

        List<MyObjectBuilder_CubeGrid> builders;
        try
        {
            builders = group.Grids.Select(GetBuilder).ToList();
        }
        catch (Exception ex)
        {
            queuedGrids.TryRemove(group.PrimaryEntityId, out _);
            plugin.Log.Error(
                "Failed to collect grid object builders",
                ex,
                new { group.PrimaryEntityId }
            );
            return false;
        }

        var owner = group.OwnerIdentityId;
        Interlocked.Increment(ref runningBackups);
        Task.Run(async () =>
        {
            await backupSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                BackupBuilders(owner, builders, reason, respectMinDelay: !force);
            }
            finally
            {
                backupSlots.Release();
                queuedGrids.TryRemove(group.PrimaryEntityId, out _);
                Interlocked.Decrement(ref runningBackups);
            }
        });

        return true;
    }

    private bool BackupBuilders(
        long ownerIdentity,
        IReadOnlyList<MyObjectBuilder_CubeGrid> builders,
        BackupReason reason,
        bool respectMinDelay
    )
    {
        if (builders.Count == 0)
            return false;

        var biggest = builders.OrderByDescending(g => g.CubeBlocks?.Count ?? 0).First();
        var primaryEntityId = biggest.EntityId;

        if (respectMinDelay && !MinDelayElapsed(primaryEntityId))
            return false;

        try
        {
            var gridName = string.IsNullOrWhiteSpace(biggest.DisplayName)
                ? "Grid"
                : biggest.DisplayName;
            var store = Store;
            var gridFolder =
                PlayerFolderName(ownerIdentity) + "/" + GridFolderName(gridName, primaryEntityId);

            string key;
            // One backup of a grid at a time: in this process, and with the file backend across the
            // processes that share the directory, so the minimum delay and the retention count hold when
            // two of them back up the same grid.
            lock (gridLocks.GetOrAdd(gridFolder, _ => new object()))
            {
                using var folderLock = (store as FileGridBackupStore)?.LockGrid(gridFolder);
                // What the folder holds, for the time since the grid's last backup by any node and for
                // free names. A storage that can't be reached does not stop a backup: its key is unique,
                // and the upload queue keeps it until the storage is back.
                // A stopping node does not ask: all that counts then is to reach the queue in time.
                IReadOnlyList<BackupEntry> existing;
                try
                {
                    existing =
                        stopping && store is QueuedGridBackupStore
                            ? Array.Empty<BackupEntry>()
                            : Wait(store.Backups(gridFolder, withInfo: false));
                }
                catch (IOException) when (store is QueuedGridBackupStore)
                {
                    existing = Array.Empty<BackupEntry>();
                }
                if (PluginCluster.IsClusterProcess)
                {
                    var latest = existing
                        .Where(entry =>
                            !entry.Name.StartsWith(
                                DailyPrefix + "_",
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        .Select(entry => entry.WrittenUtc)
                        .DefaultIfEmpty(DateTime.MinValue)
                        .Max();
                    var elapsed = DateTime.UtcNow - latest;
                    if (
                        reason == BackupReason.MaxTime
                            ? Config.MaxMinutesSinceLastSave > 0
                                && elapsed.TotalMinutes < Config.MaxMinutesSinceLastSave
                            : respectMinDelay
                                && Config.MinMinutesSinceLastSave > 0
                                && elapsed.TotalMinutes < Config.MinMinutesSinceLastSave
                    )
                        return false;
                }

                var now = DateTime.Now;
                // Before Serialize, which drops the owners unless they are kept
                var info = DescribeBuilders(builders, DateTime.UtcNow);
                info.Node = NodeId;
                info.Reason = reason.ToString();
                var bytes = Serialize(gridName, builders);
                if (bytes == null)
                    return false;

                var taken = new HashSet<string>(
                    existing.Select(entry => entry.Name),
                    StringComparer.OrdinalIgnoreCase
                );
                if (Config.NumberOfDailyBackupSaves > 0)
                {
                    var daily = $"{DailyPrefix}_{now:yyyy_MM_dd}.sbc";
                    // Behind the upload queue the listing can't say what is still queued, so there
                    // it is also once a day per grid from this process
                    if (
                        !taken.Contains(daily)
                        && (
                            store is not QueuedGridBackupStore
                            || dailies.TryAdd(gridFolder + "/" + daily, 0)
                        )
                    )
                        Wait(store.Put(gridFolder + "/" + daily, bytes, info));
                }

                var name = PluginCluster.IsClusterProcess
                    ? $"{now:yyyy_MM_dd_HH_mm_ss}_{Guid.NewGuid():N}"
                    : $"{now:yyyy_MM_dd_HH_mm_ss}";
                var file = name + ".sbc";
                // A second backup within the same second
                for (var n = 2; taken.Contains(file); n++)
                    file = $"{name}_{n}.sbc";
                key = gridFolder + "/" + file;
                if (!Wait(store.Put(key, bytes, info)))
                    return false;

                // Behind the upload queue the retention runs when the backup has arrived
                if (store is not QueuedGridBackupStore)
                    Wait(CleanUpDirectory(store, gridFolder));
            }

            var backupUtc = DateTime.UtcNow;
            var blockCount = builders.Sum(g => g.CubeBlocks?.Count ?? 0);
            lock (stateLock)
            {
                states[primaryEntityId] = new GridState(backupUtc, blockCount)
                {
                    LastBackupUtc = backupUtc,
                    LastBackupBlockCount = blockCount,
                };
            }

            plugin.Log.Info("Grid backup saved", new { key, reason = reason.ToString() });
            return true;
        }
        catch (Exception ex)
        {
            plugin.Log.Error(
                "Grid backup failed",
                ex,
                new
                {
                    ownerIdentity,
                    primaryEntityId,
                    reason = reason.ToString(),
                }
            );
            return false;
        }
    }

    private bool MinDelayElapsed(long entityId)
    {
        if (Config.MinMinutesSinceLastSave <= 0)
            return true;

        lock (stateLock)
        {
            return !states.TryGetValue(entityId, out var state)
                || state.LastBackupUtc == DateTime.MinValue
                || (DateTime.UtcNow - state.LastBackupUtc).TotalMinutes
                    >= Config.MinMinutesSinceLastSave;
        }
    }

    private IEnumerable<BackupGroup> EnumerateBackupGroups()
    {
        var exported = new HashSet<long>();

        if (Config.BackupConnectedGrids)
        {
            foreach (var group in MyCubeGridGroups.Static.Mechanical.Groups)
            {
                var grids = group.Nodes.Select(n => n.NodeData).Where(IsBackupCandidate).ToList();

                if (grids.Count == 0)
                    continue;

                var backupGroup = CreateGroup(grids);
                if (backupGroup == null)
                    continue;

                foreach (var grid in grids)
                    exported.Add(grid.EntityId);

                yield return backupGroup;
            }
        }

        foreach (var entity in MyEntities.GetEntities())
        {
            if (
                entity is not MyCubeGrid grid
                || exported.Contains(grid.EntityId)
                || !IsBackupCandidate(grid)
            )
                continue;

            var backupGroup = CreateGroup(new List<MyCubeGrid> { grid });
            if (backupGroup != null)
                yield return backupGroup;
        }
    }

    private bool IsBackupCandidate(MyCubeGrid grid)
    {
        if (grid == null || grid.MarkedForClose || grid.Closed)
            return false;

        if (grid.Physics == null && !grid.IsStatic)
            return false;

        return IsBackupOwner(GetOwnerIdentityId(grid));
    }

    private bool IsBackupOwner(long owner)
    {
        if (owner == 0)
            return Config.BackupNobodyGrids;

        return Config.BackupNpcGrids || !MySession.Static.Players.IdentityIsNpc(owner);
    }

    private BackupGroup CreateGroup(List<MyCubeGrid> grids)
    {
        var biggest = grids.OrderByDescending(g => g.BlocksCount).FirstOrDefault();
        if (biggest == null)
            return null;

        return new BackupGroup(
            biggest.EntityId,
            GetOwnerIdentityId(biggest),
            grids.Sum(g => g.BlocksCount),
            grids
        );
    }

    private static MyObjectBuilder_CubeGrid GetBuilder(MyCubeGrid grid)
    {
        if (grid.GetObjectBuilder() is MyObjectBuilder_CubeGrid builder)
            return builder;

        throw new InvalidOperationException(
            $"{grid.DisplayName} object builder is not a cube grid"
        );
    }

    private byte[] Serialize(string gridName, IReadOnlyList<MyObjectBuilder_CubeGrid> builders)
    {
        var definition =
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_ShipBlueprintDefinition>();
        definition.Id = new MyDefinitionId(
            new MyObjectBuilderType(typeof(MyObjectBuilder_ShipBlueprintDefinition)),
            gridName
        );
        definition.CubeGrids = builders.ToArray();

        if (!Config.KeepOriginalOwner)
        {
            foreach (var grid in definition.CubeGrids)
            {
                if (grid.CubeBlocks == null)
                    continue;

                foreach (var block in grid.CubeBlocks)
                {
                    block.Owner = 0;
                    block.BuiltBy = 0;
                }
            }
        }

        var definitions =
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Definitions>();
        definitions.ShipBlueprints = new[] { definition };

        using var stream = new MemoryStream();
        return MyObjectBuilderSerializerKeen.SerializeXML(stream, definitions)
            ? stream.ToArray()
            : null;
    }

    private string PlayerFolderName(long playerId)
    {
        string folderName;
        if (Config.UseSteamId && playerId != 0 && MySession.Static?.Players != null)
        {
            var steamId = MySession.Static.Players.TryGetSteamId(playerId);
            folderName = steamId == 0 ? playerId.ToString() : steamId.ToString();
        }
        else
        {
            folderName = playerId.ToString();
        }

        if (Config.PlayerNameOnFolders)
        {
            var identity = MySession.Static?.Players.TryGetIdentity(playerId);
            var name =
                identity == null ? "Nobody" : SanitizeSegment(identity.DisplayName, "Player");
            folderName = $"{name}_{folderName}";
        }

        return folderName;
    }

    private static string GridFolderName(string gridName, long entityId) =>
        $"{SanitizeSegment(gridName, "Grid")}_{entityId}";

    private static long GetOwnerIdentityId(MyCubeGrid grid) =>
        grid.BigOwners != null && grid.BigOwners.Count > 0 ? grid.BigOwners[0] : 0;

    private async Task CleanUpDirectory(IGridBackupStore store, string gridFolder)
    {
        var normalCount = 0;
        var dailyCount = 0;

        foreach (
            var entry in await store.Backups(gridFolder, withInfo: false).ConfigureAwait(false)
        )
        {
            var isDaily = entry.Name.StartsWith(DailyPrefix, StringComparison.OrdinalIgnoreCase);
            if (
                isDaily
                    ? dailyCount++ >= Config.NumberOfDailyBackupSaves
                    : normalCount++ >= Config.NumberOfBackupSaves
            )
                await store.Delete(entry.Key).ConfigureAwait(false);
        }
    }

    private void CleanupOldBackupsIfDue()
    {
        if (Config.DeleteBackupsOlderThanDays <= 0)
            return;

        var now = DateTime.UtcNow;
        if ((now - lastCleanupUtc).TotalHours < 1)
            return;

        lastCleanupUtc = now;
        var deleted = Wait(Store.Sweep(now.AddDays(-Config.DeleteBackupsOlderThanDays)));
        if (deleted != 0)
            plugin.Log.Info("Old backups deleted", new { deleted });
    }

    private string ResolveQuasarConfigRoot()
    {
        var explicitRoot = Environment.GetEnvironmentVariable("QUASAR_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return explicitRoot;

        var dsConfig = Environment.GetEnvironmentVariable("QUASAR_DS_CONFIG_PATH");
        var derived = TryGetQuasarRootFromPath(dsConfig);
        if (derived != null)
            return derived;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Quasar"
            );

        return Path.Combine(home, ".config", "Quasar");
    }

    private static string TryGetQuasarRootFromPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var full = Path.GetFullPath(path);
        var parts = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = parts.Length - 1; i >= 0; i--)
            if (string.Equals(parts[i], "Magnetars", StringComparison.OrdinalIgnoreCase))
                return string.Join(Path.DirectorySeparatorChar.ToString(), parts.Take(i));

        return null;
    }

    // A player's or grid's name as part of a folder name. Folders with a leading dot are the store's own:
    // listings leave them out, and the storage service refuses a name that starts with ".~".
    private static string SanitizeSegment(string value, string fallback)
    {
        var name = SafeFileName(value, fallback);
        return name[0] == '.' ? "_" + name.Substring(1) : name;
    }

    private static string SafeFileName(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        const int maxSegmentLength = 120;
        const string windowsInvalid = "<>:\"/\\|?*";

        var platformInvalid = Path.GetInvalidFileNameChars();
        var chars = value
            .Trim()
            .Select(c =>
                char.IsControl(c) || windowsInvalid.IndexOf(c) >= 0 || platformInvalid.Contains(c)
                    ? '_'
                    : c
            )
            .ToArray();
        var sanitized = new string(chars).TrimEnd(' ', '.');
        if (IsWindowsReservedName(sanitized))
            sanitized = "_" + sanitized;
        if (sanitized.Length > maxSegmentLength)
            sanitized = sanitized.Substring(0, maxSegmentLength).TrimEnd(' ', '.');
        // A file name holds 255 bytes on Linux, and the id still follows (SE-3047)
        const int maxSegmentBytes = 200;
        while (Encoding.UTF8.GetByteCount(sanitized) > maxSegmentBytes)
            sanitized = sanitized
                .Substring(0, sanitized.Length - (char.IsLowSurrogate(sanitized[^1]) ? 2 : 1))
                .TrimEnd(' ', '.');

        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    private static bool IsWindowsReservedName(string value)
    {
        var name = value.Split('.')[0];
        return string.Equals(name, "CON", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "PRN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "AUX", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "NUL", StringComparison.OrdinalIgnoreCase)
            || IsReservedDeviceName(name, "COM")
            || IsReservedDeviceName(name, "LPT");
    }

    private static bool IsReservedDeviceName(string value, string prefix) =>
        value.Length == 4
        && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && value[3] >= '1'
        && value[3] <= '9';

    private sealed class GridState
    {
        public GridState(DateTime now, int blockCount)
        {
            LastObservedBlockCount = blockCount;
            LastBackupBlockCount = blockCount;
            LastChangedUtc = now;
            LastBackupUtc = DateTime.MinValue;
        }

        public int LastObservedBlockCount { get; set; }
        public int LastBackupBlockCount { get; set; }
        public DateTime LastChangedUtc { get; set; }
        public DateTime LastBackupUtc { get; set; }
    }

    private sealed class BackupGroup
    {
        public BackupGroup(
            long primaryEntityId,
            long ownerIdentityId,
            int blockCount,
            List<MyCubeGrid> grids
        )
        {
            PrimaryEntityId = primaryEntityId;
            OwnerIdentityId = ownerIdentityId;
            BlockCount = blockCount;
            Grids = grids;
        }

        public long PrimaryEntityId { get; }
        public long OwnerIdentityId { get; }
        public int BlockCount { get; }
        public List<MyCubeGrid> Grids { get; }
    }

    private enum BackupReason
    {
        None,
        Initial,
        Manual,
        BeforeConcealment,
        Steady,
        MaxTime,
        BlockCountChange,
    }
}
