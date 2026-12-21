using System.Numerics;
using NAudio.CoreAudioApi;

namespace MonitorSpeakers;

/// <summary>
/// 마이크로 두 모니터 소리의 도착 시간차를 재서 싱크를 맞춘다.
/// 왼쪽 모니터와 오른쪽 모니터에서 번갈아 짧은 '휘익' 소리(처프)를 0.3초 간격으로 내고,
/// 마이크 녹음에서 같은 모양을 찾아(정합 필터) 도착 시각을 샘플 이하 정밀도로 구한다.
/// 두 소리의 간격에서 0.3초를 빼면 오른쪽이 왼쪽보다 얼마나 늦게 들리는지가 나온다.
/// </summary>
public static class AutoSync
{
    public sealed record Result(bool Ok, double DeltaMs, double SpreadMs, int Pairs, double Snr, string Message, double LevelDb = 0, double LevelSpreadDb = 0);

    const int Pairs = 6;
    const double PairGap = 0.6, SideGap = 0.3, ChirpSec = 0.03;

    public static MMDevice? DefaultMic()
    {
        using var en = new MMDeviceEnumerator();
        if (en.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var d) && !d.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
            return d;
        return Devices.List(DataFlow.Capture).FirstOrDefault(x => !x.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase));
    }

    static float[] Chirp(int rate, float amp)
    {
        int n = (int)(rate * ChirpSec);
        var w = new float[n];
        double f0 = 800, f1 = 5000, T = ChirpSec;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            double ph = 2 * Math.PI * (f0 * t + (f1 - f0) * t * t / (2 * T));
            double win = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            w[i] = (float)(amp * win * Math.Sin(ph));
        }
        return w;
    }

    /// <summary>한 번 잰다. DeltaMs &gt; 0 이면 오른쪽 모니터 소리가 그만큼 늦게 들린다.</summary>
    public static Result Measure(Engine eng, MMDevice mic, Action<string>? progress = null)
    {
        var rec = new List<float>(48000 * 6);
        var gate = new object();
        using var src = new CaptureSource(mic);
        int micRate = src.Rate;
        src.Frames += (b, n) => { lock (gate) for (int i = 0; i < n; i++) rec.Add((b[2 * i] + b[2 * i + 1]) * 0.5f); };
        src.Start();
        Thread.Sleep(400);

        int sr = eng.Source.Rate;
        float g = Math.Max(0.02f, Math.Max(eng.Left.Gain, eng.Right.Gain));
        var wave = Chirp(sr, Math.Min(0.9f, 0.5f / g)); // Windows 볼륨이 낮아도 잘 들리도록
        long start = eng.SourcePos + (long)(sr * 0.3);
        for (int k = 0; k < Pairs; k++)
        {
            eng.Schedule(start + (long)(sr * k * PairGap), true, wave);
            eng.Schedule(start + (long)(sr * (k * PairGap + SideGap)), false, wave);
        }
        progress?.Invoke("측정 중...");
        Thread.Sleep((int)(1000 * (0.3 + Pairs * PairGap + 0.6)));
        float[] x; lock (gate) x = rec.ToArray();

        var tpl = Chirp(micRate, 1f);
        int m = tpl.Length, len = x.Length - m;
        if (len < micRate) return new(false, 0, 0, 0, 0, "마이크에서 소리를 받지 못했습니다.");
        var c = new float[len];
        int vw = Vector<float>.Count;
        for (int k = 0; k < len; k++)
        {
            var acc = Vector<float>.Zero; int j = 0;
            for (; j <= m - vw; j += vw) acc += new Vector<float>(x, k + j) * new Vector<float>(tpl, j);
            float s = Vector.Dot(acc, Vector<float>.One);
            for (; j < m; j++) s += x[k + j] * tpl[j];
            c[k] = Math.Abs(s);
        }
        var sorted = (float[])c.Clone(); Array.Sort(sorted);
        float floor = Math.Max(1e-9f, sorted[sorted.Length / 2]);

        // 강한 봉우리를 0.15초 이상 떨어진 것끼리 고른다
        int sep = (int)(micRate * 0.15);
        var order = Enumerable.Range(0, len).OrderByDescending(i => c[i]);
        var peaks = new List<int>();
        foreach (var i in order)
        {
            if (peaks.Count == Pairs * 2) break;
            if (c[i] < floor * 6) break;
            if (peaks.All(p => Math.Abs(p - i) > sep)) peaks.Add(i);
        }
        peaks.Sort();
        double snr = peaks.Count > 0 ? peaks.Min(p => c[p]) / floor : 0;
        if (peaks.Count < Pairs * 2)
            return new(false, 0, 0, 0, snr, $"마이크에 시험음이 충분히 들리지 않았습니다 ({peaks.Count}/{Pairs * 2}). 마이크가 스피커 쪽을 향하게 하고, 볼륨을 올려 다시 해 보세요.");

        // 봉우리 꼭짓점을 포물선으로 보간해 샘플 이하 위치를 구한다
        double Fine(int i) => i <= 0 || i >= len - 1 ? i : i + 0.5 * (c[i - 1] - c[i + 1]) / (c[i - 1] - 2 * c[i] + c[i + 1]);
        var d = new List<double>();
        var lv = new List<double>();
        for (int k = 0; k < Pairs; k++)
        {
            double tl = Fine(peaks[2 * k]), tr = Fine(peaks[2 * k + 1]);
            lv.Add(20 * Math.Log10(c[peaks[2 * k]] / c[peaks[2 * k + 1]]));
            double gapMs = (tr - tl) * 1000.0 / micRate;
            if (Math.Abs(gapMs - SideGap * 1000) > 120)
                return new(false, 0, 0, 0, snr, "소리 간격이 예상과 달라 측정을 믿을 수 없습니다. 주변이 조용할 때 다시 해 보세요.");
            d.Add(gapMs - SideGap * 1000);
        }
        d.Sort();
        double med = (d[Pairs / 2 - 1] + d[Pairs / 2]) / 2;
        double spread = d[^1] - d[0];
        lv.Sort();
        double lmed = (lv[Pairs / 2 - 1] + lv[Pairs / 2]) / 2;
        return new(true, med, spread, Pairs, snr, "", lmed, lv[^1] - lv[0]);
    }

    /// <summary>재고 → 적용하고 → 다시 재서 남은 차이를 확인한다(최대 3번).</summary>
    public static (bool ok, string msg) Calibrate(Engine eng, Settings s, MMDevice mic, Action apply, Action<string> progress, bool matchLevel = true)
    {
        double before = s.SyncMs, beforeBal = s.BalanceDb;
        Result? last = null;
        for (int round = 1; round <= 3; round++)
        {
            progress($"측정 {round}회차...");
            var r = Measure(eng, mic, progress);
            Log.Write($"autosync round {round}: ok={r.Ok} delta={r.DeltaMs:0.000}ms spread={r.SpreadMs:0.000}ms level={r.LevelDb:+0.00;-0.00}dB(±{r.LevelSpreadDb:0.00}) snr={r.Snr:0.0} sync={s.SyncMs:0.00} bal={s.BalanceDb:0.0} {r.Message}");
            if (!r.Ok) return (false, r.Message);
            last = r;
            bool levelOk = !matchLevel || Math.Abs(r.LevelDb) < 0.3;
            if (Math.Abs(r.DeltaMs) < 0.05 && levelOk) break;
            s.SyncMs = Math.Round(Math.Clamp(s.SyncMs + r.DeltaMs, -200, 200), 2);
            if (!levelOk) s.BalanceDb = Math.Round(Math.Clamp(s.BalanceDb + r.LevelDb, -12, 12), 1);
            apply();
            Thread.Sleep(800);
        }
        var msg = $"싱크 {Describe(before)} → {Describe(s.SyncMs)} (남은 차이 {Math.Abs(last!.DeltaMs):0.00} ms)";
        if (matchLevel) msg += $"\n크기 {DescribeDb(beforeBal)} → {DescribeDb(s.BalanceDb)} (남은 차이 {Math.Abs(last.LevelDb):0.0} dB)";
        return (true, "완료: " + msg);
    }

    public static string DescribeDb(double db) =>
        Math.Abs(db) < 0.05 ? "균형 (0 dB)" : db > 0 ? $"왼쪽 {db:0.0} dB 줄임" : $"오른쪽 {-db:0.0} dB 줄임";

    public static string Describe(double ms) =>
        Math.Abs(ms) < 0.005 ? "0 ms" : ms > 0 ? $"왼쪽 {ms:0.00} ms 늦춤" : $"오른쪽 {-ms:0.00} ms 늦춤";
}
