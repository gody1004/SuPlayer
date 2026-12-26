using System.IO;
using System.Windows;

using Flyleaf.Controls.WPF;

namespace Flyleaf;

// Del 키는 확인 후, 우클릭 메뉴는 메뉴를 열 때 보던 파일만 바로 휴지통으로 보낸다.
public partial class MainWindow
{
    bool deletingFile;

    void DeleteCurrentFile() => DeleteCurrentFile(menuPath: null);

    async void DeleteCurrentFile(string? menuPath)
    {
        if (deletingFile || sendingFile || playlistDisposed) return;
        var queue = MediaElement.Queue;
        var source = queue.CurrentSource;
        var path = source?.Input ?? Player.Playlist.Url;
        if (menuPath != null && menuPath != path)
        {
            MediaElement.ShowOSD("재생 중인 파일이 바뀌어 삭제하지 않았습니다");
            return;
        }
        if (!FlyleafFileDelete.IsLocalFile(path))
        {
            MediaElement.ShowOSD("지울 수 있는 로컬 파일이 아닙니다");
            return;
        }

        var name = Path.GetFileName(path);
        deletingFile = true;
        try
        {
            if (menuPath == null)
            {
                var answer = MessageBox.Show(this, $"지금 보던 파일을 삭제할까요? (휴지통으로 이동)\n\n{name}\n{Path.GetDirectoryName(path)}",
                    "파일 삭제", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
                if (answer != MessageBoxResult.Yes) return;
            }

            var error = await FlyleafFileDelete.SendToRecycleBinWithSubtitlesAsync(path!);
            if (playlistDisposed) return;
            // 삭제가 실패하면 재생과 목록을 유지한다. 자막만 남은 경우 영상은 이미 지워졌다.
            if (error == null || !File.Exists(path))
            {
                if (source != null) queue.Remove(source);
                else if (queue.CurrentSource == null && Player.Playlist.Url == path) Player.Stop();
            }
            else if (aiBlocked == path) aiBlocked = null;

            if (error == null) MediaElement.ShowOSD($"휴지통으로 삭제함: {name}");
            else MessageBox.Show(this, $"파일을 삭제하지 못했습니다.\n\n{name}\n\n{error}", "파일 삭제", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { deletingFile = false; }
    }
}
