using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Lector.Core;
using Lector.Infrastructure.ModelServices;
using static Lector.App.DesktopUi;
using static Lector.App.Localizer;

namespace Lector.App;

internal sealed class PreferencesWindow : Window
{
    private sealed record Choice(string? Value, string Label) { public override string ToString() => Label; }
    private sealed class ProviderFields
    {
        internal StackPanel Panel { get; } = new() { Spacing = 0 };
        internal TextBox Path { get; } = Input();
        internal TextBox CliModel { get; } = Input();
        internal ComboBox Model { get; } = new();
        internal ComboBox Effort { get; } = new();
        internal TextBox Key { get; } = new() { PasswordChar = '●', MaxLength = 512 };
        internal TextBlock KeyStatus { get; } = DesktopUi.Text(null);
        internal TextBlock Feedback { get; } = DesktopUi.Text(null);
        internal TextBlock Connection { get; } = DesktopUi.Text(null);
        internal WrapPanel Actions { get; } = new();
        internal IReadOnlyList<AiModelInfo> Catalog { get; set; } = [];
        internal AiKeyStore? Keys { get; init; }
        internal bool RemoveKey { get; set; }
    }

    private readonly Workspace workspace;
    private readonly StackPanel panel = new() { Margin = new Thickness(20), Spacing = 0 };
    private readonly Dictionary<AiService, ProviderFields> providers = [];
    private readonly ComboBox service = new();
    private readonly ComboBox language = new();
    private readonly ComboBox response = new();
    private readonly ComboBox translation = new();
    private readonly ComboBox theme = new();
    private readonly ThemeColorPicker themeColors;
    private readonly ComboBox font = new();
    private readonly ComboBox ocr = new();
    private readonly ComboBox accounts = new();
    private readonly TextBlock folder = DesktopUi.Text(null);
    private readonly TextBlock folderDetails = DesktopUi.Text(null);
    private readonly TextBlock status = DesktopUi.Text(null);
    private readonly List<Action> relabel = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<AiService> testing = [];
    private CancellationTokenSource? request;
    private bool updating;
    private bool saved;
    private bool saving;
    private bool loadingAccounts;
    private bool closed;
    private AiService currentService;

    internal PreferencesWindow(Workspace workspace)
    {
        this.workspace = workspace;
        var current = workspace.Settings;
        currentService = current.Service;
        themeColors = new ThemeColorPicker(current);
        Width = 590;
        Height = 660;
        MinWidth = 420;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Scroll(panel);
        AddHeading("Ai.ServiceHeading");
        AddField(panel, "Ai.DefaultService", service);
        SetChoices(service, [new(nameof(AiService.ChatGpt), "ChatGPT"), new(nameof(AiService.AntigravityCli), "Antigravity CLI"),
            new(nameof(AiService.GeminiCli), "Gemini CLI"), new(nameof(AiService.DeepSeek), "DeepSeek API")], current.Service.ToString());
        foreach (var kind in Enum.GetValues<AiService>())
        {
            var fields = new ProviderFields { Keys = kind switch { AiService.GeminiCli => workspace.GeminiKeys, AiService.DeepSeek => workspace.DeepSeekKeys, _ => null } };
            providers.Add(kind, fields);
            panel.Children.Add(fields.Panel);
            var (id, effort) = (current with { Service = kind }).ActiveModel();
            fields.CliModel.Text = id;
            fields.Path.Text = kind == AiService.GeminiCli ? current.GeminiPath : current.AntigravityPath;
            BuildProvider(kind, fields, id, effort);
        }
        AddHeading("Settings.Appearance");
        AddField(panel, "Settings.ChatFontSize", font);
        SetChoices(font, LectorSettings.ChatFontSizes.Select(size => new Choice(size.ToString(), size.ToString())), current.ChatFontSize.ToString());
        AddField(panel, "Settings.InterfaceLanguage", language);
        AddField(panel, "Settings.ResponseLanguage", response);
        AddField(panel, "Settings.TranslationLanguage", translation);
        AddField(panel, "Settings.Theme", theme);
        AddField(panel, "Settings.ThemeColors", themeColors);
        themeColors.Changed += (_, _) =>
        {
            if (Selected(theme) == "dark") theme.SelectedIndex = 0;
            else ApplyColors();
        };
        AddHeading("Settings.OfflineOcr");
        AddField(panel, "Settings.OcrLanguage", ocr);
        var ocrHelp = DesktopUi.Text(null);
        ocrHelp.Classes.Add("muted");
        relabel.Add(() => ocrHelp.Text = Mac("Apple Vision recognizes text on this Mac. Choose the language of the captured content.",
            "Apple Vision 在本机识别文字。请选择所捕获内容的语言。", "Apple Vision reconnaît le texte sur ce Mac. Choisissez la langue du contenu capturé."));
        panel.Children.Add(ocrHelp);
        var shortcuts = DesktopUi.Text(null);
        shortcuts.Margin = new Thickness(0, 10, 0, 4);
        relabel.Add(() => shortcuts.Text = Mac("⌥⇧S  Capture region  ·  ⌥⇧T  Extract text  ·  ⌥⇧Space  Floating chat",
            "⌥⇧S  框选截图  ·  ⌥⇧T  提取文字  ·  ⌥⇧空格  悬浮会话",
            "⌥⇧S  Capturer une zone  ·  ⌥⇧T  Extraire le texte  ·  ⌥⇧Espace  Conversation flottante"));
        panel.Children.Add(shortcuts);
        var permissionActions = Tools(Button(Mac("Accessibility", "辅助功能", "Accessibilité"), () => MacDesktop.OpenPermissionSettings("Privacy_Accessibility")),
            Button(Mac("Screen Recording", "屏幕录制", "Enregistrement de l’écran"), () => MacDesktop.OpenPermissionSettings("Privacy_ScreenCapture")));
        panel.Children.Add(permissionActions);
        AddHeading("Settings.LocalData");
        panel.Children.Add(folder);
        folderDetails.Classes.Add("muted");
        folderDetails.Margin = new Thickness(0, 4, 0, 4);
        panel.Children.Add(folderDetails);
        var folderActions = Tools(Action("Settings.OpenDataFolder", () => Run(() =>
        {
            Process.Start(new ProcessStartInfo(workspace.DirectoryPath) { UseShellExecute = true });
            return Task.CompletedTask;
        })), Action("Settings.ChangeDataFolder", () => Run(ChangeFolder)), Action("Settings.CancelDataFolderChange", () => Run(async () =>
        {
            await workspace.ScheduleDataDirectoryAsync(null);
            RefreshFolder();
        })));
        folderActions.Children[1].IsVisible = workspace.CanChangeDataDirectory;
        folderActions.Children[2].IsVisible = workspace.CanChangeDataDirectory;
        panel.Children.Add(folderActions);
        status.Classes.Add("danger");
        panel.Children.Add(status);
        relabel.Add(RefreshFolder);
        RefreshLanguageChoices(current.InterfaceLanguage, current.ResponseLanguage, current.TranslationLanguage, current.Theme, current.OcrLanguage ?? current.Language);
        ApplyLabels();
        SwitchProvider();
        service.SelectionChanged += (_, _) => { if (updating) return; currentService = Enum.TryParse<AiService>(Selected(service), out var kind) ? kind : AiService.ChatGpt; SwitchProvider(); _ = InitializeProvider(); };
        language.SelectionChanged += (_, _) => { if (!updating) Localizer.SetLanguage(Selected(language)); };
        theme.SelectionChanged += (_, _) =>
        {
            if (updating) return;
            themeColors.SetMode(Selected(theme));
            ApplyColors();
        };
        font.SelectionChanged += (_, _) => { if (!updating && int.TryParse(Selected(font), out var size)) Application.Current!.Resources["ChatContentFontSize"] = (double)size; };
        Localizer.Changed += LanguageChanged;
        Opened += async (_, _) => await InitializeProvider();
        Closing += (_, args) =>
        {
            if (saved) return;
            args.Cancel = true;
            if (!saving) _ = SaveAndClose();
        };
        Closed += (_, _) =>
        {
            closed = true;
            Localizer.Changed -= LanguageChanged;
            lifetime.Cancel();
            request?.Cancel();
            lifetime.Dispose();
        };
    }

    private void BuildProvider(AiService kind, ProviderFields fields, string? model, string? effort)
    {
        var section = fields.Panel;
        fields.Path.MaxLength = 2048;
        fields.CliModel.MaxLength = 120;
        if (kind == AiService.ChatGpt)
        {
            section.Children.Add(fields.Connection);
            AddHelp(section, "Settings.SiwcHelp");
            accounts.MinWidth = 230;
            accounts.HorizontalAlignment = HorizontalAlignment.Left;
            section.Children.Add(accounts);
            var actions = Tools(Action("Settings.SiwcSignIn", () => Run(() => SignIn(false))),
                Action("Settings.SiwcAddAccount", () => Run(() => SignIn(true))),
                Action("Settings.SiwcDisconnect", () => Run(async () =>
                {
                    await workspace.ChatGpt.SignOutAsync(lifetime.Token);
                    await workspace.Chat.RefreshConnectionAsync(accountChanged: true);
                    await LoadAccounts();
                })), Action("Common.Cancel", () => { request?.Cancel(); return Task.CompletedTask; }),
                Action("Settings.SiwcManage", () => OpenUrl("https://chatgpt.com/settings/usage")));
            CopyActions(fields.Actions, actions);
            section.Children.Add(fields.Actions);
            accounts.SelectionChanged += (_, _) =>
            {
                if (loadingAccounts || Selected(accounts) is not { } id) return;
                _ = Run(async () => { await workspace.ChatGpt.SelectAccountAsync(id, lifetime.Token); await workspace.Chat.RefreshConnectionAsync(true); });
            };
        }
        if (kind is AiService.GeminiCli or AiService.AntigravityCli)
        {
            AddHelp(section, kind == AiService.GeminiCli ? "Ai.GeminiHelp" : "Ai.AntigravityHelp");
            var row = new DockPanel();
            var browse = Action("Ai.Browse", () => Run(async () =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = TextKey("Ai.CliPath"), AllowMultiple = false });
                if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) fields.Path.Text = path;
            }));
            browse.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            row.Children.Add(fields.Path);
            ToolTip.SetTip(fields.Path, TextKey("Ai.CliAutoPath"));
            AddField(section, "Ai.CliPath", row, fields.Path);
            AddField(section, "Ai.CliModel", fields.CliModel);
        }
        if (fields.Keys is not null)
        {
            AddField(section, "Ai.ApiKey", fields.Key);
            fields.KeyStatus.Classes.Add("muted");
            section.Children.Add(fields.KeyStatus);
            section.Children.Add(Tools(Action("Ai.ClearSavedKey", () =>
            {
                fields.Key.Text = "";
                fields.RemoveKey = true;
                RefreshKeyStatus(fields);
                return Task.CompletedTask;
            })));
            fields.Key.TextChanged += (_, _) => { if (!string.IsNullOrWhiteSpace(fields.Key.Text)) fields.RemoveKey = false; RefreshKeyStatus(fields); };
            relabel.Add(() => RefreshKeyStatus(fields));
        }
        if (kind is AiService.ChatGpt or AiService.DeepSeek)
        {
            AddField(section, "Settings.DefaultModel", fields.Model);
            SetChoices(fields.Model, [new(null, TextKey(kind == AiService.DeepSeek ? "Ai.DeepSeekAutomatic" : "Settings.ModelAutomatic"))], model);
            fields.Model.SelectionChanged += (_, _) => { if (!updating) RefreshEfforts(kind, fields, Selected(fields.Effort)); };
        }
        if (kind != AiService.GeminiCli)
        {
            AddField(section, "Settings.ReplyEffort", fields.Effort);
            RefreshEfforts(kind, fields, effort);
        }
        if (kind != AiService.ChatGpt)
        {
            var actions = Tools(Action("Ai.TestConnection", () => Test(kind)), Action(kind == AiService.DeepSeek ? "Ai.DeepSeekKeyLink" : "Ai.CliSetupGuide", () => OpenUrl(kind switch
            {
                AiService.DeepSeek => "https://platform.deepseek.com/api_keys",
                AiService.GeminiCli => "https://geminicli.com/docs/get-started/installation/",
                _ => "https://antigravity.google/docs/install/?tab=cli"
            })));
            section.Children.Add(actions);
        }
        fields.Feedback.Classes.Add("muted");
        section.Children.Add(fields.Feedback);
    }

    private static WrapPanel CopyActions(WrapPanel destination, WrapPanel source)
    {
        var children = source.Children.ToArray();
        source.Children.Clear();
        foreach (var child in children) destination.Children.Add(child);
        return destination;
    }

    private void AddHeading(string key)
    {
        var title = DesktopUi.Text(null, 19, true);
        title.Margin = new Thickness(0, 10, 0, 6);
        relabel.Add(() => title.Text = TextKey(key));
        panel.Children.Add(title);
    }

    private void AddHelp(Panel parent, string key)
    {
        var help = DesktopUi.Text(null);
        help.Classes.Add("muted");
        help.Margin = new Thickness(0, 0, 0, 8);
        relabel.Add(() => help.Text = TextKey(key));
        parent.Children.Add(help);
    }

    private void AddField(Panel parent, string key, Control control, Control? target = null)
    {
        var label = DesktopUi.Text(null);
        label.Margin = new Thickness(0, 4, 0, 3);
        control.Margin = new Thickness(0, 0, 0, 6);
        relabel.Add(() => { label.Text = TextKey(key); AutomationProperties.SetName(target ?? control, TextKey(key)); });
        parent.Children.Add(label);
        parent.Children.Add(control);
    }

    private Button Action(string key, Func<Task> action)
    {
        var button = Button("", action);
        relabel.Add(() => button.Content = TextKey(key));
        return button;
    }

    private async Task InitializeProvider()
    {
        if (!IsVisible || closed) return;
        if (currentService == AiService.ChatGpt) await Run(LoadAccounts);
        if (currentService == AiService.DeepSeek && workspace.DeepSeekKeys.IsConfigured) await Test(AiService.DeepSeek);
    }

    private void SwitchProvider()
    {
        foreach (var (kind, fields) in providers) fields.Panel.IsVisible = kind == currentService;
    }

    private async Task SignIn(bool additional)
    {
        if (request is not null) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        operation.CancelAfter(TimeSpan.FromMinutes(4));
        request = operation;
        var fields = providers[AiService.ChatGpt];
        fields.Feedback.Text = TextKey("Settings.SiwcAuthorizing");
        try
        {
            if (additional) await workspace.ChatGpt.SignInAnotherAsync(operation.Token);
            else await workspace.ChatGpt.SignInAsync(operation.Token);
            await workspace.Chat.RefreshConnectionAsync(accountChanged: true);
            await LoadAccounts();
            fields.Feedback.Text = TextKey("Settings.SiwcFinished");
        }
        finally { if (ReferenceEquals(request, operation)) request = null; }
    }

    private async Task LoadAccounts()
    {
        var fields = providers[AiService.ChatGpt];
        var connection = await workspace.ChatGpt.GetStatusAsync(lifetime.Token);
        var registrations = await workspace.ChatGpt.GetAccountsAsync(lifetime.Token);
        if (closed) return;
        loadingAccounts = true;
        SetChoices(accounts, registrations.Select(item => new Choice(item.ClientId, item.Label)), registrations.FirstOrDefault(item => item.IsActive)?.ClientId);
        accounts.IsVisible = registrations.Count != 0;
        loadingAccounts = false;
        fields.Connection.Text = TextKey(connection == AiConnectionStatus.Connected ? "Chat.Connected" : "Chat.NotConnected");
        var buttons = fields.Actions.Children.OfType<Button>().ToArray();
        buttons[0].Content = TextKey(registrations.Count == 0 ? "Settings.SiwcSignIn" : "Settings.SiwcReconnect");
        buttons[0].IsVisible = connection != AiConnectionStatus.Connected;
        buttons[1].IsVisible = buttons[2].IsVisible = registrations.Count != 0;
        buttons[3].IsVisible = request is not null;
        if (connection == AiConnectionStatus.Connected) await Test(AiService.ChatGpt);
    }

    private async Task Test(AiService kind)
    {
        if (!testing.Add(kind)) return;
        var fields = providers[kind];
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        operation.CancelAfter(TimeSpan.FromSeconds(45));
        fields.Feedback.Text = TextKey(kind == AiService.ChatGpt ? "Settings.ModelsLoading" : "Ai.TestWorking");
        try
        {
            IReadOnlyList<AiModelInfo> catalog;
            var settings = ReadSettings();
            switch (workspace.Provider(settings with { Service = kind }))
            {
                case GeminiCliAiProvider gemini:
                    await gemini.TestAsync(PendingKey(fields), settings.GeminiModel, operation.Token, useSavedKey: !fields.RemoveKey);
                    catalog = await gemini.GetModelsAsync(operation.Token);
                    break;
                case AntigravityCliAiProvider antigravity:
                    await antigravity.TestAsync(settings.AntigravityModel, settings.AntigravityEffort, operation.Token);
                    catalog = await antigravity.GetModelsAsync(operation.Token);
                    break;
                case DeepSeekAiProvider deepSeek:
                    catalog = await deepSeek.DiscoverModelsAsync(PendingKey(fields), operation.Token, useSavedKey: !fields.RemoveKey);
                    break;
                default: catalog = await workspace.ChatGpt.GetModelsAsync(operation.Token); break;
            }
            if (closed) return;
            fields.Catalog = catalog;
            var selected = Selected(fields.Model);
            var effort = Selected(fields.Effort);
            var previousUpdating = updating;
            updating = true;
            SetChoices(fields.Model, new[] { new Choice(null, TextKey(kind == AiService.DeepSeek ? "Ai.DeepSeekAutomatic" : "Settings.ModelAutomatic")) }
                .Concat(catalog.Select(item => new Choice(item.Id, item.Name))), selected);
            updating = previousUpdating;
            RefreshEfforts(kind, fields, effort);
            fields.Feedback.Text = TextKey(catalog.Count == 0 ? "Settings.ModelsEmpty" : "Ai.TestPassed");
        }
        catch (OperationCanceledException) { if (!closed) fields.Feedback.Text = TextKey("Ai.RequestNetwork"); }
        catch (Exception error) { if (!closed) fields.Feedback.Text = TextKey(ConversationManager.RequestErrorResource(error)); }
        finally { testing.Remove(kind); }
    }

    private void RefreshEfforts(AiService kind, ProviderFields fields, string? selected)
    {
        IReadOnlyList<string> levels = kind switch
        {
            AiService.AntigravityCli => ["low", "medium", "high", "xhigh", "max"],
            AiService.DeepSeek => fields.Catalog.FirstOrDefault(item => item.Id == (Selected(fields.Model) ?? "deepseek-flash"))?.ReasoningEfforts ?? ["none", "low", "high", "max"],
            _ => fields.Catalog.FirstOrDefault(item => item.Id == (Selected(fields.Model) ?? fields.Catalog.FirstOrDefault()?.Id))?.ReasoningEfforts ?? []
        };
        var choices = new[] { new Choice(null, TextKey("Settings.EffortAutomatic")) }.Concat(levels.Select(level => new Choice(level, EffortLabel(level))));
        SetChoices(fields.Effort, choices, selected);
        fields.Effort.IsEnabled = levels.Count != 0 || selected is not null;
    }

    private void ApplyColors() => LectorTheme.Apply(Selected(theme), themeColors.SelectedId,
        themeColors.CustomBackground, themeColors.CustomForeground);

    private void LanguageChanged(object? sender, EventArgs args)
    {
        RefreshLanguageChoices(Selected(language), Selected(response), Selected(translation), Selected(theme), Selected(ocr));
        ApplyLabels();
    }

    private void ApplyLabels()
    {
        Title = TextKey("Settings.Title");
        foreach (var action in relabel) action();
        foreach (var (kind, fields) in providers) RefreshEfforts(kind, fields, Selected(fields.Effort));
    }

    private void RefreshLanguageChoices(string? ui, string? reply, string? translated, string? palette, string? recognized)
    {
        updating = true;
        SetChoices(language, Languages("Language.System"), ui);
        SetChoices(response, Languages("Settings.ResponseAutomatic"), reply);
        SetChoices(translation, Languages("Settings.TranslationAutomatic"), translated);
        SetChoices(theme, [new("light", TextKey("Settings.Light")), new("dark", TextKey("Settings.Dark"))], palette == "dark" ? "dark" : "light");
        SetChoices(ocr, new[] { new Choice(null, Mac("Automatic", "自动", "Automatique")), new Choice("en-US", "English"), new Choice("zh-Hans", "简体中文"),
            new Choice("zh-Hant", "繁體中文"), new Choice("fr-FR", "Français"), new Choice("de-DE", "Deutsch"), new Choice("ja-JP", "日本語"),
            new Choice("ko-KR", "한국어"), new Choice("es-ES", "Español"), new Choice("it-IT", "Italiano"), new Choice("pt-BR", "Português") }, recognized);
        updating = false;
    }

    private void RefreshFolder()
    {
        folder.Text = Localizer.Text("Settings.DataFolderCurrent", workspace.DirectoryPath);
        folderDetails.Text = !workspace.CanChangeDataDirectory ? TextKey("Settings.DataFolderOverride") : workspace.PendingDataDirectory is { } pending ? Localizer.Text("Settings.DataFolderPending", pending) : TextKey("Settings.DataFolderHelp");
    }

    private async Task ChangeFolder()
    {
        var chosen = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = TextKey("Settings.ChangeDataFolder"), AllowMultiple = false });
        if (chosen.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        await workspace.ScheduleDataDirectoryAsync(path);
        RefreshFolder();
    }

    private LectorSettings ReadSettings()
    {
        var chat = providers[AiService.ChatGpt];
        var gemini = providers[AiService.GeminiCli];
        var deepSeek = providers[AiService.DeepSeek];
        var antigravity = providers[AiService.AntigravityCli];
        return workspace.Settings with
        {
            Service = currentService, ModelId = Selected(chat.Model), ReasoningEffort = Selected(chat.Effort),
            GeminiPath = Clean(gemini.Path), GeminiModel = Clean(gemini.CliModel),
            DeepSeekModel = Selected(deepSeek.Model), DeepSeekEffort = Selected(deepSeek.Effort),
            AntigravityPath = Clean(antigravity.Path), AntigravityModel = Clean(antigravity.CliModel), AntigravityEffort = Selected(antigravity.Effort),
            InterfaceLanguage = Selected(language), ResponseLanguage = Selected(response), TranslationLanguage = Selected(translation),
            ThemeColor = themeColors.SelectedId, CustomThemeBackground = themeColors.CustomBackground,
            CustomThemeForeground = themeColors.CustomForeground,
            Theme = Selected(theme) ?? "light", ChatFontSize = int.TryParse(Selected(font), out var size) ? size : workspace.Settings.ChatFontSize,
            OcrLanguage = Selected(ocr)
        };
    }

    private async Task SaveAndClose()
    {
        saving = true;
        try
        {
            var pending = providers.Values.Where(item => item.Keys is not null).Select(item => (Fields: item, Key: PendingKey(item))).ToArray();
            var credentialsChanged = pending.Any(item => item.Key is not null || item.Fields.RemoveKey);
            foreach (var (fields, key) in pending)
            {
                if (key is null && !fields.RemoveKey) continue;
                fields.Keys!.Write(key);
                fields.Key.Text = "";
                fields.RemoveKey = false;
            }
            await workspace.ApplySettingsAsync(ReadSettings());
            await workspace.Chat.RefreshConnectionAsync(accountChanged: credentialsChanged);
            saved = true;
            Close();
        }
        catch (Exception error) { status.Text = TextKey(error is AiProviderException ? "Ai.InvalidKeyFormat" : "Settings.SaveFailed"); }
        finally { saving = false; }
    }

    private void RefreshKeyStatus(ProviderFields fields)
    {
        fields.KeyStatus.Text = TextKey(fields.RemoveKey ? "Ai.KeyWillBeCleared" : !string.IsNullOrWhiteSpace(fields.Key.Text) ? "Ai.KeyStored" :
            fields.Keys?.HasSavedKey == true ? "Ai.KeyStored" : fields.Keys?.HasEnvironmentKey == true ? "Ai.KeyFromEnvironment" : "Ai.KeyMissing");
    }

    private async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { if (!closed) status.Text = TextKey("Settings.SiwcCancelled"); }
        catch (Exception error) { if (!closed) status.Text = TextKey(error is AiProviderException ? ConversationManager.RequestErrorResource(error) : "Common.LocalOperationFailed"); }
    }

    private static Task OpenUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private static string? PendingKey(ProviderFields fields)
    {
        var key = Clean(fields.Key);
        if (key is not null && !AiKeyStore.IsValid(key)) throw new AiProviderException(AiRequestFailure.Credentials);
        return key;
    }
    private static string? Clean(TextBox field) => string.IsNullOrWhiteSpace(field.Text) ? null : field.Text.Trim();
    private static string? Selected(ComboBox control) => (control.SelectedItem as Choice)?.Value;
    private static IEnumerable<Choice> Languages(string automatic) => [new(null, TextKey(automatic)), new("en", TextKey("Language.English")), new("zh-Hans", TextKey("Language.Chinese")), new("fr", TextKey("Language.French"))];
    private static string EffortLabel(string value) => TextKey(value switch { "none" => "Settings.EffortNone", "minimal" => "Settings.EffortMinimal", "low" => "Settings.EffortLow", "medium" => "Settings.EffortMedium", "high" => "Settings.EffortHigh", "xhigh" => "Settings.EffortExtraHigh", "max" => "Settings.EffortMax", _ => value });
    private static void SetChoices(ComboBox control, IEnumerable<Choice> choices, string? selected)
    {
        var list = choices.ToList();
        if (selected is not null && list.All(item => item.Value != selected)) list.Add(new(selected, selected));
        control.ItemsSource = list;
        control.SelectedItem = list.FirstOrDefault(item => item.Value == selected);
    }
}
