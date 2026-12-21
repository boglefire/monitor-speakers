using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MonitorSpeakers;

/// <summary>
/// 소리가 실제로 나지 않는 장치 두 개로 엔진을 돌려 보고, 각 장치의 소리를 루프백으로 다시 녹음해
/// 신호 경로·채널 나눔·싱크 지연 반영·버퍼 안정성을 확인한다. 결과는 selftest.txt.
/// 사용: --selftest "왼쪽장치" "오른쪽장치" 초
/// </summary>
static class SelfTest
{
    public static int ListDevices()
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "devices.txt");
        File.WriteAllText(Log.FilePath, "");
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
            foreach (var d in Devices.List(flow))
            {
                var mf = d.AudioClient.MixFormat;
                Log.Write($"{flow} | {d.FriendlyName} | {mf.SampleRate}Hz {mf.Channels}ch | hwvol={d.AudioEndpointVolume.HardwareSupport} vol={d.AudioEndpointVolume.MasterVolumeLevelScalar:0.00} mute={d.AudioEndpointVolume.Mute}");
            }
        return 0;
    }

    sealed class Probe
    {
        public readonly string Name; public double SumSq, SumDiffSq; public long N;
        public readonly List<double> Onsets = new(); double lastOnset = -1;
        public Probe(string n) => Name = n;
        public void Add(WaveInEventArgs e, WaveFormat f, double arrivalMs)
        {
            int ch = f.Channels; int frames = e.BytesRecorded / (4 * ch);
            for (int i = 0; i < frames; i++)
            {
                float a = BitConverter.ToSingle(e.Buffer, (i * ch) * 4);
                float b = ch > 1 ? BitConverter.ToSingle(e.Buffer, (i * ch + 1) * 4) : a;
                SumSq += a * a + b * b; SumDiffSq += (a - b) * (a - b); N++;
                if (Math.Abs(a) > 0.2 || Math.Abs(b) > 0.2)
                {
                    double t = arrivalMs - (frames - i) * 1000.0 / f.SampleRate;
                    if (lastOnset < 0 || t - lastOnset > 200) { Onsets.Add(t); }
                    lastOnset = t;
                }
            }
        }
        public string Summary() => N == 0 ? $"{Name}: 데이터 없음" :
            $"{Name}: RMS={Math.Sqrt(SumSq / (2 * N)):0.0000}, 좌우차 RMS={Math.Sqrt(SumDiffSq / N):0.0000}, 딸깍 {Onsets.Count}회";
        public void Reset() { SumSq = SumDiffSq = 0; N = 0; Onsets.Clear(); lastOnset = -1; }
    }

    static double MeanOffset(Probe a, Probe b)
    {
        var diffs = new List<double>();
        foreach (var t in a.Onsets)
        {
            var near = b.Onsets.OrderBy(x => Math.Abs(x - t)).FirstOrDefault(double.NaN);
            if (!double.IsNaN(near) && Math.Abs(near - t) < 200) diffs.Add(t - near);
        }
        if (diffs.Count == 0) return double.NaN;
        diffs.Sort();
        return diffs[diffs.Count / 2];
    }

    public static int Run(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "selftest.txt");
        File.WriteAllText(Log.FilePath, "");
        string ln = args.Length > 1 ? args[1] : "Realtek Digital Output";
        string rn = args.Length > 2 ? args[2] : "Voicemeeter In 5";
        int secs = args.Length > 3 ? int.Parse(args[3]) : 20;
        try
        {
            var left = Devices.Find(DataFlow.Render, ln) ?? throw new Exception("no " + ln);
            var right = Devices.Find(DataFlow.Render, rn) ?? throw new Exception("no " + rn);
            var s = new Settings { Mode = RouteMode.WideStereo, SyncMs = 0, BufferMs = 25 };
            var gen = new GeneratorSource();
            using var eng = new Engine(gen, left, right, s);
            eng.TestClick = true;

            var sw = Stopwatch.StartNew();
            var pl = new Probe("왼쪽 장치"); var pr = new Probe("오른쪽 장치");
            var gate = new object();
            using var capL = new WasapiLoopbackCapture(Devices.Find(DataFlow.Render, ln)!);
            using var capR = new WasapiLoopbackCapture(Devices.Find(DataFlow.Render, rn)!);
            capL.DataAvailable += (_, e) => { var t = sw.Elapsed.TotalMilliseconds; lock (gate) pl.Add(e, capL.WaveFormat, t); };
            capR.DataAvailable += (_, e) => { var t = sw.Elapsed.TotalMilliseconds; lock (gate) pr.Add(e, capR.WaveFormat, t); };
            capL.StartRecording(); capR.StartRecording();
            eng.Start();

            void Phase(string title, int seconds)
            {
                lock (gate) { pl.Reset(); pr.Reset(); }
                for (int i = 0; i < seconds; i++)
                {
                    Thread.Sleep(1000);
                    Log.Write($"  [{title}] fill L={eng.Left.FillMs:0.0}ms R={eng.Right.FillMs:0.0}ms adj L={eng.Left.Adjust * 100:+0.0000;-0.0000}% R={eng.Right.Adjust * 100:+0.0000;-0.0000}% underruns={eng.Left.Underruns}/{eng.Right.Underruns} hard={eng.Left.HardCorrections}/{eng.Right.HardCorrections}");
                }
                lock (gate)
                {
                    Log.Write($"{title}: {pl.Summary()} | {pr.Summary()} | 왼쪽-오른쪽 딸깍 시간차(중앙값) {MeanOffset(pl, pr):0.0} ms");
                }
            }

            int ph = Math.Max(4, secs / 4);
            Phase("넓은 스테레오, 싱크 0", ph);
            s.SyncMs = 30; eng.Apply(s);
            Phase("넓은 스테레오, 왼쪽 +30ms", ph);
            s.SyncMs = -20; eng.Apply(s);
            Phase("넓은 스테레오, 오른쪽 +20ms", ph);
            s.SyncMs = 0; s.Mode = RouteMode.Same; eng.Apply(s);
            Phase("같은 소리, 싱크 0", ph);
            capL.StopRecording(); capR.StopRecording();
            Log.Write("done. failed=" + eng.Failed + " " + eng.FailReason);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("selftest error: " + ex);
            return 1;
        }
    }
    /// <summary>
    /// 같은 장치에 출력 두 개를 내보내되 한쪽은 왼쪽 채널, 다른 쪽은 오른쪽 채널에만 쓰게 하고,
    /// 그 장치를 루프백으로 녹음해 두 채널의 딸깍 시간차를 샘플 단위로 잰다. 싱크 설정이 정확히 반영되는지 확인한다.
    /// </summary>
    public static int RunSingle(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "selftest_single.txt");
        File.WriteAllText(Log.FilePath, "");
        string dn = args.Length > 1 ? args[1] : "Realtek Digital Output";
        try
        {
            var dev = Devices.Find(DataFlow.Render, dn) ?? throw new Exception("no " + dn);
            var s = new Settings { Mode = RouteMode.WideStereo, SyncMs = 0, BufferMs = 25 };
            var gen = new GeneratorSource();
            using var eng = new Engine(gen, Devices.Find(DataFlow.Render, dn)!, Devices.Find(DataFlow.Render, dn)!, s);
            void Maps() { eng.Left.Map = (l, r) => (l, 0); eng.Right.Map = (l, r) => (0, r); }
            Maps();
            eng.TestClick = true;
            var onsL = new List<long>(); var onsR = new List<long>();
            long pos = 0, lastL = -100000, lastR = -100000; var gate = new object();
            using var cap = new WasapiLoopbackCapture(dev);
            int rate = cap.WaveFormat.SampleRate, ch = cap.WaveFormat.Channels;
            cap.DataAvailable += (_, e) =>
            {
                lock (gate)
                {
                    int frames = e.BytesRecorded / (4 * ch);
                    for (int i = 0; i < frames; i++, pos++)
                    {
                        float a = BitConverter.ToSingle(e.Buffer, i * ch * 4), b = BitConverter.ToSingle(e.Buffer, (i * ch + 1) * 4);
                        if (Math.Abs(a) > 0.2) { if (pos - lastL > rate / 5) onsL.Add(pos); lastL = pos; }
                        if (Math.Abs(b) > 0.2) { if (pos - lastR > rate / 5) onsR.Add(pos); lastR = pos; }
                    }
                }
            };
            cap.StartRecording(); eng.Start();
            void Phase(string title, double sync, int seconds)
            {
                s.SyncMs = sync; eng.Apply(s); Maps();
                Thread.Sleep(1500); // 맞춤 직후 안정 시간
                lock (gate) { onsL.Clear(); onsR.Clear(); }
                Thread.Sleep(seconds * 1000);
                List<double> d = new();
                lock (gate)
                    foreach (var t in onsL)
                    {
                        long near = onsR.OrderBy(x => Math.Abs(x - t)).DefaultIfEmpty(long.MinValue).First();
                        if (near != long.MinValue && Math.Abs(near - t) < rate / 5) d.Add((t - near) * 1000.0 / rate);
                    }
                d.Sort();
                string med = d.Count > 0 ? $"{d[d.Count / 2]:0.00}" : "n/a";
                string rng = d.Count > 0 ? $"{d[0]:0.00}~{d[^1]:0.00}" : "";
                Log.Write($"{title}: 설정 {sync:+0;-0;0}ms → 측정 (왼쪽-오른쪽) 중앙값 {med} ms, 범위 {rng}, 표본 {d.Count} | fill L={eng.Left.FillMs:0.0} R={eng.Right.FillMs:0.0} underruns={eng.Left.Underruns}/{eng.Right.Underruns}");
            }
            Phase("기준", 0, 4);
            Phase("왼쪽 늦춤", 30, 4);
            Phase("오른쪽 늦춤", -20, 4);
            Phase("미세", 3, 4);
            Phase("다시 0", 0, 4);
            cap.StopRecording();
            Log.Write("done. failed=" + eng.Failed);
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }
}