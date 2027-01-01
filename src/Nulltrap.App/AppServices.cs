using System.IO;
using System.Net.Http;
using System.Reflection;

using Nulltrap.Core.Bootstrapping;
using Nulltrap.Core.FastFlags;
using Nulltrap.Core.Installation;
using Nulltrap.Core.Maintenance;
using Nulltrap.Core.Modifications;
using Nulltrap.Core.Packages;
using Nulltrap.Core.Plugins;
using Nulltrap.Core.Presence;
using Nulltrap.Core.Profiles;
using Nulltrap.Core.Roblox;
using Nulltrap.Core.Sessions;
using Nulltrap.Core.Settings;
using Nulltrap.Core.State;
using Nulltrap.Core.Updating;
using Nulltrap.Platform.Abstractions;
using Nulltrap.Platform.Windows;

using CoreDeploymentClient = Nulltrap.Core.Deployment.DeploymentClient;

namespace Nulltrap.App;

public sealed class AppServices : IDisposable
{
    private readonly HttpClient _http;

    private bool _watching;

    public AppServices()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"Nulltrap/{Version}");

        Paths = new WindowsApplicationPaths();
        Protocols = new WindowsProtocolRegistrar();
        Shortcuts = new WindowsShortcutManager();
        UninstallEntry = new WindowsUninstallEntry();
        ProcessLauncher = new WindowsProcessLauncher();
        Remover = new WindowsDeferredRemover();
        Startup = new WindowsStartupEntry();
        Instances = new WindowsInstanceLockFactory();
        Memory = new WindowsMemoryTrimmer();
        Cache = new CacheSweeper();

        StateStore = new InstallStateStore(Paths);
        Settings = new SettingsStore(Paths);
        FastFlags = new FastFlagManager(Paths);
        Profiles = new ProfileStore(Paths);
        Plugins = new PluginKeeper(Paths, Version);
        Deployment = new CoreDeploymentClient(_http);
        Downloader = new PackageDownloader(_http, Paths);
        Bootstrapper = new ClientBootstrapper(Deployment, Downloader, Paths, StateStore);
        Installer = new Installer(Paths, Protocols, Shortcuts, UninstallEntry);
        Jobs = new InstallJobs(Bootstrapper);
        Updates = new ClientUpdateWatcher(Deployment, StateStore, Jobs);
        Mods = Bootstrapper.Mods;
        Mods.Enabled = Settings.Load().Mods;

        Games = new GameInfoClient(_http);
        Locator = new ServerLocator(_http);
        Discover = new DiscoverClient(_http);
        Servers = new ServerBrowser(_http);
        Accounts = new AccountInfoClient(_http);
        LauncherUpdates = new LauncherUpdateClient(_http);
        Sessions = new SessionTracker();
        History = new SessionHistoryStore(Paths);
        Recorder = new SessionRecorder(Sessions, Games, History);
        LogWatcher = new RobloxLogWatcher(RobloxLogWatcher.DefaultDirectory, Sessions);
        PresenceTransports = new WindowsPresenceTransportFactory();
    }

    public static string Version { get; } =
        typeof(AppServices).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? "0.0.0";

    public static string CurrentExecutablePath { get; } =
        Environment.ProcessPath
        ?? Path.Combine(AppContext.BaseDirectory, $"{Installer.ProductName}.exe");

    public IApplicationPaths Paths { get; }

    public IProtocolRegistrar Protocols { get; }

    public IShortcutManager Shortcuts { get; }

    public IUninstallEntry UninstallEntry { get; }

    public IProcessLauncher ProcessLauncher { get; }

    public IDeferredRemover Remover { get; }

    public IStartupEntry Startup { get; }

    public IInstanceLockFactory Instances { get; }

    public void ApplyStartup()
    {
        string exe = Installer.IsInstalled ? Installer.InstalledExecutablePath : CurrentExecutablePath;

        if (Settings.Load().RunAtStartup)
        {
            Startup.Register(exe, "-background");
            return;
        }

        Startup.Remove();
    }

    public IMemoryTrimmer Memory { get; }

    public CacheSweeper Cache { get; }

    public InstallStateStore StateStore { get; }

    public SettingsStore Settings { get; }

    public FastFlagManager FastFlags { get; }

    public ProfileStore Profiles { get; }

    public PluginKeeper Plugins { get; }

    public CoreDeploymentClient Deployment { get; }

    public PackageDownloader Downloader { get; }

    public ClientBootstrapper Bootstrapper { get; }

    public Installer Installer { get; }

    public InstallJobs Jobs { get; }

    public ClientUpdateWatcher Updates { get; }

    public ModManager Mods { get; }

    public GameInfoClient Games { get; }

    public DiscoverClient Discover { get; }

    public ServerBrowser Servers { get; }

    public AccountInfoClient Accounts { get; }

    public LauncherUpdateClient LauncherUpdates { get; }

    public SessionTracker Sessions { get; }

    public SessionHistoryStore History { get; }

    public SessionRecorder Recorder { get; }

    public RobloxLogWatcher? LogWatcher { get; private set; }

    public ServerLocator Locator { get; }

    public IPresenceTransportFactory PresenceTransports { get; }

    public PresenceService? Presence { get; private set; }

    public void KeepHandlersRegistered()
    {
        if (!Installer.IsInstalled)
        {
            return;
        }

        string handler = Installer.InstalledExecutablePath;
        bool wantStudio = Settings.Load().RegisterStudio;

        foreach (LaunchTarget target in Enum.GetValues<LaunchTarget>())
        {
            if (target == LaunchTarget.Studio && !wantStudio)
            {
                continue;
            }

            try
            {
                if (!Protocols.IsRegistered(target, handler))
                {
                    Protocols.Register(target, handler);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
            }
        }
    }

    public static void CloseRoblox()
    {
        foreach (System.Diagnostics.Process client in System.Diagnostics.Process.GetProcessesByName("RobloxPlayerBeta"))
        {
            try
            {
                if (!client.CloseMainWindow() || !client.WaitForExit(3000))
                {
                    client.Kill();
                }
            }
            catch (Exception failure) when (failure is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            finally
            {
                client.Dispose();
            }
        }
    }

    public GameProfile? PrepareFor(long placeId, string versionDirectory)
    {
        GameProfile? profile = Profiles.ApplyTo(versionDirectory, placeId, FastFlags.Load(), Plugins.Flags);

        Profiles.ApplySettings(profile);

        if (profile?.Mods is bool wanted)
        {
            bool was = Mods.Enabled;

            try
            {
                Mods.Enabled = wanted;
                Mods.ApplyTo(versionDirectory);
            }
            finally
            {
                Mods.Enabled = was;
            }
        }

        return profile;
    }

    public static bool RobloxIsRunning() =>
        System.Diagnostics.Process.GetProcessesByName("RobloxPlayerBeta").Length > 0
        || System.Diagnostics.Process.GetProcessesByName("RobloxStudioBeta").Length > 0;

    public SweepReport? SweepCache(bool asked = false)
    {
        NulltrapSettings settings = Settings.Load();

        if (!asked && !CacheSchedule.Due(settings.CacheSweep, settings.LastCacheSweep, DateTimeOffset.UtcNow))
        {
            return null;
        }

        if (RobloxIsRunning())
        {
            return null;
        }

        SweepReport report = Cache.Sweep();

        settings.LastCacheSweep = DateTimeOffset.UtcNow;
        Settings.Save(settings);

        return report;
    }

    public void StartClientUpdates()
    {
        NulltrapSettings settings = Settings.Load();

        if (!settings.AutomaticClientUpdates)
        {
            return;
        }

        Updates.Channel = settings.DeploymentChannel;
        Updates.Start();
    }

    public void ApplyClientUpdates()
    {
        NulltrapSettings settings = Settings.Load();

        Updates.Channel = settings.DeploymentChannel;

        if (settings.AutomaticClientUpdates)
        {
            Updates.Start();
        }
        else
        {
            Updates.Stop();
        }
    }

    public void StartPlugins()
    {
        Plugins.Start(Settings.Load().EnabledPlugins);
    }

    public void StartTracking()
    {
        _watching = false;
        ApplyMonitoring();
    }

    public void ApplyMonitoring()
    {
        bool wanted = Settings.Load().Monitoring;

        if (wanted == _watching)
        {
            return;
        }

        if (wanted)
        {
            LogWatcher = new RobloxLogWatcher(RobloxLogWatcher.DefaultDirectory, Sessions);
            Recorder.Start();
            LogWatcher.Start();
        }
        else
        {
            LogWatcher?.Dispose();
            LogWatcher = null;
            Recorder.Dispose();
        }

        _watching = wanted;
    }

    public void StartPresence()
    {
        NulltrapSettings settings = Settings.Load();

        Presence?.Dispose();
        Presence = null;

        string applicationId = PresenceService.ApplicationId(settings.DiscordApplicationId);

        if (!settings.Monitoring || !settings.DiscordPresence || string.IsNullOrWhiteSpace(applicationId))
        {
            return;
        }

        var discord = new DiscordPresenceClient(PresenceTransports, applicationId);
        Presence = new PresenceService(discord, Games, Sessions, Accounts, Locator)
        {
            Options = settings.PresenceOptions,
        };

        Presence.Start();
    }

    public void Dispose()
    {
        Updates.Dispose();
        Jobs.Dispose();
        Recorder.Dispose();
        Plugins.Dispose();
        Presence?.Dispose();
        LogWatcher?.Dispose();
        _http.Dispose();
    }
}
