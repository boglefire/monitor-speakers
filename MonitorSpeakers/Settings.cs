using System.Text.Json;

namespace MonitorSpeakers;

public enum RouteMode
{
    /// <summary>왼쪽 모니터는 왼쪽 소리, 오른쪽 모니터는 오른쪽 소리.</summary>
    WideStereo,
    /// <summary>두 모니터가 같은 스테레오 소리.</summary>
    Same,
}

/// <summary>exe 옆 settings.json에 저장되는 설정.</summary>
public sealed class Settings
{
    public bool Enabled { get; set; } = true;
    public RouteMode Mode { get; set; } = RouteMode.WideStereo;

    /// <summary>앱이 소리를 받아 오는 가상 장치(재생 쪽, Windows 기본 장치로 지정됨).</summary>
    public string VirtualRenderName { get; set; } = "CABLE Input";
    /// <summary>같은 가상 장치의 녹음 쪽.</summary>
    public string VirtualCaptureName { get; set; } = "CABLE Output";
    public string LeftName { get; set; } = "LG HDR 4K 왼쪽";
    public string RightName { get; set; } = "LG HDR 4K 오른쪽";

    /// <summary>+면 왼쪽 모니터를 늦추고, -면 오른쪽 모니터를 늦춘다(ms).</summary>
    public double SyncMs { get; set; } = 0;

    /// <summary>기본 버퍼(ms). 끊김이 있으면 올린다.</summary>
    public double BufferMs { get; set; } = 25;
    /// <summary>모니터 출력 버퍼(ms). 작을수록 지연이 줄고 끊길 위험이 커진다.</summary>
    public int OutputLatencyMs { get; set; } = 20;
    /// <summary>소리 크기 균형(dB). &gt;0 이면 왼쪽 모니터를 그만큼 줄이고, &lt;0 이면 오른쪽을 줄인다.</summary>
    public double BalanceDb { get; set; } = 0;
    public float LeftTrim => (float)Math.Pow(10, -Math.Max(0, BalanceDb) / 20);
    public float RightTrim => (float)Math.Pow(10, -Math.Max(0, -BalanceDb) / 20);
    /// <summary>가상 장치에서 받아 오는 단위(ms).</summary>
    public int CaptureMs { get; set; } = 10;

    static string PathOf() => Path.Combine(AppContext.BaseDirectory, "settings.json");
    static readonly JsonSerializerOptions Opt = new() { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    public static Settings Load()
    {
        try
        {
            var p = PathOf();
            if (File.Exists(p)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(p), Opt) ?? new Settings();
        }
        catch (Exception ex) { Log.Write("settings load failed: " + ex.Message); }
        return new Settings();
    }

    public void Save()
    {
        try { File.WriteAllText(PathOf(), JsonSerializer.Serialize(this, Opt)); }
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
