using System.IO;

using Flyleaf.Controls.WPF;
using FlyleafLib;

namespace Flyleaf;

// Su플레이어: 파일 하나를 열면 그 파일이 있는 폴더가 재생목록이 되고,
// Backspace(상위 폴더)를 누르면 한 단계 위 폴더가 재생목록이 됨 (보던 영상은 끊지 않음)
public partial class MainWindow
{
    string? suFolder;

    static bool IsSuLocalMediaFile(string input)
    {
        if (IsPlaylistInput(input) || Utils.ExtensionsSubtitles.Contains(Utils.GetUrlExtention(input))) return false;
        try { return Path.IsPathFullyQualified(input) && File.Exists(input); }
        catch (ArgumentException) { return false; }
    }

    static FolderImportOptions SuFolderOptions(string? file)
    {
        // 음악을 열었으면 음악만, 그 밖에는 영상만 (하위 폴더 포함, 최신순: 폴더 열기와 같은 규칙)
        bool audio = file != null && Utils.ExtensionsAudio.Contains(Utils.GetUrlExtention(file)) && !Utils.ExtensionsVideo.Contains(Utils.GetUrlExtention(file));
        return new(audio ? FolderMediaType.Audio : FolderMediaType.Video, IncludeSubfolders: true, FolderSort.ModifiedNewest);
    }

    static bool IsInsideFolder(string path, string folder)
    {
        var root = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        return (Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    static string SuFolderTitle(string folder)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        return string.IsNullOrEmpty(name) ? folder : name;
    }

    async Task<string[]> ScanSuFolder(string folder, string? file)
    {
        playlistStage = "Scanning folder for media";
        var scans = await FolderQueueImport.ScanAsync([folder], SuFolderOptions(file), playlistLifetime.Token);
        return scans.TryGetValue(folder, out var result) ? result.Paths : [];
    }

    /// <summary>파일을 열면 재생목록은 항상 보이게</summary>
    void ShowSuPlaylist()
    {
        if (playlistDisposed) return;
        MediaElement.SuShowQueuePanel(TimeSpan.FromSeconds(4));
    }

    void MarkSuFolderPlaylist(string folder)
    {
        suFolder = folder;
        playlistPath = null; playlistName = SuFolderTitle(folder);
        savedQueueRevision = MediaElement.Queue.Revision;
        UpdatePlaylistStatus();
    }

    async Task OpenSuFolderOfFile(string file)
    {
        var folder = Path.GetDirectoryName(file);
        if (folder == null) { await OpenQueueInputs([file]); return; }
        if (!await ConfirmPlaylistReplacement() || playlistDisposed) return;

        // 1) 폴더를 읽기 전에 그 파일부터 바로 열기 (예전 영상이 먼저 보이거나 늦게 열리지 않게)
        var scan = ScanSuFolder(folder, file);
        MediaElement.Albums.ReturnToLive(); // Su: 앨범을 덮어쓰지 않게
        var queue = MediaElement.Queue;
        queue.ApplyEntries([new FlyleafQueueEntry { Input = file }]);
        MarkSuFolderPlaylist(folder);
        var first = queue.Sources[0];
        var revision = queue.Revision;
        queue.Open(first, play: Player.Config.Playback.AutoPlay);
        ShowSuPlaylist();

        // 2) 폴더 목록은 뒤에서 읽고, 다 읽히면 재생은 그대로 두고 목록만 폴더 전체로 바꿈 (그동안 다른 파일도 바로 열 수 있게)
        _ = FinishSuFolderAsync(folder, first, revision, scan);
    }

    async Task FinishSuFolderAsync(string folder, FlyleafQueueSource first, long revision, Task<string[]> scan)
    {
        try
        {
            var paths = await scan;
            var queue = MediaElement.Queue;
            await WaitForPlaylistIdleAsync();
            while (!playlistDisposed && queue.IsOpening && queue.Sources.Count == 1 && queue.Sources[0] == first)
                await Task.Delay(50);
            if (playlistDisposed || playlistOperation || suFolder != folder) return;
            // 폴더를 읽는 동안 첫 파일이 휴지통에 들어갔어도 다음 항목을 잃지 않는다.
            bool removed = first.SkippedOnOpen && queue.Sources.Count == 0 && queue.Revision == revision + 1;
            if (!removed && (queue.Sources.Count != 1 || queue.Sources[0] != first)) return;
            int index = Array.FindIndex(paths, path => string.Equals(path, first.Input, StringComparison.OrdinalIgnoreCase));
            if (removed && index >= 0) paths = [.. paths.Take(index), .. paths.Skip(index + 1)];
            if (!removed && index < 0) paths = [first.Input, .. paths];
            if (!first.SkippedOnOpen && paths.Length <= 1) return;
            int next = removed ? Math.Max(0, index) : Math.Max(0, index) + 1;
            queue.ReplaceEntries(paths.Select(path => new FlyleafQueueEntry { Input = path }));
            MarkSuFolderPlaylist(folder);
            if (first.SkippedOnOpen && next < queue.Sources.Count)
                queue.Open(queue.Sources[next], play: Player.Config.Playback.AutoPlay);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { }
    }

    async void GoToParentFolder()
    {
        if (playlistDisposed) return;
        await RunPlaylistOperation(GoToParentFolderCore);
    }

    async Task GoToParentFolderCore()
    {
        {
            var current = MediaElement.Queue.CurrentSource?.Input ?? Player.Playlist.Url;
            var currentFile = current != null && IsSuLocalMediaFile(current) ? current : null;
            // 지금 목록이 폴더 목록이고 보던 파일이 그 안에 있으면 그 폴더 기준, 아니면 보던 파일의 폴더 기준
            var fileFolder = currentFile != null ? Path.GetDirectoryName(currentFile) : null;
            var baseFolder = suFolder != null && (fileFolder == null || IsInsideFolder(fileFolder, suFolder)) ? suFolder : fileFolder;
            if (baseFolder == null) { MediaElement.ShowOSD("상위 폴더를 알 수 없습니다 (로컬 파일을 열어 주세요)"); return; }
            var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(baseFolder))?.FullName;
            if (parent == null) { MediaElement.ShowOSD("더 위 폴더가 없습니다"); return; }
            if (!await ConfirmPlaylistReplacement() || playlistDisposed) return;

            MediaElement.ShowOSD($"상위 폴더 읽는 중: {SuFolderTitle(parent)}");
            var paths = await ScanSuFolder(parent, currentFile);
            if (playlistDisposed) return;
            if (paths.Length == 0) { MediaElement.ShowOSD($"상위 폴더에 미디어가 없습니다: {SuFolderTitle(parent)}"); return; }

            MediaElement.Albums.ReturnToLive();
            // 보던 영상은 멈추지 않고 목록만 바꿈 (새 목록에 있으면 그 항목이 현재 항목으로 이어짐)
            MediaElement.Queue.ReplaceEntries(paths.Select(path => new FlyleafQueueEntry { Input = path }));
            MarkSuFolderPlaylist(parent);
            MediaElement.ShowOSD($"상위 폴더: {SuFolderTitle(parent)} · {paths.Length:N0}개");
        }
    }
}
