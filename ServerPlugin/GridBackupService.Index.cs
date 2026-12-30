using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Definitions;
using Sandbox.Game.World;
using VRage.Game;
using VRage.ObjectBuilders.Private;

namespace ServerPlugin;

// What a backup holds, written next to it as <backup>.json when it is taken
public sealed class BackupInfo
{
    public long GridId { get; set; }
    public string Name { get; set; }

    // Big owners of the backup's biggest grid, from its blocks
    public List<long> OwnerIdentityIds { get; set; } = new List<long>();
    public List<string> OwnerSteamIds { get; set; } = new List<string>();
    public DateTime TakenUtc { get; set; }
    public int Blocks { get; set; }
    public int Pcu { get; set; }
    public int GridCount { get; set; }
    public Position Position { get; set; }

    // The cluster node that took it (CLUSTER_NODE_ID), null on a plain server
    public string Node { get; set; }
    public string Reason { get; set; }
}

// One backup in the store and what is known about it
public sealed class StoredBackup
{
    // Its key in the store, the path below the backup root: the backupId of
    // the companion operations
    public string BackupId { get; set; }

    public DateTime WrittenUtc { get; set; }

    // From the side file; null for backups taken before the index existed
    public BackupInfo Info { get; set; }

    // The identity the owner folder is named after, the single owner older
    // backups have
    public long FolderOwner { get; set; }

    public DateTime TakenUtc => Info?.TakenUtc ?? WrittenUtc;

    public IReadOnlyList<long> Owners =>
        Info?.OwnerIdentityIds
        ?? (FolderOwner != 0 ? new List<long> { FolderOwner } : new List<long>());
}

// The backup index, in the store: a side file per backup with its big owners
// and size, and the owner index, so a grid is found for any of its big
// owners, not only the one whose folder holds it. Backups taken before keep
// their owner folder as their only owner. Every method here reads the store
// and runs on a worker.
public sealed partial class GridBackupService
{
    internal const string LossesFolder = ".losses";
    internal const string RestoredFolder = ".restored";

    // Needs no game thread: definitions and identities are only read
    public static BackupInfo DescribeBuilders(
        IReadOnlyList<MyObjectBuilder_CubeGrid> builders,
        DateTime takenUtc
    )
    {
        var primary = builders.OrderByDescending(g => g.CubeBlocks?.Count ?? 0).First();
        var owners = RestoreLogic.BigOwners(
            primary.CubeBlocks?.Select(b => b.Owner) ?? Enumerable.Empty<long>()
        );
        var position = primary.PositionAndOrientation?.Position ?? default;
        return new BackupInfo
        {
            GridId = primary.EntityId,
            Name = primary.DisplayName,
            OwnerIdentityIds = owners,
            OwnerSteamIds = SteamIdsOf(owners),
            TakenUtc = takenUtc,
            Blocks = builders.Sum(g => g.CubeBlocks?.Count ?? 0),
            Pcu = builders.Sum(Pcu),
            GridCount = builders.Count,
            Position = new Position
            {
                X = position.X,
                Y = position.Y,
                Z = position.Z,
            },
        };
    }

    public static List<string> SteamIdsOf(IEnumerable<long> identityIds)
    {
        var players = MySession.Static?.Players;
        return identityIds
            .Select(id => players?.TryGetSteamId(id) ?? 0)
            .Where(steamId => steamId != 0)
            .Select(steamId => steamId.ToString())
            .ToList();
    }

    private static int Pcu(MyObjectBuilder_CubeGrid grid)
    {
        var pcu = 0;
        foreach (var block in grid.CubeBlocks ?? new List<MyObjectBuilder_CubeBlock>())
            if (MyDefinitionManager.Static.TryGetCubeBlockDefinition(block.GetId(), out var def))
                pcu += def.PCU;
        return pcu;
    }

    // Listings asked of the store at once. The cluster's store answers them from memory over one
    // connection, so a walk costs a far node a few round trips instead of one per folder.
    private const int ParallelListings = 256;

    internal static async Task Each<T>(int parallel, IEnumerable<T> items, Func<T, Task> work)
    {
        using var slots = new SemaphoreSlim(parallel);
        await Task.WhenAll(
                items.Select(async item =>
                {
                    await slots.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        await work(item).ConfigureAwait(false);
                    }
                    finally
                    {
                        slots.Release();
                    }
                })
            )
            .ConfigureAwait(false);
    }

    // Asks the store about every item at once and keeps the answers in the items' order
    private static async Task<List<(T Item, TResult Answer)>> AskAll<T, TResult>(
        IEnumerable<T> items,
        Func<T, Task<TResult>> ask
    )
    {
        var asked = items.ToList();
        var answers = new (T, TResult)[asked.Count];
        await Each(
                ParallelListings,
                Enumerable.Range(0, asked.Count),
                async at => answers[at] = (asked[at], await ask(asked[at]).ConfigureAwait(false))
            )
            .ConfigureAwait(false);
        return answers.ToList();
    }

    // The owner folders of the last walk. The next one asks for their content together with the
    // list of owner folders, a round trip earlier. Only a head start: what is shown is asked anew.
    private IReadOnlyList<string> lastOwnerFolders = Array.Empty<string>();

    // Every grid folder of every owner folder: "<owner folder>/<grid folder>"
    private async Task<List<string>> GridFolders(IGridBackupStore store)
    {
        var known = lastOwnerFolders;
        var knownFolders = AskAll(known, store.Folders);
        var owners = await store.Folders("").ConfigureAwait(false);
        var added = await AskAll(owners.Except(known), store.Folders).ConfigureAwait(false);
        lastOwnerFolders = owners;
        return (await knownFolders.ConfigureAwait(false))
            .Concat(added)
            .SelectMany(owner => owner.Answer.Select(grid => owner.Item + "/" + grid))
            .ToList();
    }

    // The same by grid id: a grid has more than one folder when it was renamed or its first big
    // owner changed
    private static Dictionary<long, List<string>> ByGridId(IEnumerable<string> folders) =>
        folders
            .GroupBy(TrailingNumber)
            .Where(group => group.Key != 0)
            .ToDictionary(group => group.Key, group => group.ToList());

    public Dictionary<long, List<string>> GridDirectories() => ByGridId(Wait(GridFolders(Store)));

    // Grid ids any of these identities owns or owned in a backup: the owner
    // index and their owner folders
    public HashSet<long> GridIdsOf(IEnumerable<long> identityIds)
    {
        var store = Store;
        var result = new HashSet<long>();
        foreach (var identity in identityIds.Distinct())
        {
            result.UnionWith(Wait(store.GridsOf(identity)));
            foreach (var grid in Wait(store.Folders(PlayerFolderName(identity))))
                if (TrailingNumber(grid) is var id and not 0)
                    result.Add(id);
        }

        return result;
    }

    public List<StoredBackup> BackupsOf(long gridId, Dictionary<long, List<string>> dirs)
    {
        var store = Store;
        var result = new List<StoredBackup>();
        if (!dirs.TryGetValue(gridId, out var gridDirs))
            return result;

        foreach (var (dir, entries) in Wait(AskAll(gridDirs, d => store.Backups(d, true))))
        {
            var folderOwner = OwnerOfFolder(dir.Substring(0, dir.IndexOf('/')));
            foreach (var entry in entries)
                result.Add(
                    new StoredBackup
                    {
                        BackupId = entry.Key,
                        WrittenUtc = entry.WrittenUtc,
                        Info = entry.Info,
                        FolderOwner = folderOwner,
                    }
                );
        }

        return result.OrderByDescending(b => b.TakenUtc).ToList();
    }

    // The side file, or for an older backup what its file holds, with its
    // owner folder as its single owner. Null when the file can't be read.
    public BackupInfo Details(StoredBackup backup)
    {
        if (backup.Info != null)
            return backup.Info;

        var builders = LoadBuilders(Wait(Store.Get(backup.BackupId)));
        if (builders == null)
            return null;

        var info = DescribeBuilders(builders, backup.WrittenUtc);
        info.OwnerIdentityIds = backup.Owners.ToList();
        info.OwnerSteamIds = SteamIdsOf(info.OwnerIdentityIds);
        return info;
    }

    public static List<MyObjectBuilder_CubeGrid> LoadBuilders(byte[] backup)
    {
        if (
            backup == null
            || !MyObjectBuilderSerializerKeen.DeserializeXML(
                backup,
                out MyObjectBuilder_Definitions definitions,
                out _
            )
        )
            return null;

        var builders = definitions
            ?.ShipBlueprints?.FirstOrDefault()
            ?.CubeGrids?.Where(builder => builder != null)
            .ToList();
        return builders == null || builders.Count == 0 ? null : builders;
    }

    // Owner folders are named <identity id>, <Steam id> or <name>_<either>
    private static long OwnerOfFolder(string folderName)
    {
        var number = TrailingNumber(folderName);
        var players = MySession.Static?.Players;
        if (number == 0 || players == null)
            return 0;
        if (players.TryGetIdentity(number) != null)
            return number;
        return players.TryGetIdentityId((ulong)number);
    }

    // The number after the last '_', or the whole name, 0 for none
    public static long TrailingNumber(string name)
    {
        if (string.IsNullOrEmpty(name))
            return 0;
        var tail = name.Substring(name.LastIndexOf('_') + 1);
        return long.TryParse(tail, out var number) && number > 0 ? number : 0;
    }
}
