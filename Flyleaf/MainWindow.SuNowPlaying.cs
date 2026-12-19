using System.ComponentModel;
using System.IO;
using System.Windows;

using Flyleaf.Controls.WPF;

using Status = FlyleafLib.MediaPlayer.Status;

namespace Flyleaf;

// Su플레이어: 지금 재생 중인 파일 이름과 진행률(%)을 영상 왼쪽 위에 작게 표시.
// 제목줄이 내려와 있을 때는 겹치지 않게 숨기고, 제목줄의 제목 옆에 진행률을 보여 줌.
public partial class MainWindow
{
    void InitializeSuNowPlaying()
    {
        PropertyChangedEventHandler playerChanged = (_, e) =>
        {
            if (e.PropertyName is nameof(Player.CurTime) or nameof(Player.Duration) or nameof(Player.Status) or nameof(Player.CanPlay))
                UpdateSuNowPlaying();
        };
        PropertyChangedEventHandler queueChanged = (_, e) =>
        {
            if (e.PropertyName is nameof(FlyleafQueue.CurrentSource) or nameof(FlyleafQueue.CurrentTitle)) UpdateSuNowPlaying();
        };
        Player.PropertyChanged += playerChanged;
        var queue = MediaElement.Queue;
        queue.PropertyChanged += queueChanged;
        HeaderBar.IsVisibleChanged += (_, _) => UpdateSuNowPlaying();
        Closed += (_, _) => { Player.PropertyChanged -= playerChanged; queue.PropertyChanged -= queueChanged; };
        UpdateSuNowPlaying();
    }

    void UpdateSuNowPlaying()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(UpdateSuNowPlaying); return; }
        if (playlistDisposed || Player.IsDisposed) return;

        string name = Player.CanPlay ? SuNowPlayingName() : "";
        string percent = name.Length > 0 ? SuProgressText(Player.CurTime, Player.Duration, Player.Status == Status.Ended) : "";
        if (SuNowName.Text != name) SuNowName.Text = name;
        if (SuNowPercent.Text != percent) SuNowPercent.Text = SuHeaderPercent.Text = percent;

        var visibility = name.Length > 0 && HeaderBar.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        if (SuNowPlaying.Visibility != visibility) SuNowPlaying.Visibility = visibility;
    }

    string SuNowPlayingName()
    {
        var input = MediaElement.Queue.CurrentSource?.Input ?? Player.Playlist.Url;
        if (FlyleafFileDelete.IsLocalFilePath(input)) return Path.GetFileName(input!);
        return MediaTitle.Text is { Length: > 0 } title ? title : input ?? "";
    }

    /// <summary>진행률. 길이를 모르는 생방송 등은 빈 글자. 100%는 정말 끝났을 때만.</summary>
    internal static string SuProgressText(long position, long duration, bool ended)
        => duration <= 0 ? "" : ended ? "100%" : $"{Math.Clamp((int)(position * 100.0 / duration), 0, 99)}%";
}
