using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;

using FlyleafLib.MediaPlayer;

namespace Flyleaf;

// Su플레이어: 보던 것 그대로 이어 보기
//  - 어떤 방법으로 창을 닫아도(X, Alt+F4, Ctrl+W, 작업 표시줄) 트레이로 숨김. 트레이 메뉴의 '종료'만 정말 끔.
//  - 정말 끌 때(또는 트레이로 숨길 때) 보던 파일과 위치를 저장했다가, 다음에 켜면 첫 번째 앨범을 열고 그 위치부터 이어서 재생.
public partial class MainWindow
{
    sealed class ResumeState
    {
        public string Input { get; set; } = "";
        public long Position { get; set; }
        public long Duration { get; set; }
    }

    bool suAllowClose;
    ResumeState? suPendingResume;
    bool suLaunchInput;

    static string ResumePath => Path.Combine(App.Instance.SettingsDirectory, "SuPlayer.Resume.json");

    /// <summary>트레이의 '모든 창 닫기'·'종료'처럼 정말 닫아야 할 때 먼저 부름</summary>
    internal void AllowRealClose() => suAllowClose = true;

    protected override void OnClosing(CancelEventArgs e)
    {        SaveResume();
        if (!suAllowClose && HideToTray()) { e.Cancel = true; return; } // 닫지 말고 트레이로
        base.OnClosing(e);
        if (e.Cancel) suAllowClose = false;
    }

    void SaveResume()
    {
        try
        {
            var input = MediaElement.Queue.CurrentSource?.Input ?? Player.Playlist.Url;
            if (string.IsNullOrWhiteSpace(input) || !Player.CanPlay) return;
            var state = new ResumeState { Input = input, Position = Player.CurTime, Duration = Player.Duration };
            Directory.CreateDirectory(Path.GetDirectoryName(ResumePath)!);
            File.WriteAllText(ResumePath, JsonSerializer.Serialize(state));
        }
        catch { }
    }

    static ResumeState? LoadResume()
    {
        try { return File.Exists(ResumePath) ? JsonSerializer.Deserialize<ResumeState>(File.ReadAllText(ResumePath)) : null; }
        catch { return null; }
    }

    /// <summary>창이 처음 뜰 때: 첫 번째 앨범을 열고, 지난번에 보던 파일이 있으면 그 위치부터 이어서 재생</summary>
    void StartSuSession()
    {
        var queue = MediaElement.Queue;
        if (suLaunchInput || queue.Sources.Count > 0 || Player.CanPlay) return; // 파일을 열면서 실행한 경우는 그 파일 우선

        var albums = MediaElement.Albums;
        if (albums.Albums.Count > 0) albums.Select(albums.Albums[0]);

        if (LoadResume() is not { } resume || !File.Exists(resume.Input)) return;
        var source = queue.Sources.FirstOrDefault(s => string.Equals(s.Input, resume.Input, StringComparison.OrdinalIgnoreCase));
        ArmResume(resume.Input);
        if (source != null) queue.Open(source);
        else _ = RunPlaylistOperation(() => OpenSuFolderOfFile(resume.Input)); // 앨범에 없는 파일이면 그 폴더째 열고 이어 보기
    }

    /// <summary>input 이 지난번에 보던 파일이면, 열리고 나서 보던 위치로 옮기게 걸어 둠</summary>
    void ArmResume(string input)
    {
        if (LoadResume() is not { } resume || !string.Equals(resume.Input, input, StringComparison.OrdinalIgnoreCase)) return;
        // 끝나기 직전에 껐으면 처음부터
        bool nearEnd = resume.Duration > 0 && resume.Duration - resume.Position < TimeSpan.FromSeconds(15).Ticks;
        if (nearEnd || resume.Position <= 0) return;
        suPendingResume = resume;
        Player.OpenCompleted -= ResumeOpenCompleted;
        Player.OpenCompleted += ResumeOpenCompleted;
    }

    void ResumeOpenCompleted(object? sender, OpenCompletedArgs e)
    {
        if (e.IsSubtitles) return;
        Player.OpenCompleted -= ResumeOpenCompleted;
        var resume = suPendingResume;
        suPendingResume = null;
        if (!e.Success || resume == null || resume.Position <= 0 ||
            !string.Equals(FlyleafLib.Utils.FixFileUrl(resume.Input), e.Url, StringComparison.OrdinalIgnoreCase)) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (Player.CanPlay) Player.SeekAccurate((int)(resume.Position / 10_000));
            MediaElement.ShowOSD($"이어서 재생: {TimeSpan.FromTicks(resume.Position):h\\:mm\\:ss}");
        });
    }
}
