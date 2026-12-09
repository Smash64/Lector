using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Threading;
using Lector.App.SentenceStudio;
using Lector.Core;
using Lector.Infrastructure.ChatGpt;
using Lector.Infrastructure.ModelServices;
using Lector.Infrastructure.Persistence;

namespace Lector.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--self-test", var fixture])
            return PortableSmoke.RunAsync(fixture).GetAwaiter().GetResult();
        return AppBuilder.Configure<MacApplication>().UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnMainWindowClose);
    }
}

internal sealed class MacApplication : Application
{
    private Workspace? workspace;
    private MacWorkspaceActivation? activation;
    private MacWorkspaceActivation? configurationActivation;

    public override void Initialize() => LectorTheme.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Localizer.SetLanguage(null);
            try
            {
                workspace = Workspace.OpenConfigured(desktop.Args ?? []);
                LectorTheme.Apply(workspace.Settings.Theme, workspace.Settings.ThemeColor,
                    workspace.Settings.CustomThemeBackground, workspace.Settings.CustomThemeForeground);
                var reader = new ReaderWindow(workspace);
                desktop.MainWindow = reader;
                activation = new MacWorkspaceActivation(workspace.DirectoryPath, reader.ActivateWorkspace);
                if (workspace.ConfigurationPath is { } configuration)
                    configurationActivation = new MacWorkspaceActivation(configuration, reader.ActivateWorkspace);
                desktop.Exit += (_, _) =>
                {
                    activation?.Dispose();
                    configurationActivation?.Dispose();
                    workspace.Dispose();
                };
            }
            catch (WorkspaceAlreadyOpenException error)
            {
                Dispatcher.UIThread.Post(async () =>
                {
                    await MacWorkspaceActivation.RequestAsync(error.DirectoryPath);
                    desktop.Shutdown();
                });
            }
            catch (Exception error)
            {
                desktop.MainWindow = new Avalonia.Controls.Window
                {
                    Title = "LECTOR", Width = 500, Height = 180,
                    Content = new Avalonia.Controls.TextBlock
                    {
                        Margin = new Thickness(24), TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = error.Message
                    }
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    internal static void ApplyTheme(string? theme) => LectorTheme.Apply(theme);

}

internal sealed class Workspace : IDisposable
{
    private readonly FileStream lease;
    private readonly FileStream legacyLease;
    private readonly SettingsStore settingsStore;
    private FileStream? configurationLease;
    private MacDataLocation? dataLocation;
    private bool disposed;
    internal string? ConfigurationPath => dataLocation?.ConfigurationPath;
    internal bool CanChangeDataDirectory => dataLocation is not null;
    internal string? PendingDataDirectory => dataLocation?.Read().PendingDirectory;
    internal string? StartupWarning { get; private set; }
    internal static string DefaultDataDirectory
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Application Support", "LECTOR") :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LECTOR");
        }
    }
    internal string DirectoryPath { get; }
    internal LectorSettings Settings { get; private set; }
    internal ChatGptAiProvider ChatGpt { get; }
    internal DeepSeekAiProvider DeepSeek { get; }
    internal AiKeyStore DeepSeekKeys { get; }
    internal AiKeyStore GeminiKeys { get; }
    internal ConversationManager Chat { get; }
    internal SentenceStudioHistory Studio { get; }
    internal string? OcrLanguage { get; set; }

    internal Workspace(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        DirectoryPath = directory;
        Directory.CreateDirectory(directory);
        settingsStore = new SettingsStore(directory);
        Settings = settingsStore.Read();
        Localizer.SetLanguage(Settings.InterfaceLanguage);
        lease = MacDataLocation.Acquire(directory);
        try { legacyLease = new FileStream(Path.Combine(directory, ".lector-instance"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            lease.Dispose();
            throw new WorkspaceAlreadyOpenException(directory);
        }
        ChatGpt = new ChatGptAiProvider(directory);
        DeepSeek = new DeepSeekAiProvider(directory);
        DeepSeekKeys = new AiKeyStore(directory, DeepSeekAiProvider.CredentialFileName, "DEEPSEEK_API_KEY");
        GeminiKeys = new AiKeyStore(directory, GeminiCliAiProvider.CredentialFileName, "GEMINI_API_KEY");
        Studio = new SentenceStudioHistory(directory);
        var logger = new LocalLogger(Path.Combine(directory, "Logs"));
        Chat = new ConversationManager(new SqliteConversationRepository(directory), ChatGpt, () => Settings,
            error => logger.Warn(11, error)) { SelectAiService = Provider };
        OcrLanguage = Settings.OcrLanguage;
    }

    internal static Workspace OpenConfigured(string[] args)
    {
        var index = Array.IndexOf(args, "--data-dir");
        if (index >= 0)
        {
            if (index + 1 == args.Length || !Path.IsPathFullyQualified(args[index + 1]))
                throw new ArgumentException("--data-dir requires an absolute path.");
            return new Workspace(args[index + 1]);
        }
        var configuration = DefaultDataDirectory + "-Configuration";
        var location = new MacDataLocation(Path.Combine(configuration, "data-location.json"));
        var configurationLock = MacDataLocation.Acquire(location.ConfigurationPath);
        try
        {
            var saved = location.Read();
            var directory = saved.ActiveDirectory;
            if (!Directory.Exists(directory) && !string.Equals(directory, DefaultDataDirectory, StringComparison.Ordinal))
                throw new IOException(Localizer.Text("Settings.DataFolderUnavailable"));
            string? warning = null;
            if (saved.PendingDirectory is not null)
            {
                try { directory = location.ResolvePending(saved); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                {
                    warning = Localizer.Text("Settings.DataFolderMigrationFailed") + Environment.NewLine + error.Message;
                }
            }
            var workspace = new Workspace(directory)
            {
                configurationLease = configurationLock, dataLocation = location, StartupWarning = warning
            };
            return workspace;
        }
        catch
        {
            configurationLock.Dispose();
            throw;
        }
    }

    internal Task ScheduleDataDirectoryAsync(string? path)
    {
        if (dataLocation is null) throw new InvalidOperationException(Localizer.Text("Settings.DataFolderOverride"));
        dataLocation.Schedule(DirectoryPath, path);
        return Task.CompletedTask;
    }

    internal IAiProvider Provider(LectorSettings settings) => settings.Service switch
    {
        AiService.GeminiCli => new GeminiCliAiProvider(GeminiKeys, settings.GeminiPath),
        AiService.AntigravityCli => new AntigravityCliAiProvider(settings.AntigravityPath),
        AiService.DeepSeek => DeepSeek,
        _ => ChatGpt
    };

    internal async Task ApplySettingsAsync(LectorSettings settings)
    {
        var previous = Settings;
        settingsStore.Write(settings);
        Settings = settings;
        OcrLanguage = settings.OcrLanguage;
        Localizer.SetLanguage(settings.InterfaceLanguage);
        LectorTheme.Apply(settings.Theme, settings.ThemeColor, settings.CustomThemeBackground, settings.CustomThemeForeground);
        await Chat.RefreshConnectionAsync(accountChanged: previous.Service != settings.Service ||
            previous.GeminiPath != settings.GeminiPath || previous.AntigravityPath != settings.AntigravityPath);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Chat.Dispose();
        ChatGpt.Dispose();
        DeepSeek.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        legacyLease.Dispose();
        lease.Dispose();
        configurationLease?.Dispose();
    }
}
