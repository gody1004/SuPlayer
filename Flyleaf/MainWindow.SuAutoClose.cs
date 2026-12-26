using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

using FlyleafLib.MediaPlayer;
using Flyleaf.Controls.WPF;

namespace Flyleaf;

// Su플레이어: 일시정지(또는 재생 안 함) 상태로 아무 조작 없이 정한 시간이 지나면 자동으로 끔.
// 끄는 방식은 X 버튼과 같음(트레이로, 다시 열면 그대로). 시간은 오른쪽 클릭 메뉴에서 고름.
public partial class MainWindow
{
    sealed class SuSettings
    {
        public int AutoCloseMinutes { get; set; } = 1; // 0 = 끔
        public bool AiSubtitles { get; set; }          // AI 자막 (일본어) 켜 둠
        public bool AutoRecycleMedia { get; set; }
        public List<string> SendFolders { get; set; } = []; // 오른쪽 클릭 → 폴더로 보내기에 나오는 폴더들
    }

    static readonly int[] AutoCloseChoices = [0, 1, 3, 5, 10, 30, 60];
    static string SuSettingsPath => Path.Combine(App.Instance.SettingsDirectory, "SuPlayer.Settings.json");
    static SuSettings? suSettings;
    static SuSettings Settings => suSettings ??= LoadSuSettings();

    DispatcherTimer? autoCloseTimer;
    DateTime? idleSince;
    bool autoCloseWarned;

    static SuSettings LoadSuSettings()
    {
        try { if (File.Exists(SuSettingsPath)) return JsonSerializer.Deserialize<SuSettings>(File.ReadAllText(SuSettingsPath)) ?? new(); }
        catch { }
        return new();
    }

    static void SaveSuSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SuSettingsPath)!);
            File.WriteAllText(SuSettingsPath, JsonSerializer.Serialize(Settings));
        }
        catch { }
    }

    void InitializeSuAutoClose()
    {
        autoCloseTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        autoCloseTimer.Tick += (_, _) => AutoCloseTick();
        autoCloseTimer.Start();
        // Su플레이어 창들(영상·재생목록·메뉴) 안의 마우스·키보드 입력만 '보는 중'으로 셈
        System.Windows.Input.InputManager.Current.PostProcessInput += AppInputSeen;
        Closed += (_, _) => { autoCloseTimer?.Stop(); System.Windows.Input.InputManager.Current.PostProcessInput -= AppInputSeen; };
    }

    DateTime lastAppInput = DateTime.UtcNow;

    void AppInputSeen(object sender, System.Windows.Input.ProcessInputEventArgs e)
    {
        if (e.StagingItem.Input is System.Windows.Input.MouseButtonEventArgs or System.Windows.Input.MouseWheelEventArgs or System.Windows.Input.KeyEventArgs
            || e.StagingItem.Input.RoutedEvent == System.Windows.Input.Mouse.MouseMoveEvent)
            lastAppInput = DateTime.UtcNow;
    }

    void AutoCloseTick()
    {
        int minutes = Settings.AutoCloseMinutes;
        // 재생 중이거나, 방금(5초 안) Su플레이어 안에서 마우스·키보드를 만졌으면 '보는 중' → 시간 초기화
        bool touching = DateTime.UtcNow - lastAppInput < TimeSpan.FromSeconds(5);
        bool watching = Player.IsPlaying || touching;
        if (minutes <= 0 || suHiddenToTray || !IsVisible || playlistDisposed || watching)
        {
            idleSince = null; autoCloseWarned = false;
            return;
        }

        idleSince ??= DateTime.UtcNow;
        var left = TimeSpan.FromMinutes(minutes) - (DateTime.UtcNow - idleSince.Value);
        if (left <= TimeSpan.Zero)
        {            idleSince = null; autoCloseWarned = false;
            Close(); // OnClosing에서 트레이로 숨김 (보던 위치는 저장됨)
            return;
        }
        if (!autoCloseWarned && left <= TimeSpan.FromSeconds(10))
        {
            autoCloseWarned = true;
            MediaElement.ShowOSD("10초 뒤 자동으로 꺼집니다 (마우스를 움직이면 취소)");
        }
    }

    static string AutoCloseLabel(int minutes) => minutes == 0 ? "끔" : $"{minutes}분";

    void SetAutoClose(int minutes)
    {
        Settings.AutoCloseMinutes = minutes;
        SaveSuSettings();
        idleSince = null; autoCloseWarned = false;
        MediaElement.ShowOSD(minutes == 0 ? "자동 끄기: 끔" : $"자동 끄기: 멈춘 채 {minutes}분 지나면 끔");
    }
}
