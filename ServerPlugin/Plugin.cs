using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using PluginSdk.Commands;
using PluginSdk.Config;
using PluginSdk.Logging;
using Sandbox.Game.Entities;
using VRage.Game;
using VRage.Plugins;
// Define assembly version when compiled by Magnetar
#if !LOCAL_BUILD
using System.Reflection;

[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]

#endif

namespace ServerPlugin;

// ReSharper disable once UnusedType.Global
public sealed class Plugin : IPlugin
{
    public const string Name = "GridBackups";
    private const string ConfigFileName = Name + ".cfg";
    private static bool failed;

    public static Plugin Instance { get; private set; }

    public Logger Log { get; } = Logger.Create(Name);
    public GridBackupsConfig Config => configFile?.Data;
    public GridBackupService Backups { get; private set; }
    public GridLossLog Losses { get; private set; }
    public CompanionOperations Companion { get; private set; }
    public string PluginDataPath { get; private set; }
    public string LoadError { get; private set; }

    private SdkConfigFile<GridBackupsConfig> configFile;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining
    )]
    public void Init(object gameInstance)
    {
#if DEBUG
        Thread.Sleep(100);
#endif

        Instance = this;
        Log.Info("Loading");

        try
        {
            PluginDataPath = ResolvePluginDataPath();
            configFile = SdkConfigFile<GridBackupsConfig>.Load(
                Log,
                Path.Combine(PluginDataPath, ConfigFileName)
            );
            Backups = new GridBackupService(this);
            Losses = new GridLossLog(this);
            Companion = new CompanionOperations(this);
            GridLossLog.Patch(new Harmony(Name), Log);
            ServerCommands.Register(Assembly.GetExecutingAssembly(), typeof(GridBackupsCommands));

            var schemaJson = ConfigStorage.SaveJson(Config);
            File.WriteAllText(Path.Combine(PluginDataPath, Name + ".schema.json"), schemaJson);

            if (
                PluginSdk.Clustering.PluginCluster.IsClusterProcess
                && !GridBackupService.ClusterStorageConfigured
            )
                throw new InvalidOperationException(
                    "This cluster has no shared storage: neither a storage service (CLUSTER_STORAGE) nor a shared directory (CLUSTER_SHARED_ROOT)"
                );
#if !PLUGIN_SDK_1_2
            if (
                PluginSdk.Clustering.PluginCluster.IsClusterProcess
                && GridBackupService.StorageService != null
            )
                throw new InvalidOperationException(
                    "This cluster has a storage service, which Grid Backups reaches through Plugin SDK contract 1.2: update Magnetar to 2.4.3.13 or later."
                );
#endif
            // The store is made at its first use, on a worker: nothing here touches the shared storage
            Log.Info("Loaded", new { PluginDataPath });
        }
        catch (Exception ex)
        {
            failed = true;
            // The commands may be registered already; they answer with this
            Backups = null;
            Losses = null;
            LoadError = ex.Message;
            Log.Critical("Failed to load", ex);
        }
    }

    public void Dispose()
    {
        try
        {
            configFile?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Critical("Dispose failed", ex);
        }
        finally
        {
            Instance = null;
        }
    }

    public void Update()
    {
        if (failed)
            return;

        try
        {
            Backups?.Update();
            Losses?.Update();
        }
        catch (Exception ex)
        {
            failed = true;
            Log.Critical("Update failed", ex);
        }
    }

    public bool BackupBeforeConcealment(List<MyObjectBuilder_CubeGrid> grids, long ownerIdentity) =>
        Backups?.BackupBeforeConcealment(grids, ownerIdentity) ?? false;

    public bool WouldBackupBeforeConcealment(List<MyCubeGrid> grids) =>
        Backups?.WouldBackupBeforeConcealment(grids) ?? false;

    public bool BackupGridsManuallyWithBuilders(
        List<MyObjectBuilder_CubeGrid> grids,
        long ownerIdentity
    ) => Backups?.BackupExternalBuilders(grids, ownerIdentity, respectMinDelay: false) ?? false;

    // The companion operations (docs/CompanionOperations.md). Quasar.Agent finds
    // these two members by reflection, so the plugin needs no Magnetar.Protocol
    // reference and loads where no Quasar.Agent is.
    public string QuasarCompanionPluginId => GridBackupService.PluginId;

    // The answer's payload JSON; an exception is a failed request, its message
    // the error. Not to be awaited on the game thread, where the operations
    // read game state.
    public async Task<string> HandleQuasarCompanionRequestAsync(
        string operation,
        string payloadJson,
        CancellationToken cancellationToken
    )
    {
        var companion =
            Companion
            ?? throw new InvalidOperationException(LoadError ?? "GridBackups is not loaded.");
        var reply = await companion.HandleAsync(operation, payloadJson, cancellationToken);
        return reply.Success ? reply.PayloadJson : throw new InvalidOperationException(reply.Error);
    }

    private static string ResolvePluginDataPath()
    {
        var root = ResolveQuasarRoot();
        return Create(Path.Combine(root, Name));
    }

    private static string ResolveQuasarRoot()
    {
        var quasarRoot = Environment.GetEnvironmentVariable("QUASAR_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(quasarRoot))
            return quasarRoot;

        var dsConfig = Environment.GetEnvironmentVariable("QUASAR_DS_CONFIG_PATH");
        var derived = TryGetQuasarRootFromPath(dsConfig);
        if (derived != null)
            return derived;

        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Quasar"
            );

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config",
            "Quasar"
        );
    }

    private static string Create(string path)
    {
        Directory.CreateDirectory(path);
        return path;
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
}
