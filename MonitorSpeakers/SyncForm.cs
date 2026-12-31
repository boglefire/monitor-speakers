using NAudio.CoreAudioApi;

namespace MonitorSpeakers;

/// <summary>
/// 설정 창. 배치는 TableLayoutPanel의 자동 크기로 잡아 화면 배율(125~200%)에서도 잘리지 않게 한다.
/// 숫자 칸(NumericUpDown)은 배율에 따라 원하는 높이를 작게 알려 아래가 잘리는 일이 있어,
/// 창이 처음 뜰 때 실제 높이로 줄 높이를 다시 맞춘다(FitRows).
/// </summary>
public sealed class SyncForm : Form
{
    readonly TrayApp app;
    readonly Label statusDot, statusText, statusSub, syncBig, balBig, autoMsg, stats;
    readonly ComboBox leftDev, rightDev, virtRender, virtCapture;
    readonly TrackBar balBar;
    readonly NumericUpDown balNum;
    readonly RadioButton wide, same;
    readonly TrackBar bar;
    readonly NumericUpDown num;
    readonly Button autoBtn, syncOnlyBtn, levelOnlyBtn;
    readonly Dictionary<Button, string> autoTexts = [];
    const string StopText = "■ 멈추기", StoppingText = "멈추는 중";
    CancellationTokenSource? cts;
    readonly CheckBox autostart;
    readonly Button clickBtn;
    bool clickOn;
    readonly ComboBox buffer;
    readonly List<TableLayoutPanel> fitRows = [];
    readonly ToolTip tips = new();
    readonly System.Windows.Forms.Timer t = new() { Interval = 500 };
    bool updating, busy;

    static readonly Color Muted = Color.FromArgb(110, 110, 110);
    static readonly Color Accent = Color.FromArgb(0, 103, 192);
    const string Missing = "  (연결 안 됨)";

    public SyncForm(TrayApp app)
    {
        this.app = app;
        Text = "모니터 스피커";
        Icon = TrayApp.AppIcon();
        Font = new Font("맑은 고딕", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Color.White;
        Padding = new Padding(20, 14, 20, 16);

        var root = Column();
        root.MinimumSize = new Size(560, 0);

        // ── 상태
        statusDot = new Label { Text = "●", AutoSize = true, Font = new Font(Font.FontFamily, 13f), Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 4, 0) };
        statusText = new Label { AutoSize = true, Font = new Font(Font.FontFamily, 12f, FontStyle.Bold), Anchor = AnchorStyles.Left, Margin = new Padding(0) };
        root.Controls.Add(Line(statusDot, statusText));
        statusSub = Small("");
        root.Controls.Add(statusSub);

        // ── 스피커
        root.Controls.Add(Header("스피커"));
        leftDev = DeviceBox(DeviceSlot.Left, DataFlow.Render);
        rightDev = DeviceBox(DeviceSlot.Right, DataFlow.Render);
        var swap = new Button { Text = "⇄ 바꾸기", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 3, 0, 3) };
        swap.Click += (_, _) => { app.SwapSides(); Refresh2(); };
        var devGrid = Grid(4);
        devGrid.Controls.Add(FieldLabel("왼쪽"), 0, 0); devGrid.Controls.Add(leftDev, 1, 0);
        devGrid.Controls.Add(TestButton(true), 2, 0);
        devGrid.Controls.Add(swap, 3, 0); devGrid.SetRowSpan(swap, 2);
        devGrid.Controls.Add(FieldLabel("오른쪽"), 0, 1); devGrid.Controls.Add(rightDev, 1, 1);
        devGrid.Controls.Add(TestButton(false), 2, 1);
        root.Controls.Add(devGrid);

        // ── 소리 방식
        root.Controls.Add(Header("소리 방식"));
        wide = new RadioButton { Text = "넓은 스테레오  (왼쪽 스피커 = 왼쪽 소리, 오른쪽 스피커 = 오른쪽 소리)", AutoSize = true, Margin = new Padding(2, 2, 0, 0) };
        same = new RadioButton { Text = "두 스피커에서 같은 소리", AutoSize = true, Margin = new Padding(2, 2, 0, 0) };
        wide.CheckedChanged += (_, _) => { if (!updating && wide.Checked) app.SetMode(RouteMode.WideStereo); };
        same.CheckedChanged += (_, _) => { if (!updating && same.Checked) app.SetMode(RouteMode.Same); };
        root.Controls.Add(wide); root.Controls.Add(same);

        // ── 싱크
        root.Controls.Add(Header("싱크 (두 스피커 소리가 동시에 들리게)"));
        syncBig = BigValue();
        root.Controls.Add(syncBig);
        bar = new TrackBar { Minimum = -1000, Maximum = 1000, TickFrequency = 100, SmallChange = 1, LargeChange = 10, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        bar.ValueChanged += (_, _) => { if (!updating) SetSync(bar.Value / 10.0); };
        root.Controls.Add(bar);
        root.Controls.Add(Ends("◀ 오른쪽 스피커 늦춤", "왼쪽 스피커 늦춤 ▶"));
        num = NumBox(2, 0.01m, 200);
        num.ValueChanged += (_, _) => { if (!updating) SetSync((double)num.Value); };
        root.Controls.Add(Stepper(num, "ms", [("−1", -1), ("−0.1", -0.1)], [("+0.1", 0.1), ("+1", 1)],
            d => SetSync(app.Settings.SyncMs + d), () => SetSync(0)));

        // ── 소리 크기
        root.Controls.Add(Header("소리 크기 (두 스피커가 같은 크기로 들리게)"));
        balBig = BigValue();
        root.Controls.Add(balBig);
        balBar = new TrackBar { Minimum = -120, Maximum = 120, TickFrequency = 10, SmallChange = 1, LargeChange = 10, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        balBar.ValueChanged += (_, _) => { if (!updating) SetBalance(balBar.Value / 10.0); };
        root.Controls.Add(balBar);
        root.Controls.Add(Ends("◀ 오른쪽 스피커 작게", "왼쪽 스피커 작게 ▶"));
        balNum = NumBox(1, 0.1m, 12);
        balNum.ValueChanged += (_, _) => { if (!updating) SetBalance((double)balNum.Value); };
        root.Controls.Add(Stepper(balNum, "dB", [("−1", -1), ("−0.1", -0.1)], [("+0.1", 0.1), ("+1", 1)],
            d => SetBalance(app.Settings.BalanceDb + d), () => SetBalance(0)));

        // ── 자동 맞추기
        root.Controls.Add(Header("마이크로 자동 맞추기"));
        autoBtn = AutoButton("싱크와 크기 함께", AutoTarget.Both, "두 스피커의 시간차와 소리 크기를 모두 맞춥니다.");
        autoBtn.BackColor = Accent; autoBtn.ForeColor = Color.White; autoBtn.FlatStyle = FlatStyle.Flat; autoBtn.FlatAppearance.BorderSize = 0;
        syncOnlyBtn = AutoButton("싱크만", AutoTarget.SyncOnly, "시간차만 맞추고 소리 크기는 그대로 둡니다.");
        levelOnlyBtn = AutoButton("크기만", AutoTarget.LevelOnly, "소리 크기만 맞추고 싱크는 그대로 둡니다.");
        clickBtn = new Button { AutoSize = true, Padding = new Padding(10, 4, 10, 4), MinimumSize = new Size(0, 40), Anchor = AnchorStyles.None, Margin = new Padding(0) };
        clickBtn.Click += (_, _) => SetClick(!clickOn);
        SetClick(false);
        var actions = Line(autoBtn, syncOnlyBtn, levelOnlyBtn, clickBtn);
        actions.Anchor = AnchorStyles.None; actions.Margin = new Padding(0, 4, 0, 0);
        root.Controls.Add(actions);
        autoMsg = Small("앉는 자리 가운데에 마이크를 두고 누르세요. '휘익' 소리가 최대 25초 납니다.\n'싱크만'·'크기만'은 다른 쪽 값을 바꾸지 않습니다.");
        autoMsg.MaximumSize = new Size(640, 0);
        autoMsg.Margin = new Padding(0, 8, 0, 0);
        root.Controls.Add(autoMsg);

        // ── 고급
        root.Controls.Add(Header("고급"));
        buffer = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 0, 3) };
        foreach (var v in new[] { 15, 25, 40, 60, 100 }) buffer.Items.Add($"{v} ms");
        buffer.SelectedIndexChanged += (_, _) => { if (!updating && buffer.SelectedIndex >= 0) app.SetBuffer(int.Parse(((string)buffer.SelectedItem!).Split(' ')[0])); };
        virtRender = DeviceBox(DeviceSlot.VirtualRender, DataFlow.Render);
        virtCapture = DeviceBox(DeviceSlot.VirtualCapture, DataFlow.Capture);
        var adv = Grid(2);
        adv.Controls.Add(FieldLabel("버퍼"), 0, 0); adv.Controls.Add(Line(buffer, Small("소리가 끊기면 늘리세요", top: 0)), 1, 0);
        adv.Controls.Add(FieldLabel("가상 장치 (재생)"), 0, 1); adv.Controls.Add(virtRender, 1, 1);
        adv.Controls.Add(FieldLabel("가상 장치 (녹음)"), 0, 2); adv.Controls.Add(virtCapture, 1, 2);
        root.Controls.Add(adv);
        stats = new SmoothLabel { ForeColor = Muted, Font = new Font("맑은 고딕", 9f), Anchor = AnchorStyles.Left };
        stats.Margin = new Padding(0, 6, 0, 0);
        // 숫자가 0.5초마다 바뀌며 글자 폭이 달라져도 창 너비가 따라 흔들리지 않게,
        // 이 줄은 크기를 스스로 정하지 않고 다른 칸이 정한 너비만 채운다.
        stats.AutoSize = false; stats.Dock = DockStyle.Fill;
        stats.Height = TextRenderer.MeasureText("지연 0", stats.Font).Height + 4;
        root.Controls.Add(stats);

        // ── 아래
        autostart = new CheckBox { Text = "Windows 시작 시 자동 실행", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0) };
        autostart.CheckedChanged += (_, _) => { if (!updating) app.SetAutostart(autostart.Checked); };
        var close = new Button { Text = "닫기", AutoSize = true, MinimumSize = new Size(90, 34), Anchor = AnchorStyles.Right, Margin = new Padding(0) };
        close.Click += (_, _) => Close();
        var bottom = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 18, 0, 0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(autostart); bottom.Controls.Add(close);
        root.Controls.Add(bottom);

        Controls.Add(root);
        AcceptButton = close; CancelButton = close;
        Refresh2();
        Shown += (_, _) => { FitRows(); foreach (var b in autoTexts.Keys) FixWidth(b); };
        t.Tick += (_, _) => Refresh2();
        t.Start();
        FormClosing += (_, _) => { cts?.Cancel(); SetClick(false); t.Stop(); };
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

    /// <summary>자동 맞추기 단추. 재는 동안에는 누른 단추가 '멈추기'로 바뀐다.</summary>
    Button AutoButton(string text, AutoTarget target, string tip)
    {
        var b = new Button { Text = text, AutoSize = true, Padding = new Padding(12, 4, 12, 4), MinimumSize = new Size(0, 40), Anchor = AnchorStyles.None, Margin = new Padding(0, 0, 8, 0) };
        autoTexts[b] = text; tips.SetToolTip(b, tip);
        b.Click += async (_, _) =>
        {
            if (busy) { cts?.Cancel(); b.Text = StoppingText; b.Enabled = false; }
            else await RunAuto(b, target);
        };
        return b;
    }

    /// <summary>재는 동안 글자가 바뀌어도 단추와 창의 너비가 흔들리지 않게, 가장 긴 글자에 맞춰 둔다.</summary>
    void FixWidth(Button b)
    {
        int w = b.Width;
        foreach (var text in new[] { StopText, StoppingText, autoTexts[b] }) { b.Text = text; w = Math.Max(w, b.GetPreferredSize(Size.Empty).Width); }
        b.MinimumSize = new Size(w, b.Height);
    }

    async Task RunAuto(Button btn, AutoTarget target)
    {
        var eng = app.CurrentEngine;
        var mic = AutoSync.DefaultMic();
        if (eng == null) { autoMsg.Text = "소리 엔진이 꺼져 있어 자동 맞추기를 할 수 없습니다."; return; }
        if (mic == null) { autoMsg.Text = "마이크를 찾지 못했습니다."; return; }
        busy = true; SetEditable(false);
        cts = new CancellationTokenSource();
        btn.Enabled = true; btn.Text = StopText;
        SetClick(false);
        autoMsg.ForeColor = Muted;
        autoMsg.Text = $"'{mic.FriendlyName}'로 재는 중입니다. 조용히 기다려 주세요...";
        var s = app.Settings;
        var name = mic.FriendlyName;
        // 재는 도중 장치가 바뀌어 엔진이 새로 떠도 지금 엔진에 값이 들어가게 매번 CurrentEngine을 본다
        var (ok, msg) = await Task.Run(() => AutoSync.Calibrate(eng, s, mic, () => app.CurrentEngine?.Apply(s),
            p => { try { BeginInvoke(() => autoMsg.Text = $"'{name}'로 재는 중: {p}"); } catch (InvalidOperationException) { } }, target, cts.Token)); // 창이 닫혔으면 무시
        bool cancelled = cts.IsCancellationRequested;
        cts.Dispose(); cts = null;
        app.SaveSettings();
        if (IsDisposed) return; // 재는 중에 창을 닫음
        btn.Text = autoTexts[btn];
        autoMsg.ForeColor = ok ? Color.FromArgb(16, 124, 16) : cancelled ? Muted : Color.FromArgb(196, 43, 28);
        autoMsg.Text = (ok ? "✔ " : cancelled ? "■ " : "✖ ") + msg;
        busy = false; SetEditable(true);
        Refresh2();
    }

    void SetEditable(bool on)
    {
        foreach (Control c in new Control[] { autoBtn, syncOnlyBtn, levelOnlyBtn, bar, num, balBar, balNum, leftDev, rightDev, virtRender, virtCapture }) c.Enabled = on;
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
            foreach (var cb in new[] { leftDev, rightDev, virtRender, virtCapture })
                if (!cb.DroppedDown) ShowCurrent(cb);
            autostart.Checked = TrayApp.IsAutostart();
            var e = app.CurrentEngine;
            // 글자가 바뀔 때만 다시 그린다(깜빡임 방지).
            var st = e == null ? "엔진 정지" :
                $"지연 왼쪽 {e.Left.TargetMs:0.0} · 오른쪽 {e.Right.TargetMs:0.0} ms    좌우 어긋남 {Math.Abs(e.Left.ErrMs - e.Right.ErrMs):0.0} ms    끊김 {e.Left.Underruns + e.Right.Underruns}회";
            if (stats.Text != st) stats.Text = st;
            if (clickOn && e != null) e.TestClick = true;
        }
        finally { updating = false; }
    }

    // ---------- 장치 고르기 ----------
    ComboBox DeviceBox(DeviceSlot slot, DataFlow flow)
    {
        var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 3), Tag = (slot, flow) };
        cb.DropDown += (_, _) => FillDevices(cb);
        cb.SelectionChangeCommitted += (_, _) =>
        {
            if (cb.SelectedItem is not DevItem { Connected: true } it) return;
            var name = it.Full;
            if (name.Equals(app.DeviceName(slot), StringComparison.OrdinalIgnoreCase)) return;
            app.SetDevice(slot, name);
            Refresh2();
        };
        FillDevices(cb);
        return cb;
    }

    /// <summary>지금 연결된 장치로 목록을 채운다. 고른 장치가 없으면 '(연결 안 됨)'으로 남겨 둔다.</summary>
    void FillDevices(ComboBox cb)
    {
        var (slot, flow) = ((DeviceSlot, DataFlow))cb.Tag!;
        var names = new List<string>();
        try { names = Devices.List(flow).Select(d => d.FriendlyName).OrderBy(n => n).ToList(); } catch { }
        // "LG HDR 4K 왼쪽(2- NVIDIA High Definition Audio)" → 칸에는 "LG HDR 4K 왼쪽"만, 같은 짧은 이름이 둘 이상이면 전체 이름
        var shorts = names.Select(DevItem.ShortOf).ToList();
        cb.BeginUpdate();
        cb.Items.Clear();
        for (int i = 0; i < names.Count; i++)
            cb.Items.Add(new DevItem(names[i], shorts.Count(x => x == shorts[i]) > 1 ? names[i] : shorts[i], true));
        cb.EndUpdate();
        ShowCurrent(cb);
        using var g = cb.CreateGraphics();
        int w = cb.Items.Cast<DevItem>().Select(n => TextRenderer.MeasureText(g, n.Text, cb.Font).Width).DefaultIfEmpty(0).Max() + SystemInformation.VerticalScrollBarWidth + 8;
        cb.DropDownWidth = Math.Max(cb.Width, w);
    }

    void ShowCurrent(ComboBox cb)
    {
        var (slot, _) = ((DeviceSlot, DataFlow))cb.Tag!;
        var cur = app.DeviceName(slot);
        var items = cb.Items.Cast<DevItem>().ToList();
        var match = items.FirstOrDefault(n => n.Connected && Devices.NameMatches(n.Full, cur));
        if (match == null)
        {
            if (string.IsNullOrWhiteSpace(cur)) { cb.SelectedIndex = -1; return; }
            match = items.FirstOrDefault(n => !n.Connected && n.Full == cur);
            if (match == null) { match = new DevItem(cur, DevItem.ShortOf(cur) + Missing, false); cb.Items.Add(match); }
        }
        if (!ReferenceEquals(cb.SelectedItem, match)) cb.SelectedItem = match;
        if (tips.GetToolTip(cb) != match.Full) tips.SetToolTip(cb, match.Full); // 매번 다시 걸면 말풍선이 깜빡이며 다시 뜬다
    }

    // ---------- 배치 도우미 ----------
    /// <summary>숫자 칸이 든 줄의 높이를 창이 뜬 뒤 실제 컨트롤 높이에 맞춘다.</summary>
    void FitRows()
    {
        foreach (var r in fitRows)
        {
            int h = r.Controls.Cast<Control>().Max(c => c.Height + c.Margin.Vertical);
            r.RowStyles.Clear();
            r.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        }
        PerformLayout();
    }

    static TableLayoutPanel Column() => new() { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Margin = new Padding(0) };

    /// <summary>컨트롤을 한 줄로 세로 가운데에 맞춰 놓는다.</summary>
    static TableLayoutPanel Line(params Control[] cs)
    {
        var p = new TableLayoutPanel { RowCount = 1, ColumnCount = cs.Length, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0) };
        for (int i = 0; i < cs.Length; i++) { p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); p.Controls.Add(cs[i], i, 0); }
        return p;
    }

    /// <summary>왼쪽 이름표 + 오른쪽 입력칸 표. 마지막 열은 남는 폭을 차지한다.</summary>
    static TableLayoutPanel Grid(int cols)
    {
        var p = new TableLayoutPanel { ColumnCount = cols, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 0) };
        p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 2; i < cols; i++) p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        return p;
    }

    Button TestButton(bool left)
    {
        var b = new Button { Text = "🔊 시험", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 3, 0, 3) };
        new ToolTip().SetToolTip(b, (left ? "왼쪽" : "오른쪽") + " 스피커에서만 '띵동' 소리를 냅니다.");
        b.Click += (_, _) => { var m = app.TestSpeaker(left); if (m != "") { autoMsg.ForeColor = Muted; autoMsg.Text = m; } };
        return b;
    }
    static Label FieldLabel(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 14, 0) };

    Label Header(string text) => new() { Text = text, AutoSize = true, Font = new Font(Font.FontFamily, 10.5f, FontStyle.Bold), Margin = new Padding(0, 20, 0, 4) };

    static Label Small(string text, int top = 4) => new() { Text = text, AutoSize = true, ForeColor = Muted, Font = new Font("맑은 고딕", 9f), Anchor = AnchorStyles.Left, Margin = new Padding(0, top, 0, 0) };

    Label BigValue() => new() { AutoSize = false, Dock = DockStyle.Fill, Height = 36, TextAlign = ContentAlignment.MiddleCenter, Font = new Font(Font.FontFamily, 14f, FontStyle.Bold), ForeColor = Accent, Margin = new Padding(0, 2, 0, 0) };

    static TableLayoutPanel Ends(string left, string right)
    {
        var p = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        p.Controls.Add(new Label { Text = left, AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Left, Margin = new Padding(0) });
        p.Controls.Add(new Label { Text = right, AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Right, Margin = new Padding(0) });
        return p;
    }

    static NumericUpDown NumBox(int decimals, decimal step, decimal limit) =>
        new() { DecimalPlaces = decimals, Increment = step, Minimum = -limit, Maximum = limit, Width = 100, TextAlign = HorizontalAlignment.Right, Anchor = AnchorStyles.None, Margin = new Padding(10, 4, 4, 4) };

    /// <summary>[−1][−0.1] [숫자] 단위 [+0.1][+1]  [0] 줄. 모든 칸을 세로 가운데에 맞춘다.</summary>
    TableLayoutPanel Stepper(NumericUpDown box, string unit, (string, double)[] down, (string, double)[] up, Action<double> step, Action zero)
    {
        Button B(string text, double d)
        {
            var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(56, 30), Anchor = AnchorStyles.None, Margin = new Padding(2, 4, 2, 4) };
            b.Click += (_, _) => step(d);
            return b;
        }
        var cs = new List<Control>();
        cs.AddRange(down.Select(x => B(x.Item1, x.Item2)));
        cs.Add(box);
        cs.Add(new Label { Text = unit, AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.None, Margin = new Padding(0, 0, 10, 0) });
        cs.AddRange(up.Select(x => B(x.Item1, x.Item2)));
        var z = new Button { Text = "0", AutoSize = true, MinimumSize = new Size(46, 30), Anchor = AnchorStyles.None, Margin = new Padding(16, 4, 0, 4) };
        z.Click += (_, _) => zero();
        cs.Add(z);
        var row = Line([.. cs]);
        row.Anchor = AnchorStyles.None;
        row.Margin = new Padding(0, 6, 0, 0);
        fitRows.Add(row);
        return row;
    }

    /// <summary>장치 목록 한 줄. Full은 저장할 전체 이름, Text는 칸에 보일 이름.</summary>
    sealed record DevItem(string Full, string Text, bool Connected)
    {
        public override string ToString() => Text;
        public static string ShortOf(string name) { int i = name.IndexOf('('); return i > 0 ? name[..i].TrimEnd() : name; }
    }
}

/// <summary>다시 그릴 때 깜빡이지 않는 글자 칸.</summary>
sealed class SmoothLabel : Label
{
    public SmoothLabel() { DoubleBuffered = true; SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true); }
}
