using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Lector.Core;
using Lector.Infrastructure.ChatGpt;
using Lector.Infrastructure.ModelServices;
using Microsoft.Win32;

namespace Lector.App;

internal sealed partial class SettingsWindow : Window
{
    private sealed record Choice(string Value, string Label);

    private readonly StackPanel panel = new() { Margin = new Thickness(20) };

    public SettingsWindow(string directory, SettingsStore store, LectorSettings current,
        IReadOnlyList<OcrLanguage> languages, string? shortcutWarning,
        ChatGptAiProvider chatGpt, DeepSeekAiProvider deepSeek, AiKeyStore geminiKeys, Func<Task> connectionChanged,
        Func<string?>? translateShortcutWarning = null, DataDirectoryStore? dataLocation = null)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(TitleProperty, "Settings.Title");
        Width = 590;
        Height = 660;
        MinWidth = 420;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var refreshing = false;

        var readAiChoices = AddAiSettings(chatGpt, deepSeek, geminiKeys, connectionChanged, current);

        AddHeading("Settings.Appearance");
        var chatFontSize = AddChoice("Settings.ChatFontSize");
        var fontSizes = LectorSettings.ChatFontSizes.Select(size => size.ToString(CultureInfo.InvariantCulture));
        SetChoices(chatFontSize, fontSizes.Select(size => new Choice(size, size)),
            current.ChatFontSize.ToString(CultureInfo.InvariantCulture));
        chatFontSize.SelectionChanged += (_, _) =>
        {
            if (int.TryParse(ReadChoice(chatFontSize), CultureInfo.InvariantCulture, out var size))
                Application.Current.Resources["ChatContentFontSize"] = (double)size;
        };
        var interfaceLanguage = AddChoice("Settings.InterfaceLanguage");
        var responseLanguage = AddChoice("Settings.ResponseLanguage");
        var translationLanguage = AddChoice("Settings.TranslationLanguage");
        var theme = AddChoice("Settings.Theme");
        var themeColors = new ThemeColorPicker(current);
        var colorLabel = new TextBlock { Margin = new Thickness(0, 6, 0, 4) };
        colorLabel.SetResourceReference(TextBlock.TextProperty, "Settings.ThemeColors");
        panel.Children.Add(colorLabel);
        panel.Children.Add(themeColors);
        themeColors.Changed += (_, _) =>
        {
            if (ReadChoice(theme) == "dark") theme.SelectedValue = "light";
            else ApplyColors();
        };

        AddHeading("Settings.OfflineOcr");
        var ocrLanguage = AddChoice("Settings.OcrLanguage");
        var ocrHelp = new TextBlock { TextWrapping = TextWrapping.Wrap };
        ocrHelp.SetResourceReference(TextBlock.TextProperty, languages.Count == 0 ? "Settings.OcrMissing" : "Settings.OcrInstalled");
        panel.Children.Add(ocrHelp);
        var shortcuts = new TextBlock { Margin = new Thickness(0, 10, 0, 4), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(shortcuts);
        AddHeading("Settings.LocalData");
        var refreshDataDirectory = AddDataDirectorySettings(directory, dataLocation);

        RefreshChoices(current.InterfaceLanguage, current.ResponseLanguage, current.TranslationLanguage,
            current.Theme, current.Language);
        interfaceLanguage.SelectionChanged += (_, _) =>
        {
            if (!refreshing)
                Localizer.SetLanguage(ReadChoice(interfaceLanguage));
        };
        theme.SelectionChanged += (_, _) =>
        {
            if (!refreshing)
            {
                themeColors.SetMode(ReadChoice(theme));
                ApplyColors();
            }
        };
        Localizer.Changed += OnLanguageChanged;
        Closing += (_, args) =>
        {
            if (args.Cancel)
                return;

            var settings = current with
            {
                Language = ReadChoice(ocrLanguage),
                InterfaceLanguage = ReadChoice(interfaceLanguage),
                ResponseLanguage = ReadChoice(responseLanguage),
                TranslationLanguage = ReadChoice(translationLanguage),
                Theme = ThemeManager.Theme,
                ThemeColor = themeColors.SelectedId,
                CustomThemeBackground = themeColors.CustomBackground,
                CustomThemeForeground = themeColors.CustomForeground,
                ChatFontSize = int.TryParse(ReadChoice(chatFontSize), CultureInfo.InvariantCulture, out var size)
                    ? size : current.ChatFontSize
            };
            try
            {
                settings = readAiChoices(settings);
                if (settings != current) store.Write(settings);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or AiProviderException)
            {
                args.Cancel = true;
                MessageBox.Show(this, Localizer.Text(error is AiProviderException ? "Ai.InvalidKeyFormat" : "Settings.SaveFailed"),
                    Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        Closed += (_, _) => Localizer.Changed -= OnLanguageChanged;

        void ApplyColors() => ThemeManager.SetTheme(ReadChoice(theme), themeColors.SelectedId,
            themeColors.CustomBackground, themeColors.CustomForeground);

        void OnLanguageChanged(object? sender, EventArgs args) =>
            RefreshChoices(ReadChoice(interfaceLanguage), ReadChoice(responseLanguage), ReadChoice(translationLanguage),
                ReadChoice(theme), ReadChoice(ocrLanguage));

        void RefreshChoices(string? ui, string? response, string? translation, string? palette, string? ocr)
        {
            refreshing = true;
            try
            {
                SetChoices(interfaceLanguage, LanguageChoices("Language.System"), ui);
                SetChoices(responseLanguage, LanguageChoices("Settings.ResponseAutomatic"), response);
                SetChoices(translationLanguage, LanguageChoices("Settings.TranslationAutomatic"), translation);
                SetChoices(theme, [new("light", Localizer.Text("Settings.Light")), new("dark", Localizer.Text("Settings.Dark"))],
                    string.Equals(palette, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light");
                var options = new List<Choice> { new("", Localizer.Text("Settings.OcrAutomatic")) };
                options.AddRange(languages.Select(language => new Choice(language.Tag, GetOcrLanguageName(language))));
                if (ocr is not null && !languages.Any(language => language.Tag == ocr))
                    options.Add(new(ocr, Localizer.Text("Settings.OcrMissingLanguage", ocr)));
                SetChoices(ocrLanguage, options, ocr);

                var warning = translateShortcutWarning is null ? shortcutWarning : translateShortcutWarning();
                if (warning is null)
                    shortcuts.SetResourceReference(TextBlock.TextProperty, "Settings.GlobalShortcuts");
                else
                    shortcuts.Text = warning;
                refreshDataDirectory();
            }
            finally { refreshing = false; }
        }
    }

    private Action AddDataDirectorySettings(string directory, DataDirectoryStore? store)
    {
        var location = store?.Read();
        var current = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
        details.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetLiveSetting(details, AutomationLiveSetting.Polite);
        var actions = new WrapPanel { Margin = new Thickness(0, 3, 0, 8) };
        var open = AddAction(actions, "Settings.OpenDataFolder");
        var change = AddAction(actions, "Settings.ChangeDataFolder");
        var cancel = AddAction(actions, "Settings.CancelDataFolderChange");
        panel.Children.Add(current);
        panel.Children.Add(details);
        panel.Children.Add(actions);

        open.Click += (_, _) => RunFolderAction(() =>
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        });
        if (store is not null)
        {
            change.Click += (_, _) => RunFolderAction(() =>
            {
                var picker = new OpenFolderDialog
                {
                    Title = Localizer.Text("Settings.ChangeDataFolder"),
                    InitialDirectory = location?.PendingDirectory ?? directory
                };
                if (picker.ShowDialog(this) == true)
                    location = store.Schedule(location!, picker.FolderName);
            });
            cancel.Click += (_, _) => RunFolderAction(() => location = store.Cancel(location!));
        }
        return Refresh;

        void Refresh()
        {
            current.Text = Localizer.Text("Settings.DataFolderCurrent", directory);
            details.Text = store is null ? Localizer.Text("Settings.DataFolderOverride")
                : location?.PendingDirectory is { } pending ? Localizer.Text("Settings.DataFolderPending", pending)
                : Localizer.Text("Settings.DataFolderHelp");
            change.Visibility = store is null ? Visibility.Collapsed : Visibility.Visible;
            cancel.Visibility = location?.PendingDirectory is null ? Visibility.Collapsed : Visibility.Visible;
        }

        void RunFolderAction(Action action)
        {
            try { action(); Refresh(); }
            catch (DataDirectoryException error) { ShowError(error.MessageKey); }
            catch (Exception) { ShowError("Common.LocalOperationFailed"); }
        }

        void ShowError(string key) => MessageBox.Show(this, Localizer.Text(key), Title,
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private Func<(string? ModelId, string? ReasoningEffort)> AddChatGptSettings(
        ChatGptAiProvider provider, Func<Task> connectionChanged, LectorSettings current, Panel panel)
    {
        var connection = new TextBlock { Margin = new Thickness(0, 0, 0, 3) };
        var help = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        help.SetResourceReference(TextBlock.TextProperty, "Settings.SiwcHelp");
        help.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var accounts = new ComboBox
        {
            DisplayMemberPath = nameof(ChatGptAccount.Label), SelectedValuePath = nameof(ChatGptAccount.ClientId),
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 230, Margin = new Thickness(0, 0, 0, 6),
            Visibility = Visibility.Collapsed
        };
        accounts.SetResourceReference(AutomationProperties.NameProperty, "Settings.SiwcAccounts");
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var signIn = AddAction(actions, "Settings.SiwcSignIn");
        signIn.SetResourceReference(StyleProperty, "Primary");
        var another = AddAction(actions, "Settings.SiwcAddAccount");
        var disconnect = AddAction(actions, "Settings.SiwcDisconnect");
        disconnect.SetResourceReference(StyleProperty, "Danger");
        var cancel = AddAction(actions, "Common.Cancel");
        var manage = AddAction(actions, "Settings.SiwcManage");
        cancel.Visibility = another.Visibility = disconnect.Visibility = Visibility.Collapsed;
        signIn.IsEnabled = false;
        panel.Children.Add(connection);
        panel.Children.Add(help);
        panel.Children.Add(accounts);
        panel.Children.Add(actions);
        panel.Children.Add(feedback);
        var model = AddChoice("Settings.DefaultModel", panel);
        var modelRow = new DockPanel { Margin = model.Margin };
        panel.Children.Remove(model);
        model.Margin = new Thickness(0);
        var reload = AddAction(modelRow, "Settings.RefreshModels");
        reload.SetResourceReference(AutomationProperties.NameProperty, "Settings.RefreshModels");
        reload.Margin = new Thickness(8, 0, 0, 0);
        reload.IsEnabled = false;
        DockPanel.SetDock(reload, Dock.Right);
        modelRow.Children.Add(model);
        panel.Children.Add(modelRow);
        var effort = AddChoice("Settings.ReplyEffort", panel);
        var modelFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        modelFeedback.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetLiveSetting(modelFeedback, AutomationLiveSetting.Polite);
        panel.Children.Add(modelFeedback);

        var closed = false;
        var refreshing = false;
        var refreshingChoices = false;
        var activeClient = (string?)null;
        var operation = (CancellationTokenSource?)null;
        var lifetime = new CancellationTokenSource();
        CancellationTokenSource? modelRefresh = null;
        IReadOnlyList<AiModelInfo>? models = null;
        var modelId = current.ModelId;
        var reasoningEffort = current.ReasoningEffort;
        reload.Click += async (_, _) => await RefreshModelsAsync(manual: true);
        RenderModelChoices();
        Localizer.Changed += OnLanguageChanged;
        Closed += (_, _) =>
        {
            closed = true;
            Localizer.Changed -= OnLanguageChanged;
            lifetime.Cancel();
            lifetime.Dispose();
        };

        model.SelectionChanged += (_, _) =>
        {
            if (refreshingChoices || model.SelectedValue is not string) return;
            modelId = ReadChoice(model);
            if (reasoningEffort is not null &&
                ResolvedModel()?.ReasoningEfforts.Contains(reasoningEffort, StringComparer.Ordinal) != true)
                reasoningEffort = null;
            RenderModelChoices();
        };
        effort.SelectionChanged += (_, _) =>
        {
            if (!refreshingChoices && effort.SelectedValue is string)
                reasoningEffort = ReadChoice(effort);
        };

        signIn.Click += async (_, _) => await UpdateConnectionAsync(provider.SignInAsync, signingIn: true);
        another.Click += async (_, _) => await UpdateConnectionAsync(provider.SignInAnotherAsync, signingIn: true);
        disconnect.Click += async (_, _) => await UpdateConnectionAsync(provider.SignOutAsync, signingIn: false);
        cancel.Click += (_, _) => operation?.Cancel();
        manage.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://chatgpt.com/settings/usage") { UseShellExecute = true });
            }
            catch (Exception) { Report("Settings.SiwcFailed"); }
        };
        accounts.SelectionChanged += async (_, _) =>
        {
            if (!refreshing && accounts.SelectedValue is string id && id != activeClient)
                await UpdateConnectionAsync(ct => provider.SelectAccountAsync(id, ct), signingIn: false);
        };
        var initialized = false;
        async Task InitializeAsync()
        {
            if (initialized || closed || !IsLoaded || !panel.IsVisible) return;
            initialized = true;
            await RefreshAsync();
            if (!closed)
            {
                signIn.IsEnabled = true;
                reload.IsEnabled = modelRefresh is null && operation is null;
            }
        }
        Loaded += async (_, _) => await InitializeAsync();
        panel.IsVisibleChanged += async (_, _) => await InitializeAsync();

        return () => (modelId, reasoningEffort);

        void OnLanguageChanged(object? sender, EventArgs args) => RenderModelChoices();

        AiModelInfo? ResolvedModel() => modelId is null ? models?.FirstOrDefault() :
            models?.FirstOrDefault(entry => entry.Id == modelId);

        void RenderModelChoices()
        {
            refreshingChoices = true;
            try
            {
                var choices = new List<Choice> { new("", Localizer.Text("Settings.ModelAutomatic")) };
                if (models is not null)
                    choices.AddRange(models.Select(entry => new Choice(entry.Id, entry.Name)));
                if (modelId is not null && !choices.Any(choice => choice.Value == modelId))
                    choices.Add(new(modelId, models is null ? modelId : Localizer.Text("Settings.ModelUnavailable", modelId)));
                SetChoices(model, choices, modelId);

                var efforts = new List<Choice> { new("", Localizer.Text("Settings.EffortAutomatic")) };
                var resolved = ResolvedModel();
                if (resolved is not null)
                    efforts.AddRange(resolved.ReasoningEfforts.Select(level => new Choice(level, EffortLabel(level))));
                if (reasoningEffort is not null && !efforts.Any(choice => choice.Value == reasoningEffort))
                {
                    var label = EffortLabel(reasoningEffort);
                    efforts.Add(new(reasoningEffort, models is null ? label : Localizer.Text("Settings.EffortUnavailable", label)));
                }
                SetChoices(effort, efforts, reasoningEffort);
                effort.IsEnabled = efforts.Count > 1;
            }
            finally { refreshingChoices = false; }
        }

        void ReportModels(string? key, ChatGptServiceException? error = null)
        {
            if (key is not null)
                modelFeedback.SetResourceReference(TextBlock.TextProperty, key);
            modelFeedback.ToolTip = LocalLogger.RequestDiagnostic(error);
            modelFeedback.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
        }

        void ResetModels()
        {
            modelRefresh?.Cancel();
            modelRefresh = null;
            models = null;
            RenderModelChoices();
            ReportModels(null);
        }

        async Task RefreshModelsAsync(bool manual = false)
        {
            if (closed || modelRefresh is not null) return;
            reload.IsEnabled = false;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            modelRefresh = request;
            request.CancelAfter(TimeSpan.FromSeconds(15));
            ReportModels("Settings.ModelsLoading");
            try
            {
                if (manual && await provider.GetStatusAsync(request.Token) != AiConnectionStatus.Connected)
                {
                    if (!closed && ReferenceEquals(modelRefresh, request)) ReportModels("Settings.ModelsReconnect");
                    return;
                }
                var available = await provider.GetModelsAsync(request.Token);
                if (closed || !ReferenceEquals(modelRefresh, request)) return;

                if (available.Count == 0)
                {
                    ReportModels("Settings.ModelsEmpty");
                    return;
                }
                models = available;
                RenderModelChoices();
                ReportModels(manual ? "Settings.ModelsUpdated" : null);
            }
            catch (Exception error)
            {
                if (closed || !ReferenceEquals(modelRefresh, request)) return;

                var failure = error as ChatGptServiceException;
                var key = failure?.Code switch
                {
                    "signed_out" or "invalid_grant" or "invalid_refresh_token" or "token_expired" or "refresh_token_expired"
                        or "refresh_token_invalidated" or "refresh_token_reused" or "login_required" or "access_unauthorized"
                        or "subscription_sharing_invalid_user" or "account_mismatch" or "invalid_identity" => "Settings.ModelsReconnect",
                    "plan_not_enabled" or "plan_forbidden" or "chatpass_v2_scope_not_authorized"
                        or "chatpass_v2_invalid_authorization_context" or "subscription_sharing_user_not_eligible"
                        or "subscription_sharing_route_not_supported" => "Settings.ModelsPermission",
                    "rate_limit" or "rate_limit_exceeded" or "subscription_sharing_usage_limit_exceeded" => "Settings.ModelsQuota",
                    "model_unavailable" or "model_not_found" or "model_not_supported" => "Settings.ModelsEmpty",
                    "service_unavailable" or "server_error" or "subscription_sharing_usage_unavailable"
                        or "subscription_sharing_user_unavailable" => "Settings.ModelsService",
                    "timeout" => "Settings.ModelsTimeout",
                    _ when error is OperationCanceledException && request.IsCancellationRequested => "Settings.ModelsTimeout",
                    _ => "Settings.ModelsFailed"
                };
                ReportModels(key, failure);
                if (key == "Settings.ModelsReconnect" || failure?.Code is "plan_not_enabled" or "chatpass_v2_scope_not_authorized")
                {
                    signIn.SetResourceReference(ContentControl.ContentProperty, "Settings.SiwcReconnect");
                    signIn.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                if (ReferenceEquals(modelRefresh, request))
                {
                    modelRefresh = null;
                    reload.IsEnabled = !closed && operation is null;
                }
            }
        }

        void Report(string key)
        {
            feedback.SetResourceReference(TextBlock.TextProperty, key);
            feedback.Visibility = Visibility.Visible;
        }

        async Task RefreshAsync()
        {
            try
            {
                var status = await provider.GetStatusAsync(lifetime.Token);
                var registrations = await provider.GetAccountsAsync(lifetime.Token);
                if (closed) return;
                refreshing = true;
                connection.SetResourceReference(TextBlock.TextProperty,
                    status == AiConnectionStatus.Connected ? "Chat.Connected" : "Chat.NotConnected");
                accounts.ItemsSource = registrations;
                activeClient = registrations.FirstOrDefault(account => account.IsActive)?.ClientId;
                accounts.SelectedValue = activeClient;
                accounts.Visibility = registrations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                signIn.SetResourceReference(ContentControl.ContentProperty,
                    activeClient is null ? "Settings.SiwcSignIn" : "Settings.SiwcReconnect");
                signIn.Visibility = status == AiConnectionStatus.Connected ? Visibility.Collapsed : Visibility.Visible;
                another.Visibility = registrations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                disconnect.Visibility = activeClient is not null ? Visibility.Visible : Visibility.Collapsed;
                if (status == AiConnectionStatus.Connected)
                    _ = RefreshModelsAsync();
            }
            catch (OperationCanceledException) when (closed) { }
            catch (Exception) { if (!closed) Report("Settings.SiwcFailed"); }
            finally { refreshing = false; }
        }

        async Task UpdateConnectionAsync(Func<CancellationToken, Task> update, bool signingIn)
        {
            if (operation is not null || closed) return;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            operation = attempt;
            ResetModels();
            reload.IsEnabled = false;
            signIn.IsEnabled = another.IsEnabled = disconnect.IsEnabled = accounts.IsEnabled = false;
            cancel.Visibility = signingIn ? Visibility.Visible : Visibility.Collapsed;
            if (signingIn) Report("Settings.SiwcAuthorizing");
            try
            {
                await update(attempt.Token);
                await connectionChanged();
                if (!closed)
                    Report(signingIn ? "Settings.SiwcFinished" : "Settings.SiwcUpdated");
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                if (!closed) Report("Settings.SiwcCancelled");
            }
            catch (ChatGptServiceException error)
            {
                if (error.Code is "revocation_not_confirmed" or "invalid_grant" or "plan_not_enabled")
                    await connectionChanged();
                if (!closed) Report(error.Code switch
                {
                    "plan_not_enabled" => "Settings.SiwcPlanRequired",
                    "authorization_denied" => "Settings.SiwcCancelled",
                    "revocation_not_confirmed" => "Settings.SiwcRevocationPending",
                    _ => "Settings.SiwcFailed"
                });
            }
            catch (Exception) { if (!closed) Report("Settings.SiwcFailed"); }
            finally
            {
                if (!closed)
                {
                    await RefreshAsync();
                    cancel.Visibility = Visibility.Collapsed;
                    signIn.IsEnabled = another.IsEnabled = disconnect.IsEnabled = accounts.IsEnabled = true;
                }
                operation = null;
                reload.IsEnabled = !closed && modelRefresh is null;
            }
        }
    }

    private static IEnumerable<Choice> LanguageChoices(string automaticKey) =>
    [
        new("", Localizer.Text(automaticKey)),
        new("en", Localizer.Text("Language.English")),
        new("zh-Hans", Localizer.Text("Language.Chinese")),
        new("fr", Localizer.Text("Language.French"))
    ];

    private static void SetChoices(ComboBox control, IEnumerable<Choice> choices, string? selected)
    {
        var available = choices.ToList();
        if (!string.IsNullOrEmpty(selected) && !available.Any(choice => choice.Value == selected))
            available.Add(new(selected, selected));
        control.ItemsSource = available;
        control.SelectedValue = selected ?? "";
    }

    private static string? ReadChoice(ComboBox control) =>
        control.SelectedValue is string { Length: > 0 } value ? value : null;

    private static string GetOcrLanguageName(OcrLanguage language)
    {
        try { return CultureInfo.GetCultureInfo(language.Tag).NativeName; }
        catch (CultureNotFoundException) { return language.Name; }
    }

    private void AddHeading(string key)
    {
        var heading = new TextBlock
        {
            FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 6)
        };
        heading.SetResourceReference(TextBlock.TextProperty, key);
        panel.Children.Add(heading);
    }

    private ComboBox AddChoice(string key, Panel? container = null)
    {
        container ??= panel;
        var label = new TextBlock { Margin = new Thickness(0, 4, 0, 3) };
        label.SetResourceReference(TextBlock.TextProperty, key);
        container.Children.Add(label);
        var control = new ComboBox
        {
            DisplayMemberPath = nameof(Choice.Label), SelectedValuePath = nameof(Choice.Value),
            Margin = new Thickness(0, 0, 0, 6)
        };
        control.SetResourceReference(AutomationProperties.NameProperty, key);
        container.Children.Add(control);
        return control;
    }

    private static string EffortLabel(string effort) => effort switch
    {
        "none" => Localizer.Text("Settings.EffortNone"),
        "minimal" => Localizer.Text("Settings.EffortMinimal"),
        "low" => Localizer.Text("Settings.EffortLow"),
        "medium" => Localizer.Text("Settings.EffortMedium"),
        "high" => Localizer.Text("Settings.EffortHigh"),
        "xhigh" => Localizer.Text("Settings.EffortExtraHigh"),
        "max" => Localizer.Text("Settings.EffortMax"),
        _ => effort
    };

    private static Button AddAction(Panel actions, string key)
    {
        var button = new Button();
        button.SetResourceReference(ContentControl.ContentProperty, key);
        actions.Children.Add(button);
        return button;
    }
}
