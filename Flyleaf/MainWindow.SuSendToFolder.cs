using System.IO;
using System.Windows;
using System.Windows.Controls;

using Microsoft.Win32;

using Flyleaf.Controls.WPF;

namespace Flyleaf;

// Su플레이어: 오른쪽 클릭 → 지정해 둔 폴더로 보던 파일을 옮김 (휴지통 삭제처럼 다음 항목으로 넘기고 옮김)
public partial class MainWindow
{
    bool sendingFile;

    /// <summary>'데이터 지우기' 바로 아래에 들어가는 메뉴: 지정한 폴더마다 한 줄 + 폴더 지정</summary>
    void AddSendToFolderItems(ContextMenu menu, bool canSend)
    {
        var folders = Settings.SendFolders;
        foreach (var folder in folders)
        {
            var target = folder;
            var send = Item("\uE8DE", $"폴더로 보내기: {SuFolderTitle(target)}", canSend ? () => SendCurrentFileTo(target) : null);
            send.ToolTip = target;
            menu.Items.Add(send);
        }
        if (folders.Count == 0)
        {
            menu.Items.Add(Item("\uE8DE", "폴더로 보내기… (폴더 지정)", AddSendFolder));
            return;
        }

        var setup = Item("\uE713", "보낼 폴더 지정", () => { });
        setup.Items.Add(Item("\uE8F4", "폴더 추가…", AddSendFolder));
        foreach (var folder in folders)
        {
            var target = folder;
            var remove = Item("\uE711", $"목록에서 빼기: {SuFolderTitle(target)}", () => RemoveSendFolder(target));
            remove.ToolTip = $"{target}\n메뉴에서만 빠지고 폴더와 파일은 그대로 있어요";
            setup.Items.Add(remove);
        }
        menu.Items.Add(setup);
    }

    void AddSendFolder()
    {
        var dialog = new OpenFolderDialog { Title = "영상을 보낼 폴더 지정" };
        if (Settings.SendFolders.LastOrDefault() is { } last && Directory.Exists(last)) dialog.InitialDirectory = last;
        using var hold = FlyleafPopupActivity.Hold(Player);
        if (dialog.ShowDialog(this) != true) return;
        var folder = dialog.FolderName;
        if (!Settings.SendFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            Settings.SendFolders.Add(folder);
            SaveSuSettings();
        }
        MediaElement.ShowOSD($"보낼 폴더로 지정함: {SuFolderTitle(folder)}");
    }

    void RemoveSendFolder(string folder)
    {
        Settings.SendFolders.Remove(folder);
        SaveSuSettings();
        MediaElement.ShowOSD($"보낼 폴더에서 뺌: {SuFolderTitle(folder)}");
    }

    async void SendCurrentFileTo(string folder)
    {
        if (deletingFile || sendingFile || playlistDisposed) { if (sendingFile) MediaElement.ShowOSD("앞의 파일을 아직 보내는 중입니다"); return; }
        var queue = MediaElement.Queue;
        var source = queue.CurrentSource;
        var path = source?.Input ?? Player.Playlist.Url;
        if (!FlyleafFileDelete.IsLocalFile(path)) { MediaElement.ShowOSD("보낼 수 있는 로컬 파일이 아닙니다"); return; }

        var name = Path.GetFileName(path!);
        if (!Directory.Exists(folder)) { MediaElement.ShowOSD($"폴더를 찾을 수 없습니다: {folder}"); return; }
        if (SuFileMove.IsIn(path!, folder)) { MediaElement.ShowOSD($"이미 그 폴더에 있습니다: {name}"); return; }

        sendingFile = true;
        try
        {
            // 파일을 열고 있으면 옮길 수 없으므로 먼저 목록에서 빼서 다음 항목으로 넘기거나 재생을 멈춤
            if (source != null && queue.Sources.Contains(source)) queue.Remove(source);
            else Player.Stop();

            MediaElement.ShowOSD($"보내는 중: {name}");
            var error = await SuFileMove.MoveAsync(path!, folder);
            if (playlistDisposed) return;
            if (error == null) MediaElement.ShowOSD($"{SuFolderTitle(folder)} 폴더로 보냄: {name}");
            else MessageBox.Show(this, $"파일을 보내지 못했습니다. 원래 파일은 그대로 있습니다.\n\n{name}\n→ {folder}\n\n{error}", "폴더로 보내기", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { sendingFile = false; }
    }
}

/// <summary>파일을 다른 폴더로 옮김. 같은 이름이 있으면 덮어쓰지 않고 "(2)"를 붙이고, 다른 드라이브면 다 복사된 뒤에만 원본을 지움.</summary>
internal static class SuFileMove
{
    public static bool IsIn(string path, string folder)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ""),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase);

    /// <summary>성공하면 null, 실패하면 오류 문구. 재생기가 파일을 놓을 때까지 잠깐씩 기다리며 다시 해 봄.</summary>
    public static Task<string?> MoveAsync(string path, string folder, int attempts = 25) => Task.Run(async () =>
    {
        string? error = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            try { Move(path, folder); return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
                // 파일이 잠긴 경우(공유 위반)만 기다렸다 다시. 디스크 부족 등은 바로 알림
                if ((ex.HResult & 0xFFFF) is not (32 or 33 or 5)) return error;
            }
            await Task.Delay(200);
        }
        return error;
    });

    static void Move(string path, string folder)
    {
        bool sameVolume = string.Equals(Path.GetPathRoot(Path.GetFullPath(path)), Path.GetPathRoot(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase);
        if (sameVolume) { File.Move(path, FreeName(path, folder)); return; }

        // 복사 전에 원본을 지울 수 있는지(아무도 안 쓰는지) 먼저 확인
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        var partial = Path.Combine(folder, $"{Guid.NewGuid():N}.supart");
        string target;
        try
        {
            File.Copy(path, partial);
            if (new FileInfo(partial).Length != new FileInfo(path).Length) throw new IOException("복사한 파일의 크기가 원본과 다릅니다");
            target = FreeName(path, folder);
            File.Move(partial, target);
        }
        catch { TryDelete(partial); throw; }
        try { File.Delete(path); }
        catch { TryDelete(target); throw; } // 원본을 못 지우면 두 벌이 되지 않게 되돌림
    }

    static string FreeName(string path, string folder)
    {
        string name = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
        var target = Path.Combine(folder, name + extension);
        for (int i = 2; File.Exists(target) || Directory.Exists(target); i++) target = Path.Combine(folder, $"{name} ({i}){extension}");
        return target;
    }

    static void TryDelete(string path) { try { File.Delete(path); } catch { } }
}
