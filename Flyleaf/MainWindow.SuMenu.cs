using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using Microsoft.Win32;

using FlyleafLib;
using Flyleaf.Controls.WPF;

namespace Flyleaf;

// Su플레이어: 오른쪽 클릭 메뉴 — 오디오 출력 장치 · 자막(사용/불러오기) · 데이터 지우기만
public partial class MainWindow
{
    void BuildSuMenu(ContextMenu menu)
    {
        menu.MinWidth = 250;
        var player = Player;

        // ── 데이터 지우기 (맨 위) ──
        var menuPath = MediaElement.Queue.CurrentSource?.Input ?? player.Playlist.Url;
        bool canDelete = FlyleafFileDelete.IsLocalFile(menuPath);
        var delete = Item("", "데이터 지우기 (휴지통)", canDelete ? () => DeleteCurrentFile(menuPath) : null, gesture: "Del");
        delete.SetResourceReference(ForegroundProperty, "FlyleafME.ErrorBrush");
        menu.Items.Add(delete);
        AddSendToFolderItems(menu, canDelete);
        menu.Items.Add(Divider());

        // ── 오디오 출력 ──
        var audio = Submenu("", "오디오 출력");
        if (Engine.Audio is { Failed: false })
        {
            var current = player.Audio.Device;
            foreach (var endpoint in Engine.Audio.Devices)
            {
                bool isDefault = endpoint.Id == "0";
                bool headset = !isDefault && AudioEndpointForm.HeadsetRank(endpoint.Id, endpoint.Name) > 0;
                string icon = isDefault ? "" : headset ? "" : "";
                string label = isDefault ? "Windows 기본 장치" : endpoint.Name;
                var target = endpoint;
                audio.Items.Add(Item(icon, label, () => Task.Run(() => { try { player.Audio.Device = target; } catch { } }),
                    selected: current?.Id == endpoint.Id));
            }
        }
        if (!audio.HasItems) audio.Items.Add(Item("", "출력 장치를 찾을 수 없음", null));
        menu.Items.Add(audio);

        // ── 자막 ──
        var subtitles = Submenu("", "자막");
        bool canPlay = player.CanPlay;
        subtitles.Items.Add(Item("", "자막 사용", canPlay ? () => player.Subtitles.Toggle() : null, selected: player.Subtitles.Enabled));
        subtitles.Items.Add(Item("", "자막 불러오기…", player.Video.IsOpened ? LoadSubtitleFile : null));
        var ai = Item("", AiMenuLabel(), ToggleAiSubtitles, selected: Settings.AiSubtitles);
        ai.ToolTip = "일본어 영상의 말소리를 AI(anime-whisper)가 받아쓰고, 내 컴퓨터의 번역 AI가 한국어로 옮겨 자막으로 띄워요. 인터넷 없이 돌고, 켜 두면 다음 영상에도 적용돼요.";
        subtitles.Items.Add(ai);
        menu.Items.Add(subtitles);

        var cleanup = Item("", "자동 삭제 (1MB 이하·재생 불가)", () =>
        {
            Settings.AutoRecycleMedia = !Settings.AutoRecycleMedia;
            SaveSuSettings();
            foreach (var window in Application.Current.Windows.OfType<MainWindow>())
                window.MediaElement.Queue.AutoRecycleMedia = Settings.AutoRecycleMedia;
            MediaElement.ShowOSD(Settings.AutoRecycleMedia
                ? "열 때 1MB 이하 또는 재생 불가 파일을 휴지통으로 보냅니다" : "파일 자동 정리 끔");
        }, selected: Settings.AutoRecycleMedia);
        cleanup.ToolTip = "열 때 1MB 이하이거나 재생할 수 없는 로컬 영상·음악 파일을 확인 없이 휴지통으로 보내고 다음 항목을 엽니다.";
        menu.Items.Add(cleanup);

        // ── 자동 끄기 (멈춘 채 아무것도 안 하면) ──
        int autoClose = Settings.AutoCloseMinutes;
        var auto = Submenu("", $"자동 끄기: {AutoCloseLabel(autoClose)}");
        auto.ToolTip = "일시정지 상태로 아무 조작이 없으면 이 시간 뒤에 꺼집니다 (트레이로, 다시 열면 그대로)";
        foreach (var minutes in AutoCloseChoices)
        {
            int value = minutes;
            auto.Items.Add(Item(value == 0 ? "" : "", value == 0 ? "끄지 않음" : $"멈춘 채 {value}분 지나면", () => SetAutoClose(value), selected: value == autoClose));
        }
        menu.Items.Add(auto);
    }

    void LoadSubtitleFile()
    {
        var target = Player;
        if (!target.Video.IsOpened) return;
        var dialog = new OpenFileDialog { Title = "자막 불러오기", Filter = "자막 파일|*.srt;*.ass;*.ssa;*.vtt;*.sub;*.idx;*.sup;*.ttml;*.smi|모든 파일|*.*" };
        using var hold = FlyleafPopupActivity.Hold(target);
        if (dialog.ShowDialog(this) != true || target.IsDisposed || !target.Video.IsOpened) return;
        target.OpenAsync(dialog.FileName, forceSubtitles: true);
        MediaElement.ShowOSD($"자막 불러옴: {System.IO.Path.GetFileName(dialog.FileName)}");
    }

    MenuItem Submenu(string glyph, string text)
    {
        var item = Item(glyph, text, null);
        item.IsEnabled = true;
        return item;
    }

    MenuItem Item(string glyph, string text, Action? action, bool selected = false, string? gesture = null)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14, Width = 18, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
        icon.SetResourceReference(TextBlock.ForegroundProperty, selected ? "FlyleafME.AccentIconBrush" : "FlyleafME.SecondaryTextBrush");
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
        if (selected) label.FontWeight = FontWeights.SemiBold;
        header.Children.Add(icon); header.Children.Add(label);
        var item = new MenuItem { Header = header, IsChecked = selected, IsEnabled = action != null, ToolTip = text.Length > 30 ? text : null };
        if (gesture != null) item.InputGestureText = gesture;
        item.SetResourceReference(StyleProperty, "FlyleafME.ThemeMenuItemStyle");
        if (action != null) item.Click += (_, _) => action();
        return item;
    }

    static Separator Divider()
    {
        var separator = new Separator { Margin = new Thickness(0, 4, 0, 4) };
        separator.SetResourceReference(StyleProperty, "FlyleafME.ThemeMenuSeparatorStyle");
        return separator;
    }
}
