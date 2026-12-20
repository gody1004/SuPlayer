using System.IO;
using System.Windows.Threading;

using Flyleaf.Controls.WPF;
using Flyleaf.SuAi;

namespace Flyleaf;

// Su플레이어: AI 한글 자막. anime-whisper 로 일본어 소리를 받아쓰고, 내 컴퓨터의 번역 AI(Qwen3)로 한국어로 옮겨 자막 자리에 띄운다.
//  - 오른쪽 클릭 메뉴 '자막 → AI 한글 자막' 로 켜고 끔. 켜 두면 다음 영상에도 계속 적용.
//  - 보는 위치부터 앞쪽으로 만들어 가고(재생보다 훨씬 빠름), 창을 닫아도 트레이에서 끝까지 만듦(받아쓰기를 먼저 다 하고 번역).
//  - 이 영상을 보는 중이 아닐 때 다른 프로그램에서 영상(유튜브 등)이 재생되면, 모델을 내리고 쉬었다가 이어서 만듦.
//  - 다 만들면 영상 옆에 같은 이름의 .srt 로 저장하고, 다음부터는 그 파일로 엶. 다른 영상을 열면 앞 영상은 그만두고 새 영상을 시작.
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
        FlyleafFileDelete.Deleting += BlockAiFor;
        // 영상을 (다시) 열 때마다 자막을 새로 정함
        Player.OpenCompleted += (_, e) => { if (!e.IsSubtitles) Dispatcher.BeginInvoke(() => { aiInput = null; aiBlocked = null; }); };
        Closed += (_, _) => { aiTimer?.Stop(); FlyleafFileDelete.Deleting -= BlockAiFor; StopAiSession(); };
    }

    string? AiInput()
    {
        var input = MediaElement.Queue.CurrentSource?.Input ?? Player.Playlist.Url;
        return !string.IsNullOrWhiteSpace(input) && File.Exists(input) ? input : null;
    }

    string? aiInput;    // 자막을 어떻게 할지 정한 영상
    bool aiUsesSrt;     // 그 영상 옆에 .srt 가 있어서 그걸로 보는 중
    string? aiBlocked;  // 옮기거나 지우는 중이라 자막을 만들면 안 되는 영상

    /// <summary>옮기거나 지울 영상: 자막을 만들던 중이면 그만두고, 다시 시작하지도 않음</summary>
    void BlockAiFor(string path)
    {
        aiBlocked = path;
        if (string.Equals(aiSession?.Input, path, StringComparison.OrdinalIgnoreCase)) StopAiSession();
    }

    void AiTick()
    {
        var input = AiInput();
        // 다른 영상으로 넘어갔으면 앞 영상 자막은 바로 그만둠
        if (aiSession != null && aiSession.Input != input) StopAiSession();
        if (!Player.CanPlay || input == null)
        {
            var why = $"대기: 켬={Settings.AiSubtitles} 재생가능={Player.CanPlay} 입력={MediaElement.Queue.CurrentSource?.Input ?? Player.Playlist.Url}";
            if (why != aiLastWhy) { aiLastWhy = why; AiSubtitleSession.Log(why); }
            MediaElement.ExtraSubtitleText = null;
            return;
        }
        if (aiInput != input)
        {
            aiInput = input;
            aiUsesSrt = false;
            // 만들던 중이면(같은 영상을 다시 연 것) 그대로 계속. 아니면 영상 옆의 .srt 가 있는지부터 봄
            if (aiSession == null && FlyleafSubtitleFiles.Find(input).FirstOrDefault() is { } srt)
            {
                aiUsesSrt = true;
                AiSubtitleSession.Log($"SRT로 열기: {srt}");
                Player.OpenAsync(srt, forceSubtitles: true);
            }
        }
        if (aiSession == null)
        {
            if (!Settings.AiSubtitles || aiUsesSrt || string.Equals(aiBlocked, input, StringComparison.OrdinalIgnoreCase)) { MediaElement.ExtraSubtitleText = null; return; }
            aiLastWhy = null;
            AiSubtitleSession.Log($"영상 시작: {input} ({TimeSpan.FromTicks(Player.Duration):hh\\:mm\\:ss})");
            aiSession = new AiSubtitleSession(input, TimeSpan.FromTicks(Player.Duration));
            aiSession.Status += AiStatus;
        }
        var t = TimeSpan.FromTicks(Player.CurTime);
        aiSession.Background = suHiddenToTray; // 트레이에 있으면 보는 위치와 상관없이 끝까지 만듦
        aiSession.Watching = Player.IsPlaying && !suHiddenToTray; // 보는 중이 아니면, 다른 영상이 재생되는 동안 쉼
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
        MediaElement.ShowOSD(Settings.AiSubtitles ? aiUsesSrt ? "AI 한글 자막 켬 (이 영상은 옆의 SRT로 보는 중)" : "AI 한글 자막 켬 (일본어 영상)" : "AI 자막 끔");
    }

    /// <summary>메뉴에 보여 줄 AI 자막 상태</summary>
    string AiMenuLabel()
    {
        const string name = "AI 한글 자막 (일본어 영상)";
        if (aiUsesSrt) return name + " · SRT로 보는 중";
        if (!Settings.AiSubtitles || aiSession == null) return name;
        int all = aiSession.CueCount, done = aiSession.TranslatedCount;
        if (aiSession.Done && done >= all) return name + " · 다 만듦";
        if (aiSession.Paused) return $"{name} · 다른 영상 재생 중이라 쉼 · 받아쓰기 {aiSession.Progress:P0} · 번역 {done}/{all}";
        return $"{name} · 받아쓰기 {aiSession.Progress:P0} · 번역 {done}/{all}";
    }
}
