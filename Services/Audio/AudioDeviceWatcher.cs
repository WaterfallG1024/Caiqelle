using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Caiqelle.Services.Audio
{
    /// <summary>
    /// Windows Core Audio COM API (IMMDeviceEnumerator / IMMNotificationClient) を用いて、
    /// 既定の再生・録音デバイス変更（イヤホン抜き差し、Bluetooth HFP/A2DP 切替、Zoom 通話切替等）を
    /// リアルタイム検知する軽量ウォッチャー。
    /// </summary>
    internal sealed class AudioDeviceWatcher : IDisposable
    {
        private const int ERender = 0;
        private const int ECapture = 1;
        private const int EConsole = 0;
        private const int EMultimedia = 1;
        private const int ECommunications = 2;

        private IMMDeviceEnumerator? _enumerator;
        private NotificationClient? _client;
        private bool _disposed;

        /// <summary>
        /// 既定デバイスが変更された際に発火（引数は isRender: true=再生デバイス, false=録音デバイス）
        /// </summary>
        public event Action<bool>? DefaultDeviceChanged;

        public void Start()
        {
            if (_disposed || _enumerator != null) return;
            try
            {
                var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
                if (enumeratorType == null) return;

                _enumerator = Activator.CreateInstance(enumeratorType) as IMMDeviceEnumerator;
                if (_enumerator == null) return;

                _client = new NotificationClient(isRender => DefaultDeviceChanged?.Invoke(isRender));
                int hr = _enumerator.RegisterEndpointNotificationCallback(_client);
                if (hr != 0)
                {
                    Debug.WriteLine($"[AudioDeviceWatcher] RegisterEndpointNotificationCallback failed: 0x{hr:X8}");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AudioDeviceWatcher] Start failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_enumerator != null && _client != null)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_client); } catch { }
            }
            if (_enumerator != null)
            {
                try { Marshal.ReleaseComObject(_enumerator); } catch { }
            }
            _enumerator = null;
            _client = null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid FmtId;
            public int Pid;
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IntPtr ppEndpoint);

            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IntPtr ppDevice);

            [PreserveSig]
            int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
        }

        [ComImport]
        [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMNotificationClient
        {
            [PreserveSig]
            int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

            [PreserveSig]
            int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

            [PreserveSig]
            int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

            [PreserveSig]
            int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);

            [PreserveSig]
            int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
        }

        private sealed class NotificationClient : IMMNotificationClient
        {
            private readonly Action<bool> _onDefaultChanged;

            public NotificationClient(Action<bool> onDefaultChanged)
            {
                _onDefaultChanged = onDefaultChanged;
            }

            public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState) => 0;
            public int OnDeviceAdded(string pwstrDeviceId) => 0;
            public int OnDeviceRemoved(string pwstrDeviceId) => 0;

            public int OnDefaultDeviceChanged(int flow, int role, string? pwstrDefaultDeviceId)
            {
                try
                {
                    // Console / Multimedia / Communications（Zoom・Bluetooth HFP 切替含む）をすべて検知
                    if (role == EConsole || role == EMultimedia || role == ECommunications)
                    {
                        if (flow == ERender)
                        {
                            _onDefaultChanged(true);
                        }
                        else if (flow == ECapture)
                        {
                            _onDefaultChanged(false);
                        }
                    }
                }
                catch
                {
                }
                return 0;
            }

            public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => 0;
        }
    }
}
