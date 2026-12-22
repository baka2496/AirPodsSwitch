using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AirPodsSwitch
{
    // 2026-12-23：連回電腦有時固定要 23～25 秒。把時間拆成兩段才知道卡在哪：
    //   按下 → 藍牙底層連線建立（link:on）：耳機有沒有回應電腦
    //   底層連線 → 聲音通道可用（on@）：Windows 建立聲音通道的時間
    // 只讀 Windows 已知的狀態，不搜尋裝置、不送任何連線要求。
    internal sealed class BluetoothLinkWatch : IDisposable
    {
        internal const int SampleMs = 250;
        private readonly object gate = new object();
        private readonly List<string> events = new List<string>();
        private readonly ManualResetEvent stop = new ManualResetEvent(false);

        internal BluetoothLinkWatch(IEnumerable<string> keywords, Stopwatch timer)
        {
            List<string> keys = new List<string>(keywords);
            Thread worker = new Thread(delegate() {
                bool? last = null;
                do
                {
                    bool? now;
                    try { now = IsLinked(keys); }
                    catch (Exception error) { Add("link:err-" + error.GetType().Name); return; }
                    if (now != last) Add("link:" + (now.HasValue ? (now.Value ? "on" : "off") : "unknown") + "@" + timer.ElapsedMilliseconds);
                    last = now;
                } while (!stop.WaitOne(SampleMs));
            });
            worker.IsBackground = true;
            worker.Name = "BluetoothLinkWatch";
            worker.Start();
        }

        private void Add(string text) { lock (gate) if (events.Count < 20) events.Add(text); }
        internal string[] Events() { lock (gate) return events.ToArray(); }
        // 背景執行緒可能還在等 stop，所以這裡只發訊號、不關閉它。
        public void Dispose() { stop.Set(); }

        // 找不到名稱相符的已配對裝置時回傳 null。
        internal static bool? IsLinked(List<string> keywords)
        {
            SearchParams search = new SearchParams { Authenticated = 1, Remembered = 1, Connected = 1 };
            search.Size = Marshal.SizeOf(typeof(SearchParams));
            DeviceInfo device = new DeviceInfo();
            device.Size = Marshal.SizeOf(typeof(DeviceInfo));
            bool? result = null;
            IntPtr find = BluetoothFindFirstDevice(ref search, ref device);
            if (find == IntPtr.Zero) return null;
            try
            {
                do
                {
                    foreach (string key in keywords)
                        if (!string.IsNullOrEmpty(key) && device.Name != null && device.Name.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                            result = result == true || device.Connected != 0;
                    device.Size = Marshal.SizeOf(typeof(DeviceInfo));
                } while (BluetoothFindNextDevice(find, ref device));
            }
            finally { BluetoothFindDeviceClose(find); }
            return result;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemTime { internal ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Ms; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DeviceInfo
        {
            internal int Size; internal ulong Address; internal uint Class;
            internal int Connected, Remembered, Authenticated;
            internal SystemTime LastSeen, LastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] internal string Name;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SearchParams
        {
            internal int Size, Authenticated, Remembered, Unknown, Connected, Inquiry;
            internal byte TimeoutMultiplier; internal IntPtr Radio;
        }

        [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)] private static extern IntPtr BluetoothFindFirstDevice(ref SearchParams search, ref DeviceInfo device);
        [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)] private static extern bool BluetoothFindNextDevice(IntPtr find, ref DeviceInfo device);
        [DllImport("bthprops.cpl")] private static extern bool BluetoothFindDeviceClose(IntPtr find);
    }
}
