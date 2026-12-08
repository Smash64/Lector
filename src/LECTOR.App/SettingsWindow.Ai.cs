using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Lector.Core;
using Lector.Infrastructure.ChatGpt;
using Lector.Infrastructure.ModelServices;
using Microsoft.Win32;

namespace Lector.App;

internal sealed partial class SettingsWindow
{
    internal bool GeminiCredentialChanged { get; private set; }
    internal bool DeepSeekCredentialChanged { get; private set; }

    private Func<LectorSettings, LectorSettings> AddAiSettings(ChatGptAiProvider chatGpt, DeepSeekAiProvider deepSeek,
        AiKeyStore geminiKeys, Func<Task> connectionChanged, LectorSettings current)
    {
        AddHeading("Ai.ServiceHeading");
        var picker = AddChoice("Ai.DefaultService");
        var lifetime = new CancellationTokenSource();
        var chatPanel = new StackPanel();
        var geminiPanel = new StackPanel();
        var deepSeekPanel = new StackPanel();
        var antigravityPanel = new StackPanel();
        var sections = new Dictionary<AiService, StackPanel>
        {
            [AiService.ChatGpt] = chatPanel,
            [AiService.GeminiCli] = geminiPanel,
            [AiService.DeepSeek] = deepSeekPanel,
            [AiService.AntigravityCli] = antigravityPanel
        };
        SetChoices(picker, [
            new(nameof(AiService.ChatGpt), "ChatGPT"),
            new(nameof(AiService.AntigravityCli), "Antigravity CLI"),
            new(nameof(AiService.GeminiCli), "Gemini CLI"),
            new(nameof(AiService.DeepSeek), "DeepSeek API")
        ], sections.ContainsKey(current.Service) ? current.Service.ToString() : nameof(AiService.ChatGpt));
        foreach (var section in sections.Values) panel.Children.Add(section);
        picker.SelectionChanged += (_, _) => SwitchSection();
        SwitchSection();
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
        };

        var chat = AddChatGptSettings(chatGpt, connectionChanged, current, chatPanel);
        var gemini = AddCliFields(geminiPanel, current.GeminiPath, current.GeminiModel, null, antigravity: false);
        var geminiCredential = new CredentialEditor(geminiPanel, geminiKeys);
        var geminiActions = new WrapPanel();
        geminiPanel.Children.Add(geminiActions);
        AddTest(geminiPanel, geminiActions, lifetime.Token, async ct =>
        {
            var cli = new GeminiCliAiProvider(geminiKeys, TextValue(gemini.Path));
            await cli.TestAsync(geminiCredential.PendingKey(), TextValue(gemini.Model), ct, useSavedKey: !geminiCredential.Removing);
            return "Ai.TestPassed";
        });
        AddLink(geminiActions, "Ai.CliSetupGuide", "https://geminicli.com/docs/get-started/installation/");

        var antigravity = AddCliFields(antigravityPanel, current.AntigravityPath, current.AntigravityModel,
            current.AntigravityEffort, antigravity: true);
        var antigravityActions = new WrapPanel();
        antigravityPanel.Children.Add(antigravityActions);
        AddTest(antigravityPanel, antigravityActions, lifetime.Token, async ct =>
        {
            var cli = new AntigravityCliAiProvider(TextValue(antigravity.Path));
            await cli.TestAsync(TextValue(antigravity.Model), ReadChoice(antigravity.Effort!), ct);
            return "Ai.TestPassed";
        });
        AddLink(antigravityActions, "Ai.CliSetupGuide", "https://antigravity.google/docs/install/?tab=cli");

        var deepSeekCredential = new CredentialEditor(deepSeekPanel, deepSeek.Keys);
        var deepSeekChoices = AddDeepSeekSettings(deepSeekPanel, deepSeek, deepSeekCredential, current, lifetime.Token);

        return settings =>
        {
            var (chatModel, chatEffort) = chat();
            var (deepSeekModel, deepSeekEffort) = deepSeekChoices();
            var geminiKey = geminiCredential.PendingKey();
            var deepSeekKey = deepSeekCredential.PendingKey();
            GeminiCredentialChanged |= geminiCredential.Commit(geminiKey);
            DeepSeekCredentialChanged |= deepSeekCredential.Commit(deepSeekKey);
            return settings with
            {
                Service = SelectedService(), ModelId = chatModel, ReasoningEffort = chatEffort,
                GeminiPath = TextValue(gemini.Path), GeminiModel = TextValue(gemini.Model),
                DeepSeekModel = deepSeekModel, DeepSeekEffort = deepSeekEffort,
                AntigravityPath = TextValue(antigravity.Path), AntigravityModel = TextValue(antigravity.Model),
                AntigravityEffort = ReadChoice(antigravity.Effort!)
            };
        };

        AiService SelectedService() => Enum.TryParse<AiService>(ReadChoice(picker), out var value) ? value : AiService.ChatGpt;

        void SwitchSection()
        {
            var currentService = SelectedService();
            foreach (var (service, section) in sections)
                section.Visibility = service == currentService ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private (TextBox Path, TextBox Model, ComboBox? Effort) AddCliFields(Panel section,
        string? executable, string? selectedModel, string? selectedEffort, bool antigravity)
    {
        AddHelp(section, antigravity ? "Ai.AntigravityHelp" : "Ai.GeminiHelp");
        var path = new TextBox { Text = executable ?? "", MaxLength = 2048, MinWidth = 100, VerticalAlignment = VerticalAlignment.Center };
        var pathRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var pick = new Button { Margin = new Thickness(6, 0, 0, 0) };
        pick.SetResourceReference(ContentControl.ContentProperty, "Ai.Browse");
        DockPanel.SetDock(pick, Dock.Right);
        pathRow.Children.Add(pick);
        pathRow.Children.Add(path);
        AddField(section, "Ai.CliPath", pathRow, path);
        path.SetResourceReference(ToolTipProperty, "Ai.CliAutoPath");
        pick.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog
            {
                Title = Localizer.Text("Ai.CliPath"), CheckFileExists = true,
                Filter = antigravity ? "Antigravity CLI (*.exe)|*.exe" : "Gemini CLI (*.cmd;*.exe;*.js;*.mjs)|*.cmd;*.exe;*.js;*.mjs"
            };
            if (dialog.ShowDialog(this) == true) path.Text = dialog.FileName;
        };

        var model = new TextBox { Text = selectedModel ?? "", MaxLength = 120, Margin = new Thickness(0, 0, 0, 6) };
        AddField(section, "Ai.CliModel", model, model);
        model.SetResourceReference(ToolTipProperty, antigravity ? "Ai.AntigravityModelHelp" : "Ai.GeminiModelHelp");
        if (!antigravity) return (path, model, null);

        var effort = AddChoice("Settings.ReplyEffort", section);
        SetEfforts(effort, ["low", "medium", "high", "xhigh", "max"], selectedEffort);
        EventHandler relabel = (_, _) => SetEfforts(effort, ["low", "medium", "high", "xhigh", "max"], ReadChoice(effort));
        Localizer.Changed += relabel;
        Closed += (_, _) => Localizer.Changed -= relabel;
        return (path, model, effort);
    }

    private Func<(string? Model, string? Effort)> AddDeepSeekSettings(Panel section, DeepSeekAiProvider provider,
        CredentialEditor credential, LectorSettings current, CancellationToken lifetime)
    {
        var model = AddChoice("Settings.DefaultModel", section);
        var effort = AddChoice("Settings.ReplyEffort", section);
        IReadOnlyList<AiModelInfo> available = [];
        var rendering = false;
        var modelId = current.DeepSeekModel;
        var effortId = current.DeepSeekEffort;
        var actions = new WrapPanel();
        section.Children.Add(actions);
        var discover = AddTest(section, actions, lifetime, async ct =>
        {
            available = await provider.DiscoverModelsAsync(credential.PendingKey(), ct, useSavedKey: !credential.Removing);
            ct.ThrowIfCancellationRequested();
            Render();
            return available.Count == 0 ? "Settings.ModelsEmpty" : "Ai.TestPassed";
        });
        AddLink(actions, "Ai.DeepSeekKeyLink", "https://platform.deepseek.com/api_keys");

        var initialized = false;
        async Task InitializeAsync()
        {
            if (initialized || lifetime.IsCancellationRequested || !IsLoaded || !section.IsVisible) return;
            initialized = true;
            if (provider.Keys.IsConfigured) await discover();
        }
        section.IsVisibleChanged += async (_, _) => await InitializeAsync();
        Loaded += async (_, _) => await InitializeAsync();
        model.SelectionChanged += (_, _) =>
        {
            if (rendering) return;
            modelId = ReadChoice(model);
            if (effortId is not null && !Levels().Contains(effortId, StringComparer.Ordinal)) effortId = null;
            Render();
        };
        effort.SelectionChanged += (_, _) => { if (!rendering) effortId = ReadChoice(effort); };
        EventHandler relabel = (_, _) => Render();
        Localizer.Changed += relabel;
        Closed += (_, _) => Localizer.Changed -= relabel;
        Render();
        return () => (modelId, effortId);

        IReadOnlyList<string> Levels() => available.FirstOrDefault(entry => entry.Id == (modelId ?? "deepseek-flash"))?.ReasoningEfforts
            ?? ["none", "low", "high", "max"];

        void Render()
        {
            rendering = true;
            try
            {
                var automatic = Localizer.Text("Ai.DeepSeekAutomatic");
                SetChoices(model, new[] { new Choice("", automatic) }.Concat(available.Select(entry => new Choice(entry.Id, entry.Name))), modelId);
                SetEfforts(effort, Levels(), effortId);
            }
            finally { rendering = false; }
        }
    }

    private static Func<Task> AddTest(Panel section, Panel actions, CancellationToken lifetime,
        Func<CancellationToken, Task<string>> test)
    {
        var button = AddAction(actions, "Ai.TestConnection");
        var feedback = AddHelp(section, null);
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        button.Click += async (_, _) => await RunAsync();
        return RunAsync;

        async Task RunAsync()
        {
            if (!button.IsEnabled || lifetime.IsCancellationRequested) return;
            button.IsEnabled = false;
            feedback.SetResourceReference(TextBlock.TextProperty, "Ai.TestWorking");
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            request.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                var message = await test(request.Token);
                if (!lifetime.IsCancellationRequested) feedback.SetResourceReference(TextBlock.TextProperty, message);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (OperationCanceledException)
            {
                feedback.SetResourceReference(TextBlock.TextProperty, "Ai.RequestNetwork");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!lifetime.IsCancellationRequested)
                    feedback.SetResourceReference(TextBlock.TextProperty, ConversationManager.RequestErrorResource(error));
            }
            finally { if (!lifetime.IsCancellationRequested) button.IsEnabled = true; }
        }
    }

    private static void AddLink(Panel actions, string label, string url)
    {
        var button = AddAction(actions, label);
        button.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { }
        };
    }

    private static TextBlock AddHelp(Panel section, string? key)
    {
        var help = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        help.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        if (key is not null) help.SetResourceReference(TextBlock.TextProperty, key);
        section.Children.Add(help);
        return help;
    }

    private static void AddField(Panel section, string key, FrameworkElement visual, Control target)
    {
        var label = new Label { Target = target, Padding = new Thickness(0, 4, 0, 3) };
        label.SetResourceReference(ContentControl.ContentProperty, key);
        target.SetResourceReference(AutomationProperties.NameProperty, key);
        section.Children.Add(label);
        section.Children.Add(visual);
    }

    private static string? TextValue(TextBox control) => control.Text.Trim() is { Length: > 0 } text ? text : null;

    private static void SetEfforts(ComboBox control, IEnumerable<string> levels, string? selected) =>
        SetChoices(control, new[] { new Choice("", Localizer.Text("Settings.EffortAutomatic")) }
            .Concat(levels.Select(level => new Choice(level, EffortLabel(level)))), selected);

    private sealed class CredentialEditor
    {
        private readonly AiKeyStore keys;
        private readonly PasswordBox input = new() { MaxLength = 512, Margin = new Thickness(0, 0, 0, 6) };
        private readonly TextBlock status;
        private readonly Button clear;
        internal bool Removing { get; private set; }

        internal CredentialEditor(Panel section, AiKeyStore keys)
        {
            this.keys = keys;
            AddField(section, "Ai.ApiKey", input, input);
            status = AddHelp(section, null);
            var actions = new WrapPanel();
            section.Children.Add(actions);
            clear = AddAction(actions, "Ai.ClearSavedKey");
            clear.Click += (_, _) => { input.Clear(); Removing = true; Render(); };
            input.PasswordChanged += (_, _) =>
            {
                using var password = input.SecurePassword;
                if (password.Length > 0) Removing = false;
                Render();
            };
            Render();
        }

        internal string? PendingKey()
        {
            var key = input.Password.Trim();
            if (key.Length == 0) return null;
            if (!AiKeyStore.IsValid(key)) throw new AiProviderException(AiRequestFailure.Credentials);
            return key;
        }

        internal bool Commit(string? key)
        {
            if (key is null && !Removing) return false;
            keys.Write(key);
            input.Clear();
            Removing = false;
            Render();
            return true;
        }

        private void Render()
        {
            var key = Removing ? "Ai.KeyWillBeCleared" : keys.HasSavedKey ? "Ai.KeyStored" :
                keys.HasEnvironmentKey ? "Ai.KeyFromEnvironment" : "Ai.KeyMissing";
            status.SetResourceReference(TextBlock.TextProperty, key);
            clear.Visibility = keys.HasSavedKey && !Removing ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
