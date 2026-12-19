using System.ComponentModel;
using System.Windows.Data;

using SharpGen.Runtime;
using SharpGen.Runtime.Win32;

using Vortice.MediaFoundation;

using FlyleafLib.MediaFramework.MediaDevice;

namespace FlyleafLib;

public class AudioEngine : CallbackBase, IMMNotificationClient, INotifyPropertyChanged
{
    #region Properties (Public)
    public AudioEndpoint DefaultDevice      { get; private set; } = new() { Id = "0", Name = "Default" };
    public AudioEndpoint CurrentDevice      { get; private set; } = new();

    /// <summary>
    /// Whether no audio devices were found or audio failed to initialize
    /// </summary>
    public bool         Failed              { get; internal set; }

    /// <summary>
    /// List of Audio Capture Devices
    /// </summary>
    public ObservableCollection<AudioDevice>
                        CapDevices          { get; set; } = [];

    /// <summary>
    /// List of Audio Devices
    /// </summary>
    public ObservableCollection<AudioEndpoint>
                        Devices             { get; private set; } = [];

    private readonly object lockDevices = new();
    private readonly object lockCapDevices = new();
    #endregion

    IMMDeviceEnumerator deviceEnum;
    private object      locker = new();

    public event PropertyChangedEventHandler PropertyChanged;

    public AudioEngine() // We consider from UI here
    {
        if (Engine.Config.DisableAudio)
        {
            Failed = true;
            return;
        }

        BindingOperations.EnableCollectionSynchronization(Devices, lockDevices);
        BindingOperations.EnableCollectionSynchronization(CapDevices, lockCapDevices);
        EnumerateDevices();
    }

    /// <summary>
    /// Enumerates Audio Capture Devices which can be retrieved from <see cref="CapDevices"/>
    /// </summary>
    public void RefreshCapDevices()
    {
        lock (lockCapDevices)
        {
            Engine.Audio.CapDevices.Clear();

            var devices = MediaFactory.MFEnumAudioDeviceSources();
            foreach (var device in devices)
            {
                Engine.Audio.CapDevices.Add(new(device.FriendlyName, device.SymbolicLink));
                device.Dispose();
            }

            devices.Dispose();
        }
    }

    private void EnumerateDevices()
    {
        try
        {
            deviceEnum = new();

            IMMDevice defaultDevice = null;
            try { defaultDevice = deviceEnum.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); } catch { }
            if (defaultDevice == null)
            {   // TBR: New devices can be connected later on
                Failed = true;
                return;
            }

            lock (lockDevices)
            {
                string dump = "";
                Devices.Clear();
                Devices.Add(DefaultDevice);
                var devices = deviceEnum.EnumAudioEndpoints(DataFlow.Render, DeviceStates.Active);
                foreach (var device in devices)
                {
                    if (CanInfo)
                        dump += $"{device.Id} | {device.FriendlyName} {(defaultDevice.Id == device.Id ? "*" : "")}\r\n";

                    Devices.Add(new() { Id = device.Id, Name = device.FriendlyName });
                    device.Dispose();
                }

                Engine.Log.Info($"Audio Devices\r\n{dump}");
            }

            CurrentDevice.Id    = defaultDevice.Id;
            CurrentDevice.Name  = defaultDevice.FriendlyName;
            defaultDevice.Dispose();
            deviceEnum.RegisterEndpointNotificationCallback(this);

        } catch { Failed = true; }
    }

    int refreshPending;

    // Su: Windows의 장치 변경 알림 안에서는 절대 기다리지 않음.
    // XAudio2가 장치를 열 때 이 알림이 끝나기를 기다리므로, 여기서 UI 스레드를 기다리면 앱 전체가 멈춤
    // (장치 열기 → 알림 → UI 스레드 → Audio.locker → 장치 열기).
    private void RefreshDevices()
    {
        if (Interlocked.Exchange(ref refreshPending, 1) == 1)
            return; // 곧 다시 읽을 예정

        Task.Run(() =>
        {
            Interlocked.Exchange(ref refreshPending, 0);
            try { ReadDevices(); }
            catch (Exception e) { Engine.Log.Error($"Audio devices refresh failed ({e.Message})"); }
        });
    }
    private void ReadDevices()
    {
        lock (locker)
        {
            List<AudioEndpoint> curs = [];
            foreach (var device in deviceEnum.EnumAudioEndpoints(DataFlow.Render, DeviceStates.Active))
            {
                curs.Add(new() { Id = device.Id, Name = device.FriendlyName });
                device.Dispose();
            }

            string defaultId = null, defaultName = null;
            try
            {
                using var defaultDevice = deviceEnum.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId   = defaultDevice?.Id;
                defaultName = defaultDevice?.FriendlyName;
            }
            catch { } // 남은 출력 장치가 없음

            UI(() => ApplyDevices(curs, defaultId, defaultName));
        }
    }
    private void ApplyDevices(List<AudioEndpoint> curs, string defaultId, string defaultName)
    {
        List<AudioEndpoint> removed  = [];

        lock (lockDevices)
        {
            foreach(var cur in curs)
            {
                bool exists = false;
                foreach (var device in Devices)
                    if (cur.Id == device.Id)
                        { exists = true; break; }

                if (!exists)
                {
                    Engine.Log.Info($"Audio device {cur} added");
                    Devices.Add(cur);
                }
            }

            foreach (var device in Devices)
            {
                if (device.Id == "0") // Default
                    continue;

                bool exists = false;
                foreach(var cur in curs)
                    if (cur.Id == device.Id)
                        { exists = true; break; }

                if (!exists)
                {
                    Engine.Log.Info($"Audio device {device} removed");
                    removed.Add(device);
                }
            }

            foreach(var device in removed)
                Devices.Remove(device);
        }

        if (defaultId != null && CurrentDevice.Id != defaultId)
        {
            CurrentDevice.Id    = defaultId;
            CurrentDevice.Name  = defaultName;
            PropertyChanged?.Invoke(this, new(nameof(CurrentDevice)));
        }

        // Fall back to DefaultDevice *Non-UI thread otherwise will freeze (not sure where and why) during xaudio.Dispose()
        if (removed.Count > 0)
            Task.Run(() =>
            {
                foreach(var device in removed)
                {
                    foreach(var player in Engine.Players)
                        if (player.Audio.Device == device)
                            player.Audio.Device = DefaultDevice;
                }
            });
    }
    
    public void OnDeviceStateChanged(string pwstrDeviceId, int newState) => RefreshDevices();
    public void OnDeviceAdded(string pwstrDeviceId) => RefreshDevices();
    public void OnDeviceRemoved(string pwstrDeviceId) => RefreshDevices();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string pwstrDefaultDeviceId) => RefreshDevices();
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public class AudioEndpoint
    {
        public string Id    { get; set; }
        public string Name  { get; set; }

        public override string ToString()
            => Name;
    }
}
