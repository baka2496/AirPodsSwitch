using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AirPodsSwitch
{
    // 2026-12-24：電腦主動連線時，Windows 會等「免持通話」那一路接好才讓「聽音樂」那一路出聲，
    // 但只要求立體聲的話，免持要等內部計時器 7～14 秒後才被要求，沒要求到就卡滿約 20 秒。
    // 所以連線時兩路要一起要求。
    // Windows 11 會把免持裝置藏起來，EnumAudioEndpoints 列不到它（11-26 的補連因此從沒動作過），
    // 只能從登錄檔查出編號，再用編號直接開啟。
    internal static class HandsFreeChannel
    {
        private const string RenderKey = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\MMDevices\\Audio\\Render";
        private const string InterfaceNameValue = "{b3f8fa53-0004-438e-9003-51a46e139bfc},6";
        private const string IdPrefix = "{0.0.0.00000000}.";

        // 找不到或目前不存在（狀態 4）時回傳 null。
        internal static Endpoint Find(Audio audio, string stereoId)
        {
            try
            {
                List<Endpoint> found = new List<Endpoint>();
                Dictionary<string, string> names = ReadInterfaceNames();
                foreach (string id in MatchIds(stereoId, names))
                {
                    uint? state = ReadState(audio, id);
                    if (state.HasValue && state.Value != 4) found.Add(new Endpoint { Id = id, Name = names[id], State = state.Value, Target = true });
                }
                return found.OrderByDescending(e => e.State == 1).FirstOrDefault();
            }
            catch (Exception) { return null; }
        }

        // 同一副耳機的免持裝置名稱＝立體聲裝置名稱後面加「Hands-Free」。
        internal static List<string> MatchIds(string stereoId, IDictionary<string, string> interfaceNames)
        {
            string stereo;
            if (stereoId == null || !interfaceNames.TryGetValue(stereoId, out stereo) || string.IsNullOrWhiteSpace(stereo)) return new List<string>();
            stereo = stereo.Trim();
            if (stereo.EndsWith(" Stereo", StringComparison.OrdinalIgnoreCase)) stereo = stereo.Substring(0, stereo.Length - 7);
            return interfaceNames
                .Where(p => p.Value != null && p.Value.Trim().StartsWith(stereo + " Hands-Free", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Key).ToList();
        }

        private static Dictionary<string, string> ReadInterfaceNames()
        {
            Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey render = hklm.OpenSubKey(RenderKey))
            {
                if (render == null) return names;
                foreach (string guid in render.GetSubKeyNames())
                    using (RegistryKey properties = render.OpenSubKey(guid + "\\Properties"))
                    {
                        string name = properties == null ? null : properties.GetValue(InterfaceNameValue) as string;
                        if (!string.IsNullOrWhiteSpace(name)) names[IdPrefix + guid] = name;
                    }
            }
            return names;
        }

        private static uint? ReadState(Audio audio, string id)
        {
            IMMDevice device = null;
            try
            {
                if (audio.Enumerator.GetDevice(id, out device) < 0 || device == null) return null;
                uint state;
                return device.GetState(out state) < 0 ? (uint?)null : state;
            }
            finally { if (device != null) Marshal.ReleaseComObject(device); }
        }
    }
}
