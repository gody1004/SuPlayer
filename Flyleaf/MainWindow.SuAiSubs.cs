using System.IO;
using System.Windows.Threading;

using Flyleaf.SuAi;

namespace Flyleaf;

// Su플레이어: AI 한글 자막. anime-whisper 로 일본어 소리를 받아쓰고, 내 컴퓨터의 번역 AI(Qwen3)로 한국어로 옮겨 자막 자리에 띄운다.
//  - 오른쪽 클릭 메뉴 '자막 → AI 한글 자막' 로 켜고 끔. 켜 두면 다음 영상에도 계속 적용.
//  - 보는 위치부터 앞쪽으로 만들어 가고(재생보다 훨씬 빠름), 다 만들면 캐시에 남겨서 다시 볼 때 바로 나옴.
public partial class MainWindow
{
    AiSubtitleSession? aiSession;
    DispatcherTimer? aiTimer;
    DateTime aiLastStatus;
    string? aiLastWhy;

    void InitializeSuAiSubs()
    {
        aiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        aiTimer.Tick += (_, _) => AiTick();
        aiTimer.Start();
        Closed += (_, _) => { aiTimer?.Stop(); StopAiSession(); };
    }

    string? AiInput()
    {
        var input = MediaElement.Queue.CurrentSource?.Input ?? Player.Playlist.Url;
        return !string.IsNullOrWhiteSpace(input) && File.Exists(input) ? input : null;
    }

    void AiTick()
    {
        if (!Settings.AiSubtitles || !Player.CanPlay || AiInput() is not { } input)
        {
            var why = $"대기: 켬={Settings.AiSubtitles} 재생가능={Player.CanPlay} 입력={MediaElement.Queue.CurrentSource?.Input ?? Player.Playlist.Url}";
            if (why != aiLastWhy) { aiLastWhy = why; AiSubtitleSession.Log(why); }
            if (!Settings.AiSubtitles) StopAiSession();
            MediaElement.ExtraSubtitleText = null;
            return;
        }
        if (aiSession?.Input != input)
        {
            StopAiSession();
            aiLastWhy = null;
            AiSubtitleSession.Log($"영상 시작: {input} ({TimeSpan.FromTicks(Player.Duration):hh\\:mm\\:ss})");
            aiSession = new AiSubtitleSession(input, TimeSpan.FromTicks(Player.Duration));
            aiSession.Status += AiStatus;
        }
        var t = TimeSpan.FromTicks(Player.CurTime);
        aiSession.EnsureWorking(t);
        var text = aiSession.TextAt(t) ?? "";
        if (text != aiLastShown)
        {
            aiLastShown = text;
            if (text.Length > 0) AiSubtitleSession.Log($"표시 {t:hh\\:mm\\:ss}: {text}");
        }
        MediaElement.ExtraSubtitleText = text;
    }

    string aiLastShown = "";

    void AiStatus(string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            // 내려받기 진행률은 너무 자주 오니 1초에 한 번만
            bool progress = message.Contains("받는 중");
            if (progress && DateTime.UtcNow - aiLastStatus < TimeSpan.FromSeconds(1)) return;
            aiLastStatus = DateTime.UtcNow;
            MediaElement.ShowOSD(message);
        });
    }

    void StopAiSession()
    {
        if (aiSession == null) return;
        aiSession.Status -= AiStatus;
        aiSession.Dispose();
        aiSession = null;
    }

    void ToggleAiSubtitles()
    {
        Settings.AiSubtitles = !Settings.AiSubtitles;
        SaveSuSettings();
        if (!Settings.AiSubtitles) { StopAiSession(); MediaElement.ExtraSubtitleText = null; }
        MediaElement.ShowOSD(Settings.AiSubtitles ? "AI 한글 자막 켬 (일본어 영상)" : "AI 자막 끔");
    }

    /// <summary>메뉴에 보여 줄 AI 자막 상태</summary>
    string AiMenuLabel()
    {
        const string name = "AI 한글 자막 (일본어 영상)";
        if (!Settings.AiSubtitles || aiSession == null) return name;
        int all = aiSession.CueCount, done = aiSession.TranslatedCount;
        if (aiSession.Done && done >= all) return name + " · 다 만듦";
        return $"{name} · 받아쓰기 {aiSession.Progress:P0} · 번역 {done}/{all}";
    }
}
