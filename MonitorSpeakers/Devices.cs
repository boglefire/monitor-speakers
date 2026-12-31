using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace MonitorSpeakers;

public static class Devices
{
    public static List<MMDevice> List(DataFlow flow)
    {
        using var en = new MMDeviceEnumerator();
        return en.EnumerateAudioEndPoints(flow, DeviceState.Active).ToList();
    }

    /// <summary>이름이 정확히 같거나 포함하는 활성 장치.</summary>
    public static MMDevice? Find(DataFlow flow, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var all = List(flow);
        return all.FirstOrDefault(d => d.FriendlyName.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(d => d.FriendlyName.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(d => d.FriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>장치 이름이 저장된 이름과 맞는지(정확히 같거나 저장된 이름으로 시작). Find와 같은 규칙의 앞 두 단계.</summary>
    public static bool NameMatches(string deviceName, string saved) =>
        !string.IsNullOrWhiteSpace(saved) &&
        (deviceName.Equals(saved, StringComparison.OrdinalIgnoreCase) || deviceName.StartsWith(saved, StringComparison.OrdinalIgnoreCase));

    public static string? DefaultRenderId()
    {
        using var en = new MMDeviceEnumerator();
        return en.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var d) ? d.ID : null;
    }

    /// <summary>Windows 기본 재생 장치를 바꾼다(모든 역할). 비공개지만 Windows 10/11에서 널리 쓰는 IPolicyConfig.</summary>
    public static bool SetDefault(string deviceId)
    {
        try
        {
            var pc = (IPolicyConfig)new CPolicyConfigClient();
            foreach (var role in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications })
                Marshal.ThrowExceptionForHR(pc.SetDefaultEndpoint(deviceId, role));
            Marshal.ReleaseComObject(pc);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("SetDefault failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>시험용: 재생 장치를 숨기거나 다시 보이게 한다(Windows 소리 설정의 '사용 안 함'과 같음).</summary>
    public static int SetVisible(string deviceId, bool visible) => ((IPolicyConfig)new CPolicyConfigClient()).SetEndpointVisibility(deviceId, visible);

    enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class CPolicyConfigClient { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string id, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string id, bool def, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string id);
        [PreserveSig] int SetDeviceFormat(string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string id, bool def, IntPtr defPeriod, IntPtr minPeriod);
        [PreserveSig] int SetProcessingPeriod(string id, IntPtr period);
        [PreserveSig] int GetShareMode(string id, IntPtr mode);
        [PreserveSig] int SetShareMode(string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string id, bool fxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string id, bool fxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, ERole role);
        [PreserveSig] int SetEndpointVisibility(string id, bool visible);
    }
}
