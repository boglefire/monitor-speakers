namespace MonitorSpeakers;

/// <summary>
/// 설정 창. 모든 배치는 TableLayoutPanel/FlowLayoutPanel의 자동 크기로 잡아 화면 배율(125~200%)에서도 잘리지 않는다.
/// </summary>
public sealed class SyncForm : Form
{
    readonly TrayApp app;
    readonly Label statusDot, statusText, statusSub, syncBig, balBig, autoMsg, stats;
    readonly TrackBar balBar;
    readonly NumericUpDown balNum;
    readonly RadioButton wide, same;
    readonly TrackBar bar;
    readonly NumericUpDown num;
    readonly Button autoBtn, zeroBtn;
    readonly CheckBox autostart;
    readonly Button clickBtn;
    bool clickOn;
    readonly ComboBox buffer;
    readonly System.Windows.Forms.Timer t = new() { Interval = 500 };
    bool updating, busy;

    static readonly Color Muted = Color.FromArgb(110, 110, 110);
    static readonly Color Accent = Color.FromArgb(0, 103, 192);

    public SyncForm(TrayApp app)
    {
        this.app = app;
        Text = "모니터 스피커";
        Icon = app.TrayIcon;
        Font = new Font("맑은 고딕", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Color.White;
        Padding = new Padding(18, 14, 18, 14);

        var root = Column();
        root.MinimumSize = new Size(460, 0);

        // ── 상태
        statusDot = new Label { Text = "●", AutoSize = true, Font = new Font(Font.FontFamily, 13f), Margin = new Padding(0, 0, 4, 0) };
        statusText = new Label { AutoSize = true, Font = new Font(Font.FontFamily, 12f, FontStyle.Bold), Margin = new Padding(0, 2, 0, 0) };
        root.Controls.Add(Row(statusDot, statusText));
        statusSub = Small("");
        root.Controls.Add(statusSub);

        // ── 소리 방식
        root.Controls.Add(Header("소리 방식"));
        wide = new RadioButton { Text = "넓은 스테레오  (왼쪽 모니터 = 왼쪽 소리, 오른쪽 모니터 = 오른쪽 소리)", AutoSize = true, Margin = new Padding(2, 2, 0, 0) };
        same = new RadioButton { Text = "두 모니터에서 같은 소리", AutoSize = true, Margin = new Padding(2, 2, 0, 0) };
        wide.CheckedChanged += (_, _) => { if (!updating && wide.Checked) app.SetMode(RouteMode.WideStereo); };
        same.CheckedChanged += (_, _) => { if (!updating && same.Checked) app.SetMode(RouteMode.Same); };
        root.Controls.Add(wide); root.Controls.Add(same);

        // ── 싱크
        root.Controls.Add(Header("싱크 (두 모니터 소리가 동시에 들리게)"));
        syncBig = new Label { AutoSize = false, Dock = DockStyle.Fill, Height = 34, TextAlign = ContentAlignment.MiddleCenter, Font = new Font(Font.FontFamily, 14f, FontStyle.Bold), ForeColor = Accent, Margin = new Padding(0, 4, 0, 0) };
        root.Controls.Add(syncBig);
        bar = new TrackBar { Minimum = -1000, Maximum = 1000, TickFrequency = 100, SmallChange = 1, LargeChange = 10, Dock = DockStyle.Fill, AutoSize = true };
        bar.ValueChanged += (_, _) => { if (!updating) SetSync(bar.Value / 10.0); };
        root.Controls.Add(bar);
        var ends = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        ends.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); ends.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        ends.Controls.Add(new Label { Text = "◀ 오른쪽 모니터 늦춤", AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Left });
        ends.Controls.Add(new Label { Text = "왼쪽 모니터 늦춤 ▶", AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Right });
        root.Controls.Add(ends);

        num = new NumericUpDown { DecimalPlaces = 2, Increment = 0.01m, Minimum = -200, Maximum = 200, Width = 110, TextAlign = HorizontalAlignment.Right, Margin = new Padding(6, 4, 6, 0) };
        num.ValueChanged += (_, _) => { if (!updating) SetSync((double)num.Value); };
        var fine = Flow();
        fine.Controls.Add(StepButton("−1", -1)); fine.Controls.Add(StepButton("−0.1", -0.1));
        fine.Controls.Add(num); fine.Controls.Add(new Label { Text = "ms", AutoSize = true, Margin = new Padding(0, 8, 6, 0) });
        fine.Controls.Add(StepButton("+0.1", 0.1)); fine.Controls.Add(StepButton("+1", 1));
        fine.Controls.Add(ZeroButton(() => SetSync(0)));
        fine.Anchor = AnchorStyles.None;
        root.Controls.Add(fine);

        // ── 소리 크기
        root.Controls.Add(Header("소리 크기 (두 모니터가 같은 크기로 들리게)"));
        balBig = new Label { AutoSize = false, Dock = DockStyle.Fill, Height = 34, TextAlign = ContentAlignment.MiddleCenter, Font = new Font(Font.FontFamily, 14f, FontStyle.Bold), ForeColor = Accent, Margin = new Padding(0, 4, 0, 0) };
        root.Controls.Add(balBig);
        balBar = new TrackBar { Minimum = -120, Maximum = 120, TickFrequency = 10, SmallChange = 1, LargeChange = 10, Dock = DockStyle.Fill, AutoSize = true };
        balBar.ValueChanged += (_, _) => { if (!updating) SetBalance(balBar.Value / 10.0); };
        root.Controls.Add(balBar);
        var bends = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        bends.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); bends.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        bends.Controls.Add(new Label { Text = "◀ 오른쪽 모니터 작게", AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Left });
        bends.Controls.Add(new Label { Text = "왼쪽 모니터 작게 ▶", AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Right });
        root.Controls.Add(bends);
        balNum = new NumericUpDown { DecimalPlaces = 1, Increment = 0.1m, Minimum = -12, Maximum = 12, Width = 110, TextAlign = HorizontalAlignment.Right, Margin = new Padding(6, 4, 6, 0) };
        balNum.ValueChanged += (_, _) => { if (!updating) SetBalance((double)balNum.Value); };
        var bfine = Flow();
        bfine.Controls.Add(BalButton("−1", -1)); bfine.Controls.Add(BalButton("−0.1", -0.1));
        bfine.Controls.Add(balNum); bfine.Controls.Add(new Label { Text = "dB", AutoSize = true, Margin = new Padding(0, 8, 6, 0) });
        bfine.Controls.Add(BalButton("+0.1", 0.1)); bfine.Controls.Add(BalButton("+1", 1));
        bfine.Controls.Add(ZeroButton(() => SetBalance(0)));
        bfine.Anchor = AnchorStyles.None;
        root.Controls.Add(bfine);

        autoBtn = new Button { Text = "마이크로 싱크·크기 자동 맞추기", AutoSize = true, Padding = new Padding(10, 4, 10, 4), BackColor = Accent, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 8, 8, 0) };
        autoBtn.FlatAppearance.BorderSize = 0;
        autoBtn.Click += async (_, _) => await RunAuto();
        clickBtn = new Button { AutoSize = true, Padding = new Padding(8, 4, 8, 4), Margin = new Padding(0, 8, 8, 0) };
        clickBtn.Click += (_, _) => SetClick(!clickOn);
        SetClick(false);
        zeroBtn = new Button { Visible = false };
        foreach (var b in new Control[] { autoBtn, clickBtn }) b.MinimumSize = new Size(0, 40);
        var actions = Flow(); actions.Controls.AddRange([autoBtn, clickBtn]); actions.Anchor = AnchorStyles.None;
        root.Controls.Add(actions);
        autoMsg = Small("자동 맞추기: 앉는 자리 가운데에 마이크를 두고 누르세요. 약 15초 동안 '휘익' 소리가 나며, 싱크와 두 모니터의 소리 크기를 함께 맞춥니다.");
        autoMsg.MaximumSize = new Size(560, 0);
        root.Controls.Add(autoMsg);

        // ── 고급
        root.Controls.Add(Header("고급"));
        buffer = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100, Margin = new Padding(6, 2, 0, 0) };
        foreach (var v in new[] { 15, 25, 40, 60, 100 }) buffer.Items.Add($"{v} ms");
        buffer.SelectedIndexChanged += (_, _) => { if (!updating && buffer.SelectedIndex >= 0) app.SetBuffer(int.Parse(((string)buffer.SelectedItem!).Split(' ')[0])); };
        root.Controls.Add(Row(new Label { Text = "버퍼 (소리가 끊기면 늘리세요)", AutoSize = true, Margin = new Padding(0, 6, 0, 0) }, buffer));
        stats = Small("");
        root.Controls.Add(stats);

        // ── 아래
        autostart = new CheckBox { Text = "Windows 시작 시 자동 실행", AutoSize = true, Margin = new Padding(0, 14, 0, 0) };
        autostart.CheckedChanged += (_, _) => { if (!updating) app.SetAutostart(autostart.Checked); };
        var close = new Button { Text = "닫기", AutoSize = true, Padding = new Padding(14, 3, 14, 3), Anchor = AnchorStyles.Right, Margin = new Padding(0, 10, 0, 0) };
        close.Click += (_, _) => Close();
        var bottom = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(autostart); bottom.Controls.Add(close);
        root.Controls.Add(bottom);

        Controls.Add(root);
        AcceptButton = close; CancelButton = close;
        Refresh2();
        t.Tick += (_, _) => Refresh2();
        t.Start();
        FormClosing += (_, _) => { SetClick(false); t.Stop(); };
    }

    // ---------- 동작 ----------
    void SetClick(bool on)
    {
        clickOn = on;
        clickBtn.Text = on ? "■  딸깍 소리 끄기" : "▶  딸깍 소리로 듣기";
        if (app.CurrentEngine is { } e) e.TestClick = on;
    }

    void SetBalance(double db)
    {
        db = Math.Round(Math.Clamp(db, -12, 12), 1);
        app.SetBalance(db);
        Refresh2();
    }

    void SetSync(double ms)
    {
        ms = Math.Round(Math.Clamp(ms, -200, 200), 2);
        app.SetSync(ms);
        Refresh2();
    }

    async Task RunAuto()
    {
        var eng = app.CurrentEngine;
        var mic = AutoSync.DefaultMic();
        if (eng == null) { autoMsg.Text = "소리 엔진이 꺼져 있어 자동 맞추기를 할 수 없습니다."; return; }
        if (mic == null) { autoMsg.Text = "마이크를 찾지 못했습니다."; return; }
        busy = true; autoBtn.Enabled = false; bar.Enabled = false; num.Enabled = false; balBar.Enabled = false; balNum.Enabled = false;
        SetClick(false);
        autoMsg.ForeColor = Muted;
        autoMsg.Text = $"'{mic.FriendlyName}'로 재는 중입니다. 조용히 기다려 주세요...";
        var s = app.Settings;
        var (ok, msg) = await Task.Run(() => AutoSync.Calibrate(eng, s, mic, () => eng.Apply(s),
            p => BeginInvoke(() => autoMsg.Text = $"'{mic.FriendlyName}'로 재는 중: {p}")));
        app.SaveSettings();
        autoMsg.ForeColor = ok ? Color.FromArgb(16, 124, 16) : Color.FromArgb(196, 43, 28);
        autoMsg.Text = (ok ? "✔ " : "✖ ") + msg;
        busy = false; autoBtn.Enabled = true; bar.Enabled = true; num.Enabled = true; balBar.Enabled = true; balNum.Enabled = true;
        Refresh2();
    }

    void Refresh2()
    {
        updating = true;
        try
        {
            var s = app.Settings;
            var (state, text, sub) = app.StatusInfo();
            statusDot.ForeColor = state switch { 1 => Color.FromArgb(16, 160, 16), 0 => Color.Gray, _ => Color.FromArgb(220, 120, 0) };
            statusText.Text = text; statusSub.Text = sub;
            wide.Checked = s.Mode == RouteMode.WideStereo; same.Checked = s.Mode == RouteMode.Same;
            syncBig.Text = AutoSync.Describe(s.SyncMs);
            if (!busy)
            {
                bar.Value = (int)Math.Round(Math.Clamp(s.SyncMs, -100, 100) * 10);
                if (!num.Focused) num.Value = (decimal)Math.Round(s.SyncMs, 2);
                balBar.Value = (int)Math.Round(Math.Clamp(s.BalanceDb, -12, 12) * 10);
                if (!balNum.Focused) balNum.Value = (decimal)Math.Round(s.BalanceDb, 1);
            }
            balBig.Text = AutoSync.DescribeDb(s.BalanceDb);
            int bi = buffer.Items.IndexOf($"{(int)s.BufferMs} ms");
            buffer.SelectedIndex = bi >= 0 ? bi : 1;
            autostart.Checked = TrayApp.IsAutostart();
            var e = app.CurrentEngine;
            stats.Text = e == null ? "엔진 정지" :
                $"지연  왼쪽 {e.Left.TargetMs:0.0} ms · 오른쪽 {e.Right.TargetMs:0.0} ms   속도 보정 {e.Left.Adjust * 100:+0.000;-0.000}% / {e.Right.Adjust * 100:+0.000;-0.000}%   끊김 {e.Left.Underruns + e.Right.Underruns}회";
            if (clickOn && e != null) e.TestClick = true;
        }
        finally { updating = false; }
    }

    // ---------- 배치 도우미 ----------
    static TableLayoutPanel Column() => new() { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Margin = new Padding(0) };
    static FlowLayoutPanel Flow() => new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
    static FlowLayoutPanel Row(params Control[] cs) { var f = Flow(); f.Controls.AddRange(cs); return f; }
    Label Header(string text) => new() { Text = text, AutoSize = true, Font = new Font(Font.FontFamily, 10.5f, FontStyle.Bold), Margin = new Padding(0, 16, 0, 2) };
    static Label Small(string text) => new() { Text = text, AutoSize = true, ForeColor = Muted, Font = new Font("맑은 고딕", 9f), Margin = new Padding(0, 4, 0, 0) };
    Button BalButton(string text, double step)
    {
        var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(52, 0), Margin = new Padding(2, 2, 2, 0) };
        b.Click += (_, _) => SetBalance(app.Settings.BalanceDb + step);
        return b;
    }
    static Button ZeroButton(Action a)
    {
        var b = new Button { Text = "0", AutoSize = true, MinimumSize = new Size(40, 0), Margin = new Padding(10, 2, 2, 0) };
        b.Click += (_, _) => a();
        return b;
    }
    Button StepButton(string text, double step)
    {
        var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(52, 0), Margin = new Padding(2, 2, 2, 0) };
        b.Click += (_, _) => SetSync(app.Settings.SyncMs + step);
        return b;
    }
}
