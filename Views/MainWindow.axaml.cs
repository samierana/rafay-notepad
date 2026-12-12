using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using Services;
using System.Text.Json;

namespace Views;

public partial class MainWindow : Window
{
    private readonly List<DocumentTab> _documents = new();
    private readonly Timer _autoSaveTimer;
    private readonly string _settingsPath;
    private readonly string _sessionPath;
    private readonly List<string> _recentFiles = new();
    private bool _autoSave;
    private bool _isDark = true;
    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProfessionalNotepad");
        Directory.CreateDirectory(appData);
        _settingsPath = Path.Combine(appData, "settings.json");
        _sessionPath = Path.Combine(appData, "session.json");
        _autoSaveTimer = new Timer(async _ => await AutoSaveAsync(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        KeyDown += MainWindow_KeyDown;
        Opened += MainWindow_Opened;
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
    }

    private async void MainWindow_Opened(object? sender, EventArgs e)
    {
        LoadPreferences();
        LoadRecentFiles();
        await RestoreSessionAsync();
        if (_documents.Count == 0)
            NewDocument();
    }

    private async void MainWindow_Closed(object? sender, EventArgs e)
    {
        await SaveSessionAsync();
        SavePreferences();
        await _autoSaveTimer.DisposeAsync();
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;

        e.Cancel = true;
        foreach (var tab in Tabs.Items.OfType<TabItem>().ToList())
        {
            if (tab.Tag is not DocumentTab doc || !doc.IsDirty) continue;
            Tabs.SelectedItem = tab;
            var choice = await ConfirmCloseAsync(doc.Title);
            if (choice == CloseChoice.Cancel) return;
            if (choice == CloseChoice.Save)
            {
                if (!await SaveCurrentAsync(false)) return;
            }
        }

        _allowClose = true;
        Close();
    }

    private async void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        var hasCommandModifier =
            (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        var hasShift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        if (!hasCommandModifier) return;

        switch (e.Key)
        {
            case Key.N:
                NewDocument();
                break;
            case Key.O:
                OpenFile_Click(this, new RoutedEventArgs());
                break;
            case Key.S:
                if (hasShift)
                    await SaveCurrentAsync(true);
                else
                    await SaveCurrentAsync(false);
                break;
            case Key.W:
                await CloseCurrentTabAsync();
                break;
            case Key.Z:
                if (hasShift) CurrentEditor.Redo();
                else CurrentEditor.Undo();
                break;
            case Key.Y:
                CurrentEditor.Redo();
                break;
            case Key.X:
                CurrentEditor.Cut();
                break;
            case Key.C:
                CurrentEditor.Copy();
                break;
            case Key.V:
                CurrentEditor.Paste();
                break;
            case Key.F:
                Find_Click(this, new RoutedEventArgs());
                break;
            case Key.H:
                Replace_Click(this, new RoutedEventArgs());
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private TextEditor CurrentEditor =>
        Tabs.SelectedContent is TextEditor editor ? editor : throw new InvalidOperationException("No active document.");

    private DocumentTab? CurrentDocument =>
        Tabs.SelectedItem is TabItem tab ? tab.Tag as DocumentTab : null;

    private void NewDocument(string? path = null, string? text = null)
    {
        var doc = new DocumentTab
        {
            FilePath = path,
            Title = path is null ? "Untitled" : Path.GetFileName(path),
            IsDirty = false
        };
        var editor = new TextEditor
        {
            Text = text ?? string.Empty,
            ShowLineNumbers = LineNumbersMenu.IsChecked == true,
            WordWrap = false,
            FontFamily = "Menlo, Consolas, monospace",
            FontSize = 14,
            Background = Avalonia.Media.Brushes.Transparent,
            Focusable = true,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch
        };
        if (path is not null)
            ApplyHighlighting(editor, path);

        var tab = new TabItem { Content = editor, Tag = doc };
        UpdateTabHeader(tab, doc);
        editor.TextChanged += (_, _) =>
        {
            if (!doc.IsDirty)
            {
                doc.IsDirty = true;
                UpdateTabHeader(tab, doc);
            }
            UpdateStatus(editor);
            UpdatePreview(editor);
        };
        editor.TextArea.Caret.PositionChanged += (_, _) => UpdateStatus(editor);
        _documents.Add(doc);
        Tabs.Items.Add(tab);
        Tabs.SelectedItem = tab;
        Dispatcher.UIThread.Post(() => editor.Focus());
    }

    private async void NewFile_Click(object? sender, RoutedEventArgs e) => NewDocument();

    private async void OpenFile_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open file",
            AllowMultiple = true
        });
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (path is null) continue;
            try
            {
                var text = await FileService.ReadTextAsync(path);
                NewDocument(path, text);
                AddRecent(path);
            }
            catch (Exception ex)
            {
                StatusText.Text = "Open failed: " + ex.Message;
            }
        }
    }

    private async void Save_Click(object? sender, RoutedEventArgs e) => await SaveCurrentAsync(false);
    private async void SaveAs_Click(object? sender, RoutedEventArgs e) => await SaveCurrentAsync(true);

    private async Task<bool> SaveCurrentAsync(bool saveAs)
    {
        var doc = CurrentDocument;
        var editor = CurrentEditor;
        if (doc is null) return false;

        var path = doc.FilePath;
        if (saveAs || path is null)
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save file",
                SuggestedFileName = doc.Title.TrimEnd('*').Replace(" *", ""),
                DefaultExtension = string.IsNullOrWhiteSpace(doc.FilePath)
                    ? "txt"
                    : Path.GetExtension(doc.FilePath).TrimStart('.'),
                SuggestedStartLocation = await StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Documents)
            });
            path = file?.TryGetLocalPath();
            if (path is null) return false;
        }

        try
        {
            await FileService.WriteTextAsync(path, editor.Text);
            doc.FilePath = path;
            doc.Title = Path.GetFileName(path);
            doc.IsDirty = false;
            if (Tabs.SelectedItem is TabItem tab) UpdateTabHeader(tab, doc);
            ApplyHighlighting(editor, path);
            AddRecent(path);
            StatusText.Text = "Saved " + path;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save failed: " + ex.Message;
            return false;
        }
        return true;
    }

    private void Undo_Click(object? sender, RoutedEventArgs e) => CurrentEditor.Undo();
    private void Redo_Click(object? sender, RoutedEventArgs e) => CurrentEditor.Redo();
    private void Cut_Click(object? sender, RoutedEventArgs e) => CurrentEditor.Cut();
    private void Copy_Click(object? sender, RoutedEventArgs e) => CurrentEditor.Copy();
    private void Paste_Click(object? sender, RoutedEventArgs e) => CurrentEditor.Paste();
    private void Find_Click(object? sender, RoutedEventArgs e)
    {
        FindPanel.IsVisible = true;
        FindBox.Focus();
        FindNext();
    }
    private void Replace_Click(object? sender, RoutedEventArgs e)
    {
        FindPanel.IsVisible = true;
        ReplaceBox.Focus();
    }

    private void FindNext()
    {
        if (CurrentEditor is null || string.IsNullOrEmpty(FindBox.Text)) return;
        var text = CurrentEditor.Text;
        var from = CurrentEditor.CaretOffset;
        var index = text.IndexOf(FindBox.Text, from, StringComparison.OrdinalIgnoreCase);
        if (index < 0) index = text.IndexOf(FindBox.Text, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            CurrentEditor.Select(index, FindBox.Text.Length);
            StatusText.Text = "Match found";
        }
    }

    private void Replace_ClickButton(object? sender, RoutedEventArgs e)
    {
        var editor = CurrentEditor;
        if (editor.SelectedText.Length == 0) FindNext();
        if (editor.SelectedText.Length > 0)
        {
            var start = editor.SelectionStart;
            editor.Document.Replace(editor.SelectionStart, editor.SelectionLength, ReplaceBox.Text ?? "");
            editor.Select(start, (ReplaceBox.Text ?? "").Length);
        }
    }

    private void ReplaceAll_Click(object? sender, RoutedEventArgs e)
    {
        var find = FindBox.Text;
        if (string.IsNullOrEmpty(find)) return;
        var editor = CurrentEditor;
        var count = 0;
        var text = editor.Text;
        while (text.Contains(find, StringComparison.OrdinalIgnoreCase))
        {
            var index = text.IndexOf(find, StringComparison.OrdinalIgnoreCase);
            text = text.Remove(index, find.Length).Insert(index, ReplaceBox.Text ?? "");
            count++;
        }
        editor.Text = text;
        StatusText.Text = $"Replaced {count} occurrence(s)";
    }

    private void WordWrap_Click(object? sender, RoutedEventArgs e)
    {
        foreach (TabItem tab in Tabs.Items.OfType<TabItem>())
            if (tab.Content is TextEditor editor) editor.WordWrap = WordWrapMenu.IsChecked == true;
    }

    private void LineNumbers_Click(object? sender, RoutedEventArgs e)
    {
        foreach (TabItem tab in Tabs.Items.OfType<TabItem>())
            if (tab.Content is TextEditor editor) editor.ShowLineNumbers = LineNumbersMenu.IsChecked == true;
    }

    private void DarkMode_Click(object? sender, RoutedEventArgs e)
    {
        _isDark = DarkModeMenu.IsChecked == true;
        if (Application.Current is not null)
            Application.Current.RequestedThemeVariant =
                _isDark ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
    }

    private void MarkdownPreview_Click(object? sender, RoutedEventArgs e)
    {
        var visible = MarkdownMenu.IsChecked == true;
        PreviewBorder.IsVisible = visible;
        PreviewSplitter.IsVisible = visible;
        EditorGrid.ColumnDefinitions[2].Width =
            visible ? new GridLength(0.5, GridUnitType.Star) : new GridLength(0);
        if (visible) UpdatePreview(CurrentEditor);
    }

    private void UpdatePreview(TextEditor? editor)
    {
        if (MarkdownMenu.IsChecked == true)
            RenderMarkdown(editor?.Text ?? "");
    }

    private void RenderMarkdown(string markdown)
    {
        MarkdownPreview.Children.Clear();
        var document = Markdig.Markdown.Parse(markdown);

        foreach (var block in document)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    MarkdownPreview.Children.Add(CreateInlinePreview(
                        heading.Inline,
                        heading.Level switch
                        {
                            1 => 30,
                            2 => 26,
                            3 => 22,
                            4 => 19,
                            5 => 17,
                            _ => 15
                        },
                        Avalonia.Media.FontWeight.Bold));
                    break;

                case ParagraphBlock paragraph:
                    MarkdownPreview.Children.Add(CreateInlinePreview(paragraph.Inline, 14));
                    break;

                case FencedCodeBlock fenced:
                    MarkdownPreview.Children.Add(CreateCodeBlock(fenced.Lines.ToString()));
                    break;

                case CodeBlock code:
                    MarkdownPreview.Children.Add(CreateCodeBlock(code.Lines.ToString()));
                    break;

                case ListBlock list:
                    foreach (var item in list)
                    {
                        if (item is ListItemBlock listItem)
                        {
                            foreach (var child in listItem)
                            {
                                var text = child switch
                                {
                                    ParagraphBlock p => GetInlineText(p.Inline),
                                    HeadingBlock h => GetInlineText(h.Inline),
                                    _ => ""
                                };
                                if (!string.IsNullOrEmpty(text))
                                {
                                    MarkdownPreview.Children.Add(CreateSelectableText(
                                        "\u2022 " + text,
                                        14,
                                        Avalonia.Media.FontWeight.Normal,
                                        new Thickness(12, 0, 0, 0)));
                                }
                            }
                        }
                    }
                    break;

                case ThematicBreakBlock:
                    MarkdownPreview.Children.Add(new Border
                    {
                        Height = 1,
                        Margin = new Thickness(0, 6),
                        Background = this.FindResource("SystemControlForegroundBaseMediumBrush") as Avalonia.Media.IBrush
                            ?? Avalonia.Media.Brushes.Gray
                    });
                    break;
            }
        }
    }

    private static WrapPanel CreateInlinePreview(
        ContainerInline? inline,
        double fontSize,
        Avalonia.Media.FontWeight fontWeight = Avalonia.Media.FontWeight.Normal)
    {
        var panel = new WrapPanel { ItemSpacing = 2 };
        AppendInlineChildren(panel, inline, fontSize, fontWeight);
        return panel;
    }

    private static void AppendInlineChildren(
        WrapPanel panel,
        ContainerInline? inline,
        double fontSize,
        Avalonia.Media.FontWeight fontWeight)
    {
        if (inline is null) return;
        foreach (var child in inline)
        {
            switch (child)
            {
                case LiteralInline literal:
                    panel.Children.Add(CreateSelectableText(
                        literal.Content.ToString(), fontSize, fontWeight));
                    break;
                case CodeInline code:
                    panel.Children.Add(CreateSelectableText(
                        code.Content, fontSize, Avalonia.Media.FontWeight.SemiBold));
                    break;
                case LineBreakInline:
                    panel.Children.Add(new TextBlock { Text = "\n" });
                    break;
                case LinkInline link:
                    var label = link.FirstChild is not null
                        ? GetInlineText(link)
                        : link.Url ?? "Link";
                    var linkButton = new Button
                    {
                        Content = label,
                        Padding = new Thickness(2, 0),
                        FontSize = fontSize,
                        Foreground = Avalonia.Media.Brushes.DodgerBlue
                    };
                    linkButton.Click += (_, _) => OpenExternalLink(link.Url);
                    panel.Children.Add(linkButton);
                    break;
                case EmphasisInline emphasis:
                    AppendInlineChildren(
                        panel,
                        emphasis,
                        fontSize,
                        emphasis.DelimiterCount >= 2
                            ? Avalonia.Media.FontWeight.Bold
                            : Avalonia.Media.FontWeight.SemiBold);
                    break;
            }
        }
    }

    private static SelectableTextBlock CreateSelectableText(
        string text,
        double fontSize,
        Avalonia.Media.FontWeight fontWeight,
        Thickness? margin = null)
    {
        var block = new SelectableTextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = fontWeight,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = margin ?? default
        };
        block.ContextMenu = new ContextMenu();
        var copyItem = new MenuItem { Header = "Copy", Tag = block };
        copyItem.Click += CopySelectableText_Click;
        block.ContextMenu.Items.Add(copyItem);
        return block;
    }

    private static void CopySelectableText_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: SelectableTextBlock block }) return;
        if (block.SelectionStart == block.SelectionEnd)
            block.SelectAll();
        block.Copy();
        block.ClearSelection();
    }

    private static void OpenExternalLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme is not ("http" or "https" or "mailto")) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    private static TextBlock CreateCodeBlock(string code)
    {
        return new SelectableTextBlock
        {
            Text = code.TrimEnd('\r', '\n'),
            FontFamily = "Menlo, Consolas, monospace",
            FontSize = 13,
            TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
            Padding = new Thickness(10),
            Background = Avalonia.Media.Brushes.DimGray
        };
    }

    private static string GetInlineText(ContainerInline? inline)
    {
        if (inline is null) return "";
        var text = new System.Text.StringBuilder();
        foreach (var child in inline)
        {
            switch (child)
            {
                case LiteralInline literal:
                    text.Append(literal.Content.ToString());
                    break;
                case CodeInline code:
                    text.Append(code.Content);
                    break;
                case LineBreakInline:
                    text.Append('\n');
                    break;
                case LinkInline link:
                    text.Append(link.FirstChild is not null ? GetInlineText(link) : link.Url);
                    break;
                case EmphasisInline emphasis:
                    text.Append(GetInlineText(emphasis));
                    break;
                case HtmlInline html:
                    text.Append(html.Tag);
                    break;
            }
        }
        return text.ToString();
    }

    private void StatusBar_Click(object? sender, RoutedEventArgs e) =>
        StatusBar.IsVisible = StatusBarMenu.IsChecked == true;

    private void AutoSave_Click(object? sender, RoutedEventArgs e) =>
        _autoSave = AutoSaveMenu.IsChecked == true;

    private async Task AutoSaveAsync()
    {
        if (!_autoSave) return;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            foreach (var tab in Tabs.Items.OfType<TabItem>())
            {
                if (tab.Tag is DocumentTab doc && doc.IsDirty && doc.FilePath is not null &&
                    tab.Content is TextEditor editor)
                {
                    await FileService.WriteTextAsync(doc.FilePath, editor.Text);
                    doc.IsDirty = false;
                    UpdateTabHeader(tab, doc);
                }
            }
        });
    }

    private void UpdateTabHeader(TabItem tab, DocumentTab doc)
    {
        var header = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto)
            },
            ColumnSpacing = 5
        };
        var title = new TextBlock
        {
            Text = doc.Title + (doc.IsDirty ? " *" : ""),
            FontSize = 12,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var closeButton = new Button
        {
            Content = "×",
            FontSize = 11,
            Padding = new Thickness(4, 0),
            MinWidth = 20,
            MinHeight = 20,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Tag = tab
        };
        closeButton.Click += CloseTabButton_Click;
        Grid.SetColumn(title, 0);
        Grid.SetColumn(closeButton, 1);
        header.Children.Add(title);
        header.Children.Add(closeButton);
        tab.Header = header;
    }

    private async void CloseTabButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TabItem tab })
            await CloseTabAsync(tab);
    }

    private async void CloseTab_Click(object? sender, RoutedEventArgs e) =>
        await CloseCurrentTabAsync();

    private async Task CloseCurrentTabAsync()
    {
        if (Tabs.SelectedItem is not TabItem tab) return;
        await CloseTabAsync(tab);
    }

    private async Task CloseTabAsync(TabItem tab)
    {
        if (tab.Tag is DocumentTab dirtyDoc && dirtyDoc.IsDirty)
        {
            Tabs.SelectedItem = tab;
            var choice = await ConfirmCloseAsync(dirtyDoc.Title);
            if (choice == CloseChoice.Cancel) return;
            if (choice == CloseChoice.Save)
            {
                if (!await SaveCurrentAsync(false)) return;
            }
        }
        if (tab.Tag is DocumentTab doc) _documents.Remove(doc);
        Tabs.Items.Remove(tab);
        if (Tabs.Items.Count == 0) NewDocument();
    }

    private void Tabs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is TabControl tabs &&
            tabs.SelectedContent is TextEditor editor &&
            PositionText is not null &&
            MarkdownPreview is not null)
        {
            UpdateStatus(editor);
            UpdatePreview(editor);
            Dispatcher.UIThread.Post(() => editor.Focus());
        }
    }

    private void UpdateStatus(TextEditor editor)
    {
        var location = editor.TextArea.Caret.Location;
        PositionText.Text = $"Ln {location.Line}, Col {location.Column}";
        var doc = CurrentDocument;
        var extension = doc?.FilePath is null ? "" : Path.GetExtension(doc.FilePath).ToLowerInvariant();
        LanguageText.Text = extension switch
        {
            ".cs" => "C#",
            ".js" or ".ts" => "JavaScript / TypeScript",
            ".html" or ".htm" => "HTML",
            ".css" => "CSS",
            ".json" => "JSON",
            ".xml" => "XML",
            ".md" or ".markdown" => "Markdown",
            ".py" => "Python",
            _ => "Plain Text"
        };
    }

    private static void ApplyHighlighting(TextEditor editor, string path)
    {
        var definition = HighlightingManager.Instance.GetDefinitionByExtension(Path.GetExtension(path));
        editor.SyntaxHighlighting = definition;
    }

    private void AddRecent(string path)
    {
        _recentFiles.Remove(path);
        _recentFiles.Insert(0, path);
        while (_recentFiles.Count > 10) _recentFiles.RemoveAt(_recentFiles.Count - 1);
        LoadRecentMenu();
    }

    private void LoadRecentMenu()
    {
        RecentMenu.Items.Clear();
        foreach (var path in _recentFiles)
        {
            var item = new MenuItem { Header = path };
            item.Click += async (_, _) =>
            {
                if (!File.Exists(path)) return;
                NewDocument(path, await FileService.ReadTextAsync(path));
            };
            RecentMenu.Items.Add(item);
        }
    }

    private void LoadRecentFiles()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath));
                if (settings?.RecentFiles is not null)
                    _recentFiles.AddRange(settings.RecentFiles);
            }
        }
        catch { }
        LoadRecentMenu();
    }

    private async Task RestoreSessionAsync()
    {
        try
        {
            if (!File.Exists(_sessionPath)) return;
            var session = JsonSerializer.Deserialize<SessionState>(await File.ReadAllTextAsync(_sessionPath));
            if (session?.Documents is null) return;
            foreach (var item in session.Documents)
            {
                if (item.FilePath is not null && File.Exists(item.FilePath))
                    NewDocument(item.FilePath, await FileService.ReadTextAsync(item.FilePath));
                else if (!string.IsNullOrEmpty(item.Text))
                    NewDocument(text: item.Text);
            }
        }
        catch { }
    }

    private async Task SaveSessionAsync()
    {
        var documents = Tabs.Items.OfType<TabItem>().Select(tab =>
        {
            var doc = (DocumentTab)tab.Tag!;
            var text = tab.Content is TextEditor editor ? editor.Text : "";
            return new SessionDocument { FilePath = doc.FilePath, Text = doc.FilePath is null ? text : null };
        }).ToList();
        await File.WriteAllTextAsync(_sessionPath, JsonSerializer.Serialize(new SessionState { Documents = documents }));
    }

    private void SavePreferences()
    {
        var settings = new AppSettings
        {
            RecentFiles = _recentFiles,
            AutoSave = _autoSave,
            DarkMode = _isDark,
            StatusBar = StatusBarMenu.IsChecked == true,
            LineNumbers = LineNumbersMenu.IsChecked == true,
            WordWrap = WordWrapMenu.IsChecked == true,
            MarkdownPreview = MarkdownMenu.IsChecked == true
        };
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings));
    }

    private void LoadPreferences()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath));
            _autoSave = settings?.AutoSave ?? false;
            _isDark = settings?.DarkMode ?? true;
            AutoSaveMenu.IsChecked = _autoSave;
            DarkModeMenu.IsChecked = _isDark;
            StatusBarMenu.IsChecked = settings?.StatusBar ?? true;
            LineNumbersMenu.IsChecked = settings?.LineNumbers ?? false;
            WordWrapMenu.IsChecked = settings?.WordWrap ?? false;
            MarkdownMenu.IsChecked = settings?.MarkdownPreview ?? false;
            StatusBar.IsVisible = StatusBarMenu.IsChecked == true;
            foreach (TabItem tab in Tabs.Items.OfType<TabItem>())
                if (tab.Content is TextEditor editor)
                {
                    editor.ShowLineNumbers = LineNumbersMenu.IsChecked == true;
                    editor.WordWrap = WordWrapMenu.IsChecked == true;
                }
            if (_isDark && Application.Current is not null)
                Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        }
        catch { }
    }

    private void Exit_Click(object? sender, RoutedEventArgs e) => Close();

    private async Task<CloseChoice> ConfirmCloseAsync(string title)
    {
        var dialog = new CloseConfirmationWindow(title);
        return await dialog.ShowDialog<CloseChoice>(this);
    }
}

public enum CloseChoice
{
    Cancel,
    DoNotSave,
    Save
}

public class CloseConfirmationWindow : Window
{
    public CloseConfirmationWindow(string title)
    {
        Title = "Unsaved Changes";
        Width = 430;
        Height = 150;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SystemDecorations = SystemDecorations.Full;

        var dock = new DockPanel { Margin = new Thickness(16) };
        var message = new TextBlock
        {
            Text = $"Save changes to \"{title}\" before closing?",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16)
        };
        DockPanel.SetDock(message, Dock.Top);

        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8
        };
        buttons.Children.Add(CreateButton("Cancel", CloseChoice.Cancel));
        buttons.Children.Add(CreateButton("Do not save", CloseChoice.DoNotSave));
        buttons.Children.Add(CreateButton("Save", CloseChoice.Save));
        DockPanel.SetDock(buttons, Dock.Bottom);

        dock.Children.Add(message);
        dock.Children.Add(buttons);
        Content = dock;
    }

    private Button CreateButton(string text, CloseChoice choice)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 90
        };
        if (choice == CloseChoice.Save)
            button.Classes.Add("accent");
        button.Click += (_, _) => Close(choice);
        return button;
    }
}

public class DocumentTab
{
    public string Title { get; set; } = "Untitled";
    public string? FilePath { get; set; }
    public bool IsDirty { get; set; }
}

public class AppSettings
{
    public List<string> RecentFiles { get; set; } = new();
    public bool AutoSave { get; set; }
    public bool DarkMode { get; set; } = true;
    public bool StatusBar { get; set; } = true;
    public bool LineNumbers { get; set; }
    public bool WordWrap { get; set; }
    public bool MarkdownPreview { get; set; }
}

public class SessionDocument
{
    public string? FilePath { get; set; }
    public string? Text { get; set; }
}

public class SessionState
{
    public List<SessionDocument> Documents { get; set; } = new();
}