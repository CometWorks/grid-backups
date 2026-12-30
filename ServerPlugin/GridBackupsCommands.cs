using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PluginSdk.Commands;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ServerPlugin;

[CommandRoot("gridbackup", "Grid Backups", "grid backup tools")]
public sealed class GridBackupsCommands : CommandModule
{
    private const int MaxListLines = 30;

    private static string NotLoaded =>
        Plugin.Instance?.LoadError is { } error
            ? $"GridBackups failed to load: {error}"
            : "GridBackups is not loaded.";

    [Command("list", "Lists backed up grids for a player")]
    [Permission(MyPromoteLevel.SpaceMaster)]
    public IEnumerable<string> List(string playerNameOrSteamId, string gridNameOrEntityId = null)
    {
        var plugin = Plugin.Instance;
        if (plugin?.Backups == null)
            return Single(NotLoaded);

        if (!TryResolvePlayer(playerNameOrSteamId, out var identityId, out var playerName))
            return Single("Player not found.");

        return ListGridsOrFiles(
            plugin,
            new[] { identityId },
            gridNameOrEntityId,
            $"Backed up grids for {playerName}"
        );
    }

    // The backups are walked on a worker: in a cluster they are in the shared storage, which can
    // be a network mount where each file call takes round trips. The reply comes on the game thread.
    private IEnumerable<string> ListGridsOrFiles(
        Plugin plugin,
        long[] ownerIds,
        string gridNameOrEntityId,
        string title
    )
    {
        return string.IsNullOrWhiteSpace(gridNameOrEntityId)
            ? Later(
                () => plugin.Backups.ListBackedUpGrids(ownerIds),
                grids => FormatGridList(grids, title)
            )
            : Later(
                () => plugin.Backups.ListBackupFiles(ownerIds, gridNameOrEntityId),
                files => FormatFileList(files, gridNameOrEntityId)
            );
    }

    // The work on a worker and the reply from the game thread when it is done. The console takes
    // a command's replies only while the command runs, so for it the work runs in place.
    private IEnumerable<string> Later<T>(Func<T> work, Func<T, IEnumerable<string>> format)
    {
        if (Context.Caller.IsConsole)
            return format(work()).ToList();
        var context = Context;
        Task.Run(work)
            .ContinueWith(task =>
                MyAPIGateway.Utilities.InvokeOnGameThread(() =>
                {
                    IEnumerable<string> lines;
                    if (task.Status == TaskStatus.RanToCompletion)
                        lines = format(task.Result);
                    else
                    {
                        var error = task.Exception?.GetBaseException();
                        Plugin.Instance?.Log.Error("Grid backup command failed", error);
                        lines = Single($"Grid backup storage failed: {error?.Message}");
                    }
                    foreach (var line in lines)
                        context.Respond(line);
                })
            );
        return Array.Empty<string>();
    }

    [Command("list faction", "Lists backed up grids for a faction")]
    [Permission(MyPromoteLevel.SpaceMaster)]
    public IEnumerable<string> ListFaction(string factionTag, string gridNameOrEntityId = null)
    {
        var plugin = Plugin.Instance;
        if (plugin?.Backups == null)
            return Single(NotLoaded);

        var faction = MySession.Static?.Factions?.TryGetFactionByTag(factionTag);
        if (faction == null)
            return Single("Faction not found.");

        return ListGridsOrFiles(
            plugin,
            faction.Members.Keys.ToArray(),
            gridNameOrEntityId,
            $"Backed up grids for [{faction.Tag}] {faction.Name}"
        );
    }

    [Command("find", "Finds backed up grids matching a name or entity id")]
    [Permission(MyPromoteLevel.SpaceMaster)]
    public IEnumerable<string> Find(string gridNameOrEntityId)
    {
        var plugin = Plugin.Instance;
        if (plugin?.Backups == null)
            return Single(NotLoaded);

        var owners = plugin.Backups.KnownOwnerIds();
        return Later(
            () => plugin.Backups.FindBackedUpGrids(owners, gridNameOrEntityId),
            grids => FormatGridList(grids, $"Find results for {gridNameOrEntityId}")
        );
    }

    [Command("restore", "Restores a backed up grid")]
    [Permission(MyPromoteLevel.SpaceMaster)]
    public string Restore(
        string playerNameOrSteamId,
        string gridNameOrEntityId,
        int backupNumber = 1,
        bool keepOriginalPosition = false,
        bool force = false
    )
    {
        var plugin = Plugin.Instance;
        if (plugin?.Backups == null)
            return NotLoaded;

        if (!TryResolvePlayer(playerNameOrSteamId, out var identityId, out _))
            return "Player not found.";

        return Restore(
            plugin,
            new[] { identityId },
            gridNameOrEntityId,
            backupNumber,
            keepOriginalPosition,
            force
        );
    }

    [Command("restore faction", "Restores a backed up grid from a faction member")]
    [Permission(MyPromoteLevel.SpaceMaster)]
    public string RestoreFaction(
        string factionTag,
        string gridNameOrEntityId,
        int backupNumber = 1,
        bool keepOriginalPosition = false,
        bool force = false
    )
    {
        var plugin = Plugin.Instance;
        if (plugin?.Backups == null)
            return NotLoaded;

        var faction = MySession.Static?.Factions?.TryGetFactionByTag(factionTag);
        if (faction == null)
            return "Faction not found.";

        return Restore(
            plugin,
            faction.Members.Keys,
            gridNameOrEntityId,
            backupNumber,
            keepOriginalPosition,
            force
        );
    }

    [Command("run", "Starts a full backup scan now")]
    [Permission(MyPromoteLevel.Admin)]
    public string Run()
    {
        var plugin = Plugin.Instance;
        if (plugin?.Backups == null)
            return NotLoaded;

        return plugin.Backups.StartManualBackup()
            ? "Backup creation started."
            : "Backup could not start.";
    }

    [Command("status", "Shows backup service state")]
    [Permission(MyPromoteLevel.Admin)]
    public string Status()
    {
        return Plugin.Instance?.Backups?.GetStatus() ?? NotLoaded;
    }

    private string Restore(
        Plugin plugin,
        IEnumerable<long> ownerIds,
        string gridNameOrEntityId,
        int backupNumber,
        bool keepOriginalPosition,
        bool force
    )
    {
        Vector3D? spawnPosition = null;
        if (!keepOriginalPosition)
        {
            if (Context.Caller.IsConsole)
                return "Console restore must use keepOriginalPosition=true.";

            var identity = MySession.Static?.Players?.TryGetIdentity(Context.Caller.IdentityId);
            var character = identity?.Character;
            if (character == null)
                return "Caller has no character to restore near.";

            spawnPosition =
                character.PositionComp.GetPosition() + character.WorldMatrix.Forward * 100.0;
        }

        var ids = ownerIds.ToArray();
        var caller = Context.Caller.Name;
        // The backup is found and read on a worker, the grids spawned on the game thread
        var lines = Later(
                () =>
                    plugin.Backups.LoadBackup(
                        ids,
                        gridNameOrEntityId,
                        backupNumber,
                        keepOriginalPosition,
                        spawnPosition
                    ),
                loaded =>
                {
                    var result = loaded.Error ?? plugin.Backups.SpawnBackup(loaded, force);
                    if (!result.Success)
                        return Single(result.Message);
                    plugin.Log.Info("Grid backup restored", new { result.FilePath, caller });
                    return Single($"Restored {Path.GetFileName(result.FilePath)} successfully.");
                }
            )
            .ToList();
        // Empty when the reply comes later
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private static IEnumerable<string> FormatGridList(
        IReadOnlyList<BackupGridEntry> grids,
        string title
    )
    {
        if (grids.Count == 0)
            return Single("No matching backup grids found.");

        var lines = new List<string> { title };
        foreach (var grid in grids.Take(MaxListLines))
            lines.Add(
                $"{grid.Index}. {grid.OwnerName}: {grid.GridFolderName} - latest {grid.LatestBackupLocal:yyyy-MM-dd HH:mm:ss}"
            );

        if (grids.Count > MaxListLines)
            lines.Add(
                $"Showing {MaxListLines} of {grids.Count} matches. Narrow the grid name or entity id."
            );

        return lines;
    }

    private static IEnumerable<string> FormatFileList(
        IReadOnlyList<BackupFileEntry> files,
        string gridNameOrEntityId
    )
    {
        if (files.Count == 0)
            return Single("Grid not found.");

        var lines = new List<string>
        {
            $"Backups for {files[0].GridFolderName} matching {gridNameOrEntityId}",
        };
        foreach (var file in files.Take(MaxListLines))
            lines.Add($"{file.Index}. {file.FileName} {file.SizeKb:#,##0.00} kb");

        if (files.Count > MaxListLines)
            lines.Add($"Showing {MaxListLines} of {files.Count} backups.");

        return lines;
    }

    private static IEnumerable<string> Single(string message) => new[] { message };

    private static bool TryResolvePlayer(
        string playerNameOrSteamId,
        out long identityId,
        out string playerName
    )
    {
        identityId = 0;
        playerName = "Nobody";

        if (
            string.Equals(playerNameOrSteamId, "0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(playerNameOrSteamId, "nobody", StringComparison.OrdinalIgnoreCase)
        )
            return true;

        var players = MySession.Static?.Players;
        if (players == null)
            return false;

        if (long.TryParse(playerNameOrSteamId, out var parsed))
        {
            var identity = players.TryGetIdentity(parsed);
            if (identity != null)
            {
                identityId = identity.IdentityId;
                playerName = identity.DisplayName;
                return true;
            }

            foreach (var candidate in players.GetAllIdentities())
            {
                if ((long)players.TryGetSteamId(candidate.IdentityId) != parsed)
                    continue;

                identityId = candidate.IdentityId;
                playerName = candidate.DisplayName;
                return true;
            }
        }

        var exact = players
            .GetAllIdentities()
            .FirstOrDefault(identity =>
                string.Equals(
                    identity.DisplayName,
                    playerNameOrSteamId,
                    StringComparison.OrdinalIgnoreCase
                )
            );
        if (exact != null)
        {
            identityId = exact.IdentityId;
            playerName = exact.DisplayName;
            return true;
        }

        var partialMatches = players
            .GetAllIdentities()
            .Where(identity =>
                identity.DisplayName.IndexOf(
                    playerNameOrSteamId,
                    StringComparison.OrdinalIgnoreCase
                ) >= 0
            )
            .Take(2)
            .ToList();
        if (partialMatches.Count != 1)
            return false;

        identityId = partialMatches[0].IdentityId;
        playerName = partialMatches[0].DisplayName;
        return true;
    }
}

public sealed class BackupGridEntry
{
    public int Index { get; set; }
    public long OwnerIdentityId { get; set; }
    public string OwnerName { get; set; }
    public string GridFolderName { get; set; }
    public DateTime LatestBackupLocal { get; set; }

    // The grid folder's key in the store: <owner folder>/<grid folder>
    public string Folder { get; set; }
}

public sealed class BackupFileEntry
{
    public int Index { get; set; }
    public string GridFolderName { get; set; }
    public string FileName { get; set; }
    public double SizeKb { get; set; }
    public string Key { get; set; }
}

public sealed class RestoreBackupResult
{
    private RestoreBackupResult(bool success, string message, string filePath)
    {
        Success = success;
        Message = message;
        FilePath = filePath;
    }

    public bool Success { get; }
    public string Message { get; }
    public string FilePath { get; }

    public static RestoreBackupResult Ok(string filePath) =>
        new RestoreBackupResult(true, null, filePath);

    public static RestoreBackupResult Fail(string message) =>
        new RestoreBackupResult(false, message, null);
}

public partial class GridBackupService
{
    public IReadOnlyList<BackupGridEntry> ListBackedUpGrids(IEnumerable<long> ownerIds)
    {
        var entries = Wait(GridsOfOwners(Store, ownerIds.Distinct().ToList()))
            .OrderBy(entry => entry.OwnerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.GridFolderName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < entries.Count; i++)
            entries[i].Index = i + 1;

        return entries;
    }

    // Game thread: the identities whose backups find looks through
    public IReadOnlyList<long> KnownOwnerIds() => EnumerateKnownOwnerIds().ToList();

    public IReadOnlyList<BackupGridEntry> FindBackedUpGrids(
        IReadOnlyList<long> ownerIds,
        string gridNameOrEntityId
    )
    {
        var entries = Wait(FindGrids(Store, ownerIds, gridNameOrEntityId))
            .OrderByDescending(entry => entry.LatestBackupLocal)
            .ToList();

        for (var i = 0; i < entries.Count; i++)
            entries[i].Index = i + 1;

        return entries;
    }

    public IReadOnlyList<BackupFileEntry> ListBackupFiles(
        IEnumerable<long> ownerIds,
        string gridNameOrEntityId
    )
    {
        var grid = FindGridDirectory(ownerIds, gridNameOrEntityId);
        if (grid == null)
            return Array.Empty<BackupFileEntry>();

        var files = Wait(Store.Backups(grid.Folder, withInfo: false))
            .Select(
                (entry, index) =>
                    new BackupFileEntry
                    {
                        Index = index + 1,
                        GridFolderName = grid.GridFolderName,
                        FileName = entry.Name,
                        SizeKb = entry.Bytes / 1024.0,
                        Key = entry.Key,
                    }
            )
            .ToList();

        return files;
    }

    // A backup read for a restore: its grids, already moved, or why there are none
    public sealed class LoadedBackup
    {
        public RestoreBackupResult Error;
        public List<MyObjectBuilder_CubeGrid> Builders;
        public string FilePath;
    }

    // Finds and reads the backup; any thread
    public LoadedBackup LoadBackup(
        IEnumerable<long> ownerIds,
        string gridNameOrEntityId,
        int backupNumber,
        bool keepOriginalPosition,
        Vector3D? spawnPosition
    )
    {
        LoadedBackup Fail(string message) =>
            new LoadedBackup { Error = RestoreBackupResult.Fail(message) };

        if (backupNumber < 1)
            return Fail("Backup number must be at least 1.");

        if (!keepOriginalPosition && !spawnPosition.HasValue)
            return Fail("No restore spawn position is available.");

        var grid = FindGridDirectory(ownerIds, gridNameOrEntityId);
        if (grid == null)
            return Fail("Grid not found.");

        var store = Store;
        var file = Wait(store.Backups(grid.Folder, withInfo: false))
            .Skip(backupNumber - 1)
            .FirstOrDefault();
        if (file == null)
            return Fail("Backup not found. Check if the number is in range.");

        var bytes = Wait(store.Get(file.Key));
        if (
            bytes == null
            || !MyObjectBuilderSerializerKeen.DeserializeXML(
                bytes,
                out MyObjectBuilder_Definitions definitions,
                out _
            )
        )
            return Fail("Backup file could not be read.");

        var blueprint = definitions.ShipBlueprints?.FirstOrDefault();
        var builders = blueprint?.CubeGrids?.Where(builder => builder != null).ToList();
        if (builders == null || builders.Count == 0)
            return Fail("Backup file contains no grids.");

        if (!keepOriginalPosition)
            MoveBuildersNearPosition(builders, spawnPosition.Value);

        return new LoadedBackup { Builders = builders, FilePath = file.Key };
    }

    // Spawns a read backup's grids; game thread
    public RestoreBackupResult SpawnBackup(LoadedBackup backup, bool force)
    {
        var builders = backup.Builders;
        MyEntities.RemapObjectBuilderCollection(builders.Cast<MyObjectBuilder_EntityBase>());
        foreach (var builder in builders)
            builder.PersistentFlags |= MyPersistentEntityFlags2.InScene;

        if (!force && IsRestorePositionOccupied(builders))
            return RestoreBackupResult.Fail(
                "Restore area appears occupied. Repeat with force=true to ignore the occupation check."
            );

        foreach (var builder in builders)
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false);

        return RestoreBackupResult.Ok(backup.FilePath);
    }

    // The grid folders in each owner's folder, and those in another owner's folder with a backup
    // this owner is a big owner in, each once. The owner markers only say where to look: a marker
    // outlives the backups it was written for, and the grid may be another player's by now.
    private async Task<List<BackupGridEntry>> GridsOfOwners(
        IGridBackupStore store,
        IReadOnlyList<long> ownerIds
    )
    {
        // Each asked as early as it can be: far from the storage every wait for an answer shows
        var marked = AskAll(ownerIds, store.GridsOf);
        var allFolders = GridFolders(store);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var own = new List<(long Owner, string Folder)>();
        foreach (
            var (owner, grids) in await AskAll(ownerIds, id => store.Folders(PlayerFolderName(id)))
                .ConfigureAwait(false)
        )
        foreach (var grid in grids)
            if (seen.Add(PlayerFolderName(owner) + "/" + grid))
                own.Add((owner, PlayerFolderName(owner) + "/" + grid));
        var ownEntries = Newest(store, own);

        // A renamed or shared grid can have folders under more than one owner
        var others = new List<(long Owner, string Folder)>();
        var byGridId = ByGridId(await allFolders.ConfigureAwait(false));
        foreach (var (owner, gridIds) in await marked.ConfigureAwait(false))
        foreach (var gridId in gridIds)
            if (byGridId.TryGetValue(gridId, out var list))
                others.AddRange(
                    list.Where(folder => !seen.Contains(folder)).Select(f => (owner, f))
                );
        var otherEntries = await WithBackupsOf(store, others).ConfigureAwait(false);
        return (await ownEntries.ConfigureAwait(false)).Concat(otherEntries).ToList();
    }

    // Of these folders of other owners, those with a backup the owner is a big owner in, each once
    private async Task<List<BackupGridEntry>> WithBackupsOf(
        IGridBackupStore store,
        IEnumerable<(long Owner, string Folder)> grids
    )
    {
        var asked = await AskAll(
                grids.GroupBy(grid => grid.Folder, grid => grid.Owner),
                group => store.Backups(group.Key, withInfo: true)
            )
            .ConfigureAwait(false);
        var entries = new List<BackupGridEntry>();
        foreach (var (group, backups) in asked)
        foreach (var owner in group)
            if (backups.Any(b => b.Info?.OwnerIdentityIds?.Contains(owner) == true))
            {
                entries.Add(GridEntry(owner, group.Key, backups[0]));
                break;
            }
        return entries;
    }

    // The matching grid folders of all these owners. Names first, so only the matches are listed.
    private async Task<List<BackupGridEntry>> FindGrids(
        IGridBackupStore store,
        IReadOnlyList<long> ownerIds,
        string gridNameOrEntityId
    )
    {
        var ownerOf = new Dictionary<string, long>();
        foreach (var owner in ownerIds)
            ownerOf.TryAdd(PlayerFolderName(owner), owner);

        var matches = new List<(long Owner, string Folder)>();
        var unknown = new List<string>();
        foreach (var folder in await GridFolders(store).ConfigureAwait(false))
        {
            var slash = folder.IndexOf('/');
            if (!MatchesGrid(folder.Substring(slash + 1), gridNameOrEntityId))
                continue;
            if (ownerOf.TryGetValue(folder.Substring(0, slash), out var owner))
                matches.Add((owner, folder));
            else
                unknown.Add(folder);
        }
        var entries = Newest(store, matches);
        if (unknown.Count == 0)
            return await entries.ConfigureAwait(false);

        // In the folder of an owner this server doesn't know: shown for a co-owner it does know
        var known = new HashSet<long>(ownerIds);
        var markedBy = (await store.Markers().ConfigureAwait(false))
            .Where(marker => known.Contains(marker.Owner))
            .ToLookup(marker => marker.Grid, marker => marker.Owner);
        var others = unknown.SelectMany(folder =>
            markedBy[TrailingNumber(folder)].Select(owner => (owner, folder))
        );
        var otherEntries = await WithBackupsOf(store, others).ConfigureAwait(false);
        return (await entries.ConfigureAwait(false)).Concat(otherEntries).ToList();
    }

    // With the time of the newest backup in each folder; a folder without backups is left out
    private async Task<List<BackupGridEntry>> Newest(
        IGridBackupStore store,
        IEnumerable<(long Owner, string Folder)> grids
    ) =>
        (
            await AskAll(grids, grid => store.Backups(grid.Folder, withInfo: false))
                .ConfigureAwait(false)
        )
            .Where(grid => grid.Answer.Count > 0)
            .Select(grid => GridEntry(grid.Item.Owner, grid.Item.Folder, grid.Answer[0]))
            .ToList();

    private BackupGridEntry GridEntry(long owner, string folder, BackupEntry newest) =>
        new BackupGridEntry
        {
            OwnerIdentityId = owner,
            OwnerName = GetOwnerDisplayName(owner),
            GridFolderName = folder.Substring(folder.IndexOf('/') + 1),
            LatestBackupLocal = newest.WrittenUtc.ToLocalTime(),
            Folder = folder,
        };

    private IEnumerable<long> EnumerateKnownOwnerIds()
    {
        if (Config.BackupNobodyGrids)
            yield return 0;

        var identities = MySession.Static?.Players?.GetAllIdentities();
        if (identities == null)
            yield break;

        foreach (var identity in identities)
        {
            if (
                !Config.BackupNpcGrids
                && MySession.Static.Players.IdentityIsNpc(identity.IdentityId)
            )
                continue;

            yield return identity.IdentityId;
        }
    }

    private BackupGridEntry FindGridDirectory(IEnumerable<long> ownerIds, string gridNameOrEntityId)
    {
        var dirs = ListBackedUpGrids(ownerIds);
        if (int.TryParse(gridNameOrEntityId, out var index) && index >= 1 && index <= dirs.Count)
            return dirs[index - 1];

        return dirs.FirstOrDefault(dir => MatchesGrid(dir.GridFolderName, gridNameOrEntityId));
    }

    private string GetOwnerDisplayName(long ownerId)
    {
        if (ownerId == 0)
            return "Nobody";

        var identity = MySession.Static?.Players?.TryGetIdentity(ownerId);
        return identity == null ? ownerId.ToString() : $"{identity.DisplayName} #{ownerId}";
    }

    private static bool MatchesGrid(string name, string gridNameOrEntityId)
    {
        if (name == null || string.IsNullOrWhiteSpace(gridNameOrEntityId))
            return false;

        var lastUnderscore = name.LastIndexOf('_');
        var gridName = lastUnderscore < 0 ? name : name.Substring(0, lastUnderscore);
        var entityId = lastUnderscore < 0 ? string.Empty : name.Substring(lastUnderscore + 1);
        var regex = WildcardRegex(gridNameOrEntityId);
        var sanitized = SanitizeSegment(gridNameOrEntityId, gridNameOrEntityId);

        return Matches(regex)
            || (
                !string.Equals(sanitized, gridNameOrEntityId, StringComparison.Ordinal)
                && Matches(WildcardRegex(sanitized))
            );

        bool Matches(string pattern) =>
            Regex.IsMatch(entityId, pattern, RegexOptions.IgnoreCase)
            || Regex.IsMatch(gridName, pattern, RegexOptions.IgnoreCase)
            || Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase);

        static string WildcardRegex(string value) =>
            "^" + Regex.Escape(value).Replace("\\?", ".").Replace("\\*", ".*") + "$";
    }

    private static void MoveBuildersNearPosition(
        IReadOnlyList<MyObjectBuilder_CubeGrid> builders,
        Vector3D spawnPosition
    )
    {
        var primary = builders.OrderByDescending(builder => builder.CubeBlocks?.Count ?? 0).First();
        var primaryPosition = GetBuilderPosition(primary);
        var offset = spawnPosition - primaryPosition;

        foreach (var builder in builders)
        {
            var orientation = builder.PositionAndOrientation ?? MyPositionAndOrientation.Default;
            builder.PositionAndOrientation = new MyPositionAndOrientation(
                (Vector3D)orientation.Position + offset,
                orientation.Forward,
                orientation.Up
            );
        }
    }

    private static Vector3D GetBuilderPosition(MyObjectBuilder_CubeGrid builder)
    {
        if (builder.PositionAndOrientation.HasValue)
            return builder.PositionAndOrientation.Value.Position;

        return Vector3D.Zero;
    }

    private static bool IsRestorePositionOccupied(IEnumerable<MyObjectBuilder_CubeGrid> builders)
    {
        foreach (var builder in builders)
        {
            var sphere = builder.CalculateBoundingSphere();
            var matrix = builder.PositionAndOrientation.HasValue
                ? builder.PositionAndOrientation.Value.GetMatrix()
                : MatrixD.Identity;
            var sphereD = new BoundingSphereD(
                Vector3D.Transform((Vector3D)sphere.Center, matrix),
                sphere.Radius
            );
            if (MyEntities.IsSpherePenetrating(ref sphereD))
                return true;
        }

        return false;
    }
}
