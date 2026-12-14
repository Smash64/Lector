using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Lector.Core;
using static Lector.App.DesktopUi;
using static Lector.App.Localizer;

namespace Lector.App;

internal sealed class ReaderWindow : Window
{
    private readonly Workspace workspace;
    private ConversationManager Chat => workspace.Chat;
    private readonly ChatSurface surface;
    private readonly ContentControl page = new();
    private readonly ContentControl navigation = new();
    private readonly TextBlock status = DesktopUi.Text(null, 12);
    private readonly Border statusFrame;
    private readonly Border shell;
    private readonly HashSet<Guid> selectedChats = [];
    private readonly DispatcherTimer selectionTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private readonly MacDesktop desktop;
    private readonly TrayIcon? tray;
    private StudioWorkspace? studio;
    private ArchiveView? conversationArchive;
    private ArchiveView? syntaxArchive;
    private bool archiveShowsSyntax;
    private WindowState beforeStructureFullScreen;
    private bool initialized;
    private bool floating;
    private bool expanded;
    private bool pinned = true;
    private bool captureActive;
    private bool quitting;
    private bool selectingChats;
    private string currentPage = "home";
    private string beforeStudio = "home";
    private (string Text, string? App, string? Title)? lastSelection;
    private PixelPoint workspacePosition;
    private Size workspaceSize = new(1070, 745);
    private double expandedHeight = 495;
    private double floatingWidth = 530;
    private PixelPoint? floatingPosition;
    private string PlacementPath => Path.Combine(workspace.DirectoryPath, "floating-window.json");

    internal ReaderWindow(Workspace workspace)
    {
        this.workspace = workspace;
        Title = "LECTOR";
        Width = 1070;
        Height = 745;
        MinWidth = 680;
        MinHeight = 405;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://LECTOR/Assets/LECTOR.ico")));
        LoadFloatingPlacement();
        surface = new ChatSurface(workspace) { IsEnabled = false };
        surface.CaptureRequested = () => Safe(() => Capture(false));
        surface.OCRRequested = () => Safe(() => Capture(true));
        surface.ImportRequested = () => Safe(ImportImages);
        surface.ImportFilesRequested = files => Safe(() => ImportImages(files));
        surface.PasteRequested = () => Safe(Paste);
        surface.ReadingSettingsRequested = OpenReadingSettings;
        surface.InspectAttachmentRequested = attachment => Safe(() => InspectAttachment(attachment));
        surface.CopyImageRequested = attachment => Safe(() => CopyAttachmentImage(attachment));
        surface.SaveImageRequested = attachment => Safe(() => SaveAttachmentImage(attachment));
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Row(root, 0, navigation);
        Row(root, 1, page);
        statusFrame = new Border
        {
            Padding = new Thickness(17,5), BorderThickness = new Thickness(0,1,0,0),
            [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("CardSurface"),
            [!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
            Child = status, IsVisible = false
        };
        Row(root, 2, statusFrame);
        status.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) statusFrame.IsVisible = !string.IsNullOrWhiteSpace(status.Text); };
        shell = new Border { Child = root };
        Content = shell;
        Opened += async (_, _) => await Safe(async () =>
        {
            await Chat.InitializeAsync();
            initialized = true;
            surface.IsEnabled = true;
            ShowHome();
            if (workspace.StartupWarning is { Length: > 0 } warning) status.Text = warning;
            if (OperatingSystem.IsMacOS() && !desktop!.AllShortcutsRegistered)
                status.Text = Mac("Some global shortcuts are in use.", "部分全局快捷键已被占用。", "Certains raccourcis sont déjà utilisés.");
        });
        Chat.PropertyChanged += ChatChanged;
        Chat.ConversationsChanged += ConversationsChanged;
        Localizer.Changed += LanguageChanged;
        AddHandler(KeyDownEvent, KeyPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        desktop = new MacDesktop(Hotkey);
        if (OperatingSystem.IsMacOS())
        {
            tray = MakeTray();
            TrayIcon.SetIcons(Application.Current!, new TrayIcons { tray });
            Closing += (_, e) =>
            {
                if (quitting || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
                e.Cancel = true;
                SaveFloatingPlacement();
                Hide();
            };
            if (Application.Current?.ApplicationLifetime is IActivatableLifetime activatable)
                activatable.Activated += (_, _) => { if (initialized && !captureActive) Reveal(); };
            selectionTimer.Start();
        }
        selectionTimer.Tick += (_, _) =>
        {
            if (floating && pinned && IsVisible && !captureActive && !OwnedWindows.Any(window => window.IsVisible) &&
                currentPage != "studio") ReadSelection(activate: false);
        };
        Closed += (_, _) =>
        {
            SaveFloatingPlacement();
            selectionTimer.Stop();
            desktop.Dispose();
            tray?.Dispose();
            studio?.Discard();
            surface.Dispose();
            Chat.PropertyChanged -= ChatChanged;
            Chat.ConversationsChanged -= ConversationsChanged;
            Localizer.Changed -= LanguageChanged;
        };
        ShowHome();
    }

    internal void ActivateWorkspace()
    {
        if (floating) ToggleFloating();
        if (currentPage == "studio") LeaveStudio();
        Reveal();
    }

    private static void Resource(AvaloniaObject control, AvaloniaProperty property, string key) =>
        control.Bind(property, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(key));

    private void BuildNavigation()
    {
        navigation.IsVisible = true;
        var bar = new DockPanel { LastChildFill = true };
        var home = Button("Lector", ShowHome);
        home.Classes.Add("home");
        home.FontSize = floating ? 16 : 20;
        home.MinWidth = floating ? 0 : 82;
        home.Margin = new Thickness(floating ? 5 : 0, 0, floating ? 3 : 12, 0);
        home.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(home, TextKey("Chat.Home"));
        Avalonia.Automation.AutomationProperties.SetName(home, TextKey("Chat.Home"));
        DockPanel.SetDock(home, Dock.Left);
        bar.Children.Add(home);
        var syntax = IconButton("syntax", TextKey("Studio.Open"), () => _ = OpenStudio());
        syntax.Classes.Add("toolbar");
        if (!floating)
        {
            syntax.Content = IconLabel("syntax", TextKey("Studio.Open"));
            syntax.Width = double.NaN;
        }
        if (currentPage == "studio") syntax.Classes.Add("nav-selected");
        syntax.Margin = new Thickness(0, 0, 4, 0);
        DockPanel.SetDock(syntax, Dock.Left);
        bar.Children.Add(syntax);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (floating)
        {
            right.Children.Add(IconButton("add", TextKey("Chat.New"), NewDraft));
            var rename = IconButton("rename", TextKey("Chat.Rename"), () => _ = Safe(Rename));
            rename.IsEnabled = Chat.CanManage;
            right.Children.Add(rename);
            right.Children.Add(IconButton("float", TextKey("Chat.Workspace"), ToggleFloating));
            var pin = IconButton("pin", Mac("Keep on top", "置顶", "Premier plan"), () =>
            {
                pinned = !pinned;
                Topmost = pinned;
                BuildNavigation();
                SaveFloatingPlacement();
            });
            if (pinned) pin.Classes.Add("selected");
            right.Children.Add(pin);
            right.Children.Add(IconButton(expanded ? "collapse" : "expand", TextKey(expanded ? "Chat.Collapse" : "Chat.Expand"), ToggleExpanded));
            right.Children.Add(IconButton("close", TextKey("Chat.Hide"), () => { SaveFloatingPlacement(); Hide(); }));
        }
        else
        {
            if (currentPage == "chat")
            {
                var manage = IconButton("more", TextKey("Chat.Manage"), () => { });
                manage.IsEnabled = Chat.CanManage;
                manage.Click += (_, _) => OpenManageMenu(manage);
                right.Children.Add(manage);
            }
            right.Children.Add(IconButton("float", TextKey("Chat.Float"), ToggleFloating));
        }
        DockPanel.SetDock(right, Dock.Right);
        bar.Children.Add(right);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (!floating)
        {
            AddTab("chats", TextKey("Main.Chats"), "home", ShowHome);
            AddTab("archive", TextKey("Main.ChatArchive"), "archive", () => _ = OpenArchive(currentPage == "studio" || archiveShowsSyntax));
            AddTab("settings", TextKey("Main.Settings"), "settings", () => _ = OpenSettings());
        }
        bar.Children.Add(tabs);
        var frame = new Border { Padding = floating ? new Thickness(10, 6, 10, 7) : new Thickness(17,6),
            BorderThickness = new Thickness(0, 0, 0, floating ? 0 : 1), Child = bar };
        Resource(frame, Border.BackgroundProperty, floating ? "Page" : "CardSurface");
        Resource(frame, Border.BorderBrushProperty, "Line");
        frame.PointerPressed += (_, e) =>
        {
            if (floating && e.Source is Border or DockPanel && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };
        navigation.Content = frame;

        void AddTab(string icon, string label, string target, Action action)
        {
            var button = Button("", action);
            button.Content = IconLabel(icon,label);
            button.Classes.Add("toolbar");
            if (currentPage == target || target == "home" && currentPage == "chat") button.Classes.Add("nav-selected");
            tabs.Children.Add(button);
        }
    }

    private void ShowHome()
    {
        studio?.ExitFullScreen();
        if (floating) ToggleFloating();
        currentPage = "home";
        selectingChats = false;
        selectedChats.Clear();
        RenderHome();
        BuildNavigation();
    }

    private void RenderHome()
    {
        var heading = DesktopUi.Text(TextKey("Main.Chats"), 26, true);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        if (selectingChats)
        {
            var count = DesktopUi.Text(Localizer.Text("Main.SelectedChats",selectedChats.Count), 14);
            count.Margin = new Thickness(0,8,10,0);
            Resource(count, TextBlock.ForegroundProperty,"Muted");
            actions.Children.Add(count);
            actions.Children.Add(Button(TextKey("Common.Cancel"), () => { selectingChats=false; selectedChats.Clear(); RenderHome(); }));
            var remove = Button(TextKey("Main.DeleteSelectedChats"), () => _ = Safe(DeleteSelected));
            remove.Classes.Add("danger");
            remove.IsEnabled = selectedChats.Count > 0 && Chat.CanDeleteMany;
            actions.Children.Add(remove);
        }
        else
        {
            var select = Button(TextKey("Main.SelectChats"), () => { selectingChats = true; RenderHome(); });
            select.Margin = new Thickness(0,0,8,0);
            actions.Children.Add(select);
            var add = Button("",NewDraft, true);
            add.Content = IconLabel("add",TextKey("Chat.New"));
            actions.Children.Add(add);
        }
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin=new Thickness(0,0,0,16) };
        header.Children.Add(heading);
        Grid.SetColumn(actions,1);
        header.Children.Add(actions);
        var gallery = new WrapPanel();
        foreach (var row in Chat.Recent)
        {
            var grid = new Grid { Width = 260, Height = workspace.Settings.CompactConversationCards ? 54 : 130, Margin = new Thickness(0,0,12,12) };
            var title = DesktopUi.Text(row.Title,16,true);
            Resource(title, TextBlock.ForegroundProperty, "Ink");
            title.TextWrapping = TextWrapping.NoWrap;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            var text = Column(title);
            text.Spacing = 0;
            if (!workspace.Settings.CompactConversationCards)
            {
                var preview = DesktopUi.Text(row.Preview);
                preview.Height = 42;
                preview.TextTrimming = TextTrimming.CharacterEllipsis;
                preview.Margin = new Thickness(0,6,0,0);
                Resource(preview,TextBlock.ForegroundProperty,"Muted");
                text.Children.Add(preview);
                var updated = DesktopUi.Text(row.Updated,11);
                updated.Margin = new Thickness(0,7,0,0);
                Resource(updated,TextBlock.ForegroundProperty,"Muted");
                text.Children.Add(updated);
            }
            var button = Button("", () => _ = Safe(async () =>
            {
                if (selectingChats) { ToggleSelection(row.Id); return; }
                await Chat.SelectAsync(row.Id);
                ShowChat();
            }));
            button.Content = text;
            button.Classes.Add("preview");
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.VerticalAlignment = VerticalAlignment.Stretch;
            if (selectedChats.Contains(row.Id)) button.Classes.Add("selected");
            ToolTip.SetTip(button,row.Title);
            Avalonia.Automation.AutomationProperties.SetName(button,row.Title);
            button.ContextMenu = CardMenu(row);
            grid.Children.Add(button);
            if (selectingChats)
            {
                var check = new CheckBox { IsChecked = selectedChats.Contains(row.Id), HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment=VerticalAlignment.Top, Margin=new Thickness(0,15,12,0), MinWidth=0, MinHeight=0 };
                check.Click += (_,_) => ToggleSelection(row.Id);
                grid.Children.Add(check);
            }
            gallery.Children.Add(grid);
        }
        var content = new Grid { RowDefinitions=new RowDefinitions("Auto,*"), Margin=new Thickness(24,17,24,13) };
        Row(content,0,header);
        if (Chat.Recent.Count == 0)
        {
            var empty = DesktopUi.Text(TextKey("Main.NoChats"));
            empty.HorizontalAlignment=HorizontalAlignment.Center;
            empty.VerticalAlignment=VerticalAlignment.Center;
            Resource(empty,TextBlock.ForegroundProperty,"Muted");
            Row(content,1,empty);
        }
        else Row(content,1,Scroll(gallery));
        page.Content = content;
    }

    private void ToggleSelection(Guid id)
    {
        if (!selectedChats.Add(id)) selectedChats.Remove(id);
        RenderHome();
    }

    private async Task DeleteSelected()
    {
        var ids = selectedChats.ToArray();
        if (ids.Length == 0 || !await Confirm(this, Localizer.Text("Main.ConfirmDeleteChats", ids.Length))) return;
        if (await Chat.DeleteManyAsync(ids))
        {
            selectedChats.Clear();
            selectingChats=false;
            RenderHome();
        }
    }

    private ContextMenu CardMenu(ConversationRow row)
    {
        var menu=new ContextMenu();
        var rename=new MenuItem { Header=TextKey("Chat.Rename") };
        rename.Click += async (_,_) => await Safe(async () =>
        {
            if (await Ask(this,TextKey("Chat.Rename"),row.Title) is {Length:>0} title) await Chat.RenameAsync(row.Id,title);
        });
        var compact=new MenuItem { Header=TextKey("Main.CompactChatCards"), ToggleType=MenuItemToggleType.Radio, IsChecked=workspace.Settings.CompactConversationCards };
        var detailed=new MenuItem { Header=TextKey("Main.DetailedChatCards"), ToggleType=MenuItemToggleType.Radio, IsChecked=!workspace.Settings.CompactConversationCards };
        compact.Click += async (_,_) => await SetCardMode(true);
        detailed.Click += async (_,_) => await SetCardMode(false);
        menu.ItemsSource=new object[] {rename,new Separator(),compact,detailed};
        return menu;
    }

    private async Task SetCardMode(bool compact)
    {
        await workspace.ApplySettingsAsync(workspace.Settings with { CompactConversationCards=compact });
        RenderHome();
    }

    private void ShowChat()
    {
        studio?.ExitFullScreen();
        currentPage="chat";
        page.Content=surface;
        surface.Margin=floating ? new Thickness(10,0,10,10) : new Thickness(24,17,24,13);
        if (floating) surface.SetFloating(expanded);
        else surface.SetWorkspace();
        surface.RefreshState();
        BuildNavigation();
    }

    private void NewDraft()
    {
        if (!initialized || !Chat.StartNewDraft()) return;
        ShowChat();
        surface.FocusComposer();
    }

    private void ChatChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(Chat.CanManage) or nameof(Chat.ActiveId)) BuildNavigation();
    }
    private void ConversationsChanged(object? sender,EventArgs args)
    {
        if (currentPage=="home") RenderHome();
    }
    private void LanguageChanged(object? sender,EventArgs args)
    {
        BuildNavigation();
        if (currentPage=="home") RenderHome();
        surface.RefreshAppearance();
    }

    private void OpenManageMenu(Button button)
    {
        var menu=new ContextMenu();
        Add(TextKey("Chat.Rename"),()=>Safe(Rename),Chat.CanManage);
        Add(Chat.ArchiveLabel,()=>Safe(Chat.ToggleArchiveAsync),Chat.CanManage);
        Add(TextKey("Chat.EditLast"),()=>Safe(EditLast),Chat.CanEditLast);
        menu.Items.Add(new Separator());
        var remove=Add(TextKey("Chat.Delete"),()=>Safe(Delete),Chat.CanManage);
        remove.Classes.Add("danger");
        menu.Open(button);
        MenuItem Add(string title,Func<Task> action,bool enabled)
        {
            var item=new MenuItem { Header=title,IsEnabled=enabled };
            item.Click+=async (_,_)=>await action();
            menu.Items.Add(item);
            return item;
        }
    }

    private void KeyPressed(object? sender,KeyEventArgs e)
    {
        if (e.Key == Key.Escape && currentPage == "archive" &&
            (archiveShowsSyntax ? syntaxArchive : conversationArchive)?.TryEscape() == true)
        {
            e.Handled = true;
            return;
        }
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Meta) && !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.Key==Key.N) { e.Handled=true; NewDraft(); }
        else if (e.Key==Key.OemComma) { e.Handled=true; _=OpenSettings(); }
        else if (e.Key==Key.V && surface.Composer.IsFocused && Chat.CanEditDraft && OperatingSystem.IsMacOS() &&
            ReadPasteboardImage() is {} image)
        {
            e.Handled=true;
            _=Safe(()=> { AddImages([(Mac("Pasted image","粘贴的图片","Image collée"),image)]); return Task.CompletedTask; });
        }
    }

    private void ToggleFloating()
    {
        if (currentPage=="studio") LeaveStudio();
        if (!floating)
        {
            workspacePosition=Position;
            workspaceSize=ClientSize;
            floating=true;
            MinWidth=380;
            MinHeight=142;
            SystemDecorations=SystemDecorations.None;
            shell.CornerRadius = new CornerRadius(12);
            shell.BorderThickness = new Thickness(1);
            Resource(shell, Border.BackgroundProperty, "Page");
            Resource(shell, Border.BorderBrushProperty, "Line");
            Width=floatingWidth;
            Height=expanded ? expandedHeight : 170;
            SizeToContent=expanded?SizeToContent.Manual:SizeToContent.Height;
            Topmost=pinned;
            if (floatingPosition is {} saved) Position=saved;
            else if (Screens.ScreenFromWindow(this) is {} screen)
                Position=new PixelPoint(screen.WorkingArea.Right-(int)((Width+16)*screen.Scaling),screen.WorkingArea.Y+(int)(16*screen.Scaling));
            ClampToScreen();
            ShowChat();
        }
        else
        {
            SaveFloatingPlacement();
            floating=false;
            Topmost=false;
            SizeToContent=SizeToContent.Manual;
            shell.CornerRadius = new CornerRadius(0);
            shell.BorderThickness = new Thickness(0);
            SystemDecorations=SystemDecorations.Full;
            MinWidth=680;
            MinHeight=405;
            Width=workspaceSize.Width;
            Height=workspaceSize.Height;
            Position=workspacePosition;
            ShowChat();
        }
        surface.FocusComposer();
    }

    private void ToggleExpanded()
    {
        if (!floating) return;
        if (expanded) expandedHeight=Height;
        expanded=!expanded;
        SizeToContent=expanded?SizeToContent.Manual:SizeToContent.Height;
        MinHeight=expanded?280:142;
        Height=expanded ? Math.Max(280,expandedHeight) : 170;
        surface.SetFloating(expanded);
        ClampToScreen();
        BuildNavigation();
        SaveFloatingPlacement();
    }

    private void ClampToScreen()
    {
        var screen=Screens.ScreenFromWindow(this)??Screens.Primary;
        if (screen is null) return;
        var work=screen.WorkingArea;
        Width=Math.Min(Width,work.Width/screen.Scaling);
        Height=Math.Min(Height,work.Height/screen.Scaling);
        Position=new PixelPoint(Math.Clamp(Position.X,work.X,Math.Max(work.X,work.Right-(int)(Width*screen.Scaling))),
            Math.Clamp(Position.Y,work.Y,Math.Max(work.Y,work.Bottom-(int)(Height*screen.Scaling))));
    }

    private void LoadFloatingPlacement()
    {
        var placement=FloatingWindowPlacement.Read(PlacementPath);
        if (placement is null) return;
        floatingWidth=double.IsFinite(placement.Width) ? Math.Clamp(placement.Width,380,1600):530;
        expandedHeight=double.IsFinite(placement.ExpandedHeight)?Math.Clamp(placement.ExpandedHeight,280,1600):495;
        pinned=placement.Pinned;
        expanded=placement.Expanded;
        floatingPosition=new PixelPoint(placement.Left,placement.Top);
    }

    private void SaveFloatingPlacement()
    {
        if (!floating) return;
        floatingWidth=Width;
        floatingPosition=Position;
        if (expanded && currentPage!="studio") expandedHeight=Height;
        new FloatingWindowPlacement(Position.X,Position.Y,floatingWidth,expandedHeight,pinned,expanded).Write(PlacementPath);
    }

    private Task OpenStudio() => Safe(() =>
    {
        if (currentPage=="studio") return Task.CompletedTask;
        studio ??= CreateStudio();
        if (floating) ToggleFloating();
        beforeStudio=currentPage;
        studio.RefreshFont();
        currentPage="studio";
        page.Content=studio;
        BuildNavigation();
        return Task.CompletedTask;
    });

    private StudioWorkspace CreateStudio()
    {
        var view=new StudioWorkspace(workspace,surface.SelectedDraftText()??Chat.DraftText);
        view.CloseRequested+=LeaveStudio;
        view.StructureFullScreenChanged+=full=>
        {
            if (full) beforeStructureFullScreen = WindowState;
            WindowState = full ? WindowState.FullScreen : beforeStructureFullScreen;
            navigation.IsVisible = !full;
        };
        return view;
    }

    private void LeaveStudio()
    {
        if (currentPage!="studio") return;
        studio?.ExitFullScreen();
        currentPage=beforeStudio;
        if (currentPage=="home") ShowHome();
        else if (currentPage=="archive") _=OpenArchive(archiveShowsSyntax);
        else ShowChat();
        BuildNavigation();
    }

    private Task OpenReadingSettings() => Safe(async () =>
    {
        await new ReadingActionsWindow(workspace).ShowDialog(this);
        surface.RefreshAppearance();
    });

    private Task OpenSettings() => Safe(async () =>
    {
        await new PreferencesWindow(workspace).ShowDialog(this);
        surface.RefreshAppearance();
        if (currentPage=="home") RenderHome();
        BuildNavigation();
    });

    private Task OpenArchive(bool syntax) => Safe(async () =>
    {
        var chatStore = syntax ? null : Chat.OpenArchive();
        if (!syntax && chatStore is null) return;
        if (floating) ToggleFloating();
        studio?.ExitFullScreen();
        currentPage="archive";
        archiveShowsSyntax = syntax;
        ArchiveView view;
        if (syntax)
        {
            view = syntaxArchive ??= new ArchiveView(TextKey("Studio.Open"), workspace.Studio, async entry =>
            {
                var saved = await workspace.Studio.ReadAsync(entry);
                await OpenStudio();
                studio!.ShowAnalysis(saved);
            });
        }
        else if (chatStore is not null)
        {
            view = conversationArchive ??= new ArchiveView(TextKey("Main.Chats"), chatStore, async entry =>
            {
                if (Guid.TryParse(entry.Path, out var id)) { await Chat.SelectAsync(id); ShowChat(); }
            }, chatStore.SearchAsync);
        }
        else return;
        if (view.Parent is DockPanel previous) previous.Children.Remove(view);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 0, 9) };
        foreach (var item in new[] { (Label: "Main.Chats", Syntax: false), (Label: "Studio.Open", Syntax: true) })
        {
            var tab = Button(TextKey(item.Label), () => _ = OpenArchive(item.Syntax));
            tab.Classes.Add("toolbar");
            if (syntax == item.Syntax) tab.Classes.Add("nav-selected");
            tabs.Children.Add(tab);
        }
        DockPanel.SetDock(tabs, Dock.Top);
        page.Content = new DockPanel { Margin = new Thickness(24, 17, 24, 13), Children = { tabs, view } };
        BuildNavigation();
        await view.ReloadAsync();
    });

    private async Task InspectAttachment(ChatAttachment attachment)
    {
        var full=attachment.Data is null && attachment.Text is null ? await Chat.ReadAttachmentAsync(attachment.Id) : attachment;
        if (full?.Data is {} bytes && AiImage.SupportsMediaType(full.MediaType)) await ShowImage(full.Name,bytes,full.MediaType);
        else if (full is not null)
            await Dialog(full.Name,Scroll(new SelectableTextBlock { Text=string.Join(Environment.NewLine,
                new[] {full.Context?.ProcessName,full.Context?.WindowTitle,full.Text}.Where(value=>!string.IsNullOrWhiteSpace(value))),
                TextWrapping=TextWrapping.Wrap,Margin=new Thickness(16) })).ShowDialog(this);
    }

    private async Task CopyAttachmentImage(ChatAttachment attachment)
    {
        var full=attachment.Data is null ? await Chat.ReadAttachmentAsync(attachment.Id):attachment;
        if (full?.Data is not {} bytes) return;
        using var bitmap=new Bitmap(new MemoryStream(bytes));
        if (OperatingSystem.IsMacOS()) CopyImage(bitmap);
    }

    private async Task SaveAttachmentImage(ChatAttachment attachment)
    {
        var full=attachment.Data is null ? await Chat.ReadAttachmentAsync(attachment.Id):attachment;
        if (full?.Data is not {} bytes) return;
        await SaveAsync(this,Path.GetFileNameWithoutExtension(full.Name),"."+full.MediaType.Split('/')[1],stream=>stream.WriteAsync(bytes).AsTask());
    }

    private TrayIcon MakeTray()
    {
        var menu = new NativeMenu();
        IReadOnlyList<ArchiveEntry> recentAnalyses = [];
        var icon = new TrayIcon { Icon = Icon, ToolTipText = "LECTOR", Menu = menu, IsVisible = true };
        icon.Clicked += (_, _) => { if (initialized) Reveal(); };
        menu.NeedsUpdate += (_, _) =>
        {
            menu.Items.Clear();
            Add(menu, Mac("Show LECTOR", "打开 LECTOR", "Afficher LECTOR"), () => { if (floating) ToggleFloating(); ShowHome(); Reveal(); });
            Add(menu, Mac("Floating chat", "悬浮会话", "Conversation flottante"), () => { if (!floating) ToggleFloating(); Reveal(); });
            if (initialized)
            {
                if (Chat.Recent.Count > 0 || recentAnalyses.Count > 0) menu.Items.Add(new NativeMenuItemSeparator());
                foreach (var entry in Chat.Recent.Take(3)) ChatItem(menu, entry);
                foreach (var entry in recentAnalyses.Take(3)) AnalysisItem(menu, entry);
                if (Chat.Recent.Count > 3 || recentAnalyses.Count > 3)
                {
                    var more = new NativeMenu();
                    foreach (var entry in Chat.Recent.Skip(3).Take(6)) ChatItem(more, entry);
                    foreach (var entry in recentAnalyses.Skip(3).Take(6)) AnalysisItem(more, entry);
                    menu.Items.Add(new NativeMenuItem(Mac("More", "更多", "Plus")) { Menu = more });
                }
                _ = Safe(async () => recentAnalyses = await workspace.Studio.ListRecentAsync(9, CancellationToken.None));
            }
            menu.Items.Add(new NativeMenuItemSeparator());
            Add(menu, Mac("New conversation", "新会话", "Nouvelle conversation"), () => { Reveal(); NewDraft(); });
            Add(menu, Mac("Screenshot", "截图", "Capture"), () => _ = Safe(() => Capture(false)));
            Add(menu, Mac("Extract text", "提取文字", "Extraire le texte"), () => _ = Safe(() => Capture(true)));
            Add(menu, Mac("Quit LECTOR", "退出 LECTOR", "Quitter LECTOR"), () => _ = Safe(Quit));
        };
        _ = Safe(async () => recentAnalyses = await workspace.Studio.ListRecentAsync(9, CancellationToken.None));
        return icon;

        static string Short(string value) => value.Length > 54 ? value[..54].TrimEnd() + "…" : value;
        void ChatItem(NativeMenu target, ConversationRow entry) =>
            Add(target, Short(entry.Title), () => _ = Safe(async () => { Reveal(); await Chat.SelectAsync(entry.Id); ShowChat(); }));

        void AnalysisItem(NativeMenu target, ArchiveEntry entry) =>
            Add(target, Short(entry.Preview), () => _ = Safe(async () =>
            {
                if (OwnedWindows.Any(window => window.IsVisible)) return;
                var analysis = await workspace.Studio.ReadAsync(entry);
                Reveal();
                await OpenStudio();
                studio!.ShowAnalysis(analysis);
            }));

        static void Add(NativeMenu target, string label, Action action)
        {
            var item = new NativeMenuItem(label);
            item.Click += (_, _) => action();
            target.Items.Add(item);
        }
    }

    private void Reveal()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private async Task Quit()
    {
        Reveal();
        if ((Chat.IsGenerating || Chat.HasLocalOperation || studio?.IsBusy == true) &&
            !await Confirm(this, Mac("Quit while a request is in progress?", "请求仍在进行，确定退出？",
                "Quitter pendant une requête en cours ?"))) return;
        quitting = true;
        Close();
    }

    private async Task Safe(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { status.Text = error is AiProviderException ? TextKey(ConversationManager.RequestErrorResource(error)) : error.Message; }
    }

    private async Task Rename()
    {
        if (Chat.ActiveId is not { } id) return;
        if (await Ask(this, TextKey("Chat.Rename"), Chat.Title) is { Length: > 0 } name) await Chat.RenameAsync(id, name);
    }

    private async Task EditLast()
    {
        if (!Chat.CanEditLast || Chat.LastUserMessage is not { } message) return;
        var field = Input(message.Text, multi: true);
        var dialog = Dialog(Mac("Edit last message", "编辑最后一条消息", "Modifier le dernier message"), new Panel());
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12) };
        Row(layout, 0, field);
        Row(layout, 1, Tools(Button(TextKey("Common.Cancel"), () => dialog.Close()),
            Button(TextKey("Common.Ok"), () => dialog.Close(field.Text), true)));
        dialog.Content = layout;
        if (await dialog.ShowDialog<string?>(this) is { Length: > 0 } updated) await Chat.EditLastAsync(updated);
    }

    private async Task Delete()
    {
        if (Chat.ActiveId is not null && await Confirm(this, Localizer.Text("Main.ConfirmDeleteChats", 1))) await Chat.DeleteAsync();
    }

    private void Hotkey(uint action)
    {
        if (!initialized || captureActive || OwnedWindows.Any(window => window.IsVisible)) return;
        if (action == 1) ReadSelection(activate: true);
        else _ = Safe(() => Capture(action == 3));
    }

    private void ReadSelection(bool activate)
    {
        var selection = MacDesktop.ReadSelection();
        if (selection is { } value && selection != lastSelection && Chat.CanEditDraft)
        {
            var context = new ChatContext("accessibility", value.App, value.Title, DateTimeOffset.UtcNow);
            if (Chat.AddSelection(new ChatAttachment(Guid.NewGuid(), Mac("Selected text", "所选文字", "Sélection"),
                "text/plain", null, value.Text, context)))
                lastSelection = selection;
        }
        if (!activate) return;
        if (!floating) ToggleFloating();
        if (!IsVisible) Show();
        ShowChat();
        Activate();
        surface.Composer.Focus();
        if (!MacDesktop.AccessibilityAllowed) status.Text = Mac("Allow Accessibility in Settings to read selections.",
            "若要读取外部应用选区，请在设置中允许辅助功能访问。", "Autorisez l’accessibilité dans les réglages.");
    }

    private async Task Capture(bool recognize)
    {
        if (!initialized || captureActive || !Chat.CanEditDraft) return;
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Screen capture is available on macOS.");
        captureActive = true;
        var target = Chat.ActiveId;
        var wasVisible = IsVisible;
        try
        {
            MacDesktop.RequestScreenCaptureAccess();
            if (wasVisible) Hide();
            await Task.Delay(140);
            var data = await MacDesktop.CaptureAsync();
            if (data is null)
            {
                if (!MacDesktop.ScreenCaptureAllowed)
                    throw new IOException(Mac("Allow Screen Recording in macOS System Settings and try again.",
                        "请在 macOS 系统设置中允许屏幕录制后重试。", "Autorisez l’enregistrement de l’écran dans les réglages système."));
                return;
            }
            if (!IsVisible) Show();
            Activate();
            if (Chat.ActiveId != target) return;
            ShowChat();
            if (recognize) await ReviewCapture(data);
            else AddScreenshot(data);
        }
        finally
        {
            captureActive = false;
            if (wasVisible && !IsVisible) { Show(); Activate(); }
        }
    }

    private void AddScreenshot(byte[] data)
    {
        Chat.AddAttachments([new ChatAttachment(Guid.NewGuid(), $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png", "image/png", data,
            null, new ChatContext("screen", null, null, DateTimeOffset.UtcNow))]);
        surface.RefreshState();
    }

    private async Task ReviewCapture(byte[] data)
    {
        using var image = new Bitmap(new MemoryStream(data));
        var preview = new Image { Source = image, MaxHeight = 260, Stretch = Stretch.Uniform };
        var field = Input(multi: true);
        var keep = new CheckBox { Content = TextKey("Capture.KeepScreenshot"), IsChecked = false };
        var info = DesktopUi.Text(null, 12);
        var dialog = Dialog(TextKey("Capture.Review"), new Panel(), 660, 610);
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(14) };
        Row(grid, 0, Column(preview, info));
        Row(grid, 1, field);
        var attach = Button(Mac("Add to draft", "加入草稿", "Ajouter au brouillon"), () => dialog.Close(true), true);
        var again = Button(TextKey("Capture.RecognizeAgain"), () => { });
        again.Click += async (_, _) => await Recognize(confirm: true);
        Row(grid, 2, Column(keep, Tools(again, Button(TextKey("Common.CopyText"), async () =>
        {
            if (dialog.Clipboard is not null) await dialog.Clipboard.SetTextAsync(field.Text ?? "");
        }), Button(TextKey("Common.Cancel"), () => dialog.Close(false)), attach)));
        dialog.Content = grid;
        dialog.Opened += async (_, _) => await Recognize(confirm: false);
        if (!await dialog.ShowDialog<bool>(this)) return;
        if (keep.IsChecked == true) AddScreenshot(data);
        if (!string.IsNullOrWhiteSpace(field.Text))
        {
            var context = new ChatContext("apple-vision", null, null, DateTimeOffset.UtcNow);
            Chat.AddSelection(new ChatAttachment(Guid.NewGuid(), TextKey("Capture.ExtractedText"), "text/plain", null, field.Text, context));
        }

        async Task Recognize(bool confirm)
        {
            if (confirm && !string.IsNullOrEmpty(field.Text) && !await Confirm(dialog, TextKey("Capture.RecognizeAgainPrompt"))) return;
            info.Text = TextKey("Capture.Processing");
            field.IsReadOnly = true;
            again.IsEnabled = false;
            attach.IsEnabled = false;
            try
            {
                field.Text = await MacVision.RecognizeAsync(data, workspace.OcrLanguage);
                info.Text = string.IsNullOrWhiteSpace(field.Text) ? TextKey("Capture.NoText") : "Apple Vision";
            }
            catch (Exception) { info.Text = TextKey("Capture.RecognitionFailed"); }
            finally { field.IsReadOnly = false; again.IsEnabled = true; attach.IsEnabled = true; }
        }
    }

    private async Task Paste()
    {
        if (Clipboard is null || !Chat.CanEditDraft) return;
        if (OperatingSystem.IsMacOS() && ReadPasteboardImage() is { } image)
        {
            AddImages([(Mac("Pasted image", "粘贴的图片", "Image collée"), image)]);
            return;
        }
        if (await Clipboard.TryGetTextAsync() is { Length: > 0 } text) surface.Composer.SelectedText = text;
    }

    private static byte[]? ReadPasteboardImage()
    {
        using var pool = new ObjC.Pool();
        var pasteboard = ObjC.Send(ObjC.Class("NSPasteboard"), "generalPasteboard");
        var data = ObjC.Send(pasteboard, "dataForType:", ObjC.String("public.png"));
        if (data == 0)
        {
            var tiff = ObjC.Send(pasteboard, "dataForType:", ObjC.String("public.tiff"));
            if (tiff == 0) return null;
            var bitmap = ObjC.Send(ObjC.Class("NSBitmapImageRep"), "imageRepWithData:", tiff);
            data = ObjC.Send(bitmap, "representationUsingType:properties:", 4,
                ObjC.Send(ObjC.Class("NSDictionary"), "dictionary"));
        }
        var length = (long)ObjC.Send(data, "length");
        if (length is <= 0 or > 25 * 1024 * 1024) return null;
        var bytes = new byte[(int)length];
        System.Runtime.InteropServices.Marshal.Copy(ObjC.Send(data, "bytes"), bytes, 0, bytes.Length);
        return bytes;
    }

    private async Task ImportImages()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true, FileTypeFilter = [new FilePickerFileType("PNG, JPEG, WebP, GIF") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"] }]
        });
        await ImportImages(files);
    }

    private async Task ImportImages(IReadOnlyList<IStorageFile> files)
    {
        var target = Chat.ActiveId;
        var images = new List<(string, byte[])>();
        foreach (var file in files.Take(8))
        {
            await using var input = await file.OpenReadAsync();
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            while (await input.ReadAsync(chunk) is > 0 and var size)
            {
                if (buffer.Length + size > 25 * 1024 * 1024) throw new IOException("An image is larger than 25 MB.");
                buffer.Write(chunk, 0, size);
            }
            images.Add((file.Name, buffer.ToArray()));
        }
        if (Chat.ActiveId == target) AddImages(images);
    }

    private void AddImages(IEnumerable<(string Name, byte[] Bytes)> images)
    {
        var result = new List<ChatAttachment>();
        foreach (var (name, bytes) in images)
        {
            var media = MediaType(bytes);
            if (media is null) throw new IOException(Mac("Choose a PNG, JPEG, WebP or GIF image.",
                "请选择 PNG、JPEG、WebP 或 GIF 图片。", "Choisissez une image PNG, JPEG, WebP ou GIF."));
            using var bitmap = Bitmap.DecodeToWidth(new MemoryStream(bytes), 120);
            result.Add(new(Guid.NewGuid(), name, media, bytes, null, null));
        }
        Chat.AddAttachments(result);
        surface.RefreshState();
    }

    private static string? MediaType(ReadOnlySpan<byte> image)
    {
        if (image.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (image.StartsWith(new byte[] { 255, 216, 255 })) return "image/jpeg";
        if (image.StartsWith("GIF87a"u8) || image.StartsWith("GIF89a"u8)) return "image/gif";
        if (image.Length >= 12 && image[..4].SequenceEqual("RIFF"u8) && image[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }

    private async Task ShowImage(string name, byte[] data, string media)
    {
        using var image = new Bitmap(new MemoryStream(data));
        var dialog = Dialog(name, new Panel(), 760, 620);
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12) };
        Row(layout, 0, new Image { Source = image, Stretch = Stretch.Uniform });
        Row(layout, 1, Tools(Button(Mac("Save image", "保存图片", "Enregistrer l’image"), () => Safe(() =>
            SaveAsync(dialog, Path.GetFileNameWithoutExtension(name), "." + media.Split('/')[1], stream => stream.WriteAsync(data).AsTask()))),
            Button(Mac("Copy image", "复制图片", "Copier l’image"), () => Safe(() =>
            {
                if (OperatingSystem.IsMacOS()) CopyImage(image);
                return Task.CompletedTask;
            })),
            Button(TextKey("Common.Close"), () => dialog.Close())));
        dialog.Content = layout;
        await dialog.ShowDialog(this);
    }

    private static unsafe void CopyImage(Bitmap image)
    {
        using var png = new MemoryStream();
        image.Save(png);
        using var pool = new ObjC.Pool();
        var pasteboard = ObjC.Send(ObjC.Class("NSPasteboard"), "generalPasteboard");
        if (pasteboard == 0) throw new IOException("The macOS pasteboard is unavailable.");
        fixed (byte* bytes = png.GetBuffer())
        {
            var data = ObjC.Send(ObjC.Class("NSData"), "dataWithBytes:length:", (nint)bytes, (nint)png.Length);
            ObjC.Send(pasteboard, "clearContents");
            if ((byte)ObjC.Send(pasteboard, "setData:forType:", data, ObjC.String("public.png")) == 0)
                throw new IOException("The image could not be copied.");
        }
    }


}
