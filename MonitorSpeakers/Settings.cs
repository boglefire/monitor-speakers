using System.Text.Json;

namespace MonitorSpeakers;

/// <summary>설정에서 고르는 장치 자리.</summary>
public enum DeviceSlot { Left, Right, VirtualRender, VirtualCapture }

public enum RouteMode
{
    /// <summary>왼쪽 스피커는 왼쪽 소리, 오른쪽 스피커는 오른쪽 소리.</summary>
    WideStereo,
    /// <summary>두 스피커가 같은 스테레오 소리.</summary>
    Same,
}

/// <summary>exe 옆 settings.json에 저장되는 설정.</summary>
public sealed record SavedVolume(float Level, bool Mute);

public sealed class Settings
{
    public bool Enabled { get; set; } = true;
    public RouteMode Mode { get; set; } = RouteMode.WideStereo;

    /// <summary>앱이 소리를 받아 오는 가상 장치(재생 쪽, Windows 기본 장치로 지정됨).</summary>
    public string VirtualRenderName { get; set; } = "CABLE Input";
    /// <summary>같은 가상 장치의 녹음 쪽.</summary>
    public string VirtualCaptureName { get; set; } = "CABLE Output";
    /// <summary>왼쪽·오른쪽 스피커로 쓸 재생 장치 이름. 처음에는 비어 있고 설정 창에서 고른다.</summary>
    public string LeftName { get; set; } = "";
    public string RightName { get; set; } = "";

    /// <summary>+면 왼쪽 스피커를 늦추고, -면 오른쪽 스피커를 늦춘다(ms).</summary>
    public double SyncMs { get; set; } = 0;

    /// <summary>기본 버퍼(ms). 끊김이 있으면 올린다.</summary>
    public double BufferMs { get; set; } = 25;
    /// <summary>스피커 출력 버퍼(ms). 작을수록 지연이 줄고 끊길 위험이 커진다.</summary>
    public int OutputLatencyMs { get; set; } = 20;
    /// <summary>소리 크기 균형(dB). &gt;0 이면 왼쪽 스피커를 그만큼 줄이고, &lt;0 이면 오른쪽을 줄인다.</summary>
    public double BalanceDb { get; set; } = 0;
    public float LeftTrim => (float)Math.Pow(10, -Math.Max(0, BalanceDb) / 20);
    public float RightTrim => (float)Math.Pow(10, -Math.Max(0, -BalanceDb) / 20);
    /// <summary>가상 장치에서 받아 오는 단위(ms).</summary>
    public int CaptureMs { get; set; } = 10;
    /// <summary>
    /// 동작하는 동안 두 스피커의 Windows 볼륨을 100으로 두고, 원래 볼륨을 여기 적어 둔다(장치 ID → 0~1, 음소거).
    /// 끌 때 되돌린다. 파일에 남기므로 프로그램이 갑자기 꺼져도 다음 종료 때 되돌린다.
    /// </summary>
    public Dictionary<string, SavedVolume> SpeakerVolumes { get; set; } = new();
    /// <summary>BufferMs에 더하는 여유(ms). 입력이 가끔 한 묶음(10ms) 늦게 오므로 6에서 시작하고, 소리가 끊기면 스스로 늘린다.</summary>
    public int AutoBufferMs { get; set; } = 6;
    /// <summary>AutoBufferMs를 마지막으로 바꾼 때. 하루 동안 다시 늘릴 일이 없었으면 켤 때 5ms씩 줄여 지연이 늘기만 하지 않게 한다.</summary>
    public DateTime? AutoBufferAt { get; set; }
    public void RelaxAutoBuffer()
    {
        // 날짜가 없으면 v1.0.5가 한 번 끊길 때마다 늘려 놓은 값이다(최대 31).
        int to = AutoBufferAt == null ? Math.Min(AutoBufferMs, 11) : DateTime.Now - AutoBufferAt > TimeSpan.FromDays(1) ? Math.Max(6, AutoBufferMs - 5) : AutoBufferMs;
        if (to == AutoBufferMs && AutoBufferAt != null) return;
        if (to != AutoBufferMs) Log.Write($"auto buffer {AutoBufferMs} -> {to} ms");
        AutoBufferMs = to; AutoBufferAt = DateTime.Now; Save();
    }
    /// <summary>스피커마다 Windows 출력 대기열의 기준 길이(ms). 켤 때마다 같은 기준을 써야 싱크가 달라지지 않는다.</summary>
    public Dictionary<string, double> QueueRefs { get; set; } = new();

    static string PathOf() => Path.Combine(AppContext.BaseDirectory, "settings.json");
    static readonly JsonSerializerOptions Opt = new() { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    public static Settings Load()
    {
        // 원본이 깨졌으면 바로 앞에 저장한 것을 읽는다
        foreach (var p in new[] { PathOf(), PathOf() + ".bak" })
        {
            try
            {
                if (File.Exists(p) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(p), Opt) is { } s) return s;
            }
            catch (Exception ex) { Log.Write($"settings load failed ({Path.GetFileName(p)}): {ex.Message}"); }
        }
        return new Settings();
    }

    static readonly object SaveGate = new();
    public void Save()
    {
        // 임시 파일에 다 쓴 뒤 바꿔치기한다. 쓰는 도중 전원이 꺼져도 설정이 통째로 사라지지 않는다.
        try
        {
            lock (SaveGate)
            {
                var p = PathOf(); var tmp = p + ".tmp";
                using (var f = new FileStream(tmp, FileMode.Create)) { JsonSerializer.Serialize(f, this, Opt); f.Flush(true); }
                if (File.Exists(p)) File.Replace(tmp, p, p + ".bak"); else File.Move(tmp, p);
            }
        }
        catch (Exception ex) { Log.Write("settings save failed: " + ex.Message); }
    }
}

public static class Log
{
    static readonly object Gate = new();
    public static string FilePath { get; set; } = Path.Combine(AppContext.BaseDirectory, "log.txt");

    public static void Write(string msg)
    {
        try
        {
            lock (Gate)
            {
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 512 * 1024)
                {
                    File.Copy(FilePath, FilePath + ".old", true);
                    File.WriteAllText(FilePath, "");
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
