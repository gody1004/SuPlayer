using System.ComponentModel;
using System.Runtime.InteropServices;

using FlyleafLib;

namespace Flyleaf;

// Su플레이어: 제목줄 "Su플레이어" 옆에 지금 소리가 나가는 곳이 스피커인지 헤드셋인지 표시
// 소리는 헤드셋이 연결돼 있을 때만 켬: 연결되면 켜고, 빠지면 바로 무음 (스피커로 새어 나가지 않게)
// 그 사이에 직접 켜고 끈 것(M 키, 볼륨)은 헤드셋을 꽂거나 뺄 때까지 그대로 둠
public partial class MainWindow
{
    bool suHeadsetOn;

    void InitializeSuAudioOutput()
    {
        Player.Audio.Mute = true; // 헤드셋이 확인되기 전에는 항상 무음
        if (Engine.Audio == null || Engine.Audio.Failed) { AudioOutputText.Text = ""; return; }
        if (Engine.Audio is INotifyPropertyChanged engineAudio)
            engineAudio.PropertyChanged += (_, _) => Dispatcher.BeginInvoke(ApplySuPreferredOutput);
        // 헤드셋을 꽂거나 빼면(장치 목록이 바뀌면) 다시 고름
        Engine.Audio.Devices.CollectionChanged += (_, e) =>
        {
            // 듣던 헤드셋이 빠지면 스피커로 넘어가기 전에 바로 무음
            if (suHeadsetOn && e.OldItems is { } gone && gone.OfType<AudioEngine.AudioEndpoint>().Any(d => d.Id == Player.Audio.Device?.Id))
            {
                suHeadsetOn = false;
                Player.Audio.Mute = true;
            }
            Dispatcher.BeginInvoke(ApplySuPreferredOutput);
        };
        Player.Audio.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Player.Audio.Device)) Dispatcher.BeginInvoke(UpdateSuAudioOutput); };
        ApplySuPreferredOutput();
    }

    // 기본 출력: 헤드셋(헤드폰)이 연결돼 있으면 헤드셋, 없을 때만 스피커(Windows 기본 장치)
    async void ApplySuPreferredOutput()
    {
        try
        {
            if (Engine.Audio == null || Engine.Audio.Failed) return;
            var devices = Engine.Audio.Devices.ToArray();
            // 블루투스 헤드셋은 '헤드폰'(스테레오, 음질 좋음)과 'Hands-Free'(통화용 모노)로 두 번 잡히므로 헤드폰을 먼저
            var headset = devices.Where(d => d.Id != "0")
                .Select(d => (device: d, rank: AudioEndpointForm.HeadsetRank(d.Id, d.Name)))
                .Where(x => x.rank > 0).OrderBy(x => x.rank).Select(x => x.device).FirstOrDefault();
            bool connected = headset != null && !suHeadsetOn, disconnected = headset == null && suHeadsetOn;
            suHeadsetOn = headset != null;
            if (disconnected) Player.Audio.Mute = true;

            var target = headset ?? Engine.Audio.DefaultDevice;
            if (Player.Audio.Device?.Id != target.Id)
            {
                var player = Player;
                // 장치 전환은 UI 스레드에서 하면 멈출 수 있어 백그라운드에서 (FlyleafLib 권장 방식)
                if (headset != null) MediaElement.ShowOSD($"헤드셋으로 출력: {headset.Name}");
                await Task.Run(async () => { try { await player.Audio.SetDeviceAsync(target); } catch { } });
            }
            // 헤드셋으로 다 바뀐 뒤에 소리를 켬. 그새 다시 빠졌으면 그대로 무음
            if (connected && suHeadsetOn) Player.Audio.Mute = false;
        }
        catch { }
        UpdateSuAudioOutput();
    }

    void UpdateSuAudioOutput()
    {
        try
        {
            if (Engine.Audio == null || Engine.Audio.Failed) { AudioOutputText.Text = ""; return; }
            var device = Player.Audio.Device;
            // "기본 장치"를 쓰는 중이면 Windows의 현재 기본 출력 장치를 봄
            string? id = device == null || device.Id == "0" ? Engine.Audio.CurrentDevice.Id : device.Id;
            string name = device == null || device.Id == "0" ? Engine.Audio.CurrentDevice.Name : device.Name;
            bool headset = AudioEndpointForm.IsHeadset(id, name);
            AudioOutputIcon.Text = headset ? "" : "";
            AudioOutputText.Text = headset ? "헤드셋" : "스피커";
            AudioOutputPanel.ToolTip = $"오디오 출력: {name}";
        }
        catch { AudioOutputText.Text = ""; }
    }

    /// <summary>오디오 출력 장치의 형태(FormFactor)를 Windows에서 읽음. 못 읽으면 이름으로 추측.</summary>
    static class AudioEndpointForm
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr instance);
            int OpenPropertyStore(int access, out IPropertyStore store);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            int GetCount(out int count);
            int GetAt(int index, out PropertyKey key);
            int GetValue(ref PropertyKey key, out PropVariant value);
        }

        [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid fmtid; public int pid; }
        [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVariant { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public uint uintVal; }

        // PKEY_AudioEndpoint_FormFactor
        static readonly Guid FormFactorKey = new("1da5d803-d492-4edd-8c23-e0c0ffee7f0e");
        const int Headphones = 3, Headset = 5, Handset = 6;

        /// <summary>헤드셋 우선순위: 1 = 스테레오 헤드폰, 2 = 헤드셋, 3 = 통화용(Hands-Free), 0 = 헤드셋 아님</summary>
        internal static int HeadsetRank(string? id, string? name)
        {
            bool handsFree = System.Text.RegularExpressions.Regex.IsMatch(name ?? "", "Hands-Free|핸즈프리|머리에 거는 수화기", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return FormFactor(id) switch
            {
                Headphones => handsFree ? 3 : 1,
                Headset or Handset => handsFree ? 3 : 2,
                null when IsHeadset(id, name) => handsFree ? 3 : 2,
                _ => 0
            };
        }

        static uint? FormFactor(string? id)
        {
            try
            {
                if (string.IsNullOrEmpty(id) || id == "0") return null;
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                try
                {
                    if (enumerator.GetDevice(id, out var device) != 0 || device == null) return null;
                    try
                    {
                        if (device.OpenPropertyStore(0, out var store) != 0 || store == null) return null;
                        try
                        {
                            var key = new PropertyKey { fmtid = FormFactorKey, pid = 0 };
                            return store.GetValue(ref key, out var value) == 0 && value.vt == 19 ? value.uintVal : null;
                        }
                        finally { Marshal.ReleaseComObject(store); }
                    }
                    finally { Marshal.ReleaseComObject(device); }
                }
                finally { Marshal.ReleaseComObject(enumerator); }
            }
            catch { return null; }
        }

        internal static bool IsHeadset(string? id, string? name)
        {
            try
            {
                if (!string.IsNullOrEmpty(id) && id != "0")
                {
                    var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                    try
                    {
                        if (enumerator.GetDevice(id, out var device) == 0 && device != null)
                            try
                            {
                                if (device.OpenPropertyStore(0, out var store) == 0 && store != null)
                                    try
                                    {
                                        var key = new PropertyKey { fmtid = FormFactorKey, pid = 0 };
                                        if (store.GetValue(ref key, out var value) == 0 && value.vt == 19 /* VT_UI4 */)
                                            return value.uintVal is Headphones or Headset or Handset;
                                    }
                                    finally { Marshal.ReleaseComObject(store); }
                            }
                            finally { Marshal.ReleaseComObject(device); }
                    }
                    finally { Marshal.ReleaseComObject(enumerator); }
                }
            }
            catch { }
            name ??= "";
            return System.Text.RegularExpressions.Regex.IsMatch(name, "헤드셋|헤드폰|이어폰|Headset|Headphone|Earphone|Buds|AirPods|Hands-Free|핸즈프리", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
    }
}
