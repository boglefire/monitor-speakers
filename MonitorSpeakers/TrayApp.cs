using System.Diagnostics;
using System.Drawing.Drawing2D;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace MonitorSpeakers;

public sealed class TrayApp : ApplicationContext
{
    readonly Settings s = Settings.Load();
    readonly NotifyIcon icon;
    readonly System.Windows.Forms.Timer tick = new() { Interval = 100 };
    readonly MMDeviceEnumerator enumr = new();
    Engine? engine;
    MMDeviceNotificationClient? notify;
    MMDevice? virtRender, leftDev;
    AudioEndpointVolume? vol;
    bool softwareVolume; // true면 Windows가 이미 볼륨을 적용했으므로 앱은 건드리지 않는다
    string status = "시작 중";
    DateTime nextTry = DateTime.MinValue;
    volatile bool devicesChanged;
    DateTime devicesChangedAt;
    SyncForm? syncForm;
    readonly SynchronizationContext ui;

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "MonitorSpeakers";

    public TrayApp()
    {
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        icon = new NotifyIcon { Icon = MakeIcon(), Visible = true, Text = "모니터 스피커" };
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowSync(); };
        icon.ContextMenuStrip = new ContextMenuStrip();
        icon.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        BuildMenu();
        try
        {
            notify = enumr.CreateNotificationClient(false);
            notify.DeviceStateChanged += (_, e) => Changed(e.DeviceId);
            notify.DeviceRemoved += (_, e) => Changed(e.DeviceId);
        }
        catch (Exception ex) { Log.Write("notify reg failed: " + ex.Message); }
        tick.Tick += (_, _) => OnTick();
        tick.Start();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => RestoreDefault();
        Application.ApplicationExit += (_, _) => { if (s.Enabled) { /* 종료 메뉴에서 처리 */ } };
        // 끄기·재부팅·로그아웃 때 기본 장치를 왼쪽 스피커로 돌려 둔다.
        // 다음 부팅 때 이 앱이 뜨기 전(시작 프로그램은 1~2분 늦게 뜰 수 있음)에도 소리가 끊기지 않게 하려는 것.
        Microsoft.Win32.SystemEvents.SessionEnding += (_, e) => { ending = sessionEnding = true; Log.Write($"session ending ({e.Reason})"); StopEngine(); RestoreDefault(); };
        // 다른 프로그램이 막거나 사용자가 취소해 Windows 종료가 취소되면 다시 시작한다. 없으면 앱이 멈춘 채 남는다.
        sessionWatch = new SessionWatch(() =>
        {
            if (!sessionEnding) return;
            ending = sessionEnding = false; nextTry = DateTime.MinValue;
            Log.Write("session end cancelled, resuming");
        });
        Log.Write("app started");
    }

    // ---------- 메뉴 ----------
    void BuildMenu()
    {
        var m = icon.ContextMenuStrip!;
        m.Items.Clear();
        m.Items.Add(new ToolStripMenuItem(status) { Enabled = false });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem("켜기", null, (_, _) => SetEnabled(!s.Enabled)) { Checked = s.Enabled });
        m.Items.Add(new ToolStripMenuItem("넓은 스테레오 (왼쪽 스피커=왼쪽 소리)", null, (_, _) => SetMode(RouteMode.WideStereo)) { Checked = s.Mode == RouteMode.WideStereo });
        m.Items.Add(new ToolStripMenuItem("두 스피커 같은 소리", null, (_, _) => SetMode(RouteMode.Same)) { Checked = s.Mode == RouteMode.Same });
        m.Items.Add(new ToolStripMenuItem("설정·싱크 맞추기...", null, (_, _) => ShowSync()) { Font = new Font(m.Font, FontStyle.Bold) });
        m.Items.Add(new ToolStripSeparator());
        var dev = new ToolStripMenuItem("장치");
        dev.DropDownItems.Add(DeviceMenu("왼쪽 스피커", DataFlow.Render, DeviceSlot.Left));
        dev.DropDownItems.Add(DeviceMenu("오른쪽 스피커", DataFlow.Render, DeviceSlot.Right));
        dev.DropDownItems.Add(new ToolStripMenuItem("왼쪽/오른쪽 바꾸기", null, (_, _) => SwapSides()));
        dev.DropDownItems.Add(new ToolStripSeparator());
        dev.DropDownItems.Add(DeviceMenu("가상 장치 (재생)", DataFlow.Render, DeviceSlot.VirtualRender));
        dev.DropDownItems.Add(DeviceMenu("가상 장치 (녹음)", DataFlow.Capture, DeviceSlot.VirtualCapture));
        m.Items.Add(dev);
        m.Items.Add(new ToolStripMenuItem("Windows 시작 시 자동 실행", null, (_, _) => SetAutostart(!IsAutostart())) { Checked = IsAutostart() });
        m.Items.Add(new ToolStripMenuItem("기록 파일 열기", null, (_, _) => { try { Process.Start(new ProcessStartInfo(Log.FilePath) { UseShellExecute = true }); } catch { } }));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(new ToolStripMenuItem("종료 (소리를 왼쪽 스피커로 되돌림)", null, (_, _) => Quit()));
    }

    ToolStripMenuItem DeviceMenu(string title, DataFlow flow, DeviceSlot slot)
    {
        var cur = DeviceName(slot);
        var item = new ToolStripMenuItem($"{title}: {(cur == "" ? "(고르지 않음)" : cur)}");
        try
        {
            foreach (var d in Devices.List(flow))
            {
                var name = d.FriendlyName;
                item.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, _) => SetDevice(slot, name)) { Checked = Devices.NameMatches(name, cur) });
            }
        }
        catch { }
        return item;
    }

    public string DeviceName(DeviceSlot slot) => slot switch
    {
        DeviceSlot.Left => s.LeftName,
        DeviceSlot.Right => s.RightName,
        DeviceSlot.VirtualRender => s.VirtualRenderName,
        _ => s.VirtualCaptureName,
    };

    /// <summary>장치를 바꾸고 엔진을 새 장치로 다시 시작한다. 바꾸기 전에 기본 장치를 옛 왼쪽 스피커로 돌려 두지 않는다(곧 다시 가상 장치로 잡힘).</summary>
    public void SetDevice(DeviceSlot slot, string name)
    {
        switch (slot)
        {
            case DeviceSlot.Left: s.LeftName = name; break;
            case DeviceSlot.Right: s.RightName = name; break;
            case DeviceSlot.VirtualRender: s.VirtualRenderName = name; break;
            default: s.VirtualCaptureName = name; break;
        }
        s.Save();
        Log.Write($"device {slot} -> {name}");
        Restart();
    }

    /// <summary>한쪽 스피커 확인음. 엔진이 돌면 실제 소리 길로, 아니면 그 장치에 직접 낸다.</summary>
    public string TestSpeaker(bool left)
    {
        if (engine != null) { engine.TestSide(left); return ""; }
        var name = left ? s.LeftName : s.RightName;
        var dev = string.IsNullOrEmpty(name) ? null : Devices.Find(DataFlow.Render, name);
        if (dev == null) return (left ? "왼쪽" : "오른쪽") + " 스피커 장치를 찾지 못했습니다.";
        new Thread(() =>
        {
            try
            {
                var fmt = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                var buf = new NAudio.Wave.BufferedWaveProvider(fmt);
                var w = Engine.Chime(48000, 0.3f); var st = new float[w.Length * 2];
                for (int i = 0; i < w.Length; i++) { st[2 * i] = w[i]; st[2 * i + 1] = w[i]; }
                var b = new byte[st.Length * 4]; Buffer.BlockCopy(st, 0, b, 0, b.Length); buf.AddSamples(b, 0, b.Length);
                using var o = new NAudio.Wave.WasapiOut(dev, AudioClientShareMode.Shared, true, 50); o.Init(buf); o.Play();
                Thread.Sleep(1200); o.Stop();
            }
            catch (Exception ex) { Log.Write("test speaker failed: " + ex.Message); }
        }) { IsBackground = true }.Start();
        return "엔진이 꺼져 있어 장치에 직접 냈습니다.";
    }
    public void SwapSides() { (s.LeftName, s.RightName) = (s.RightName, s.LeftName); s.Save(); Restart(); }

    void SetEnabled(bool on)
    {
        s.Enabled = on; s.Save();
        if (on) Restart();
        else { StopEngine(); RestoreDefault(); SetStatus("꺼짐 (소리는 왼쪽 스피커로)"); }
    }

    public void SetMode(RouteMode mode) { s.Mode = mode; s.Save(); engine?.Apply(s); }
    public void SetSync(double ms) { s.SyncMs = ms; s.Save(); engine?.Apply(s); }
    public void SetBalance(double db) { s.BalanceDb = db; s.Save(); }
    public void SetBuffer(int ms) { s.BufferMs = ms; s.Save(); engine?.Apply(s); }
    public void SaveSettings() => s.Save();
    public Icon TrayIcon => icon.Icon!;
    /// <summary>(상태 1=동작 0=꺼짐 -1=문제, 제목, 설명)</summary>
    public (int, string, string) StatusInfo()
    {
        if (!s.Enabled) return (0, "꺼짐", "소리는 왼쪽 스피커에서만 납니다. 트레이 메뉴의 '켜기'로 다시 켤 수 있습니다.");
        if (engine != null) return (1, "동작 중", $"{s.LeftName}  +  {s.RightName}");
        return (-1, "연결 안 됨", status);
    }

    public void ApplyLive() { s.Save(); engine?.Apply(s); }
    public Settings Settings => s;
    public Engine? CurrentEngine => engine;

    public void ShowSync()
    {
        if (syncForm == null || syncForm.IsDisposed) syncForm = new SyncForm(this);
        syncForm.Show(); syncForm.Activate();
    }

    public void Quit()
    {
        // 타이머를 먼저 멈춘다. 멈추지 않으면 종료 직후 타이머가 엔진을 다시 켜고
        // 기본 장치를 가상 장치로 되돌려, 종료 뒤 소리가 아무 데서도 안 나게 된다(2026-12-22 버그).
        ending = true;
        tick.Stop();
        try { syncForm?.Close(); } catch { }
        StopEngine();
        RestoreDefault();
        icon.Visible = false;
        try { notify?.Dispose(); } catch { }
        Log.Write("app exit");
        ExitThread();
    }

    // ---------- 엔진 ----------
    void Restart() { StopEngine(); nextTry = DateTime.MinValue; }

    void StopEngine()
    {
        engine?.Dispose(); engine = null;
        vol = null;
    }

    void TryStart()
    {
        StopEngine();
        try
        {
            virtRender = Devices.Find(DataFlow.Render, s.VirtualRenderName);
            var virtCap = Devices.Find(DataFlow.Capture, s.VirtualCaptureName);
            leftDev = Devices.Find(DataFlow.Render, s.LeftName);
            var right = Devices.Find(DataFlow.Render, s.RightName);
            if (virtRender == null || virtCap == null) { SetStatus($"가상 장치({s.VirtualRenderName}) 없음 · VB-CABLE 설치 필요"); return; }
            if (string.IsNullOrWhiteSpace(s.LeftName) || string.IsNullOrWhiteSpace(s.RightName)) { SetStatus("왼쪽·오른쪽 스피커를 설정 창에서 고르세요"); if (!askedForDevices) { askedForDevices = true; ShowSync(); } return; }
            if (leftDev == null || right == null)
            {
                bool useOne = UseOnlyOne(leftDev ?? right, virtRender);
                SetStatus(leftDev == null && right == null ? "두 스피커 모두 찾지 못함 (꺼져 있음?)"
                    : $"{(leftDev == null ? "왼쪽" : "오른쪽")} 스피커({(leftDev == null ? s.LeftName : s.RightName)})를 찾지 못함 (꺼져 있음?)" + (useOne ? $" · 그동안 {(leftDev == null ? "오른쪽" : "왼쪽")}에서만 소리가 납니다" : ""));
                return;
            }
            if (leftDev.ID == right.ID) { SetStatus("왼쪽과 오른쪽에 같은 장치가 골라져 있음"); return; }
            if (leftDev.ID == virtRender.ID || right.ID == virtRender.ID) { SetStatus("스피커로 가상 장치를 고를 수 없음"); return; }

            missingSince = null;
            s.RelaxAutoBuffer();
            var e = new Engine(new CaptureSource(virtCap, s.CaptureMs), leftDev, right, s);
            engine = e; // Start가 실패해도 아래 catch의 StopEngine이 정리한다
            e.Start();
            ourIds = [virtRender.ID, virtCap.ID, leftDev.ID, right.ID];
            HoldSpeakerVolumes(leftDev, right);

            vol = virtRender.AudioEndpointVolume;
            softwareVolume = ((int)vol.HardwareSupport & 1) == 0;
            Log.Write($"virtual volume hw-support={vol.HardwareSupport} (app applies volume: {!softwareVolume})");

            if (Devices.DefaultRenderId() != virtRender.ID)
            {
                Devices.SetDefault(virtRender.ID);
                Log.Write("default device -> " + virtRender.FriendlyName);
            }
            SetStatus("동작 중");
        }
        catch (Exception ex)
        {
            Log.Write("start failed: " + ex);
            SetStatus("시작 실패: " + ex.Message);
            StopEngine();
        }
    }

    DateTime? missingSince;
    /// <summary>
    /// 스피커 하나만 켜져 있으면 기본 장치를 그 스피커로 돌려 소리가 끊기지 않게 한다(가상 장치에 두면 아무 데서도 안 난다).
    /// 모니터가 차례로 켜지고 꺼지는 짧은 순간에는 바꾸지 않도록 4초 기다린다. 둘 다 돌아오면 TryStart가 가상 장치로 되돌린다.
    /// </summary>
    bool UseOnlyOne(MMDevice? only, MMDevice virt)
    {
        if (only == null) { missingSince = null; return false; }
        missingSince ??= DateTime.Now;
        if (DateTime.Now - missingSince < TimeSpan.FromSeconds(4)) return false;
        var def = Devices.DefaultRenderId();
        if (def == only.ID) return true;
        if (def != virt.ID) return false; // 사용자가 다른 장치를 골라 둠
        if (s.SpeakerVolumes.ContainsKey(only.ID)) { RestoreVolume(only.ID); s.Save(); }
        Devices.SetDefault(only.ID);
        Log.Write("one speaker missing, default device -> " + only.FriendlyName);
        return true;
    }

    /// <summary>
    /// 동작 중에는 두 스피커의 Windows 볼륨을 100(음소거 해제)으로 둔다. 전체 볼륨은 가상 장치 볼륨으로 이 앱이 조절한다.
    /// 그래야 꺼졌을 때 쓰려고 낮춰 둔 스피커 볼륨이 이 앱의 소리까지 줄이지 않는다.
    /// </summary>
    void HoldSpeakerVolumes(params MMDevice[] speakers)
    {
        try
        {
            bool changed = false;
            var keep = speakers.Select(d => d.ID).ToHashSet();
            foreach (var id in s.SpeakerVolumes.Keys.Where(k => !keep.Contains(k)).ToList())
                changed |= RestoreVolume(id);      // 더 이상 쓰지 않는 스피커는 바로 되돌림
            foreach (var d in speakers)
            {
                var v = d.AudioEndpointVolume;
                float level = v.MasterVolumeLevelScalar; bool mute = v.Mute;
                // 처음 잡을 때 원래 볼륨을 적는다. 이미 적혀 있는데 100이 아니면 동작 중에 사용자가 바꾼 것이므로 그 값으로 고쳐 적는다.
                if (!s.SpeakerVolumes.TryGetValue(d.ID, out var old) || level < 0.999f || (mute && !old.Mute))
                {
                    s.SpeakerVolumes[d.ID] = new SavedVolume(old != null && level >= 0.999f ? old.Level : level, mute);
                    Log.Write($"speaker volume saved: {d.FriendlyName} {s.SpeakerVolumes[d.ID].Level * 100:0}{(mute ? " muted" : "")}");
                    changed = true;
                }
            }
            if (changed) s.Save(); // 100으로 올리기 전에 적어 둔다. 바로 뒤에 꺼져도 원래 값을 잃지 않는다.
            foreach (var d in speakers)
            {
                var v = d.AudioEndpointVolume;
                if (v.MasterVolumeLevelScalar < 0.999f) v.MasterVolumeLevelScalar = 1f;
                if (v.Mute) v.Mute = false;
            }
        }
        catch (Exception ex) { Log.Write("hold volume failed: " + ex.Message); }
    }

    /// <summary>적어 둔 볼륨으로 되돌린다. 스피커가 꺼져 있으면 지우지 않고 남겨 다음에 되돌린다.</summary>
    bool RestoreVolume(string id)
    {
        if (!s.SpeakerVolumes.TryGetValue(id, out var saved)) return false;
        try
        {
            var d = Devices.List(DataFlow.Render).FirstOrDefault(x => x.ID == id);
            if (d == null) return false;
            var v = d.AudioEndpointVolume;
            // 동작 중에 사용자가 그 스피커 볼륨을 직접 바꿨다면 그 값을 존중한다.
            if (v.MasterVolumeLevelScalar >= 0.999f) v.MasterVolumeLevelScalar = saved.Level;
            if (!v.Mute) v.Mute = saved.Mute;
            Log.Write($"speaker volume restored: {d.FriendlyName} {v.MasterVolumeLevelScalar * 100:0}{(v.Mute ? " muted" : "")}");
            return s.SpeakerVolumes.Remove(id);
        }
        catch (Exception ex) { Log.Write("restore volume failed: " + ex.Message); return false; }
    }

    void RestoreDefault()
    {
        if (s.SpeakerVolumes.Count > 0)
        {
            foreach (var id in s.SpeakerVolumes.Keys.ToList()) RestoreVolume(id);
            s.Save();
        }
        try
        {
            // 왼쪽이 꺼져 있으면 오른쪽으로라도 돌린다. 가상 장치에 두면 아무 데서도 소리가 나지 않는다.
            var l = Devices.Find(DataFlow.Render, s.LeftName) ?? Devices.Find(DataFlow.Render, s.RightName);
            var v = Devices.Find(DataFlow.Render, s.VirtualRenderName);
            if (l != null && (v == null || Devices.DefaultRenderId() == v.ID))
            {
                Devices.SetDefault(l.ID);
                Log.Write("default device restored -> " + l.FriendlyName);
            }
        }
        catch { }
    }

    bool ending, sessionEnding;
    readonly SessionWatch sessionWatch;
    /// <summary>Windows 종료가 취소됐다는 신호(WM_ENDSESSION, wParam 0)를 받는 보이지 않는 창.</summary>
    sealed class SessionWatch : NativeWindow
    {
        readonly Action cancelled;
        public SessionWatch(Action cancelled) { this.cancelled = cancelled; CreateHandle(new CreateParams { Caption = "MonitorSpeakers.Session" }); }
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x16 && m.WParam == IntPtr.Zero) cancelled();
        }
    }
    bool askedForDevices;
    void OnTick()
    {
        if (!s.Enabled || ending) return;
        if (devicesChanged && DateTime.Now - devicesChangedAt > TimeSpan.FromSeconds(1.5))
        {
            devicesChanged = false; Log.Write("devices changed, restarting"); Restart();
        }
        if (engine is { Failed: true })
        {
            SetStatus("다시 연결 중: " + engine.FailReason);
            StopEngine(); nextTry = DateTime.Now.AddSeconds(2);
        }
        if (engine == null && DateTime.Now >= nextTry)
        {
            TryStart();
            if (engine == null) nextTry = DateTime.Now.AddSeconds(3);
        }
        if (engine != null)
        {
            while (engine.Notes.TryDequeue(out var note)) Log.Write(note);
            if (engine.SettingsDirty) { engine.SettingsDirty = false; s.Save(); }
        }
        if (engine != null && vol != null)
        {
            try
            {
                float g = 1f;
                if (!softwareVolume) g = vol.Mute ? 0f : (float)Math.Pow(10, vol.MasterVolumeLevel / 20.0);
                engine.Left.Gain = g * s.LeftTrim; engine.Right.Gain = g * s.RightTrim;
            }
            catch { }
        }
    }

    void SetStatus(string text)
    {
        if (status == text) return;
        status = text;
        var t = "모니터 스피커 · " + text;
        icon.Text = t.Length > 127 ? t[..127] : t;
    }

    // ---------- 자동 실행 ----------
    public static bool IsAutostart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunName) is string;
    }

    public void SetAutostart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(RunName, false);
    }

    // ---------- 장치 변화 알림 (COM 스레드) ----------
    volatile string[] ourIds = [];
    void Changed(string id) { if (engine != null && ourIds.Contains(id)) { devicesChangedAt = DateTime.Now; devicesChanged = true; } }

    /// <summary>실행 파일에 넣은 app.ico에서 알림 영역 크기(화면 배율 반영)에 맞는 그림을 고른다.</summary>
    static Icon MakeIcon()
    {
        using var st = typeof(TrayApp).Assembly.GetManifestResourceStream("app.ico")!;
        int px = (int)Math.Round(16 * (DeviceDpi() / 96.0));
        return new Icon(st, px, px);
    }
    static int DeviceDpi() { using var g = Graphics.FromHwnd(IntPtr.Zero); return (int)g.DpiX; }
    /// <summary>창 제목줄·작업 표시줄용 전체 아이콘.</summary>
    public static Icon AppIcon()
    {
        using var st = typeof(TrayApp).Assembly.GetManifestResourceStream("app.ico")!;
        return new Icon(st);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { sessionWatch.DestroyHandle(); StopEngine(); icon.Dispose(); tick.Dispose(); }
        base.Dispose(disposing);
    }
}
