using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Flyleaf.Controls.WPF;
using Microsoft.Win32;
using FlyleafLib;
using FlyleafLib.MediaPlayer;

namespace Flyleaf;

public partial class MainWindow
{
    static readonly HttpClient playlistHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    readonly CancellationTokenSource playlistLifetime = new();
    string? playlistPath;
    string playlistName = "새 재생목록";
    long savedQueueRevision;
    bool playlistOperation, playlistDisposed, allowPlaylistClose, closeAfterPlaylistOperation;
    bool playlistClosePromptQueued;
    string playlistStage = "Starting playlist operation";
    bool PlaylistDirty => savedQueueRevision != MediaElement.Queue.Revision;
    // Su: 앨범 탭에서 보던 목록은 앨범에 자동 저장되므로 묻지 않음
    bool ShouldConfirmPlaylistChanges => PlaylistDirty && App.Instance.Config.ConfirmUnsavedQueueChanges && MediaElement.Albums.Selected.IsLive &&
        (playlistPath != null || MediaElement.Queue.TotalItems > 1);
    TaskCompletionSource? playlistIdle;

    static readonly FlyleafShortcutGesture NewWindowShortcut = new(Key.N, Ctrl: true, IsKeyUp: true);
    static readonly FlyleafShortcutGesture CloseWindowShortcut = new(Key.W, Ctrl: true, IsKeyUp: true);
    static readonly FlyleafShortcutGesture PlaylistShortcut = new(Key.F6, IsKeyUp: true); // Su: 팟플레이어처럼 F6 = 재생목록
    static readonly FlyleafShortcutGesture DeleteFileShortcut = new(Key.Delete, IsKeyUp: true); // Su: 보던 파일 삭제
    static readonly FlyleafShortcutGesture ParentFolderShortcut = new(Key.Back, IsKeyUp: true); // Su: 상위 폴더를 재생목록으로

    void OpenNewPlayerWindow()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!playlistDisposed) App.Instance.OpenWindow(this);
        }));
    }

    void ClosePlayerWindow()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!playlistDisposed) Close();
        }));
    }

    void InitializePlaylistCommands()
    {
        MediaElement.PlaylistActionRequested += PlaylistActionRequested;
        MediaElement.SupportsFolderImport = true;
        MediaElement.Queue.PropertyChanged += QueueDocumentChanged;
        Closing += PlaylistClosing;
        var bindings = Player.Config.Playback.KeyBindings.Keys;
        EnsureWindowShortcut("app.newWindow", NewWindowShortcut);
        EnsureWindowShortcut("app.closeWindow", CloseWindowShortcut);
        EnsureWindowShortcut("app.playlist", PlaylistShortcut);
        EnsureWindowShortcut("app.deleteFile", DeleteFileShortcut);
        // Su: Backspace는 원래 역재생이었지만 상위 폴더 이동으로 씀 (처음 한 번만 바꾸고, 그 뒤 사용자가 바꾼 키는 그대로 둠)
        if (!bindings.Any(binding => GetApplicationActionId(binding) == "app.parentFolder"))
            bindings.RemoveAll(binding => binding.Action == KeyBindingAction.ToggleReversePlayback && binding.Key == Key.Back && !binding.Ctrl && !binding.Shift && !binding.Alt);
        EnsureWindowShortcut("app.parentFolder", ParentFolderShortcut);
        foreach (var binding in bindings)
        {
            var actionId = GetApplicationActionId(binding);
            if (actionId == null) continue;
            binding.Action = KeyBindingAction.Custom;
            binding.ActionName = actionId;
            Action command = actionId switch
            {
                "app.open" => MediaElement.OpenFile,
                "app.paste" => PasteMediaInput,
                "app.newWindow" => OpenNewPlayerWindow,
                "app.closeWindow" => ClosePlayerWindow,
                "app.playlist" => () => MediaElement.TogglePanel("queue"),
                "app.deleteFile" => DeleteCurrentFile,
                "app.parentFolder" => GoToParentFolder,
                _ => throw new InvalidOperationException($"Unknown application action '{actionId}'.")
            };
            binding.SetAction(command, binding.IsKeyUp);
        }
        savedQueueRevision = MediaElement.Queue.Revision; MediaElement.PlaylistActionsAvailable = true; UpdatePlaylistStatus();

        void EnsureWindowShortcut(string action, FlyleafShortcutGesture gesture)
        {
            if (bindings.Any(binding => GetApplicationActionId(binding) == action)) return;
            bool occupied = bindings.Any(binding => binding.Key == gesture.Key && binding.Ctrl == gesture.Ctrl &&
                binding.Shift == gesture.Shift && binding.Alt == gesture.Alt);
            bindings.Add(new()
            {
                Action = KeyBindingAction.Custom, ActionName = action,
                Key = occupied ? Key.None : gesture.Key,
                Ctrl = !occupied && gesture.Ctrl, Shift = !occupied && gesture.Shift, Alt = !occupied && gesture.Alt,
                IsKeyUp = gesture.IsKeyUp
            });
        }
    }
    static string? GetApplicationActionId(FlyleafLib.MediaPlayer.KeyBinding binding) => binding.Action switch
    {
        KeyBindingAction.OpenFromFileDialog => "app.open",
        KeyBindingAction.OpenFromClipboard => "app.paste",
        KeyBindingAction.Custom when binding.ActionName is "app.open" or "app.paste" or "app.newWindow" or "app.closeWindow" or "app.playlist" or "app.deleteFile" or "app.parentFolder" => binding.ActionName,
        _ => null
    };

    void PasteMediaInput()
    {
        MediaElement.PasteInput();
    }

    void DisposePlaylistCommands()
    {
        playlistDisposed = true; playlistLifetime.Cancel();
        MediaElement.PlaylistActionRequested -= PlaylistActionRequested;
        MediaElement.Queue.PropertyChanged -= QueueDocumentChanged;
        Closing -= PlaylistClosing;
    }
    void QueueDocumentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FlyleafQueue.Revision)) UpdatePlaylistStatus();
        if (e.PropertyName == nameof(FlyleafQueue.IsAutoAdvancing)) UpdateHeaderVisibility();
    }
    void UpdatePlaylistStatus()
    {
        if (!playlistDisposed) MediaElement.PlaylistStatus = playlistName + (PlaylistDirty ? " *" : "") + (playlistOperation ? " — 작업 중…" : "");
    }
    static Uri PlaylistUri(string input) => Uri.TryCreate(input, UriKind.Absolute, out var uri) ? uri : new Uri(Path.GetFullPath(input));
    static string PlaylistExtension(string input)
    {
        try { return Path.GetExtension(PlaylistUri(input).AbsolutePath).ToLowerInvariant(); }
        catch (UriFormatException) { return ""; }
    }
    static bool IsPlaylistInput(string input)
    {
        if (input.StartsWith("fmt://", StringComparison.Ordinal) || input.StartsWith("device://", StringComparison.Ordinal) || input.StartsWith("bluray:", StringComparison.Ordinal)) return false;
        var extension = PlaylistExtension(input);
        // Remote M3U8 inputs belong to the normal media opening pipeline.
        return FlyleafPlaylistSerializer.IsSupportedExtension(extension) && (extension != ".m3u8" || PlaylistUri(input).IsFile);
    }
    async Task RunPlaylistOperation(Func<Task> operation)
    {
        if (playlistOperation || playlistDisposed) return;
        playlistOperation = true; MediaElement.PlaylistActionsAvailable = false;
        playlistStage = "Starting playlist operation";
        UpdatePlaylistStatus();
        using var activity = FlyleafPopupActivity.Hold(Player);
        try { await operation(); }
        catch (OperationCanceledException) when (playlistLifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RecordPlaylistError(ex);
            // Let pending player reset notifications finish before displaying the operation error.
            if (!playlistDisposed)
                await Dispatcher.InvokeAsync(() => { if (!playlistDisposed) MediaElement.ShowError(ex.Message); }, System.Windows.Threading.DispatcherPriority.Background);
        }
        finally
        {
            playlistOperation = false;
            playlistIdle?.TrySetResult();
            playlistIdle = null;
            if (!playlistDisposed) MediaElement.PlaylistActionsAvailable = true;
            UpdatePlaylistStatus();
            if (closeAfterPlaylistOperation) { closeAfterPlaylistOperation = false; _ = Dispatcher.BeginInvoke(new Action(() => { if (!playlistDisposed) Close(); })); }
        }
    }
    async Task WaitForPlaylistIdleAsync()
    {
        while (playlistOperation && !playlistDisposed)
            await (playlistIdle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    internal async Task OpenLaunchInputsAsync(string[] inputs)
    {
        suLaunchInput = inputs.Length > 0; // Su: 파일을 열며 켰으면 '이어 보기'로 예전 영상을 먼저 열지 않음
        await WaitForPlaylistIdleAsync();
        if (playlistDisposed) return;
        if (inputs.Length == 1 && Utils.ExtensionsSubtitles.Contains(Utils.GetUrlExtention(inputs[0])))
        {
            if (Player.Video.IsOpened) MediaElement.OpenInput(inputs[0]);
            else MessageBox.Show(this, "자막을 추가하려면 먼저 영상을 여세요.", "자막", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var media = GetQueueMediaFiles(inputs);
        if (media is [var one]) ArmResume(one); // Su: 지난번에 보던 파일을 다시 열면 보던 위치부터
        if (media is [var single] && IsSuLocalMediaFile(single)) await RunPlaylistOperation(() => OpenSuFolderOfFile(single)); // Su: 그 폴더가 재생목록
        else if (media.Length > 0) await RunPlaylistOperation(() => OpenQueueInputs(media));
    }

    internal async Task<bool> CloseFromTrayAsync()
    {
        await WaitForPlaylistIdleAsync();
        if (playlistDisposed) return true;
        if (playlistClosePromptQueued) return false;

        await RunPlaylistOperation(async () => { allowPlaylistClose = await ConfirmPlaylistReplacement(); });
        if (allowPlaylistClose && !playlistDisposed) { AllowRealClose(); Close(); } // Su: 트레이 '종료'·'모든 창 닫기'는 정말 닫음
        if (!playlistDisposed) allowPlaylistClose = false;
        return playlistDisposed;
    }

    async void PlaylistActionRequested(object? sender, FlyleafPlaylistActionEventArgs e)
    {
        await RunPlaylistOperation(async () =>
        {
            bool append = e.Action is FlyleafPlaylistAction.Add or FlyleafPlaylistAction.AddFolder or FlyleafPlaylistAction.AddUrl;
            switch (e.Action)
            {
                case FlyleafPlaylistAction.ParentFolder: // Su
                    await GoToParentFolderCore();
                    break;
                case FlyleafPlaylistAction.New:
                    if (!await ConfirmPlaylistReplacement()) return;
                    MediaElement.Albums.ReturnToLive(); MediaElement.Queue.Clear(); playlistPath = null; playlistName = "새 재생목록";
                    savedQueueRevision = MediaElement.Queue.Revision;
                    break;
                case FlyleafPlaylistAction.Open:
                case FlyleafPlaylistAction.Add:
                    var dialog = new OpenFileDialog { Title = append ? "파일 추가" : "파일 열기", Filter = "지원하는 모든 입력|*.*", Multiselect = true };
                    if (dialog.ShowDialog(this) == true)
                    {
                        var inputs = GetQueueMediaFiles(dialog.FileNames);
                        if (inputs.Length > 0)
                        {
                            if (append) await AddQueueInputs(inputs);
                            else await OpenQueueInputs(inputs);
                        }
                    }
                    break;
                case FlyleafPlaylistAction.OpenFolder:
                case FlyleafPlaylistAction.AddFolder:
                    await ImportQueueFolders(append);
                    break;
                case FlyleafPlaylistAction.OpenUrl:
                case FlyleafPlaylistAction.AddUrl:
                    var input = MediaElement.PromptForInput(append ? "주소 추가" : "주소 열기", "미디어 또는 재생목록 주소", append ? "추가" : "열기");
                    if (!string.IsNullOrWhiteSpace(input) && !Utils.ExtensionsSubtitles.Contains(Utils.GetUrlExtention(input)))
                    {
                        if (append) await AddQueueInputs([input]);
                        else await OpenQueueInputs([input]);
                    }
                    break;
                case FlyleafPlaylistAction.OpenInputs:
                    var pasted = GetQueueMediaFiles(e.Inputs);
                    if (pasted.Length > 0) await OpenQueueInputs(pasted);
                    break;
                case FlyleafPlaylistAction.AddInputs:
                    if (e.FileDropTarget is { } target)
                    {
                        var folders = e.Inputs.Where(Directory.Exists).ToArray();
                        if (folders.Length > 0)
                        {
                            // Return from the Explorer drop before opening a modal dialog.
                            await System.Windows.Threading.Dispatcher.Yield();
                            if (!playlistDisposed) await ImportQueueFolders(append: true, folders, e.Inputs, Window.GetWindow(target));
                            break;
                        }
                    }
                    await AddQueueInputs(e.Inputs);
                    break;
                case FlyleafPlaylistAction.Save: await SavePlaylist(false); break;
                case FlyleafPlaylistAction.SaveAs: await SavePlaylist(true); break;
                case FlyleafPlaylistAction.Export: await ExportPlaylist(); break;
            }
        });
    }
    async Task LoadPlaylist(string input, bool append)
    {
        if (!append)
        {
            if (!await ConfirmPlaylistReplacement() || playlistDisposed) return;
            MediaElement.Albums.ReturnToLive(); MediaElement.Queue.Clear(); playlistPath = null; playlistName = "재생목록";
            savedQueueRevision = MediaElement.Queue.Revision;
            UpdatePlaylistStatus();
        }

        playlistStage = "Reading playlist document";
        var location = PlaylistUri(input); var baseUri = location;
        string text;
        if (location.IsFile) text = await PlaylistDocumentFiles.ReadTextAsync(location.LocalPath, playlistLifetime.Token);
        else
        {
            if (location.Scheme is not ("http" or "https")) throw new FormatException("재생목록 문서는 로컬 파일이나 HTTP/HTTPS 주소에서만 불러올 수 있습니다.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(playlistLifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var response = await playlistHttp.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType == "text/html") throw new FormatException("주소가 재생목록이 아닌 웹 페이지를 반환했습니다.");
                if (response.Content.Headers.ContentLength > PlaylistDocumentFiles.MaximumDocumentBytes) throw PlaylistDocumentFiles.TooLarge();
                Encoding? declaredEncoding = null;
                var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
                if (!string.IsNullOrWhiteSpace(charset))
                {
                    try { declaredEncoding = CodePagesEncodingProvider.Instance.GetEncoding(charset) ?? Encoding.GetEncoding(charset); }
                    catch (ArgumentException ex) { throw new FormatException("지원하지 않는 재생목록 텍스트 인코딩입니다: " + charset, ex); }
                }
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                text = await PlaylistDocumentFiles.ReadTextAsync(stream, deadline.Token, declaredEncoding);
                baseUri = response.RequestMessage?.RequestUri ?? location;
            }
            catch (OperationCanceledException) when (!playlistLifetime.IsCancellationRequested)
            { throw new TimeoutException("재생목록 다운로드가 30초를 넘었습니다."); }
        }
        if (playlistDisposed) return;
        playlistStage = "Parsing playlist document";
        var extension = Path.GetExtension(baseUri.AbsolutePath).ToLowerInvariant();
        if (!FlyleafPlaylistSerializer.IsSupportedExtension(extension)) extension = PlaylistExtension(input);
        if (!FlyleafPlaylistSerializer.IsSupportedExtension(extension))
        {
            var start = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (start.StartsWith('<')) throw new FormatException("이 문서는 재생목록이 아니라 웹 페이지로 보입니다.");
            extension = start.StartsWith('{') ? FlyleafPlaylistSerializer.NativeExtension : start.StartsWith("[playlist]", StringComparison.OrdinalIgnoreCase) ? ".pls" : ".m3u";
        }
        var hls = extension is ".m3u" or ".m3u8" && FlyleafPlaylistSerializer.IsHls(text);
        var document = hls ? new FlyleafPlaylistDocument { Entries = [new() { Input = input }] }
            : FlyleafPlaylistSerializer.Read(text, extension, baseUri);
        if (playlistDisposed) return;
        playlistStage = append ? "Appending playlist entries" : "Replacing queue entries";
        MediaElement.Queue.ApplyEntries(document.Entries.Select(entry => new FlyleafQueueEntry { Input = entry.Input, Title = entry.Title, UserAgent = entry.UserAgent, Referrer = entry.Referrer }), append);
        if (!append)
        {
            playlistName = extension == FlyleafPlaylistSerializer.NativeExtension && !string.IsNullOrWhiteSpace(document.Title)
                ? document.Title : Path.GetFileNameWithoutExtension(location.AbsolutePath);
            if (string.IsNullOrWhiteSpace(playlistName)) playlistName = "가져온 재생목록";
            playlistPath = extension == FlyleafPlaylistSerializer.NativeExtension && location.IsFile ? location.LocalPath : null;
            savedQueueRevision = MediaElement.Queue.Revision;
        }
        if (!append && MediaElement.Queue.Sources.FirstOrDefault() is { } first)
            MediaElement.Queue.Open(first, play: Player.Config.Playback.AutoPlay);
    }
    FlyleafPlaylistDocument CapturePlaylist(string title) => new()
    {
        Title = title,
        Entries = MediaElement.Queue.CaptureEntries().Select(entry => new FlyleafPlaylistEntry
        { Input = entry.Input, Title = entry.Title, UserAgent = entry.UserAgent, Referrer = entry.Referrer }).ToList()
    };
    async Task ImportQueueFolders(bool append, string[]? folders = null, IReadOnlyList<string>? droppedInputs = null, Window? owner = null)
    {
        if (folders == null)
        {
            playlistStage = "Choosing a folder";
            var picker = new OpenFolderDialog { Title = append ? "재생목록에 폴더 추가" : "폴더 열기" };
            if (picker.ShowDialog(this) != true) return;
            folders = [picker.FolderName];
        }

        playlistStage = "Opening folders";
        var folderInputs = folders.Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(folder => folder, FlyleafDiscInput.FromFolder, StringComparer.OrdinalIgnoreCase);
        var mediaFolders = folderInputs.Where(entry => entry.Value == null).Select(entry => entry.Key).ToArray();
        Dictionary<string, FolderImportResult> scans = [];
        if (mediaFolders.Length > 0)
        {
            // Su: 묻는 창 없이 영상만, 하위 폴더 포함, 수정한 날짜 최신순으로 바로 추가
            if (playlistDisposed) return;
            var options = new FolderImportOptions(FolderMediaType.Video, IncludeSubfolders: true, FolderSort.ModifiedNewest);

            playlistStage = "Scanning folders for media";
            scans = await FolderQueueImport.ScanAsync(mediaFolders, options, playlistLifetime.Token);
        }
        if (playlistDisposed) return;

        // Keep each folder's sorted results together, in the order of the dropped inputs.
        var expanded = new List<string>();
        bool hasPlaylistFile = false;
        foreach (var input in droppedInputs ?? folders)
        {
            if (folderInputs.TryGetValue(input, out var disc))
            {
                if (disc != null) expanded.Add(disc);
                else expanded.AddRange(scans[input].Paths);
            }
            else if (!Utils.ExtensionsSubtitles.Contains(Utils.GetUrlExtention(input)))
            {
                expanded.Add(input);
                hasPlaylistFile |= IsPlaylistInput(input);
            }
        }
        var paths = expanded.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // Explicitly dropped playlists still expand through the normal playlist loader.
        if (hasPlaylistFile)
        {
            if (append) await AddQueueInputs(paths);
            else await OpenQueueInputs(paths);
            return;
        }
        if (paths.Length > 0)
        {
            if (!append && !await ConfirmPlaylistReplacement()) return;
            if (playlistDisposed) return;
            bool wasEmpty = MediaElement.Queue.Sources.Count == 0;
            if (!append) MediaElement.Albums.ReturnToLive(); // Su: 앨범을 덮어쓰지 않게
            MediaElement.Queue.ApplyEntries(paths.Select(path => new FlyleafQueueEntry { Input = path }), append);
            if (append) PlayFirstAddedQueueItem(wasEmpty);
            else
            {
                playlistPath = null; playlistName = "재생목록";
                savedQueueRevision = MediaElement.Queue.Revision;
                UpdatePlaylistStatus();
                if (MediaElement.Queue.Sources.FirstOrDefault() is { } first)
                    MediaElement.Queue.Open(first, play: Player.Config.Playback.AutoPlay);
            }
        }

        if (mediaFolders.Length == 0) return;
        string message = paths.Length == 0 ? "일치하는 미디어가 없습니다" : append ? $"재생목록에 {paths.Length:N0}개 추가함" : $"{paths.Length:N0}개 항목 열림";
        if (paths.Length > 0 && scans.Values.Any(scan => scan.UsedNameFallback))
            message += " · 탐색기 표시 순서를 알 수 없는 곳은 Windows 이름순으로 정렬함";
        int skipped = scans.Values.Sum(scan => scan.SkippedFolders);
        if (skipped > 0) message += $" · 건너뛴 폴더: {skipped:N0}개";
        MediaElement.ShowOSD(message);
    }

    async Task AddQueueInputs(IEnumerable<string> inputs)
    {
        bool wasEmpty = MediaElement.Queue.Sources.Count == 0;
        var items = inputs.Select(input => FlyleafDiscInput.FromFolder(input) ?? input).ToArray();
        if (wasEmpty && !PlaylistDirty && playlistPath == null && items.Length == 1 && IsPlaylistInput(items[0]))
        {
            await LoadPlaylist(items[0], false);
            return;
        }
        await AppendQueueInputs(items);
        PlayFirstAddedQueueItem(wasEmpty);
    }

    void PlayFirstAddedQueueItem(bool wasEmpty)
    {
        // Su: 이미 영상이 재생 중이면(앨범에 폴더를 담을 때 등) 끊지 않음
        if (!wasEmpty || playlistDisposed || !Player.Config.Playback.AutoPlay || Player.IsPlaying) return;

        var queue = MediaElement.Queue;
        if (queue.Sources.FirstOrDefault() is { } first && queue.CurrentItemNumber == 0)
            queue.Open(first);
    }

    async Task AppendQueueInputs(IEnumerable<string> inputs)
    {
        foreach (var input in inputs)
        {
            if (playlistDisposed) return;
            if (IsPlaylistInput(input)) await LoadPlaylist(input, true);
            else if (!Utils.ExtensionsSubtitles.Contains(Utils.GetUrlExtention(input))) MediaElement.Queue.Add(input);
        }
    }
    async Task OpenQueueInputs(IReadOnlyList<string> inputs)
    {
        inputs = inputs.Select(input => FlyleafDiscInput.FromFolder(input) ?? input).ToArray();
        if (inputs.Count == 1 && IsPlaylistInput(inputs[0])) { await LoadPlaylist(inputs[0], false); return; }
        if (!await ConfirmPlaylistReplacement() || playlistDisposed) return;
        MediaElement.Albums.ReturnToLive(); MediaElement.Queue.Clear(); playlistPath = null; playlistName = "재생목록";
        savedQueueRevision = MediaElement.Queue.Revision;
        await AppendQueueInputs(inputs);
        if (playlistDisposed) return;
        savedQueueRevision = MediaElement.Queue.Revision;
        UpdatePlaylistStatus();
        if (MediaElement.Queue.Sources.FirstOrDefault() is { } first)
            MediaElement.Queue.Open(first, play: Player.Config.Playback.AutoPlay);
        ShowSuPlaylist(); // Su: 파일을 열면 재생목록은 항상 보이게
    }
    async Task<bool> SavePlaylist(bool saveAs)
    {
        var path = saveAs ? null : playlistPath;
        if (path == null)
        {
            playlistStage = "Choosing playlist save path";
            var dialog = new SaveFileDialog { Title = "Su플레이어 재생목록 저장", Filter = "Su플레이어 재생목록|*.fpls", DefaultExt = FlyleafPlaylistSerializer.NativeExtension, FileName = Utils.GetValidFileName(playlistName) };
            if (dialog.ShowDialog(this) != true) return false;
            path = dialog.FileName;
        }
        var name = Path.GetFileNameWithoutExtension(path);
        playlistStage = "Serializing native playlist";
        if (!string.Equals(Path.GetExtension(path), FlyleafPlaylistSerializer.NativeExtension, StringComparison.OrdinalIgnoreCase)) throw new FormatException("Su플레이어 재생목록은 .fpls 확장자로 저장하세요.");
        var document = CapturePlaylist(name); var revision = MediaElement.Queue.Revision;
        await WritePlaylistFile(path, FlyleafPlaylistSerializer.Write(document));
        if (playlistDisposed) return false;
        playlistPath = path; playlistName = name; savedQueueRevision = revision; UpdatePlaylistStatus(); return true;
    }
    async Task ExportPlaylist()
    {
        playlistStage = "Choosing playlist export path";
        var dialog = new SaveFileDialog { Title = "M3U 재생목록 내보내기", Filter = "UTF-8 M3U8 재생목록|*.m3u8|M3U 재생목록|*.m3u", DefaultExt = ".m3u8", FileName = Utils.GetValidFileName(playlistName) };
        if (dialog.ShowDialog(this) != true) return;
        playlistStage = "Serializing M3U playlist";
        var text = FlyleafPlaylistSerializer.WriteM3U(CapturePlaylist(playlistName));
        if (Path.GetExtension(dialog.FileName).ToLowerInvariant() is not (".m3u" or ".m3u8")) throw new FormatException(".m3u 또는 .m3u8 파일로 내보내세요.");
        await WritePlaylistFile(dialog.FileName, text);
    }
    async Task WritePlaylistFile(string path, string text)
    {
        playlistStage = "Writing playlist file";
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), playlistLifetime.Token);
            playlistLifetime.Token.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    async Task<bool> ConfirmPlaylistReplacement()
    {
        if (!ShouldConfirmPlaylistChanges) return true;
        playlistStage = "Confirming unsaved playlist changes";
        var decision = MessageBox.Show(this, playlistPath != null ? "현재 재생목록의 변경 사항을 저장할까요?" : "현재 재생목록을 파일로 저장할까요?", "재생목록 변경", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (decision == MessageBoxResult.Cancel) return false;
        if (decision == MessageBoxResult.No) return true;
        return await SavePlaylist(false) && !PlaylistDirty;
    }
    string? RecordPlaylistError(Exception error)
    {
        try
        {
            Directory.CreateDirectory(App.Instance.SettingsDirectory);
            var path = Path.Combine(App.Instance.SettingsDirectory, "Playlist.Errors.log");
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} | {playlistStage}\n{error}\n\n");
            return path;
        }
        catch { return null; } // A diagnostics failure must not hide the original error.
    }
    void PlaylistClosing(object? sender, CancelEventArgs e)
    {
        if (allowPlaylistClose) return;
        if (playlistOperation) { e.Cancel = true; closeAfterPlaylistOperation = true; return; }
        if (!ShouldConfirmPlaylistChanges) return;
        e.Cancel = true;
        if (playlistClosePromptQueued) return;
        playlistClosePromptQueued = true;
        // Even a completed Task can continue inline. Return from Closing before
        // opening dialogs or requesting Close again (including the Discard path).
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (playlistDisposed) return;
                await RunPlaylistOperation(async () => { if (await ConfirmPlaylistReplacement()) allowPlaylistClose = true; });
                if (allowPlaylistClose && !playlistDisposed) Close();
            }
            finally { playlistClosePromptQueued = false; }
        }));
    }
}
