using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AirPodsSwitch
{
    // 2026-12-17：「顯示已連線卻忽然沒聲音」的現場紀錄。
    // 使用者在耳機已連著時按「連回電腦」＝聽不到聲音的訊號，重連之前先記下：
    //   - 耳機端點的峰值（Windows 有沒有在送聲音出去）
    //   - 每個程式的播放狀態與峰值（程式有沒有在播、是不是卡在「未啟動」）
    //   - 免持那一路是否連著
    // 用來分辨兩種原因：
    //   A. Windows 有在送（端點峰值 > 0）→ 聲音在耳機那端不見（最可能是 iPhone 把耳機搶走）
    //   B. 程式卡住／端點峰值 0 → Windows 這端串流卡住（可以由程式自動偵測修復）
    internal static class NoSoundDiagnostics
    {
        internal const int SampleMs = 800;

        internal static string Capture(Audio audio, string endpointId)
        {
            StringBuilder sb = new StringBuilder();
            IMMDevice device = null;
            object meterObj = null, managerObj = null;
            try
            {
                Marshal.ThrowExceptionForHR(audio.Enumerator.GetDevice(endpointId, out device));
                Guid miid = typeof(IAudioMeterInformationLb).GUID;
                Marshal.ThrowExceptionForHR(device.Activate(ref miid, 23, IntPtr.Zero, out meterObj));
                IAudioMeterInformationLb meter = (IAudioMeterInformationLb)meterObj;

                List<SessionInfo> sessions = new List<SessionInfo>();
                Guid siid = typeof(IAudioSessionManager2Dx).GUID;
                if (device.Activate(ref siid, 23, IntPtr.Zero, out managerObj) >= 0)
                {
                    IAudioSessionManager2Dx manager = (IAudioSessionManager2Dx)managerObj;
                    IAudioSessionEnumeratorDx list;
                    if (manager.GetSessionEnumerator(out list) >= 0 && list != null)
                    {
                        int count; list.GetCount(out count);
                        for (int i = 0; i < count; i++)
                        {
                            IAudioSessionControl2Dx control;
                            if (list.GetSession(i, out control) < 0 || control == null) continue;
                            SessionInfo info = new SessionInfo { Control = control };
                            int state; if (control.GetState(out state) >= 0) info.State = state;
                            uint pid; if (control.GetProcessId(out pid) >= 0) info.Name = ProcessName(pid);
                            info.Meter = control as IAudioMeterInformationLb;
                            sessions.Add(info);
                        }
                        Marshal.ReleaseComObject(list);
                    }
                }

                // 取樣一小段時間，取最大峰值（避免剛好兩首歌之間的空白）。
                float endpointPeak = 0;
                Stopwatch watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < SampleMs)
                {
                    float p; if (meter.GetPeakValue(out p) >= 0 && p > endpointPeak) endpointPeak = p;
                    foreach (SessionInfo s in sessions)
                    {
                        if (s.Meter == null) continue;
                        float sp; try { if (s.Meter.GetPeakValue(out sp) >= 0 && sp > s.Peak) s.Peak = sp; } catch { s.Meter = null; }
                    }
                    Thread.Sleep(50);
                }

                sb.Append("peak=").Append(endpointPeak.ToString("0.000"));
                sb.Append(" sessions=");
                List<string> parts = new List<string>();
                foreach (SessionInfo s in sessions)
                {
                    if (s.State == 2) continue; // 已過期的
                    parts.Add((s.Name ?? "?") + ":" + StateName(s.State) + ":" + s.Peak.ToString("0.00"));
                    Marshal.ReleaseComObject(s.Control);
                }
                sb.Append(parts.Count == 0 ? "none" : string.Join(",", parts.ToArray()));
                sb.Append(" verdict=").Append(Verdict(endpointPeak, sessions));
            }
            catch (Exception error) { sb.Append("diag-err:" + error.GetType().Name + ":" + error.Message); }
            finally
            {
                if (managerObj != null) Marshal.ReleaseComObject(managerObj);
                if (meterObj != null) Marshal.ReleaseComObject(meterObj);
                if (device != null) Marshal.ReleaseComObject(device);
            }
            return sb.ToString();
        }

        // A = Windows 有在送聲音（問題在耳機那端）；B = 有程式但卡住沒送；silent = 根本沒程式在播。
        internal static string Verdict(float endpointPeak, IEnumerable<SessionInfo> sessions)
        {
            if (endpointPeak > 0.001f) return "A-windows-sending";
            bool anyApp = false;
            foreach (SessionInfo s in sessions) if (s.State != 2 && s.Name != null && s.Name != "Idle") anyApp = true;
            return anyApp ? "B-stream-stuck-or-paused" : "silent-nothing-playing";
        }

        private static string StateName(int state) { return state == 1 ? "active" : state == 0 ? "inactive" : state == 2 ? "expired" : state.ToString(); }

        private static string ProcessName(uint pid)
        {
            if (pid == 0) return "system";
            try { using (Process p = Process.GetProcessById((int)pid)) return p.ProcessName; } catch { return "pid" + pid; }
        }

        internal sealed class SessionInfo
        {
            internal IAudioSessionControl2Dx Control;
            internal IAudioMeterInformationLb Meter;
            internal int State = -1;
            internal string Name;
            internal float Peak;
        }
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionManager2Dx
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr guid, uint flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, uint flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumeratorDx list);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEnumeratorDx
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2Dx session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl2Dx
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid param);
        [PreserveSig] int SetGroupingParam(IntPtr param, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }
}
