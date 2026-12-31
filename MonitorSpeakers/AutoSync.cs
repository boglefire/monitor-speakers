using System.Numerics;
using NAudio.CoreAudioApi;

namespace MonitorSpeakers;

/// <summary>자동 맞추기에서 무엇을 맞출지.</summary>
public enum AutoTarget { Both, SyncOnly, LevelOnly }

/// <summary>
/// 마이크로 두 모니터 소리의 도착 시간차를 재서 싱크를 맞춘다.
/// 왼쪽 모니터와 오른쪽 모니터에서 번갈아 짧은 '휘익' 소리(처프)를 0.3초 간격으로 내고,
/// 마이크 녹음에서 같은 모양을 찾아(정합 필터) 도착 시각을 샘플 이하 정밀도로 구한다.
/// 여섯 쌍 가운데 튄 것을 빼고, 마이크와 스피커의 시계 속도 차이를 바로잡아 오른쪽이 왼쪽보다 얼마나 늦게 들리는지를 낸다.
/// </summary>
public static class AutoSync
{
    public sealed record Result(bool Ok, double DeltaMs, double SpreadMs, int Pairs, double Snr, string Message, double LevelDb = 0, double LevelSpreadDb = 0);

    /// <summary>시험용: 정하면(환경 변수 MONITORSPEAKERS_DUMP) 마이크 녹음을 이 폴더에 남긴다(32비트 float).</summary>
    public static string? DumpDir = Environment.GetEnvironmentVariable("MONITORSPEAKERS_DUMP");

    const int Pairs = 6;
    const double PairGap = 0.6, SideGap = 0.3, ChirpSec = 0.03;

    public static MMDevice? DefaultMic()
    {
        using var en = new MMDeviceEnumerator();
        if (en.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var d) && !d.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
            return d;
        return Devices.List(DataFlow.Capture).FirstOrDefault(x => !x.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase));
    }

    static float[] Chirp(int rate, float amp, double phase = 0)
    {
        int n = (int)(rate * ChirpSec);
        var w = new float[n];
        double f0 = 800, f1 = 5000, T = ChirpSec;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            double ph = 2 * Math.PI * (f0 * t + (f1 - f0) * t * t / (2 * T)) + phase;
            double win = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            w[i] = (float)(amp * win * Math.Sin(ph));
        }
        return w;
    }

    /// <summary>한 번 잰다. DeltaMs &gt; 0 이면 오른쪽 모니터 소리가 그만큼 늦게 들린다.</summary>
    public static Result Measure(Engine eng, MMDevice mic, CancellationToken ct = default)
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
        Wait((int)(1000 * (0.3 + Pairs * PairGap + 0.6)));
        float[] x; lock (gate) x = rec.ToArray();
        return Analyze(x, micRate);
    }

    /// <summary>마이크 녹음에서 왼쪽·오른쪽 처프 쌍을 찾아 시간차와 크기 차이를 구한다.</summary>
    static Result Analyze(float[] x, int micRate)
    {
        if (DumpDir != null) File.WriteAllBytes(Path.Combine(DumpDir, $"mic_{DateTime.Now:HHmmss}_{micRate}.f32"), System.Runtime.InteropServices.MemoryMarshal.AsBytes(x.AsSpan()).ToArray());
        var t0 = Chirp(micRate, 1f); var t90 = Chirp(micRate, 1f, Math.PI / 2);
        int m = t0.Length, len = x.Length - m;
        if (len < micRate * (Pairs * PairGap)) return new(false, 0, 0, 0, 0, "마이크에서 소리를 받지 못했습니다.");
        // 90도 어긋난 두 처프와 맞춰 보고 합쳐 '윤곽'을 구한다. 파형의 골 하나를 도착 시각으로 삼으면,
        // 벽·책상 반사로 이웃 골의 높이가 비슷해질 때 0.16ms(골 간격)씩 건너뛴다(2026-12-31 녹음으로 확인).
        var c = new float[len];
        Parallel.For(0, len, k =>
        {
            var span = x.AsSpan(k, m); float s = Dot(span, t0), q = Dot(span, t90);
            c[k] = MathF.Sqrt(s * s + q * q);
        });
        var sorted = (float[])c.Clone(); Array.Sort(sorted);
        double floor = Math.Max(1e-9, sorted[sorted.Length / 2]);

        // 처프 12개가 0.3초 간격으로 늘어선 자리를 통째로 찾는다. 다른 큰 소리가 하나 끼어도 그쪽으로 끌려가지 않는다.
        const int block = 24; int blocks = len / block, step = (int)(micRate * SideGap) / block;
        var bm = new double[blocks];
        for (int i = 0; i < blocks; i++) { float v = 0; for (int j = 0; j < block; j++) v = Math.Max(v, c[i * block + j]); bm[i] = Math.Log(Math.Max(v, floor)); }
        int bestAt = 0; double best = double.NegativeInfinity;
        for (int s = 0; s + (Pairs * 2 - 1) * step < blocks; s++)
        {
            double sum = 0; for (int k = 0; k < Pairs * 2; k++) sum += bm[s + k * step];
            if (sum > best) { best = sum; bestAt = s; }
        }
        var pos = new double[Pairs * 2]; var amp = new double[Pairs * 2]; // 예정 시각에서 벗어난 정도(ms), 크기
        int win = micRate / 100;
        for (int k = 0; k < Pairs * 2; k++)
        {
            double plan = bestAt * (double)block + k * SideGap * micRate;
            int lo = Math.Max(1, (int)plan - win), hi = Math.Min(len - 2, (int)plan + win), at = lo;
            for (int i = lo; i <= hi; i++) if (c[i] > c[at]) at = i;
            // 도착 시각은 정점이 아니라 앞자락(정점의 절반을 넘는 때)으로 잡는다. 직접 온 소리와 0.4ms쯤 뒤의 반사음이
            // 비슷한 크기로 겹치면 정점은 둘 사이를 오가지만(±0.2ms), 앞자락은 먼저 온 소리가 정해 ±0.01ms로 반복된다
            // (2026-12-31 녹음 18개로 비교). 귀도 먼저 온 소리로 방향을 판단한다.
            double half = c[at] * 0.5; int e0 = at;
            while (e0 > 0 && c[e0] > half) e0--;
            double fine = c[e0 + 1] > c[e0] ? e0 + (half - c[e0]) / (c[e0 + 1] - c[e0]) : e0;
            pos[k] = (fine - plan) * 1000 / micRate; amp[k] = c[at];
        }

        // 도착 시각 = 시작 + (오른쪽이면 시간차) + 시계 속도 차이*순서. 이 식에 0.1ms 안으로 맞는 처프가 가장 많은 답을 고른다.
        // 몇 개가 잡음이나 순간 끊김으로 튀어도 나머지로 정확히 잰다.
        const double tol = 0.1, maxSlope = 0.3 * SideGap; // 시계 차이는 0.03%까지
        bool[] ok = new bool[Pairs * 2]; double delta = 0; int okCount = 0; double okErr = double.MaxValue;
        for (int i = 0; i < pos.Length; i++)
            for (int j = i + 2; j < pos.Length; j += 2) // 같은 쪽 두 개로 시작과 기울기를 정하고
                for (int r = (i + 1) % 2; r < pos.Length; r += 2) // 다른 쪽 하나로 시간차를 정한다
                {
                    double slope = (pos[j] - pos[i]) / (j - i); if (Math.Abs(slope) > maxSlope) continue;
                    double off = pos[r] - pos[i] - slope * (r - i); // 다른 쪽 - i쪽
                    int cnt = 0; double err = 0; var set = new bool[pos.Length];
                    for (int k = 0; k < pos.Length; k++)
                    {
                        double e = Math.Abs(pos[k] - pos[i] - slope * (k - i) - (k % 2 == i % 2 ? 0 : off));
                        if (e < tol) { set[k] = true; cnt++; err += e; }
                    }
                    if (cnt > okCount || (cnt == okCount && err < okErr)) { okCount = cnt; okErr = err; ok = set; }
                }
        int nl = 0, nr = 0; for (int k = 0; k < pos.Length; k++) if (ok[k]) { if (k % 2 == 0) nl++; else nr++; }
        double snr = Enumerable.Range(0, pos.Length).Where(k => ok[k]).Select(k => amp[k]).DefaultIfEmpty(0).Min() / floor;
        if (nl < MinGood || nr < MinGood || snr < 6)
            return new(false, 0, 0, Math.Min(nl, nr), snr, snr < 6
                ? "마이크에 시험음이 충분히 들리지 않았습니다. 마이크가 스피커 쪽을 향하게 하고, 볼륨을 올려 다시 해 보세요."
                : $"시험음이 고르게 들리지 않았습니다(왼쪽 {nl}/{Pairs}, 오른쪽 {nr}/{Pairs}). 다른 소리를 끄고 다시 해 보세요.");
        // 고른 처프만으로 최소제곱: 쪽마다 평균을 빼고 공통 기울기를 구한 뒤 시간차를 낸다
        double Mean(int side, Func<int, double> f) => Enumerable.Range(0, pos.Length).Where(k => ok[k] && k % 2 == side).Average(f);
        double ml = Mean(0, k => pos[k]), mr = Mean(1, k => pos[k]), kl = Mean(0, k => k), kr = Mean(1, k => k), sxy = 0, sxx = 0;
        for (int k = 0; k < pos.Length; k++) if (ok[k]) { double kk = k - (k % 2 == 0 ? kl : kr); sxy += kk * (pos[k] - (k % 2 == 0 ? ml : mr)); sxx += kk * kk; }
        double sl = sxy / sxx; delta = mr - ml - sl * (kr - kl);
        var res = Enumerable.Range(0, pos.Length).Where(k => ok[k]).Select(k => pos[k] - (k % 2 == 0 ? ml + sl * (k - kl) : mr + sl * (k - kr))).ToList();
        // 크기도 고른 처프만 쓴다(쪽마다 가운데 값)
        List<double> Db(int side) => Enumerable.Range(0, pos.Length).Where(k => ok[k] && k % 2 == side).Select(k => 20 * Math.Log10(amp[k])).Order().ToList();
        static double Med(List<double> v) => (v[(v.Count - 1) / 2] + v[v.Count / 2]) / 2;
        var dl = Db(0); var dr = Db(1);
        return new(true, delta, res.Max() - res.Min(), Math.Min(nl, nr), snr, "", Med(dl) - Med(dr), Math.Max(dl[^1] - dl[0], dr[^1] - dr[0]));
    }

    static float Dot(ReadOnlySpan<float> a, float[] b)
    {
        int vw = Vector<float>.Count, j = 0; var acc = Vector<float>.Zero;
        for (; j <= b.Length - vw; j += vw) acc += new Vector<float>(a.Slice(j, vw)) * new Vector<float>(b, j);
        float s = Vector.Dot(acc, Vector<float>.One);
        for (; j < b.Length; j++) s += a[j] * b[j];
        return s;
    }

    /// <summary>저장해 둔 녹음을 다시 분석한다(시험용).</summary>
    public static Result AnalyzeFile(string path)
    {
        var x = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(path)).ToArray();
        return Analyze(x, int.Parse(Path.GetFileNameWithoutExtension(path).Split('_')[^1]));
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

    // 믿을 수 있는 측정의 기준: 쪽마다 처프 6개 가운데 4개 이상이 0.1ms 안에서 같은 답을 내야 한다(Analyze).
    // 그래서 튄 처프나 잡음은 이미 걸러졌고, 여기서는 시험음이 너무 작은 경우와 크기가 널뛰는 경우만 더 거른다.
    const int MinGood = 4;
    const double MinSnr = 40, MaxLevelDb = 10;
    const double MaxLevelSpreadDb = 3;

    /// <summary>
    /// 재고 → 적용하고 → 다시 재서 남은 차이를 확인한다(최대 4번).
    /// 2026-12-22 시험: 측정 자체는 ±0.03ms로 반복되고 싱크 변경도 그만큼 정확히 반영되지만,
    /// 두 모니터의 실제 지연 차이가 6초마다 0.04ms쯤씩 스스로 움직였다(장치 쪽, 이 앱의 버퍼는 ±0.02ms 안).
    /// 그래서 0.05ms 안으로 들어오는 것을 목표로 한 번 더 재고, 그보다 더 정밀하게는 맞추지 않는다.
    /// 싱크만·크기만 고르면 고르지 않은 쪽은 값도 바꾸지 않고, 그쪽 측정이 나쁘다는 이유로 거부하지도 않는다.
    /// 믿을 수 없는 측정은 버리고 다시 잰다. 멈추거나, 한 번도 제대로 재지 못하고 세 번 실패하면 맞추기 전 값으로 되돌린다.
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
        Result? last = null; bool verified = false; int bad = 0; string badWhy = "";
        for (int round = 1; round <= 4;)
        {
            progress(bad == 0 ? $"측정 {round}회차..." : $"측정 {round}회차 (시끄러워서 다시 재는 중)...");
            Result r;
            try { r = Measure(eng, mic, ct); }
            catch (OperationCanceledException) { return Revert("멈췄습니다."); }
            catch (Exception ex) { Log.Write("autosync failed: " + ex); return Revert($"마이크를 쓸 수 없습니다({ex.Message}). Windows 설정의 마이크 권한과 연결을 확인해 주세요."); }
            Log.Write($"autosync {target} round {round}: ok={r.Ok} delta={r.DeltaMs:0.000}ms spread={r.SpreadMs:0.000}ms good={r.Pairs}/{Pairs} level={r.LevelDb:+0.00;-0.00}dB(±{r.LevelSpreadDb:0.00}) snr={r.Snr:0.0} sync={s.SyncMs:0.00} bal={s.BalanceDb:0.0} {r.Message}");
            string? why = !r.Ok ? r.Message
                : r.Snr < MinSnr ? $"시험음이 잡음보다 {r.Snr:0}배밖에 크지 않아 믿을 수 없습니다. 다른 소리를 끄고 다시 해 보세요."
                : matchLevel && r.LevelSpreadDb > MaxLevelSpreadDb ? $"소리 크기가 {r.LevelSpreadDb:0.0} dB나 흔들려 믿을 수 없습니다. 다른 소리를 끄고 다시 해 보세요." : null;
            if (why != null)
            {
                // 잠깐 시끄러웠을 수 있으니 그 회차만 버리고 다시 잰다. 세 번 실패하면 그만둔다.
                badWhy = why;
                if (++bad >= 3) { if (last == null) return Revert(why); break; }
                continue;
            }
            if (matchLevel && Math.Abs(s.BalanceDb + r.LevelDb) > MaxLevelDb)
                return Revert($"{(r.LevelDb < 0 ? "왼쪽" : "오른쪽")} 스피커가 마이크에 {Math.Abs(r.LevelDb):0.0} dB나 작게 들립니다. 마이크가 한쪽으로 치우쳤거나, 그 스피커 자체의 볼륨이 낮은지 확인해 주세요.");
            last = r; round++;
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
        if (bad >= 3) lines.Add("맞춘 뒤 확인 측정은 시끄러워서 하지 못했습니다.");
        return (true, string.Join("\n", lines));
    }

    public static string DescribeDb(double db) =>
        Math.Abs(db) < 0.05 ? "균형 (0 dB)" : db > 0 ? $"왼쪽 {db:0.0} dB 줄임" : $"오른쪽 {-db:0.0} dB 줄임";

    public static string Describe(double ms) =>
        Math.Abs(ms) < 0.005 ? "0 ms" : ms > 0 ? $"왼쪽 {ms:0.00} ms 늦춤" : $"오른쪽 {-ms:0.00} ms 늦춤";
}
