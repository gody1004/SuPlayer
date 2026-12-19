using System.IO;
using System.Windows;

using Flyleaf.Controls.WPF;

namespace Flyleaf;

// Su플레이어: 보던 중 Del → 확인 창(Enter = 삭제) → 다음 항목으로 넘기고 파일을 휴지통으로 삭제
public partial class MainWindow
{
    bool deletingFile;

    async void DeleteCurrentFile()
    {
        if (deletingFile || sendingFile || playlistDisposed) return;
        var queue = MediaElement.Queue;
        var source = queue.CurrentSource;
        var path = source?.Input ?? Player.Playlist.Url;
        if (!FlyleafFileDelete.IsLocalFile(path))
        {
            MediaElement.ShowOSD("지울 수 있는 로컬 파일이 아닙니다");
            return;
        }

        var name = Path.GetFileName(path);
        deletingFile = true;
        try
        {
            var answer = MessageBox.Show(this, $"지금 보던 파일을 삭제할까요? (휴지통으로 이동)\n\n{name}\n{Path.GetDirectoryName(path)}",
                "파일 삭제", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
            if (answer != MessageBoxResult.Yes) return;

            // 파일을 열고 있으면 지울 수 없으므로 먼저 목록에서 빼서 다음 항목으로 넘기거나 재생을 멈춤
            if (source != null && queue.Sources.Contains(source)) queue.Remove(source);
            else Player.Stop();

            var error = await FlyleafFileDelete.SendToRecycleBinWithSubtitlesAsync(path!);
            if (error == null) MediaElement.ShowOSD($"휴지통으로 삭제함: {name}");
            else MessageBox.Show(this, $"파일을 삭제하지 못했습니다.\n\n{name}\n\n{error}", "파일 삭제", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { deletingFile = false; }
    }
}
