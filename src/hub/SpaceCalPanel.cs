// "空间校准" page of UTK-Hub.exe. The calibration itself runs in the VR overlay process (overlay\SpaceCalHost.cs);
// this page shows its state and sends commands over a local pipe. It starts the overlay when needed.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace UtkHub
{
    static class SpaceCalClient
    {
        const string PipeName = "UTKHubSpaceCal";

        // null when the overlay is not there
        public static Dictionary<string, object> Send(Dictionary<string, object> request, int connectMs)
        {
            var json = new JavaScriptSerializer();
            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    pipe.Connect(connectMs);
                    byte[] data = Encoding.UTF8.GetBytes(json.Serialize(request) + "\n");
                    pipe.Write(data, 0, data.Length);
                    using (var all = new MemoryStream())
                    {
                        var buf = new byte[8192];
                        while (true)
                        {
                            var r = pipe.BeginRead(buf, 0, buf.Length, null, null);
                            if (!r.AsyncWaitHandle.WaitOne(6000)) return null;
                            int n = pipe.EndRead(r);
                            if (n <= 0) break;
                            all.Write(buf, 0, n);
                            if (buf[n - 1] == (byte)'\n') break;
                        }
                        return json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(all.ToArray()));
                    }
                }
            }
            catch { return null; }
        }

        public static Dictionary<string, object> Cmd(string cmd)
        {
            var d = new Dictionary<string, object>(); d["cmd"] = cmd; return d;
        }
    }

    class SpaceCalPanel : Panel
    {
        public Func<string> FindOverlay = delegate { return null; };
        public Action AutoStartEnabled = delegate { };      // the overlay itself must then start with SteamVR

        readonly Label head = new Label(), instruction = new Label(), facts = new Label(), contHint = new Label(), onceHint = new Label();
        readonly FluentProgressBar progress = new FluentProgressBar();
        readonly FluentButton btnCont, btnOnce, btnApply, btnClear, btnLeft, btnRight, btnHmd;
        readonly ComboBox trackerCombo = new ComboBox();
        readonly FluentToggleSwitch chkAuto = new FluentToggleSwitch(), chkVoice = new FluentToggleSwitch();
        readonly List<string> comboSerials = new List<string>();
        // How the calibration gets to the trackers (hub_server.py, PoseOutput)
        readonly Label outText = new Label();
        readonly FluentToggleSwitch chkDriver = new FluentToggleSwitch();
        readonly FluentButton btnSwitch;
        Dictionary<string, object> output; bool service, serviceBusy; string outProblem = "";
        Dictionary<string, object> state;
        string target = "right", problem = ""; bool targetChosen;
        volatile bool busy, closing;
        bool steamVr;

        public SpaceCalPanel()
        {
            BackColor = Theme.Panel;
            AutoScroll = true;
            Theme.ApplyDarkControlTheme(this);
            var stack = new TableLayoutPanel { Location = Point.Empty, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, RowCount = 4, BackColor = Theme.Panel, Margin = Padding.Empty, Padding = new Padding(0, 4, 2, 4) };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 4; i++) stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // What to do now
            var now = Card(4);
            head.Font = Theme.Small; head.ForeColor = Theme.Dim; head.AutoSize = true; head.Margin = new Padding(0, 0, 0, 4);
            instruction.Font = Theme.Big; instruction.AutoSize = false; instruction.Dock = DockStyle.Fill; instruction.Height = 62;
            instruction.TextAlign = ContentAlignment.MiddleLeft; instruction.Margin = new Padding(0, 0, 0, 8);
            progress.Dock = DockStyle.Fill; progress.Height = 6; progress.Margin = new Padding(0, 0, 0, 8);
            progress.Minimum = 0; progress.Maximum = 100;
            facts.Font = Theme.Small; facts.ForeColor = Theme.Dim; facts.AutoSize = true; facts.Margin = Padding.Empty;
            now.Controls.Add(head, 0, 0); now.Controls.Add(instruction, 0, 1); now.Controls.Add(progress, 0, 2); now.Controls.Add(facts, 0, 3);

            // Continuous
            var cont = Card(4);
            Title(cont, "持续校准", contHint, "在头显上固定一台 UTK，点一下开始，之后自动保持对齐");
            btnCont = Big("开始持续校准", Theme.Accent);
            btnCont.Click += delegate { Toggle(true); };
            cont.Controls.Add(btnCont, 0, 2);
            var opts = Flow();
            chkAuto.Text = "随 SteamVR 自动开始"; chkVoice.Text = "语音提示";
            foreach (var c in new[] { chkAuto, chkVoice }) { c.AutoSize = true; c.ForeColor = Theme.Text; c.Font = Theme.Small; c.Margin = new Padding(0, 3, 20, 0); }
            chkAuto.Click += delegate
            {
                bool on = chkAuto.Checked;
                if (on) AutoStartEnabled();
                var d = SpaceCalClient.Cmd("autostart"); d["on"] = on; Run(d, false);
            };
            chkVoice.Click += delegate { var d = SpaceCalClient.Cmd("voice"); d["on"] = chkVoice.Checked; Run(d, false); };
            opts.Controls.AddRange(new Control[] { chkAuto, chkVoice });
            cont.Controls.Add(opts, 0, 3);

            // One-shot
            var once = Card(5);
            Title(once, "一次校准", onceHint, "把 UTK 贴紧目标一起动，完成后取下来即可");
            var targets = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1, BackColor = Theme.Inset, Margin = new Padding(0, 0, 0, 8) };
            for (int i = 0; i < 3; i++) targets.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f)); targets.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            btnLeft = TargetButton("left", "左手柄"); btnRight = TargetButton("right", "右手柄"); btnHmd = TargetButton("hmd", "头显");
            btnHmd.Margin = Padding.Empty;
            targets.Controls.Add(btnLeft, 0, 0); targets.Controls.Add(btnRight, 1, 0); targets.Controls.Add(btnHmd, 2, 0);
            once.Controls.Add(targets, 0, 2);
            btnOnce = Big("开始一次校准", Theme.Surface);
            btnOnce.Click += delegate { Toggle(false); };
            once.Controls.Add(btnOnce, 0, 3);
            var more = Flow();
            var lbl = new Label { Text = "使用的 UTK", Font = Theme.Small, ForeColor = Theme.Dim, AutoSize = true, Margin = new Padding(0, 8, 8, 0) };
            trackerCombo.DropDownStyle = ComboBoxStyle.DropDownList; trackerCombo.Width = 150; trackerCombo.Font = Theme.Small;
            trackerCombo.BackColor = Theme.Surface; trackerCombo.ForeColor = Theme.Text; trackerCombo.Margin = new Padding(0, 4, 16, 0);
            Theme.ApplyDarkControlTheme(trackerCombo, "DarkMode_CFD");
            trackerCombo.Items.Add("自动识别"); trackerCombo.SelectedIndex = 0;
            btnApply = SmallBtn("恢复上次校准"); btnClear = SmallBtn("清除校准"); btnClear.ForeColor = Theme.Bad;
            btnApply.Click += delegate { Run(SpaceCalClient.Cmd("apply"), true); };
            btnClear.Click += delegate
            {
                if (MessageBox.Show(FindForm(), "清除后，UTK 会回到没有校准的位置。", "清除校准", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    Run(SpaceCalClient.Cmd("clear"), true);
            };
            more.Controls.AddRange(new Control[] { lbl, trackerCombo, btnApply, btnClear });
            once.Controls.Add(more, 0, 4);

            // Built in or SpaceCalibrator
            var way = Card(2);
            outText.Font = Theme.Small; outText.AutoSize = true; outText.Margin = new Padding(0, 0, 0, 4);
            way.Controls.Add(outText, 0, 0);
            var wayRow = Flow();
            chkDriver.Text = "改用 SpaceCalibrator 驱动（备用）"; chkDriver.AutoSize = true; chkDriver.ForeColor = Theme.Text; chkDriver.Font = Theme.Small;
            chkDriver.Margin = new Padding(0, 4, 20, 0);
            chkDriver.Click += delegate { SwitchOutput(chkDriver.Checked ? "driver" : "relay"); };
            btnSwitch = SmallBtn("重启服务并切换"); btnSwitch.Visible = false;
            btnSwitch.Click += delegate { SwitchOutput(Api.Str(output, "mode")); };
            wayRow.Controls.AddRange(new Control[] { chkDriver, btnSwitch });
            way.Controls.Add(wayRow, 0, 1);
            stack.Controls.Add(way, 0, 3);

            stack.Controls.Add(now, 0, 0); stack.Controls.Add(cont, 0, 1); stack.Controls.Add(once, 0, 2);
            Controls.Add(stack);
            Resize += delegate { int w = Math.Max(200, ClientSize.Width); stack.MinimumSize = new Size(w, 0); stack.MaximumSize = new Size(w, 0); };
            Disposed += delegate { closing = true; };
            ShowState();
        }

        public Dictionary<string, object> State { get { return state; } }

        public void Start() { new Thread(PollLoop) { IsBackground = true }.Start(); }

        public void SetOutput(Dictionary<string, object> o, bool serviceRuns, bool changing)
        {
            output = o; service = serviceRuns; serviceBusy = changing;
            ShowOutput();
        }

        void ShowOutput()
        {
            bool driver = Api.Str(output, "mode") == "driver", active = Api.Bool(output, "active"), pending = Api.Bool(output, "pending");
            string problem = outProblem.Length > 0 ? outProblem : Api.Str(output, "problem"), text;
            Color color = Theme.Dim;
            if (output == null) text = "校准方式：正在读取…";
            else if (serviceBusy) text = "WiFi 服务正在重启，追踪器稍后会重新连上…";
            else if (!service) text = driver ? "校准方式：SpaceCalibrator 驱动（需要安装它）" : "校准方式：内置（启动 WiFi 服务后生效，不需要 SpaceCalibrator）";
            else if (pending && !driver) { text = "校准方式：还是 SpaceCalibrator 驱动，重启 WiFi 服务后改用内置校准"; color = Theme.Warn; }
            else if (pending) { text = "校准方式：还是内置，重启 WiFi 服务后改用 SpaceCalibrator 驱动"; color = Theme.Warn; }
            else text = active ? "校准方式：内置，不需要 SpaceCalibrator" : "校准方式：SpaceCalibrator 驱动（需要安装它）";
            if (!serviceBusy && problem.Length > 0) { text = problem + (outProblem.Length == 0 ? "，暂时用 SpaceCalibrator 驱动" : ""); color = Theme.Warn; }
            Set(outText, text);
            outText.ForeColor = color;
            bool may = output != null && !serviceBusy && !Api.Bool(state, "active");
            if (chkDriver.Enabled != may) chkDriver.Enabled = may;
            if (!serviceBusy && chkDriver.Checked != driver) chkDriver.Checked = driver;
            bool show = pending && service && !serviceBusy;
            if (btnSwitch.Visible != show) btnSwitch.Visible = show;
            if (btnSwitch.Enabled != may) btnSwitch.Enabled = may;
        }

        void SwitchOutput(string mode)
        {
            outProblem = "";
            if (service && MessageBox.Show(FindForm(), "WiFi 服务会重启一次，追踪器会断开几秒再连上。切换后如果位置不对，请重新校准一次。", "切换校准方式",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) { ShowOutput(); return; }
            if (service) serviceBusy = true;
            if (output != null) output["mode"] = mode;
            ShowOutput();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = "";
                try
                {
                    var r = Api.Post("/api/pose-output", new Dictionary<string, object> { { "mode", mode } });
                    if (!Api.Bool(r, "ok")) error = Api.Str(r, "error");
                }
                catch (Exception ex) { error = ex.Message; }
                try { BeginInvoke((Action)delegate { outProblem = error; }); } catch { }
            });
        }

        static FluentCardTable Card(int rows)
        {
            var c = new FluentCardTable { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = rows, BackColor = Theme.Inset,
                Padding = new Padding(14, 12, 14, 12), Margin = new Padding(0, 0, 0, 8) };
            c.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < rows; i++) c.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            return c;
        }
        static void Title(TableLayoutPanel card, string title, Label hint, string text)
        {
            card.Controls.Add(new Label { Text = title, Font = Theme.Bold, ForeColor = Theme.Text, AutoSize = true, Margin = new Padding(0, 0, 0, 3) }, 0, 0);
            hint.Text = text; hint.Font = Theme.Small; hint.ForeColor = Theme.Dim; hint.AutoSize = true; hint.Margin = new Padding(0, 0, 0, 8);
            card.Controls.Add(hint, 0, 1);
        }
        static FluentButton Big(string text, Color back)
        {
            var b = (FluentButton)Theme.MakeButton(text, back);
            b.Dock = DockStyle.Fill; b.MinimumSize = new Size(0, 40); b.Margin = new Padding(0, 0, 0, 8);
            return b;
        }
        static FluentButton SmallBtn(string text)
        {
            var b = (FluentButton)Theme.MakeButton(text, Theme.Surface);
            b.Font = Theme.Small; b.MinimumSize = new Size(0, 30); b.Margin = new Padding(0, 0, 8, 0);
            return b;
        }
        static FlowLayoutPanel Flow()
        {
            return new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, BackColor = Theme.Inset, Margin = Padding.Empty };
        }
        FluentButton TargetButton(string id, string text)
        {
            var b = (FluentButton)Theme.MakeButton(text, Theme.Surface);
            b.Dock = DockStyle.Fill; b.MinimumSize = new Size(0, 34); b.Margin = new Padding(0, 0, 6, 0);
            b.Click += delegate { target = id; targetChosen = true; ShowState(); };
            return b;
        }

        // ---- state

        void PollLoop()
        {
            while (!closing)
            {
                bool vr = Process.GetProcessesByName("vrserver").Length > 0;
                var s = busy ? null : SpaceCalClient.Send(SpaceCalClient.Cmd("status"), 150);
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        steamVr = vr;
                        if (!busy) { state = s; ShowState(); }
                    });
                }
                catch { if (closing || IsDisposed) return; }
                bool active = s != null && Api.Bool(s, "active");
                Thread.Sleep(active ? 200 : 700);
            }
        }

        string PickedTracker { get { int i = trackerCombo.SelectedIndex - 1; return i >= 0 && i < comboSerials.Count ? comboSerials[i] : ""; } }

        void Toggle(bool continuous)
        {
            if (Api.Bool(state, "active")) { Run(SpaceCalClient.Cmd("stop"), false); return; }
            var d = SpaceCalClient.Cmd(continuous ? "continuous" : "once");
            d["tracker"] = PickedTracker;
            if (!continuous) { d["target"] = target; d["samples"] = 250; }
            Run(d, true);
        }

        // Sends a command; starts the overlay first when it is not running.
        void Run(Dictionary<string, object> request, bool mayStart)
        {
            if (busy) return;
            busy = true; problem = "";
            ShowState();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = "";
                var answer = SpaceCalClient.Send(request, 300);
                if (answer == null && mayStart)
                {
                    error = StartOverlay();
                    for (int i = 0; error.Length == 0 && answer == null && i < 40; i++)
                    {
                        Thread.Sleep(400);
                        var s = SpaceCalClient.Send(SpaceCalClient.Cmd("status"), 200);
                        if (s != null) answer = SpaceCalClient.Send(request, 1000);
                    }
                    if (answer == null && error.Length == 0) error = "校准后台没有响应，请在“地图管理”里关闭 SteamVR 控制台再试";
                }
                else if (answer == null) error = "校准后台没有运行";
                if (answer != null && answer.ContainsKey("ok") && !Api.Bool(answer, "ok")) { error = Api.Str(answer, "error"); answer = null; }
                try { BeginInvoke((Action)delegate { busy = false; problem = error; if (answer != null) state = answer; ShowState(); }); } catch { }
            });
        }

        string StartOverlay()
        {
            if (Process.GetProcessesByName("vrserver").Length == 0) return "请先启动 SteamVR";
            if (Process.GetProcessesByName("UtkVrOverlay").Length > 0) return "";
            string exe = FindOverlay();
            if (exe == null) return "找不到 overlay\\UtkVrOverlay.exe";
            try
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) });
                return "";
            }
            catch (Exception ex) { return "校准后台启动失败：" + ex.Message; }
        }

        static void Set(Control c, string text) { if (c.Text != text) c.Text = text; }
        static void Look(FluentButton b, string text, Color back, Color fore, bool enabled)
        {
            Set(b, text);
            b.IsAccent = back == Theme.Accent;
            b.BackColor = back; b.ForeColor = fore;
            if (b.Enabled != enabled) b.Enabled = enabled;
            b.Invalidate();
        }

        void ShowState()
        {
            var s = state;
            bool there = s != null, active = Api.Bool(s, "active"), cont = active && Api.Bool(s, "continuous"), running = Api.Str(s, "phase") == "Running";
            bool lost = active && Api.Bool(s, "inputLost"), relock = active && Api.Bool(s, "relock");
            int applied = Api.Int(s, "applied", 0);
            var trackers = there && s.ContainsKey("trackers") ? s["trackers"] as ArrayList : null;

            Set(head, busy ? "请稍候" : !there ? "未连接" : running ? "持续校准中" : active ? "校准中" : applied > 0 ? "已校准" : "未校准");
            string line = busy ? "正在准备…" : Api.Str(s, "instruction");
            Color color = lost || relock ? Theme.Warn : Theme.Text;
            if (!busy && problem.Length > 0 && !active) { line = problem; color = Theme.Bad; }
            else if (!busy && !there) line = steamVr ? "选择一种方式开始校准" : "请先启动 SteamVR";
            else if (!active && line.Length == 0) line = applied > 0 ? "校准已生效" : "选择一种方式开始校准";
            else if (!active && there && Api.Str(s, "lastResult").Length > 0 && !Api.Bool(s, "lastOk")) color = Theme.Bad;
            Set(instruction, line);
            instruction.ForeColor = color;
            progress.Value = active ? Math.Max(0, Math.Min(100, Api.Int(s, "progress", 0))) : 0;

            var f = new List<string>();
            if (there)
            {
                f.Add("UTK 已连接 " + (trackers == null ? 0 : trackers.Count) + " 台，已对齐 " + applied + " 台");
                double mm = 0; object v;
                if (s.TryGetValue("errorMm", out v) && v != null) try { mm = Convert.ToDouble(v); } catch { }
                if (mm > 0 && (running || applied > 0)) f.Add("误差 " + mm.ToString("F1") + " 毫米");
                if (active && Api.Str(s, "tracker").Length > 0) f.Add("使用 " + Api.Str(s, "tracker"));
                if (Api.Str(s, "phase") == "Collecting" && Api.Int(s, "pointsWanted", 0) > 0) f.Insert(0, "已采集 " + Api.Int(s, "points", 0) + " / " + Api.Int(s, "pointsWanted", 0) + " 点");
                if (running && Api.Int(s, "jumps", 0) > 0) f.Add("已自动对齐 " + Api.Int(s, "jumps", 0) + " 次");
            }
            else f.Add(steamVr ? "点开始后会自动启动校准后台" : "校准时 SteamVR 要开着");
            Set(facts, string.Join("　·　", f.ToArray()));

            Color stop = Color.FromArgb(88, 56, 24);
            Look(btnCont, cont ? "停止持续校准" : "开始持续校准", cont ? stop : Theme.Accent, cont ? Theme.Warn : Theme.AccentInk, !busy && steamVrOr(there) && (!active || cont));
            bool once = active && !cont;
            Look(btnOnce, once ? "取消" : "开始一次校准", once ? stop : Theme.Surface, once ? Theme.Warn : Theme.Text, !busy && steamVrOr(there) && (!active || once));
            bool left = !there || Api.Bool(s, "left"), right = !there || Api.Bool(s, "right");
            if (there && !active && !targetChosen) target = right ? "right" : left ? "left" : "hmd";   // the first one that is there
            TargetLook(btnLeft, "left", "左手柄", left, active); TargetLook(btnRight, "right", "右手柄", right, active); TargetLook(btnHmd, "hmd", "头显", true, active);
            bool gloves = there && Api.Bool(s, "gloves") && (!left || !right);
            Set(onceHint, gloves ? "手套的位置来自 UTK，不能当目标；请用手柄或头显" : target == "hmd" ? "把 UTK 贴紧或固定在头显上，转头、点头，完成后可取下"
                : "把 UTK 贴紧手柄，一起慢慢画 8 字，完成后取下来即可");
            btnApply.Enabled = !busy && !active && there && Api.Bool(s, "hasProfile");
            btnClear.Enabled = !busy && !active && there;
            chkAuto.Enabled = chkVoice.Enabled = !busy && there;
            if (there && !busy)
            {
                if (chkAuto.Checked != Api.Bool(s, "autoStart")) chkAuto.Checked = Api.Bool(s, "autoStart");
                if (chkVoice.Checked != Api.Bool(s, "voice")) chkVoice.Checked = Api.Bool(s, "voice");
            }

            var serials = new List<string>(); var labels = new List<string> { "自动识别" };
            if (trackers != null) foreach (var o in trackers)
            {
                var d = o as Dictionary<string, object>;
                serials.Add(Api.Str(d, "serial")); labels.Add(Api.Str(d, "serial") + (Api.Bool(d, "tracking") ? "" : "（未追踪）"));
            }
            bool same = labels.Count == trackerCombo.Items.Count;
            for (int i = 0; same && i < labels.Count; i++) same = (string)trackerCombo.Items[i] == labels[i];
            if (!same && !trackerCombo.DroppedDown)
            {
                string keep = PickedTracker;
                comboSerials.Clear(); comboSerials.AddRange(serials);
                trackerCombo.Items.Clear();
                foreach (var l in labels) trackerCombo.Items.Add(l);
                trackerCombo.SelectedIndex = serials.IndexOf(keep) + 1;
            }
            trackerCombo.Enabled = !active && !busy;
            ShowOutput();
        }

        bool steamVrOr(bool there) { return there || steamVr; }

        void TargetLook(FluentButton b, string id, string name, bool ready, bool active)
        {
            bool sel = target == id;
            Look(b, name + (ready ? "" : "（未连接）"), sel ? Color.FromArgb(28, 62, 84) : Theme.Surface, sel ? Theme.Accent : ready ? Theme.Text : Theme.Dim, !active && !busy);
        }
    }
}
