using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Flyleaf.Controls.WPF;

public partial class FlyleafQueuePanel : UserControl
{
    public static readonly DependencyProperty ContextProperty = DependencyProperty.Register(
        nameof(Context), typeof(FlyleafPanelContext), typeof(FlyleafQueuePanel), new PropertyMetadata(null, (d, _) => { if (((FlyleafQueuePanel)d).IsLoaded) ((FlyleafQueuePanel)d).Attach(); }));
    public FlyleafPanelContext? Context { get => (FlyleafPanelContext?)GetValue(ContextProperty); set => SetValue(ContextProperty, value); }
    readonly ObservableCollection<object> rows = [];
    readonly HashSet<FlyleafQueueSource> collapsed = [];
    FlyleafPanelContext? observedContext;
    FlyleafQueue? queue;
    Point dragStart;
    FlyleafQueueSource? dragSource;
    bool deferredSelection;
    string searchText = "";
    bool IsSearching => searchText.Length != 0;
    IDisposable? queueMenuActivity;
    // Su플레이어: 폴더 보기와 앨범
    readonly HashSet<string> collapsedFolders = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, FlyleafQueueFolder> folderRows = new(StringComparer.OrdinalIgnoreCase);
    FlyleafAlbums? albums;
    public FlyleafQueuePanel()
    {
        InitializeComponent(); Items.ItemsSource = rows;
        CreateAutoHideBox();
        SearchBox.TextChanged += Search_TextChanged;
        Loaded += (_, _) => { Attach(); InitializeOpacitySliders(); };
        Unloaded += (_, _) => { Detach(); FlyleafPanelOverlay.Save(); };
    }
    void Attach()
    {
        Detach(); observedContext = Context;
        if (observedContext != null) observedContext.PropertyChanged += ContextChanged;
        SetQueue();
    }
    void Detach()
    {
        if (observedContext != null) observedContext.PropertyChanged -= ContextChanged;
        observedContext = null;
        if (Items.ContextMenu.IsOpen) Items.ContextMenu.IsOpen = false;
        if (queue != null) queue.PropertyChanged -= QueueChanged;
        queue = null; DataContext = null;
    }
    void ContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(queue, observedContext?.MediaElement?.Queue)) SetQueue();
    }
    void SetQueue()
    {
        if (queue != null) queue.PropertyChanged -= QueueChanged;
        queue = observedContext?.MediaElement?.Queue;
        if (queue != null) queue.PropertyChanged += QueueChanged;
        albums = observedContext?.MediaElement?.Albums;
        AlbumTabs.ItemsSource = albums?.Albums;
        UpdateAlbumButtons();
        DataContext = queue; RefreshRows();
    }
    void QueueChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FlyleafQueue.Revision) or nameof(FlyleafQueue.TotalItems)) RefreshRows();
    }
    void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = SearchBox.Text.Trim();
        if (searchText == text) return;
        searchText = text;
        dragSource = null; deferredSelection = false;
        Items.Tag = IsSearching;
        RefreshRows();
        if (!IsSearching) ScheduleCurrentScroll(true);
    }

    void ClearSearch_Click(object sender, RoutedEventArgs e) { SearchBox.Clear(); SearchBox.Focus(); }
    // Su: 상위 폴더를 재생목록으로
    void ParentFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Context?.MediaElement is { HasPlaylistActionHandler: true } view)
            view.RequestPlaylistAction(new FlyleafPlaylistActionEventArgs(FlyleafPlaylistAction.ParentFolder));
    }


    void RefreshRows()
    {
        SortQueueButton.IsEnabled = queue?.Sources.Count >= 2;
        var desired = new List<object>();
        int matches = 0;
        if (queue != null && !IsSearching) BuildFolderRows(desired);
        else if (queue != null)
            foreach (var source in queue.Sources)
            {
                source.SetDepth(0);
                if (FlyleafQueueSearch.Matches(source, searchText))
                {
                    desired.Add(source); desired.AddRange(source.Children);
                    matches += Math.Max(1, source.Children.Count);
                }
                else
                {
                    // Keep the parent as context, even when only its children match.
                    var children = source.Children.Where(child => FlyleafQueueSearch.Matches(child, searchText)).ToArray();
                    if (children.Length == 0) continue;
                    desired.Add(source); desired.AddRange(children); matches += children.Length;
                }
            }
        SearchCount.Text = IsSearching ? $"{matches}개 일치" : "";
        NoSearchResults.Visibility = IsSearching && matches == 0 ? Visibility.Visible : Visibility.Collapsed;
        var selection = Items.SelectedItems.Cast<object>().ToArray();
        var desiredSet = desired.ToHashSet();
        for (int i = rows.Count - 1; i >= 0; i--) if (!desiredSet.Contains(rows[i])) rows.RemoveAt(i);
        var retained = rows.ToHashSet();
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < rows.Count && ReferenceEquals(rows[i], desired[i])) continue;
            var existing = retained.Contains(desired[i]) ? rows.IndexOf(desired[i]) : -1;
            if (existing >= 0) rows.Move(existing, i); else rows.Insert(i, desired[i]);
        }
        foreach (var item in selection) if (rows.Contains(item) && !Items.SelectedItems.Contains(item)) Items.SelectedItems.Add(item);
        collapsed.RemoveWhere(source => queue?.Sources.Contains(source) != true);
        UpdateSelection();
    }
    void UpdateSelection() => RemoveSelection.IsEnabled = SelectedSources(Items.SelectedItems.Cast<object>()).Length > 0;

    // 선택한 항목 + 선택한 폴더 안의 항목
    static FlyleafQueueSource[] SelectedSources(IEnumerable<object> selection) => selection
        .SelectMany(item => item switch
        {
            FlyleafQueueSource source => [source],
            FlyleafQueueFolder folder => folder.Sources,
            _ => Enumerable.Empty<FlyleafQueueSource>()
        }).Distinct().ToArray();

    #region Su플레이어 폴더 보기 (탐색기처럼 폴더를 폴더로 표시)
    sealed class FolderNode(string path, string name, int depth, bool isVirtual)
    {
        public string Path = path, Name = name;
        public int Depth = depth;
        public bool Virtual = isVirtual;
        public readonly List<object> Items = [];
        public int Count;
    }

    static string? LocalDirectory(string input)
    {
        try
        {
            if (input.Contains("://", StringComparison.Ordinal) || !System.IO.Path.IsPathFullyQualified(input)) return null;
            var dir = System.IO.Path.GetDirectoryName(input.TrimEnd('\\', '/'));
            return string.IsNullOrEmpty(dir) ? null : dir.TrimEnd('\\', '/');
        }
        catch { return null; }
    }

    static string? ParentDirectory(string dir)
    {
        try { var parent = System.IO.Path.GetDirectoryName(dir); return string.IsNullOrEmpty(parent) ? null : parent.TrimEnd('\\', '/'); }
        catch { return null; }
    }

    static string FolderName(string dir)
    {
        var name = System.IO.Path.GetFileName(dir);
        return string.IsNullOrEmpty(name) ? dir : name;
    }

    void BuildFolderRows(List<object> desired)
    {
        var sources = queue!.Sources;
        var directoryOf = new Dictionary<FlyleafQueueSource, string?>();
        var dirSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            var dir = LocalDirectory(source.Input);
            directoryOf[source] = dir;
            if (dir != null) dirSet.Add(dir);
        }

        // 다른 폴더의 하위가 아닌 폴더 = 최상위 폴더 줄.
        var rootCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string RootOf(string dir)
        {
            if (rootCache.TryGetValue(dir, out var cached)) return cached;
            var root = dir;
            for (var parent = ParentDirectory(dir); parent != null; parent = ParentDirectory(parent))
                if (dirSet.Contains(parent)) root = parent;
            return rootCache[dir] = root;
        }
        // 폴더가 하나뿐이어도 폴더 줄을 보여 주고 그 아래에 파일을 들여써서 보여 줍니다 (탐색기처럼).
        const bool singleRoot = false;

        var nodes = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        var top = new List<object>();
        FolderNode GetNode(string path, string root)
        {
            if (nodes.TryGetValue(path, out var existing)) return existing;
            FolderNode node;
            if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            {
                node = new FolderNode(path, FolderName(path), singleRoot ? -1 : 0, singleRoot);
                top.Add(node);
            }
            else
            {
                var parent = GetNode(ParentDirectory(path) ?? root, root);
                node = new FolderNode(path, FolderName(path), parent.Depth + 1, false);
                parent.Items.Add(node);
            }
            return nodes[path] = node;
        }

        foreach (var source in sources)
        {
            var dir = directoryOf[source];
            if (dir == null) { top.Add(source); continue; }
            GetNode(dir, RootOf(dir)).Items.Add(source);
        }

        int CountFiles(FolderNode node)
        {
            node.Count = node.Items.Sum(item => item is FolderNode child ? CountFiles(child) : 1);
            return node.Count;
        }
        foreach (var node in top.OfType<FolderNode>()) CountFiles(node);

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Emit(object item, int depth)
        {
            if (item is FlyleafQueueSource source)
            {
                source.SetDepth(depth);
                desired.Add(source);
                if (!collapsed.Contains(source)) desired.AddRange(source.Children);
                return;
            }
            var node = (FolderNode)item;
            if (node.Virtual) { foreach (var child in node.Items) Emit(child, 0); return; }
            if (!folderRows.TryGetValue(node.Path, out var row)) folderRows[node.Path] = row = new FlyleafQueueFolder(node.Path, node.Name);
            used.Add(node.Path);
            bool expanded = !collapsedFolders.Contains(node.Path);
            row.Update(node.Depth, node.Count, expanded, CollectSources(node));
            desired.Add(row);
            if (expanded) foreach (var child in node.Items) Emit(child, node.Depth + 1);
        }
        foreach (var item in top) Emit(item, 0);

        foreach (var stale in folderRows.Keys.Where(key => !used.Contains(key)).ToArray()) folderRows.Remove(stale);
        collapsedFolders.RemoveWhere(path => !folderRows.ContainsKey(path));
    }

    static List<FlyleafQueueSource> CollectSources(FolderNode node)
    {
        var list = new List<FlyleafQueueSource>();
        void Walk(FolderNode n) { foreach (var item in n.Items) if (item is FolderNode child) Walk(child); else list.Add((FlyleafQueueSource)item); }
        Walk(node);
        return list;
    }

    void ToggleFolder(FlyleafQueueFolder folder, bool? expand = null)
    {
        bool target = expand ?? !folder.IsExpanded;
        if (target) collapsedFolders.Remove(folder.FullPath); else collapsedFolders.Add(folder.FullPath);
        RefreshRows();
    }
    #endregion

    #region Su플레이어 투명도 막대 2개 (제목 옆: 배경 / 버튼)
    FrameworkElement? headerTools;
    Slider? backgroundSlider, controlsSlider;
    bool opacityLoading;

    /// <summary>패널 제목 옆에 들어가는 작은 투명도 막대 두 개</summary>
    internal FrameworkElement HeaderTools => headerTools ??= CreateHeaderTools();

    FrameworkElement CreateHeaderTools()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) };
        backgroundSlider = AddOpacitySlider(panel, "배경", "재생목록 배경 투명도", value => FlyleafPanelOverlay.BackgroundOpacity = value);
        controlsSlider = AddOpacitySlider(panel, "버튼", "버튼·검색창 투명도", value => FlyleafPanelOverlay.ControlsOpacity = value);
        InitializeOpacitySliders();
        return panel;
    }

    // 정렬·섞기 줄 오른쪽에 "자동 숨김" 체크
    void CreateAutoHideBox()
    {
        autoHideBox = new CheckBox
        {
            Content = "자동 숨김", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "켜면 재생목록을 숨겨 두고, 마우스가 재생목록 자리(오른쪽)로 가면 보여 줍니다"
        };
        autoHideBox.SetResourceReference(StyleProperty, "FlyleafME.CheckBoxStyle");
        autoHideBox.Checked += (_, _) => { if (!opacityLoading) { FlyleafPanelOverlay.AutoHide = true; FlyleafPanelOverlay.Save(); } };
        autoHideBox.Unchecked += (_, _) => { if (!opacityLoading) { FlyleafPanelOverlay.AutoHide = false; FlyleafPanelOverlay.Save(); } };
        PlaybackTools.Children.Add(autoHideBox);
        opacityLoading = true; autoHideBox.IsChecked = FlyleafPanelOverlay.AutoHide; opacityLoading = false;
    }

    CheckBox? autoHideBox;

    /// <summary>검색창에 입력 중인지 (자동 숨김 중에도 그동안은 보여 줌)</summary>
    internal bool IsSearchFocused => SearchBox.IsKeyboardFocusWithin || Items.ContextMenu?.IsOpen == true;

    Slider AddOpacitySlider(Panel host, string label, string description, Action<double> apply)
    {
        var text = new TextBlock { Text = label, FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(host.Children.Count == 0 ? 0 : 8, 0, 4, 0) };
        text.SetResourceReference(TextBlock.ForegroundProperty, "FlyleafME.SecondaryTextBrush");
        var slider = new Slider
        {
            Width = 44, Height = 20, Minimum = 0, Maximum = 100, SmallChange = 5, LargeChange = 10,
            IsSnapToTickEnabled = true, TickFrequency = 5, VerticalAlignment = VerticalAlignment.Center
        };
        slider.SetResourceReference(StyleProperty, "FlyleafME.PlaybackVolumeStyle");
        System.Windows.Automation.AutomationProperties.SetName(slider, description);
        slider.ValueChanged += (_, e) =>
        {
            slider.ToolTip = $"{description}: {e.NewValue:0}% (왼쪽 = 투명)";
            if (!opacityLoading) apply(e.NewValue / 100);
        };
        slider.PreviewMouseLeftButtonUp += (_, _) => FlyleafPanelOverlay.Save();
        host.Children.Add(text); host.Children.Add(slider);
        return slider;
    }

    void InitializeOpacitySliders()
    {
        if (backgroundSlider == null || controlsSlider == null) return;
        opacityLoading = true;
        backgroundSlider.Value = Math.Round(FlyleafPanelOverlay.BackgroundOpacity * 100);
        controlsSlider.Value = Math.Round(FlyleafPanelOverlay.ControlsOpacity * 100);
        if (autoHideBox != null) autoHideBox.IsChecked = FlyleafPanelOverlay.AutoHide;
        opacityLoading = false;
    }
    #endregion

    #region Su플레이어 앨범 (팟플레이어식 재생목록 탭)
    void AddAlbum_Click(object sender, RoutedEventArgs e) => AddAlbum();

    // + : 폴더를 고르면 그 폴더 이름으로 앨범을 만들고 폴더 안의 파일을 담습니다.
    void AddAlbum()
    {
        if (albums == null || Context?.MediaElement is not { } view) return;
        string folder;
        using (FlyleafPopupActivity.Hold(Context.Player))
        {
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = "앨범으로 추가할 폴더 선택" };
            if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
            folder = picker.FolderName;
        }
        var name = System.IO.Path.GetFileName(folder.TrimEnd('\\', '/'));
        albums.Add(string.IsNullOrWhiteSpace(name) ? folder : name);
        UpdateAlbumButtons();
        SearchBox.Clear();
        if (view.HasPlaylistActionHandler)
            // 앱의 폴더 가져오기(하위 폴더 포함 여부·정렬 선택)를 그대로 사용
            view.RequestPlaylistAction(new FlyleafPlaylistActionEventArgs(FlyleafPlaylistAction.AddInputs, [folder]) { FileDropTarget = this });
        else
            foreach (var file in System.IO.Directory.EnumerateFiles(folder).Order(StringComparer.CurrentCultureIgnoreCase)) try { queue?.Add(file); } catch (ArgumentException) { }
        view.ShowOSD($"앨범 '{albums.Selected.Name}' 추가함");
    }

    void DeleteAlbum_Click(object sender, RoutedEventArgs e)
    {
        if (albums?.Selected is not { IsLive: false } album) return;
        if (MessageBox.Show(Window.GetWindow(this), $"'{album.Name}' 앨범을 삭제할까요?\n앨범에 담긴 목록만 지워지고 파일은 그대로 남습니다.",
                "앨범 삭제", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        albums.Delete(album);
        UpdateAlbumButtons();
    }

    void UpdateAlbumButtons() => DeleteAlbumButton.IsEnabled = albums?.Selected is { IsLive: false };

    void AlbumTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: FlyleafAlbum album } tab || albums == null) return;
        albums.Select(album);
        tab.IsChecked = album.IsSelected;
        UpdateAlbumButtons();
        SearchBox.Clear();
    }

    void AlbumTab_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FlyleafAlbum album } tab || albums == null || Context?.MediaElement is not { } view) return;
        e.Handled = true;
        var menu = CreateToolbarMenu(tab);
        FlyleafMenuItems.Add(menu, "이 앨범 열기", album.IsSelected ? null : () => { albums.Select(album); UpdateAlbumButtons(); });
        if (!album.IsLive)
        {
            FlyleafMenuItems.Add(menu, "이름 바꾸기…", () =>
            {
                var name = view.PromptForText("앨범 이름 바꾸기", "앨범 이름", "바꾸기", album.Name);
                if (name != null) albums.Rename(album, name);
            });
            FlyleafMenuItems.Add(menu, "앨범 삭제", () =>
            {
                if (MessageBox.Show(Window.GetWindow(this), $"'{album.Name}' 앨범을 삭제할까요?\n앨범에 담긴 목록도 함께 지워집니다 (파일은 지워지지 않음).",
                        "앨범 삭제", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                { albums.Delete(album); UpdateAlbumButtons(); }
            });
        }
        FlyleafMenuItems.Separator(menu);
        FlyleafMenuItems.Add(menu, "폴더로 새 앨범…", AddAlbum);
        OpenToolbarMenu(menu);
    }
    #endregion
    void Items_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelection();
    void Expand_Click(object sender, RoutedEventArgs e)
    {
        if (!IsSearching && sender is Button { Tag: FlyleafQueueSource source })
        {
            if (!collapsed.Add(source)) collapsed.Remove(source);
            ((Button)sender).Content = collapsed.Contains(source) ? "›" : "⌄";
            RefreshRows(); e.Handled = true;
        }
    }
    void PlayItem(object? item)
    {
        if (item is FlyleafQueueSource source) queue?.Open(source);
        else if (item is FlyleafQueueChild child) queue?.Open(child.Source, child);
        else if (item is FlyleafQueueFolder { Sources.Length: > 0 } folder) queue?.Open(folder.Sources[0]); // 폴더 = 첫 파일부터
        else return;
        Context?.MediaElement?.FocusPlayback(); // Su: 재생을 시작하면 단축키가 바로 먹도록 영상 쪽으로 포커스
    }
    static T? Ancestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element != null) { if (element is T match) return match; element = VisualTreeHelper.GetParent(element); }
        return null;
    }
    void Remove_Click(object sender, RoutedEventArgs e) => DeleteFiles(SelectedSources(Items.SelectedItems.Cast<object>()), confirm: true);

    // 우클릭 메뉴는 바로 휴지통으로 보낸다. 주소 등 파일이 아닌 항목은 목록에서만 뺀다.
    bool deletingFiles;
    async void DeleteFiles(FlyleafQueueSource[] sources, bool confirm)
    {
        if (deletingFiles || queue == null || sources.Length == 0) return;
        var target = queue;
        var files = sources.Where(source => FlyleafFileDelete.IsLocalFile(source.Input)).Select(source => source.Input).ToArray();
        deletingFiles = true;
        try
        {
            if (confirm)
            {
                string list = string.Join("\n", files.Take(8).Select(System.IO.Path.GetFileName));
                if (files.Length > 8) list += $"\n… 외 {files.Length - 8}개";
                string message = files.Length == 0
                    ? $"선택한 {sources.Length}개는 내 컴퓨터의 파일이 아니라서 목록에서만 뺍니다. 계속할까요?"
                    : $"선택한 파일 {files.Length}개를 삭제할까요? (휴지통으로 이동)\n\n{list}" +
                      (sources.Length > files.Length ? $"\n\n파일이 아닌 {sources.Length - files.Length}개는 목록에서만 뺍니다." : "");
                using var hold = FlyleafPopupActivity.Hold(Context?.Player);
                if (MessageBox.Show(Window.GetWindow(this), message, "파일 삭제", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes) != MessageBoxResult.Yes) return;
            }

            target.Remove(sources); // 보던 파일이면 다음 항목으로 넘어가서 파일을 놓게 함
            var failed = new List<string>();
            foreach (var file in files)
                if (await FlyleafFileDelete.SendToRecycleBinWithSubtitlesAsync(file) is { } error) failed.Add($"{System.IO.Path.GetFileName(file)}: {error}");

            if (failed.Count == 0) Context?.MediaElement?.ShowOSD(files.Length == 0 ? $"목록에서 {sources.Length}개 뺌" : $"휴지통으로 {files.Length}개 삭제함");
            else MessageBox.Show(Window.GetWindow(this), "일부 파일을 삭제하지 못했습니다.\n\n" + string.Join("\n", failed.Take(10)), "파일 삭제", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { deletingFiles = false; }
    }
    void Items_KeyDown(object sender, KeyEventArgs e)
    {
        if (Items.SelectedItem is FlyleafQueueFolder folder && e.Key is Key.Enter or Key.Left or Key.Right && Keyboard.Modifiers == ModifierKeys.None)
        {
            ToggleFolder(folder, e.Key switch { Key.Left => false, Key.Right => true, _ => null });
            e.Handled = true; return;
        }
        if (e.Key == Key.Delete) { Remove_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Enter) { PlayItem(Items.SelectedItem); e.Handled = true; }
    }
    void Items_MouseDown(object sender, MouseButtonEventArgs e)
    {
        dragSource = null; deferredSelection = false;
        if (e.OriginalSource is not DependencyObject original || Ancestor<ButtonBase>(original) != null) return;
        var row = Ancestor<ListBoxItem>(original);
        if (row?.DataContext is FlyleafQueueFolder folder)
        {
            // 폴더 줄: 화살표 쪽 클릭이나 더블클릭으로 펼치기/접기
            bool onChevron = e.GetPosition(row).X <= folder.Indent.Left + 26;
            if (e.ClickCount == 2 || onChevron)
            {
                Items.SelectedItem = folder; ToggleFolder(folder); e.Handled = true;
            }
            return;
        }
        if (row != null && e.ClickCount == 2)
        {
            Items.SelectedItem = row.DataContext;
            PlayItem(row.DataContext); e.Handled = true; return;
        }
        dragSource = IsSearching ? null : row?.DataContext as FlyleafQueueSource;
        dragStart = e.GetPosition(Items);
        // Keep an existing multiple selection intact until this is a click rather than a drag.
        if (dragSource != null && row!.IsSelected && Keyboard.Modifiers == ModifierKeys.None)
        {
            deferredSelection = true; e.Handled = true;
            row.Focus();
        }
    }
    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (deferredSelection && dragSource != null) { Items.SelectedItems.Clear(); Items.SelectedItem = dragSource; }
        deferredSelection = false; dragSource = null;
        base.OnPreviewMouseLeftButtonUp(e);
    }
    void Items_MouseMove(object sender, MouseEventArgs e)
    {
        if (IsSearching || dragSource == null || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(Items);
        if (Math.Abs(position.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var moving = Items.SelectedItems.OfType<FlyleafQueueSource>().ToArray();
        if (!moving.Contains(dragSource)) moving = [dragSource];
        dragSource = null; deferredSelection = false;
        DragDrop.DoDragDrop(Items, new DataObject(typeof(FlyleafQueueSource[]), moving), DragDropEffects.Move);
    }
    void Items_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(FlyleafQueueSource[])))
            e.Effects = !IsSearching && e.Data.GetData(typeof(FlyleafQueueSource[])) is FlyleafQueueSource[] moving && moving.All(s => queue?.Sources.Contains(s) == true) ? DragDropEffects.Move : DragDropEffects.None;
        else e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Text) ? DragDropEffects.Copy : DragDropEffects.None;
        if (e.OriginalSource is DependencyObject original && Ancestor<ListBoxItem>(original) is { } row) row.BringIntoView();
        e.Handled = true;
    }
    void Items_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(typeof(FlyleafQueueSource[])) is FlyleafQueueSource[] moving)
        {
            if (IsSearching || queue == null || moving.Any(s => !queue.Sources.Contains(s))) return;
            var row = e.OriginalSource is DependencyObject original ? Ancestor<ListBoxItem>(original) : null;
            var before = row?.DataContext is FlyleafQueueChild child ? child.Source : row?.DataContext as FlyleafQueueSource;
            if (before != null && row != null && e.GetPosition(row).Y > row.ActualHeight / 2)
            {
                var index = queue.Sources.IndexOf(before);
                before = index + 1 < queue.Sources.Count ? queue.Sources[index + 1] : null;
            }
            queue.MoveBefore(moving, before);
        }
        else if (Context?.MediaElement is { } view)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            var inputs = files;
            if (inputs == null && e.Data.GetData(DataFormats.Text) is string input) inputs = [input];
            if (inputs == null) return;
            if (view.HasPlaylistActionHandler)
                view.RequestPlaylistAction(new FlyleafPlaylistActionEventArgs(FlyleafPlaylistAction.AddInputs, inputs)
                { FileDropTarget = files == null ? null : this });
            else foreach (var value in inputs) queue?.Add(value);
        }
    }
    void Sort_Click(object sender, RoutedEventArgs e) => OpenToolbarMenu(CreateSortMenu());

    internal ContextMenu CreateSortMenu()
    {
        var menu = CreateToolbarMenu(SortQueueButton);
        AddSortChoices(menu);
        return menu;
    }

    void AddSortChoices(ItemsControl menu)
    {
        if (queue is not { Sources.Count: >= 2 } target) return;

        FlyleafMenuItems.QueueSort(menu, target, () => ReferenceEquals(queue, target));
    }

    void Shuffle_Click(object sender, RoutedEventArgs e) => ShuffleQueue();

    void ShuffleQueue()
    {
        queue?.ShuffleItems(); Context?.MediaElement?.ShowOSD("재생목록을 무작위로 섞었습니다");
    }
    void Add_Click(object sender, RoutedEventArgs e) => OpenToolbarMenu(CreateAddMenu());
    void Queue_Click(object sender, RoutedEventArgs e) => OpenToolbarMenu(CreateQueueMenu());

    internal ContextMenu CreateAddMenu()
    {
        var menu = CreateToolbarMenu(AddButton);
        AddImportChoices(menu);
        return menu;
    }

    internal ContextMenu CreateQueueMenu()
    {
        var menu = CreateToolbarMenu(QueueButton);
        AddQueueChoices(menu);
        return menu;
    }

    void AddQueueChoices(ItemsControl menu)
    {
        if (Context?.MediaElement is not { } view) return;

        view.AddQueueMenuItems(menu);
    }

    void Items_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var row = e.OriginalSource is DependencyObject element
            ? ItemsControl.ContainerFromElement(Items, element) as ListBoxItem : null;
        PopulateQueueMenu(row?.DataContext ?? (e.CursorLeft < 0 && e.CursorTop < 0 ? Items.SelectedItem : null));
    }

    internal void PopulateQueueMenu(object? rowItem = null)
    {
        var menu = Items.ContextMenu;
        menu.Items.Clear();
        menu.Resources = Context?.MediaElement?.Resources ?? Resources;
        menu.SetResourceReference(StyleProperty, "FlyleafME.ThemeContextMenuStyle");

        var target = queue;
        var item = rowItem;
        if (target != null && item != null)
        {
            var selection = Items.SelectedItems.Contains(rowItem)
                ? Items.SelectedItems.Cast<object>() : new[] { item };
            var removable = SelectedSources(selection);

            if (item is FlyleafQueueFolder folder)
            {
                FlyleafMenuItems.Add(menu, folder.IsExpanded ? "폴더 접기" : "폴더 펼치기", () => ToggleFolder(folder));
                FlyleafMenuItems.Add(menu, "폴더 처음부터 재생", target.HasPlayer && folder.Sources.Length > 0 ? () => PlayItem(folder) : null);
                FlyleafMenuItems.Separator(menu);
            }
            else
            FlyleafMenuItems.Add(menu, "재생", target.HasPlayer ? () => PlayItem(item) : null).InputGestureText = "Enter";
            // Su: 목록에서 빼는 게 아니라 실제 파일(데이터)을 휴지통으로 삭제
            var deleteLabel = removable.Length > 1 ? $"선택 항목 {removable.Length}개 삭제 (휴지통)" : "선택 파일 삭제 (휴지통)";
            FlyleafMenuItems.Add(menu, deleteLabel, removable.Length > 0 ? () => DeleteFiles(removable, confirm: false) : null)
                .InputGestureText = "Delete";
            FlyleafMenuItems.Add(menu, "목록에서만 빼기", removable.Length > 0 ? () => target.Remove(removable) : null);
            if (Context?.MediaElement is { } view && view.IsPanelRegistered("downloads"))
            {
                var targets = selection.SelectMany(row => row switch
                {
                    FlyleafQueueChild child => new[] { FlyleafDownloadTarget.From(child.Source, child) },
                    FlyleafQueueSource source when source.Children.Count != 0 => source.Children.Select(c => FlyleafDownloadTarget.From(source, c)).ToArray(),
                    FlyleafQueueSource source => new[] { FlyleafDownloadTarget.From(source) },
                    _ => Array.Empty<FlyleafDownloadTarget>()
                }).Distinct().ToArray();
                FlyleafMenuItems.Add(menu, "선택 항목 다운로드…", targets.Length == 0 ? null : () =>
                {
                    if (view.ShowPanel("downloads").Editor is FlyleafDownloadsPanel panel) panel.AddDownloads(targets);
                });
            }
            FlyleafMenuItems.Separator(menu);
        }

        if (Context?.MediaElement != null)
        {
            AddImportChoices(FlyleafMenuItems.Group(menu, "추가"));
            AddQueueChoices(FlyleafMenuItems.Group(menu, "재생목록"));
        }

        if (target != null)
        {
            FlyleafMenuItems.Separator(menu);
            if (target.Sources.Count >= 2)
            {
                AddSortChoices(FlyleafMenuItems.Group(menu, "정렬"));
                FlyleafMenuItems.Add(menu, "무작위 섞기", ShuffleQueue);
                FlyleafMenuItems.Separator(menu);
            }
            FlyleafMenuItems.Add(menu, "자동 다음 항목", () => target.AutoAdvance = !target.AutoAdvance, target.AutoAdvance).IsCheckable = true;
            FlyleafMenuItems.Add(menu, "재생목록 반복", () => target.Repeat = !target.Repeat, target.Repeat).IsCheckable = true;
        }
    }

    void AddImportChoices(ItemsControl menu)
    {
        Context?.MediaElement?.AddAppendQueueMenuItems(menu);
    }

    void QueueMenu_Opened(object sender, RoutedEventArgs e) => queueMenuActivity ??= FlyleafPopupActivity.Hold(Context?.Player);

    void QueueMenu_Closed(object sender, RoutedEventArgs e)
    {
        queueMenuActivity?.Dispose();
        queueMenuActivity = null;
    }

    void Toolbar_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ToolbarDivider.Visibility = QueueTools.DesiredSize.Width + PlaybackTools.DesiredSize.Width <= e.NewSize.Width
            ? Visibility.Visible : Visibility.Hidden;

    ContextMenu CreateToolbarMenu(FrameworkElement anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom, Resources = Context?.MediaElement?.Resources ?? Resources };
        menu.SetResourceReference(StyleProperty, "FlyleafME.ThemeContextMenuStyle");
        menu.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "FlyleafME.ThemeMenuItemStyle");
        return menu;
    }

    void OpenToolbarMenu(ContextMenu menu)
    {
        IDisposable? activity = null;
        menu.Opened += (_, _) => activity = FlyleafPopupActivity.Hold(Context?.Player);
        menu.Closed += (_, _) => { activity?.Dispose(); activity = null; };
        menu.IsOpen = true;
    }
}
