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
                string med = d.Count > 0 ? $"{d[d.Count / 2]:0.000}" : "n/a";
                string rng = d.Count > 0 ? $"{d[0]:0.000}~{d[^1]:0.000}" : "";
                Log.Write($"{title}: 설정 {sync:+0;-0;0}ms → 측정 (왼쪽-오른쪽) 중앙값 {med} ms, 범위 {rng}, 표본 {d.Count} | fill L={eng.Left.FillMs:0.0} R={eng.Right.FillMs:0.0} underruns={eng.Left.Underruns}/{eng.Right.Underruns}");
            }
            Phase("기준", 0, 4);
            Phase("왼쪽 늦춤", 30, 4);
            Phase("오른쪽 늦춤", -20, 4);
            Phase("미세", 3, 4);
            Phase("0.01ms 단위", 3.37, 4);
            Phase("0.01ms 단위 2", -1.23, 4);
            Phase("다시 0", 0, 4);
            cap.StopRecording();
            Log.Write("done. failed=" + eng.Failed);
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }
    /// <summary>
    /// 실제 확인: 기본 장치로 작은 소리(왼쪽만→오른쪽만)를 내고 두 모니터를 루프백으로 녹음해 소리가 어디로 갔는지,
    /// 가상 장치 볼륨을 절반으로 내렸을 때 줄어드는지 잰다. 결과는 probe.txt.
    /// </summary>
    public static int LiveProbe(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "probe.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var st = Settings.Load();
            using var en = new MMDeviceEnumerator();
            var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            Log.Write("기본 장치: " + def.FriendlyName);
            var L = Devices.Find(DataFlow.Render, st.LeftName)!; var R = Devices.Find(DataFlow.Render, st.RightName)!;
            long nl = 0, nr = 0; var gate = new object();
            using var cl = new WasapiLoopbackCapture(L); using var cr = new WasapiLoopbackCapture(R);
            double sl = 0, cl2 = 0, sr = 0, cr2 = 0; long il = 0, ir = 0;
            void Acc(WaveInEventArgs e, ref double s, ref double c, ref long n, ref long idx)
            {
                for (int i = 0; i + 8 <= e.BytesRecorded; i += 8, idx++, n++)
                {
                    double v = (BitConverter.ToSingle(e.Buffer, i) + BitConverter.ToSingle(e.Buffer, i + 4)) / 2;
                    double w = 2 * Math.PI * 1000 * idx / 48000.0; s += v * Math.Sin(w); c += v * Math.Cos(w);
                }
            }
            cl.DataAvailable += (_, e) => { lock (gate) Acc(e, ref sl, ref cl2, ref nl, ref il); };
            cr.DataAvailable += (_, e) => { lock (gate) Acc(e, ref sr, ref cr2, ref nr, ref ir); };
            cl.StartRecording(); cr.StartRecording();
            var vol = def.AudioEndpointVolume; float orig = vol.MasterVolumeLevelScalar; bool origMute = vol.Mute;
            (double, double) Play(bool left, bool right)
            {
                var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                var buf = new NAudio.Wave.BufferedWaveProvider(fmt);
                var samples = new float[48000 * 2 * 6 / 10];
                for (int i = 0; i < samples.Length / 2; i++) { float s = 0.05f * (float)Math.Sin(2 * Math.PI * 1000 * i / 48000.0); samples[2 * i] = left ? s : 0; samples[2 * i + 1] = right ? s : 0; }
                var bytes = new byte[samples.Length * 4]; Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length); buf.AddSamples(bytes, 0, bytes.Length);
                using var o = new WasapiOut(def, AudioClientShareMode.Shared, true, 30); o.Init(buf); o.Play();
                Thread.Sleep(250); lock (gate) { sl = cl2 = sr = cr2 = 0; nl = nr = 0; }
                Thread.Sleep(300);
                double a, b; lock (gate) { a = nl > 0 ? 2 * Math.Sqrt(sl * sl + cl2 * cl2) / nl : 0; b = nr > 0 ? 2 * Math.Sqrt(sr * sr + cr2 * cr2) / nr : 0; }
                Thread.Sleep(300); o.Stop(); Thread.Sleep(300);
                return (a, b);
            }
            vol.Mute = false;
            var p1 = Play(true, false); Log.Write($"왼쪽 소리만: 왼쪽 모니터 RMS {p1.Item1:0.0000}, 오른쪽 모니터 {p1.Item2:0.0000} (볼륨 {orig:0.00})");
            var p2 = Play(false, true); Log.Write($"오른쪽 소리만: 왼쪽 모니터 {p2.Item1:0.0000}, 오른쪽 모니터 {p2.Item2:0.0000}");
            vol.MasterVolumeLevelScalar = orig * 0.5f; Thread.Sleep(300);
            var p3 = Play(true, false); Log.Write($"볼륨 절반({vol.MasterVolumeLevelScalar:0.00}, {vol.MasterVolumeLevel:0.0}dB): 왼쪽 모니터 {p3.Item1:0.0000} → 비율 {p3.Item1 / Math.Max(1e-9, p1.Item1):0.000}");
            vol.Mute = true; Thread.Sleep(300);
            var p4 = Play(true, false); Log.Write($"음소거: 왼쪽 모니터 {p4.Item1:0.0000}");
            vol.MasterVolumeLevelScalar = orig; vol.Mute = origMute;
            cl.StopRecording(); cr.StopRecording();
            Log.Write($"볼륨 원래대로 {orig:0.00}");
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }
    /// <summary>실제 모니터와 마이크로 자동 싱크를 돌려 본다(설정은 저장하지 않음). 결과는 autosync.txt.</summary>
    public static int AutoSyncTest(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "autosync.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load();
            if (args.Length > 1) s.SyncMs = double.Parse(args[1]);
            var mic = AutoSync.DefaultMic() ?? throw new Exception("마이크 없음");
            Log.Write($"마이크: {mic.FriendlyName}, 시작 싱크 {s.SyncMs:0.00}");
            var gen = new GeneratorSource { Level = 0 };
            using var eng = new Engine(gen, Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
            eng.Start(); Thread.Sleep(800);
            var (ok, msg) = AutoSync.Calibrate(eng, s, mic, () => eng.Apply(s), m => Log.Write(m));
            Log.Write($"결과 ok={ok}: {msg}");
            // 한 번 더 재서 반복성 확인
            var r = AutoSync.Measure(eng, mic);
            Log.Write($"확인 측정: ok={r.Ok} 남은 차이 {r.DeltaMs:0.000} ms, 흔들림 {r.SpreadMs:0.000} ms, SNR {r.Snr:0}");
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }
}