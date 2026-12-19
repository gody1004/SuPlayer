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
        bool canDelete = FlyleafFileDelete.IsLocalFile(MediaElement.Queue.CurrentSource?.Input ?? player.Playlist.Url);
        var delete = Item("", "데이터 지우기 (휴지통)", canDelete ? DeleteCurrentFile : null, gesture: "Del");
        delete.SetResourceReference(ForegroundProperty, "FlyleafME.ErrorBrush");
        menu.Items.Add(delete);
        AddSendToFolderItems(menu, canDelete);
        menu.Items.Add(Divider());

        // ── 오디오 출력 ──
        menu.Items.Add(Caption("", "오디오 출력"));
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
                menu.Items.Add(Item(icon, label, () => Task.Run(() => { try { player.Audio.Device = target; } catch { } }),
                    selected: current?.Id == endpoint.Id, indent: true));
            }
        }
        else menu.Items.Add(Item("", "출력 장치를 찾을 수 없음", null, indent: true));

        menu.Items.Add(Divider());

        // ── 자막 ──
        menu.Items.Add(Caption("", "자막"));
        bool canPlay = player.CanPlay;
        menu.Items.Add(Item("", "자막 사용", canPlay ? () => player.Subtitles.Toggle() : null, selected: player.Subtitles.Enabled, indent: true));
        menu.Items.Add(Item("", "자막 불러오기…", player.Video.IsOpened ? LoadSubtitleFile : null, indent: true));
        var ai = Item("", AiMenuLabel(), ToggleAiSubtitles, selected: Settings.AiSubtitles, indent: true);
        ai.ToolTip = "일본어 영상의 말소리를 AI(anime-whisper)가 받아쓰고, 내 컴퓨터의 번역 AI가 한국어로 옮겨 자막으로 띄워요. 인터넷 없이 돌고, 켜 두면 다음 영상에도 적용돼요.";
        menu.Items.Add(ai);

        menu.Items.Add(Divider());

        // ── 자동 끄기 (멈춘 채 아무것도 안 하면) ──
        int autoClose = Settings.AutoCloseMinutes;
        var auto = Item("", $"자동 끄기: {AutoCloseLabel(autoClose)}", () => { });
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

    // 작은 회색 제목 줄 (누를 수 없음)
    MenuItem Caption(string glyph, string text)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-2, 2, 0, 0) };
        var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "FlyleafME.AccentIconBrush");
        var label = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "FlyleafME.SecondaryTextBrush");
        header.Children.Add(icon); header.Children.Add(label);
        var item = new MenuItem { Header = header, IsHitTestVisible = false, Focusable = false };
        item.SetResourceReference(StyleProperty, "FlyleafME.ThemeMenuItemStyle");
        return item;
    }

    MenuItem Item(string glyph, string text, Action? action, bool selected = false, bool indent = false, string? gesture = null)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(indent ? 16 : 0, 0, 0, 0) };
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
