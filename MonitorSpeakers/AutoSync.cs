using System.Numerics;
using NAudio.CoreAudioApi;

namespace MonitorSpeakers;

/// <summary>자동 맞추기에서 무엇을 맞출지.</summary>
public enum AutoTarget { Both, SyncOnly, LevelOnly }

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
    public static Result Measure(Engine eng, MMDevice mic, Action<string>? progress = null, CancellationToken ct = default)
    {
        void Wait(int ms) { if (ct.WaitHandle.WaitOne(ms)) { eng.ClearSchedule(); ct.ThrowIfCancellationRequested(); } }
        var rec = new List<float>(48000 * 6);
        var gate = new object();
        using var src = new CaptureSource(mic);
        int micRate = src.Rate;
        src.Frames += (b, n) => { lock (gate) for (int i = 0; i < n; i++) rec.Add((b[2 * i] + b[2 * i + 1]) * 0.5f); };
        src.Start();
        Wait(400);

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
        Wait((int)(1000 * (0.3 + Pairs * PairGap + 0.6)));
        float[] x; lock (gate) x = rec.ToArray();
        return Analyze(x, micRate);
    }

    /// <summary>마이크 녹음에서 왼쪽·오른쪽 처프 쌍을 찾아 시간차와 크기 차이를 구한다.</summary>
    static Result Analyze(float[] x, int micRate)
    {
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

    /// <summary>
    /// 켜져 있는 앱을 그대로 두고 잰다(확인용). 기본 장치로 왼쪽만·오른쪽만 처프를 내므로 '넓은 스테레오'일 때만 뜻이 있다.
    /// </summary>
    public static Result MeasureThrough(MMDevice render, MMDevice mic)
    {
        const int rate = 48000;
        var w = Chirp(rate, 0.9f);
        var pcm = new float[(int)(rate * (0.5 + Pairs * PairGap + 0.3)) * 2];
        for (int k = 0; k < Pairs; k++)
            for (int i = 0; i < w.Length; i++)
            {
                pcm[2 * ((int)(rate * (0.5 + k * PairGap)) + i)] = w[i];
                pcm[2 * ((int)(rate * (0.5 + k * PairGap + SideGap)) + i) + 1] = w[i];
            }
        var bytes = new byte[pcm.Length * 4]; Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
        using var ms = new MemoryStream(bytes);
        var ws = new NAudio.Wave.RawSourceWaveStream(ms, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(rate, 2));
        var rec = new List<float>(rate * 6); var gate = new object();
        using var src = new CaptureSource(mic);
        src.Frames += (b, n) => { lock (gate) for (int i = 0; i < n; i++) rec.Add((b[2 * i] + b[2 * i + 1]) * 0.5f); };
        src.Start(); Thread.Sleep(300);
        using var o = new NAudio.Wave.WasapiOut(render, AudioClientShareMode.Shared, true, 100);
        o.Init(ws); o.Play();
        Thread.Sleep((int)(1000 * (0.5 + Pairs * PairGap + 0.3)) + 500);
        float[] x; lock (gate) x = rec.ToArray();
        return Analyze(x, src.Rate);
    }

    // 믿을 수 있는 측정의 기준. 2026-12-21~22 실제 측정에서 정상일 때 시험음/잡음 354~1437배, 흔들림 0.02~0.12ms,
    // 마이크가 치우치거나 시끄러울 때 29~75배, 0.26~9.5ms였다.
    const double MinSnr = 150, MaxSpreadMs = 0.5, MaxLevelDb = 10;
    // 크기 측정값끼리의 차이: 정상일 때 0.1~1.7dB, 잘못된 측정에서 3.3~7.6dB였다.
    const double MaxLevelSpreadDb = 3;

    /// <summary>
    /// 재고 → 적용하고 → 다시 재서 남은 차이를 확인한다(최대 4번).
    /// 2026-12-22 시험: 측정 자체는 ±0.03ms로 반복되고 싱크 변경도 그만큼 정확히 반영되지만,
    /// 두 모니터의 실제 지연 차이가 6초마다 0.04ms쯤씩 스스로 움직였다(장치 쪽, 이 앱의 버퍼는 ±0.02ms 안).
    /// 그래서 0.05ms 안으로 들어오는 것을 목표로 한 번 더 재고, 그보다 더 정밀하게는 맞추지 않는다.
    /// 싱크만·크기만 고르면 고르지 않은 쪽은 값도 바꾸지 않고, 그쪽 측정이 나쁘다는 이유로 거부하지도 않는다.
    /// 어느 회차든 실패·멈춤·믿을 수 없는 측정이면 맞추기 전 값으로 되돌린다.
    /// </summary>
    public static (bool ok, string msg) Calibrate(Engine eng, Settings s, MMDevice mic, Action apply, Action<string> progress, AutoTarget target = AutoTarget.Both, CancellationToken ct = default)
    {
        bool matchSync = target != AutoTarget.LevelOnly, matchLevel = target != AutoTarget.SyncOnly;
        double before = s.SyncMs, beforeBal = s.BalanceDb;
        (bool, string) Revert(string why)
        {
            s.SyncMs = before; s.BalanceDb = beforeBal; apply();
            Log.Write("autosync reverted: " + why.Replace("\n", " "));
            return (false, $"{why}\n맞추기 전 값으로 되돌렸습니다: " + string.Join(", ", new[] { matchSync ? $"싱크 {Describe(before)}" : null, matchLevel ? $"크기 {DescribeDb(beforeBal)}" : null }.Where(x => x != null)));
        }
        Result? last = null; bool verified = false;
        for (int round = 1; round <= 4; round++)
        {
            progress($"측정 {round}회차...");
            Result r;
            try { r = Measure(eng, mic, progress, ct); }
            catch (OperationCanceledException) { return Revert("멈췄습니다."); }
            catch (Exception ex) { Log.Write("autosync failed: " + ex); return Revert($"마이크를 쓸 수 없습니다({ex.Message}). Windows 설정의 마이크 권한과 연결을 확인해 주세요."); }
            Log.Write($"autosync {target} round {round}: ok={r.Ok} delta={r.DeltaMs:0.000}ms spread={r.SpreadMs:0.000}ms level={r.LevelDb:+0.00;-0.00}dB(±{r.LevelSpreadDb:0.00}) snr={r.Snr:0.0} sync={s.SyncMs:0.00} bal={s.BalanceDb:0.0} {r.Message}");
            if (!r.Ok) return Revert(r.Message);
            if (r.Snr < MinSnr || (matchSync && r.SpreadMs > MaxSpreadMs) || (matchLevel && r.LevelSpreadDb > MaxLevelSpreadDb))
                return Revert($"측정이 고르지 않아 믿을 수 없습니다(시험음이 잡음보다 {r.Snr:0}배 큼, {(matchSync ? $"시간 흔들림 {r.SpreadMs:0.00} ms" : "")}{(matchSync && matchLevel ? ", " : "")}{(matchLevel ? $"크기 흔들림 {r.LevelSpreadDb:0.0} dB" : "")}). 주변을 조용히 하고 마이크를 두 스피커 가운데, 스피커 쪽을 향하게 둔 뒤 다시 해 보세요.");
            if (matchLevel && Math.Abs(s.BalanceDb + r.LevelDb) > MaxLevelDb)
                return Revert($"{(r.LevelDb < 0 ? "왼쪽" : "오른쪽")} 스피커가 마이크에 {Math.Abs(r.LevelDb):0.0} dB나 작게 들립니다. 마이크가 한쪽으로 치우쳤거나, 그 스피커 자체의 볼륨이 낮은지 확인해 주세요.");
            last = r;
            bool syncOk = !matchSync || Math.Abs(r.DeltaMs) < 0.05, levelOk = !matchLevel || Math.Abs(r.LevelDb) < 0.3;
            if (syncOk && levelOk) { verified = true; break; }
            if (matchSync) s.SyncMs = Math.Round(Math.Clamp(s.SyncMs + r.DeltaMs, -200, 200), 2);
            if (!levelOk) s.BalanceDb = Math.Round(Math.Clamp(s.BalanceDb + r.LevelDb, -12, 12), 1);
            apply();
            if (ct.WaitHandle.WaitOne(800)) return Revert("멈췄습니다.");
        }
        // verified: 마지막 측정이 이미 기준 안이라 그대로 둠. 아니면 마지막 측정 차이를 반영했고 그 뒤로는 다시 재지 않음.
        string tail = verified ? "남은 차이" : "마지막 측정 차이를 반영";
        var lines = new List<string>();
        if (matchSync) lines.Add($"싱크 {Describe(before)} → {Describe(s.SyncMs)} ({tail} {Math.Abs(last!.DeltaMs):0.00} ms)");
        if (matchLevel) lines.Add($"크기 {DescribeDb(beforeBal)} → {DescribeDb(s.BalanceDb)} ({tail} {Math.Abs(last!.LevelDb):0.0} dB)");
        return (true, string.Join("\n", lines));
    }


    public static string DescribeDb(double db) =>
        Math.Abs(db) < 0.05 ? "균형 (0 dB)" : db > 0 ? $"왼쪽 {db:0.0} dB 줄임" : $"오른쪽 {-db:0.0} dB 줄임";

    public static string Describe(double ms) =>
        Math.Abs(ms) < 0.005 ? "0 ms" : ms > 0 ? $"왼쪽 {ms:0.00} ms 늦춤" : $"오른쪽 {-ms:0.00} ms 늦춤";
}
