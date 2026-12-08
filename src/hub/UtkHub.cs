// UTK Hub: native Windows front end for the local UTK Hub backend (hub_server.py, 127.0.0.1:19010).
// Build: csc /target:winexe /codepage:65001 /r:System.Web.Extensions.dll /out:UTK-Hub.exe UtkHub.cs
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace UtkHub
{
    static class Api
    {
        public const string Base = "http://127.0.0.1:19010";
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static Dictionary<string, object> Get(string path, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(Base + path);
            req.Timeout = timeoutMs;
            req.Proxy = null;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
        }

        public static Dictionary<string, object> Post(string path, Dictionary<string, object> body)
        {
            return Post(path, body, 5000);
        }

        public static Dictionary<string, object> Post(string path, Dictionary<string, object> body, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(Base + path);
            req.Method = "POST";
            req.Timeout = timeoutMs;
            req.Proxy = null;
            req.ContentType = "application/json";
            byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(body ?? new Dictionary<string, object>()));
            req.ContentLength = data.Length;
            using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
            }
            catch (WebException ex)
            {
                if (ex.Response == null) throw;
                using (var sr = new StreamReader(ex.Response.GetResponseStream(), Encoding.UTF8))
                    return Json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
            }
        }

        public static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : "";
        }

        public static bool Bool(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) && v is bool && (bool)v;
        }

        public static int Int(Dictionary<string, object> d, string k, int def)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToInt32(v); } catch { return def; }
        }
    }

    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(13, 19, 28);
        public static readonly Color Panel = Color.FromArgb(23, 31, 44);
        public static readonly Color Surface = Color.FromArgb(30, 40, 55);
        public static readonly Color Inset = Color.FromArgb(17, 25, 37);
        public static readonly Color Line = Color.FromArgb(52, 66, 86);
        public static readonly Color Text = Color.FromArgb(234, 241, 250);
        public static readonly Color Dim = Color.FromArgb(160, 175, 196);
        public static readonly Color Ok = Color.FromArgb(99, 220, 160);
        public static readonly Color Warn = Color.FromArgb(250, 192, 108);
        public static readonly Color Bad = Color.FromArgb(252, 136, 142);
        public static readonly Color Accent = Color.FromArgb(101, 183, 255);
        public static readonly Color AccentInk = Color.FromArgb(14, 35, 58);
        public static readonly Color Shake = Color.FromArgb(36, 66, 96);
        public static readonly Font Normal = new Font("Microsoft YaHei UI", 10f);
        public static readonly Font Small = new Font("Microsoft YaHei UI", 8.5f);
        public static readonly Font Bold = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
        public static readonly Font Big = new Font("Microsoft YaHei UI", 15f);
        public static readonly Font Title = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold);
        public static readonly Font Section = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);

        public static Button MakeButton(string text, Color back)
        {
            var b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = back == Accent ? Accent : Line;
            b.FlatAppearance.MouseOverBackColor = back == Accent ? Color.FromArgb(142, 202, 255) : Shake;
            b.BackColor = back;
            b.ForeColor = back == Accent ? AccentInk : Text;
            b.Font = Normal;
            b.AutoSize = true;
            b.Padding = new Padding(5, 2, 5, 2);
            b.Cursor = Cursors.Hand;
            return b;
        }

        public static void FillCard(Graphics g, Rectangle rect, Color fill, Color border, int radius)
        {
            using (var path = new GraphicsPath())
            {
                int d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
                if (d <= 0) return;
                path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
                path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
                using (var pen = new Pen(border)) g.DrawPath(pen, path);
            }
        }

        public static void DrawTracker(Graphics g, int x, int y, int size, Color color)
        {
            using (var pen = new Pen(color, 1.6f))
            using (var lens = new SolidBrush(color))
            {
                pen.LineJoin = LineJoin.Round;
                g.DrawPolygon(pen, new PointF[] { new PointF(x + size * .50f, y + size * .15f),
                    new PointF(x + size * .86f, y + size * .47f), new PointF(x + size * .76f, y + size * .84f),
                    new PointF(x + size * .24f, y + size * .84f), new PointF(x + size * .14f, y + size * .47f) });
                float d = size * .14f;
                g.FillEllipse(lens, x + size * .30f, y + size * .46f, d, d);
                g.FillEllipse(lens, x + size * .56f, y + size * .46f, d, d);
            }
        }
    }

    // One tracker: a list row drawn by hand (icon wiggles while the tracker is being shaken).
    class TrackerRow
    {
        public string Ip, Serial, Firmware, Track, LastText;
        public int Battery = -1;
        public bool Shaking, PositionValid;
        public Rectangle BlinkRect, OffRect;
    }

    class TrackerList : Panel
    {
        public readonly List<TrackerRow> Rows = new List<TrackerRow>();
        public event Action<TrackerRow, string> RowAction;
        int phase;
        const int RowH = 66;

        public TrackerList()
        {
            DoubleBuffered = true;
            BackColor = Theme.Panel;
            var t = new System.Windows.Forms.Timer();
            t.Interval = 60;
            t.Tick += delegate { phase++; bool any = false; foreach (var r in Rows) if (r.Shaking) any = true; if (any) Invalidate(); };
            t.Start();
            MouseClick += OnClick;
            MouseMove += delegate (object s, MouseEventArgs e)
            {
                bool hot = false;
                foreach (var r in Rows) if (r.BlinkRect.Contains(e.Location) || r.OffRect.Contains(e.Location)) hot = true;
                Cursor = hot ? Cursors.Hand : Cursors.Default;
            };
        }

        void OnClick(object sender, MouseEventArgs e)
        {
            foreach (var r in Rows)
            {
                if (r.BlinkRect.Contains(e.Location) && RowAction != null) RowAction(r, "identify");
                if (r.OffRect.Contains(e.Location) && RowAction != null) RowAction(r, "off");
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            int w = ClientSize.Width;
            int statusX = Math.Max(158, w - 239);
            TextRenderer.DrawText(g, "设备", Theme.Small, new Point(54, 4), Theme.Dim);
            TextRenderer.DrawText(g, "状态", Theme.Small, new Point(statusX + 6, 4), Theme.Dim);
            TextRenderer.DrawText(g, "电量", Theme.Small, new Point(w - 133, 4), Theme.Dim);
            if (Rows.Count == 0)
            {
                TextRenderer.DrawText(g, "暂无追踪器 · 短按设备电源键唤醒", Theme.Normal, new Point(12, 42), Theme.Dim);
                return;
            }
            for (int i = 0; i < Rows.Count; i++)
            {
                var r = Rows[i];
                int y = 26 + i * RowH;
                Theme.FillCard(g, new Rectangle(0, y, w - 1, RowH - 7), r.Shaking ? Theme.Shake : Theme.Inset,
                    r.Shaking ? Theme.Accent : Theme.Line, 8);

                // The tracker icon follows the device's motion.
                Color ring = r.Track == "tracking" ? Theme.Ok : r.Track == "lost" ? Theme.Warn : Theme.Dim;
                var state = g.Save();
                g.TranslateTransform(26, y + 29);
                if (r.Shaking)
                {
                    float ang = (float)(Math.Sin(phase * 1.3) * 16.0);
                    g.RotateTransform(ang);
                    g.ScaleTransform(1.2f, 1.2f);
                }
                Theme.FillCard(g, new Rectangle(-17, -17, 34, 34), Theme.Surface, ring, 8);
                Theme.DrawTracker(g, -13, -14, 26, ring);
                g.Restore(state);

                DrawText(g, r.Serial.Length == 0 ? "等待识别" : r.Serial, Theme.Bold, Theme.Text, 52, y + 9, statusX - 56);
                string deviceInfo = r.Ip + (r.Firmware.Length == 0 ? "" : "  ·  " + r.Firmware);
                DrawText(g, deviceInfo, Theme.Small, Theme.Dim, 52, y + 32, statusX - 54);
                string st = r.Track == "tracking" ? "追踪中" : r.Track == "lost" ? "丢失追踪" : "未在线";
                using (var dot = new SolidBrush(ring)) g.FillEllipse(dot, statusX + 6, y + 14, 7, 7);
                DrawText(g, st, Theme.Small, ring, statusX + 18, y + 9, w - statusX - 150);
                string last = r.LastText.StartsWith("地图已加载") ? "地图已加载" : r.LastText;
                DrawText(g, last, Theme.Small, Theme.Dim, statusX + 6, y + 32, w - statusX - 148);
                if (r.Battery >= 0)
                {
                    DrawText(g, r.Battery + "%", Theme.Small, Theme.Text, w - 133, y + 9, 42);
                    using (var bg = new SolidBrush(Theme.Line)) g.FillRectangle(bg, w - 131, y + 33, 31, 4);
                    using (var fb = new SolidBrush(r.Battery <= 15 ? Theme.Bad : Theme.Ok))
                        g.FillRectangle(fb, w - 131, y + 33, 31 * Math.Min(100, r.Battery) / 100, 4);
                }
                r.BlinkRect = new Rectangle(w - 94, y + 15, 41, 27);
                r.OffRect = new Rectangle(w - 48, y + 15, 41, 27);
                DrawBtn(g, r.BlinkRect, "闪灯", Theme.Surface, Theme.Text);
                DrawBtn(g, r.OffRect, "关机", Theme.Inset, Theme.Bad);
            }
        }

        static void DrawText(Graphics g, string text, Font font, Color color, int x, int y, int width)
        {
            TextRenderer.DrawText(g, text, font, new Rectangle(x, y, Math.Max(1, width), 20), color,
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        static void DrawBtn(Graphics g, Rectangle rc, string text, Color back, Color color)
        {
            Theme.FillCard(g, rc, back, Theme.Line, 5);
            TextRenderer.DrawText(g, text, Theme.Small, rc, color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        public int WantedHeight { get { return 30 + Math.Max(1, Rows.Count) * RowH; } }
    }

    // Map-building progress: 8 areas x 8 marks.
    class AreaGrid : Panel
    {
        public int Area = -1, Marks;
        public string Stage = "";
        static readonly string[] Names = { "低·前", "低·右", "低·后", "低·左", "高·前", "高·右", "高·后", "高·左" };
        static readonly string[] Arrows = { "↑", "↓", "←", "→", "↑", "↓", "←", "→" };

        public AreaGrid() { DoubleBuffered = true; BackColor = Theme.Panel; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int cols = 4, gap = 8;
            int cw = (ClientSize.Width - gap * (cols - 1)) / cols;
            int ch = (ClientSize.Height - gap) / 2;
            if (cw < 34 || ch < 49) return;
            for (int i = 0; i < 8; i++)
            {
                int x = (i % cols) * (cw + gap), y = (i / cols) * (ch + gap);
                bool done = Area > i || Stage == "saving" || Stage == "done";
                bool now = Area == i && (Stage == "scan" || Stage == "turn");
                Theme.FillCard(g, new Rectangle(x, y, cw - 1, ch - 1), now ? Theme.Shake : Theme.Inset,
                    now ? Theme.Accent : Theme.Line, 9);
                TextRenderer.DrawText(g, Names[i], Theme.Small, new Point(x + 9, y + 7), now ? Theme.Text : Theme.Dim);
                int cell = Math.Max(4, Math.Min((cw - 20) / 4 - 3, (ch - 37) / 2 - 3));
                int left = x + (cw - (4 * cell + 9)) / 2;
                for (int k = 0; k < 8; k++)
                {
                    int cx = left + (k % 4) * (cell + 3), cy = y + 28 + (k / 4) * (cell + 3);
                    Color c = Theme.Surface, tc = Theme.Dim;
                    if (done || (now && k < Marks)) { c = Theme.Ok; tc = Color.FromArgb(11, 38, 23); }
                    else if (now && Stage == "scan" && k == Marks) { c = Theme.Warn; tc = Color.FromArgb(43, 28, 3); }
                    var rect = new Rectangle(cx, cy, cell, cell);
                    Theme.FillCard(g, rect, c, c, 4);
                    TextRenderer.DrawText(g, Arrows[k], Theme.Bold, rect, tc,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }
        }
    }

    class MapSyncDialog : Form
    {
        readonly ComboBox source = new ComboBox();
        readonly ComboBox receiver = new ComboBox();
        readonly Label status = new Label();
        readonly ProgressBar progress = new ProgressBar();
        readonly Button send = Theme.MakeButton("开始传图", Theme.Accent);
        readonly Button cancel = Theme.MakeButton("取消传图", Theme.Line);
        bool active, starting, waitingForActive;
        string jobId = "";

        class Choice
        {
            public TrackerRow Tracker;
            public override string ToString() { return Tracker.Serial + "  (" + Tracker.Ip + ")"; }
        }

        public MapSyncDialog(IEnumerable<TrackerRow> trackers)
        {
            Text = "地图互传";
            ClientSize = new Size(520, 225);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            BackColor = Theme.Panel; ForeColor = Theme.Text; Font = Theme.Normal;

            var sourceLabel = new Label { Text = "地图源", Location = new Point(18, 23), AutoSize = true };
            var receiverLabel = new Label { Text = "接收端", Location = new Point(18, 59), AutoSize = true };
            source.Location = new Point(99, 18); receiver.Location = new Point(99, 54);
            foreach (ComboBox selector in new[] { source, receiver })
            {
                selector.Width = 400;
                selector.DropDownStyle = ComboBoxStyle.DropDownList;
                selector.SelectionChangeCommitted += delegate { UpdateButtons(); };
            }
            foreach (TrackerRow tracker in trackers)
            {
                var choice = new Choice { Tracker = tracker };
                if (tracker.Track == "tracking") source.Items.Add(choice);
                if (tracker.Track == "tracking" || tracker.Track == "lost") receiver.Items.Add(choice);
            }
            status.Location = new Point(18, 95); status.Size = new Size(480, 52);
            status.Text = "请选择地图源和接收端。同步会覆盖接收端已有的地图。";
            progress.SetBounds(18, 153, 481, 8);
            send.Location = new Point(18, 179); cancel.Location = new Point(125, 179);
            send.Click += delegate { StartSync(); };
            cancel.Click += delegate { RequestCancel(); };
            Controls.AddRange(new Control[] { sourceLabel, receiverLabel, source, receiver, status, progress, send, cancel });
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (!active && !starting && !waitingForActive) return;
                e.Cancel = true;
                status.Text = "请等待传图结束，或点“取消传图”。";
            };
            UpdateButtons();
        }

        void UpdateButtons()
        {
            bool busy = active || starting || waitingForActive;
            source.Enabled = receiver.Enabled = !busy;
            send.Enabled = !busy && source.SelectedItem != null && receiver.SelectedItem != null && source.SelectedItem != receiver.SelectedItem;
            cancel.Enabled = active && !starting;
            progress.Style = busy ? ProgressBarStyle.Marquee : ProgressBarStyle.Blocks;
        }

        public void Apply(Dictionary<string, object> state)
        {
            if (state == null || starting || jobId.Length == 0 || Api.Str(state, "id") != jobId) return;
            bool running = Api.Bool(state, "active");
            active = running;
            waitingForActive = false;
            status.Text = Api.Str(state, "text");
            status.ForeColor = Api.Str(state, "error").Length > 0 ? Theme.Warn
                : Api.Bool(state, "localized") ? Theme.Ok : Theme.Text;
            UpdateButtons();
        }

        void StartSync()
        {
            var from = ((Choice)source.SelectedItem).Tracker;
            var to = ((Choice)receiver.SelectedItem).Tracker;
            string confirmation = "把 " + from.Serial + " 的地图传给 " + to.Serial + "？\n接收端的现有地图会被覆盖。";
            if (MessageBox.Show(this, confirmation, Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            starting = true;
            status.Text = "正在启动传图…";
            status.ForeColor = Theme.Text;
            UpdateButtons();
            var body = new Dictionary<string, object> { { "source", from.Ip }, { "receiver", to.Ip }, { "replace", true } };
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = "";
                string id = "";
                try
                {
                    var result = Api.Post("/api/map-sync/start", body);
                    id = Api.Str(result, "id");
                    if (id.Length == 0) error = Api.Str(result, "error");
                    if (id.Length == 0 && error.Length == 0) error = "后台未能启动传图。";
                }
                catch (Exception ex) { error = ex.Message; }
                BeginInvoke((Action)delegate
                {
                    starting = false;
                    jobId = id;
                    waitingForActive = error.Length == 0;
                    if (error.Length > 0) { status.Text = error; status.ForeColor = Theme.Warn; }
                    UpdateButtons();
                });
            });
        }

        void RequestCancel()
        {
            cancel.Enabled = false;
            var body = new Dictionary<string, object> { { "id", jobId } };
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Api.Post("/api/map-sync/cancel", body); }
                catch (Exception ex)
                {
                    if (!IsDisposed) BeginInvoke((Action)delegate { status.Text = ex.Message; UpdateButtons(); });
                }
            });
        }
    }

    class CalibrationDialog : Form
    {
        readonly CheckedListBox choices = new CheckedListBox();
        readonly List<string> ips = new List<string>();
        readonly Button start = Theme.MakeButton("开始校准", Theme.Accent);

        public CalibrationDialog(TrackerRow source, IEnumerable<TrackerRow> trackers, bool canDistribute)
        {
            Text = "房间校准";
            ClientSize = new Size(475, 330);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            BackColor = Theme.Panel; ForeColor = Theme.Text; Font = Theme.Normal;
            var sourceText = new Label { Text = "地图源  " + source.Serial + "  ·  " + source.Ip,
                Location = new Point(16, 17), AutoSize = true, Font = Theme.Bold };
            var explanation = new Label { Text = "重新校准会覆盖地图源的旧地图。保存成功后，新地图会依次覆盖勾选设备的旧地图。",
                Location = new Point(16, 50), Size = new Size(443, 54), ForeColor = Theme.Dim };
            choices.SetBounds(16, 112, 443, 154);
            choices.BackColor = Theme.Inset; choices.ForeColor = Theme.Text;
            choices.BorderStyle = BorderStyle.FixedSingle;
            choices.CheckOnClick = true;
            choices.AccessibleName = "接收设备";
            if (canDistribute)
            {
                foreach (var tracker in trackers)
                {
                    if (tracker.Ip == source.Ip || tracker.Serial.Length == 0 || tracker.Track == "nodata") continue;
                    choices.Items.Add(tracker.Serial + "  ·  " + tracker.Ip + "  ·  " + tracker.Firmware, true);
                    ips.Add(tracker.Ip);
                }
            }
            if (ips.Count == 0)
            {
                choices.Items.Add(canDistribute ? "暂无其他在线追踪器" : "当前桥接服务仅支持校准");
                choices.Enabled = false;
            }
            start.Text = ips.Count > 0 ? "校准并分发" : "仅校准";
            choices.ItemCheck += delegate(object sender, ItemCheckEventArgs e)
            {
                int count = choices.CheckedItems.Count + (e.NewValue == CheckState.Checked ? 1 : -1);
                start.Text = count > 0 ? "校准并分发" : "仅校准";
            };
            start.Location = new Point(16, 281);
            start.DialogResult = DialogResult.OK;
            var cancel = Theme.MakeButton("取消", Theme.Surface);
            cancel.Location = new Point(143, 281);
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = start; CancelButton = cancel;
            Controls.AddRange(new Control[] { sourceText, explanation, choices, start, cancel });
        }

        public string[] Receivers()
        {
            var result = new List<string>();
            foreach (int index in choices.CheckedIndices) result.Add(ips[index]);
            return result.ToArray();
        }
    }

    class UsbConfigDialog : Form
    {
        readonly Label devInfo = new Label();
        readonly TextBox txtServerIp = new TextBox();
        readonly TextBox txtSsid = new TextBox();
        readonly TextBox txtPass = new TextBox();
        readonly TextBox txtStaticIp = new TextBox();
        readonly CheckBox chkKeepWifi = new CheckBox();
        readonly Label msg = new Label();
        readonly Button btnRefresh, btnApply, btnDongle;
        bool busy;
        bool hasDevice;
        string savedSsid = "";

        public UsbConfigDialog()
        {
            Text = "USB 写入 / 换机配置";
            BackColor = Theme.Panel; ForeColor = Theme.Text; Font = Theme.Normal;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 410);

            var tip = new Label
            {
                Text = "用 USB-C 数据线将追踪器连到电脑，即可写入 WiFi 模式、更新目标电脑 IP 或切回接收器模式。",
                ForeColor = Theme.Dim, Font = Theme.Small,
                Location = new Point(18, 14), Size = new Size(524, 24)
            };

            devInfo.Location = new Point(18, 44);
            devInfo.Size = new Size(418, 54);
            devInfo.BackColor = Theme.Inset;
            devInfo.Padding = new Padding(10, 6, 10, 6);
            devInfo.Text = "正在检测 USB 追踪器…";

            btnRefresh = Theme.MakeButton("刷新", Theme.Surface);
            btnRefresh.Location = new Point(448, 52);
            btnRefresh.Size = new Size(94, 36);
            btnRefresh.Click += delegate { RefreshUsb(); };

            var lIp = new Label { Text = "目标电脑 IP（本机局域网 IP）", ForeColor = Theme.Dim, Font = Theme.Small, Location = new Point(18, 110), AutoSize = true };
            txtServerIp.Location = new Point(18, 132); txtServerIp.Width = 248;
            txtServerIp.BackColor = Theme.Surface; txtServerIp.ForeColor = Theme.Text; txtServerIp.BorderStyle = BorderStyle.FixedSingle;

            var lStatic = new Label { Text = "追踪器静态 IP（可选，留空自动获取）", ForeColor = Theme.Dim, Font = Theme.Small, Location = new Point(290, 110), AutoSize = true };
            txtStaticIp.Location = new Point(290, 132); txtStaticIp.Width = 252;
            txtStaticIp.BackColor = Theme.Surface; txtStaticIp.ForeColor = Theme.Text; txtStaticIp.BorderStyle = BorderStyle.FixedSingle;

            chkKeepWifi.Text = "保留追踪器已存的 WiFi 名称与密码（换电脑仅改 IP 时勾选）";
            chkKeepWifi.ForeColor = Theme.Text;
            chkKeepWifi.Location = new Point(18, 170);
            chkKeepWifi.AutoSize = true;
            chkKeepWifi.Checked = true;
            chkKeepWifi.CheckedChanged += delegate { UpdateInputs(); };

            var lSsid = new Label { Text = "5GHz WiFi 名称（SSID）", ForeColor = Theme.Dim, Font = Theme.Small, Location = new Point(18, 202), AutoSize = true };
            txtSsid.Location = new Point(18, 224); txtSsid.Width = 248;
            txtSsid.BackColor = Theme.Surface; txtSsid.ForeColor = Theme.Text; txtSsid.BorderStyle = BorderStyle.FixedSingle;

            var lPass = new Label { Text = "WiFi 密码", ForeColor = Theme.Dim, Font = Theme.Small, Location = new Point(290, 202), AutoSize = true };
            txtPass.Location = new Point(290, 224); txtPass.Width = 252;
            txtPass.BackColor = Theme.Surface; txtPass.ForeColor = Theme.Text; txtPass.BorderStyle = BorderStyle.FixedSingle;
            txtPass.UseSystemPasswordChar = true;

            msg.Location = new Point(18, 266);
            msg.Size = new Size(524, 62);
            msg.ForeColor = Theme.Dim;
            msg.Text = "提示：换新电脑时，先点主界面“启动服务”，再逐台插 USB 点“写入 WiFi 模式”即可。";

            btnApply = Theme.MakeButton("写入 WiFi 模式", Theme.Accent);
            btnApply.Location = new Point(18, 344);
            btnApply.Size = new Size(165, 38);
            btnApply.Click += delegate { ApplyWifi(); };

            btnDongle = Theme.MakeButton("切回接收器模式", Theme.Surface);
            btnDongle.Location = new Point(195, 344);
            btnDongle.Size = new Size(155, 38);
            btnDongle.Click += delegate { RestoreDongle(); };

            var btnClose = Theme.MakeButton("关闭", Theme.Inset);
            btnClose.Location = new Point(448, 344);
            btnClose.Size = new Size(94, 38);
            btnClose.DialogResult = DialogResult.Cancel;
            CancelButton = btnClose;

            Controls.AddRange(new Control[]
            {
                tip, devInfo, btnRefresh, lIp, txtServerIp, lStatic, txtStaticIp,
                chkKeepWifi, lSsid, txtSsid, lPass, txtPass, msg, btnApply, btnDongle, btnClose
            });

            UpdateInputs();
            Load += delegate { RefreshUsb(); };
        }

        void UpdateInputs()
        {
            bool editWifi = !chkKeepWifi.Checked;
            txtSsid.Enabled = !busy && editWifi;
            txtPass.Enabled = !busy && editWifi;
            txtServerIp.Enabled = !busy;
            txtStaticIp.Enabled = !busy;
            chkKeepWifi.Enabled = !busy;
            btnRefresh.Enabled = !busy;
            btnApply.Enabled = !busy && hasDevice;
            btnDongle.Enabled = !busy && hasDevice;
        }

        void RefreshUsb()
        {
            busy = true;
            devInfo.Text = "正在检测 USB 追踪器…";
            UpdateInputs();
            ThreadPool.QueueUserWorkItem(delegate
            {
                Dictionary<string, object> res = null;
                string err = "";
                try { res = Api.Get("/api/usb/status", 10000); }
                catch (Exception ex) { err = ex.Message; }
                BeginInvoke((Action)delegate
                {
                    busy = false;
                    if (err.Length > 0 || res == null)
                    {
                        hasDevice = false;
                        devInfo.Text = "检测失败：" + (err.Length > 0 ? err : "后台无响应");
                        devInfo.ForeColor = Theme.Warn;
                    }
                    else
                    {
                        string lanIp = Api.Str(res, "lanIp");
                        if (txtServerIp.Text.Trim().Length == 0 && lanIp.Length > 0) txtServerIp.Text = lanIp;
                        object devObj;
                        var dev = res.TryGetValue("device", out devObj) ? devObj as Dictionary<string, object> : null;
                        if (dev == null)
                        {
                            hasDevice = false;
                            string apiErr = Api.Str(res, "error");
                            devInfo.Text = apiErr.Length > 0 ? apiErr : "未检测到 USB 追踪器 · 请插好支持数据传输的 Type-C 线后点“刷新”";
                            devInfo.ForeColor = Theme.Dim;
                        }
                        else
                        {
                            hasDevice = true;
                            string sn = Api.Str(dev, "serial");
                            string fw = Api.Str(dev, "firmware");
                            string mode = Api.Str(dev, "mode") == "wifi" ? "WiFi 模式" : "接收器模式";
                            savedSsid = Api.Str(dev, "ssid");
                            string curIp = Api.Str(dev, "serverIp");
                            string stIp = Api.Str(dev, "staticIp");
                            devInfo.Text = string.Format("已连接：{0}  (固件 {1})  ·  当前：{2}\n已存 WiFi：{3}  →  目标电脑：{4}",
                                sn, fw.Length > 0 ? fw : "未知", mode,
                                savedSsid.Length > 0 ? savedSsid : "未设置",
                                curIp.Length > 0 ? curIp : "未设置");
                            devInfo.ForeColor = Theme.Ok;
                            if (savedSsid.Length > 0 && txtSsid.Text.Trim().Length == 0) txtSsid.Text = savedSsid;
                            if (savedSsid.Length == 0) chkKeepWifi.Checked = false;
                            txtStaticIp.Text = stIp;
                        }
                    }
                    UpdateInputs();
                });
            });
        }

        void ApplyWifi()
        {
            string serverIp = txtServerIp.Text.Trim();
            if (serverIp.Length == 0)
            {
                msg.Text = "请填写目标电脑的局域网 IP。";
                msg.ForeColor = Theme.Warn;
                return;
            }
            var body = new Dictionary<string, object>
            {
                { "serverIp", serverIp },
                { "staticIp", txtStaticIp.Text.Trim() },
                { "ssid", chkKeepWifi.Checked ? "" : txtSsid.Text.Trim() },
                { "password", chkKeepWifi.Checked ? "" : txtPass.Text },
                { "country", "CN" }
            };
            busy = true;
            msg.Text = "正在写入 WiFi 模式并重启追踪器服务，请勿拔线…";
            msg.ForeColor = Theme.Text;
            UpdateInputs();
            ThreadPool.QueueUserWorkItem(delegate
            {
                Dictionary<string, object> res = null;
                string err = "";
                try { res = Api.Post("/api/usb/apply-wifi", body, 25000); }
                catch (Exception ex) { err = ex.Message; }
                BeginInvoke((Action)delegate
                {
                    busy = false;
                    if (err.Length > 0 || res == null)
                    {
                        msg.Text = "写入失败：" + (err.Length > 0 ? err : "后台无响应");
                        msg.ForeColor = Theme.Bad;
                    }
                    else if (Api.Bool(res, "ok"))
                    {
                        msg.Text = Api.Str(res, "message");
                        msg.ForeColor = Theme.Ok;
                        RefreshUsb();
                        return;
                    }
                    else
                    {
                        msg.Text = Api.Str(res, "error");
                        msg.ForeColor = Theme.Warn;
                    }
                    UpdateInputs();
                });
            });
        }

        void RestoreDongle()
        {
            if (MessageBox.Show(this, "把当前 USB 连接的追踪器切回接收器模式（Dongle）？\n（已保存的 WiFi 账号密码会保留）",
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            busy = true;
            msg.Text = "正在切回接收器模式，请稍候…";
            msg.ForeColor = Theme.Text;
            UpdateInputs();
            ThreadPool.QueueUserWorkItem(delegate
            {
                Dictionary<string, object> res = null;
                string err = "";
                try { res = Api.Post("/api/usb/restore-dongle", null, 25000); }
                catch (Exception ex) { err = ex.Message; }
                BeginInvoke((Action)delegate
                {
                    busy = false;
                    if (err.Length > 0 || res == null)
                    {
                        msg.Text = "切换失败：" + (err.Length > 0 ? err : "后台无响应");
                        msg.ForeColor = Theme.Bad;
                    }
                    else if (Api.Bool(res, "ok"))
                    {
                        msg.Text = Api.Str(res, "message");
                        msg.ForeColor = Theme.Ok;
                        RefreshUsb();
                        return;
                    }
                    else
                    {
                        msg.Text = Api.Str(res, "error");
                        msg.ForeColor = Theme.Warn;
                    }
                    UpdateInputs();
                });
            });
        }
    }

    class MainForm : Form
    {
        readonly Label svcText = new Label();
        readonly Panel svcDot = new Panel();
        readonly Button btnSvcToggle, btnOffAll, btnMb, btnMbCancel, btnSync, btnUsb;
        readonly Button tabMapBtn, tabScanBtn;
        readonly Panel mapHubPanel = new Panel();
        readonly TableLayoutPanel scanPanel = new TableLayoutPanel();
        readonly CheckBox chkFusion = new CheckBox();
        readonly CheckBox chkVrAutoLaunch = new CheckBox();
        readonly Button btnVrOverlayToggle;
        readonly Label vrOverlayStatus = new Label();
        readonly Button btnFusionToggle, btnEvolve, btnPcCancel, btnPcRefresh, btnPcPush, btnPcPull;
        readonly ComboBox pcMapCombo = new ComboBox();
        readonly ComboBox pcTargetCombo = new ComboBox();
        readonly Label pcStatusLabel = new Label();
        readonly ProgressBar pcProgress = new ProgressBar();
        readonly TextBox pcLogBox = new TextBox();
        readonly List<string> pcMapPaths = new List<string>();
        readonly List<string> pcTargetIps = new List<string>();
        readonly TrackerList list = new TrackerList();
        readonly Label countLabel = new Label();
        readonly FlowLayoutPanel steps = new FlowLayoutPanel();
        readonly Label say = new Label();
        readonly AreaGrid grid = new AreaGrid();
        readonly ComboBox target = new ComboBox();
        readonly Label mbMsg = new Label();
        readonly ListView transferList = new ListView();
        readonly List<string> targetIps = new List<string>();
        Process backend;
        volatile bool closing;
        MapSyncDialog syncDialog;
        bool serviceRunning, serviceBusy, mapSyncActive, pcMapActive, roomActive, roomStarting, calibrationReady, mapDistributionReady;
        bool pcMapsLoaded, pcMapsLoading;
        long lastVrCheckTicks;
        string lastPcLogSig = "";
        static readonly string[,] StepNames = { { "prepare", "准备设备" }, { "scan", "房间扫描" }, { "saving", "保存地图" }, { "sync", "分发地图" } };

        public MainForm()
        {
            Text = "UTK Hub";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Normal;
            ClientSize = new Size(1180, 680);
            MinimumSize = new Size(920, 540);
            StartPosition = FormStartPosition.CenterScreen;

            // top bar (clean & minimal)
            var top = new FlowLayoutPanel();
            top.Dock = DockStyle.Top;
            top.Height = 58;
            top.WrapContents = false;
            top.Padding = new Padding(16, 11, 16, 6);
            top.BackColor = Theme.Bg;
            var brand = new Panel { Size = new Size(35, 35), Margin = new Padding(0, 0, 6, 0) };
            brand.Paint += delegate(object sender, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Theme.FillCard(e.Graphics, new Rectangle(0, 0, 33, 33), Theme.Shake, Theme.Line, 9);
                Theme.DrawTracker(e.Graphics, 2, 2, 29, Theme.Accent);
            };
            var title = new Label { Text = "UTK Hub", Font = Theme.Title, AutoSize = true, Margin = new Padding(0, 3, 21, 0) };
            svcDot.Size = new Size(9, 9); svcDot.Margin = new Padding(0, 13, 5, 0); svcDot.BackColor = Theme.Dim;
            svcText.AutoSize = true; svcText.Margin = new Padding(0, 8, 16, 0); svcText.Text = "连接中…";
            btnSvcToggle = Theme.MakeButton("启动服务", Theme.Surface);
            btnUsb = Theme.MakeButton("USB 配置", Theme.Surface);
            btnOffAll = Theme.MakeButton("全部关机", Theme.Inset);
            btnOffAll.ForeColor = Theme.Bad;
            btnOffAll.Margin = new Padding(18, 3, 3, 3);
            btnSvcToggle.Click += delegate
            {
                if (serviceRunning)
                {
                    if (Confirm("停止服务？追踪器约 20 秒后会进入待机。")) PostAsync("/api/service/stop", null, null);
                }
                else
                {
                    PostAsync("/api/service/start", null, null);
                }
            };
            btnOffAll.Click += delegate
            {
                if (Confirm("关闭所有连接的追踪器？")) PostAsync("/api/poweroff", D("target", "all"), "关机失败");
            };
            btnUsb.Click += delegate
            {
                using (var dialog = new UsbConfigDialog())
                {
                    dialog.ShowDialog(this);
                }
            };
            top.Controls.AddRange(new Control[] { brand, title, svcDot, svcText, btnSvcToggle, btnUsb, btnOffAll });

            // left: trackers
            var left = new TableLayoutPanel { BackColor = Theme.Panel, Padding = new Padding(16), ColumnCount = 1, RowCount = 3 };
            left.RowStyles.Add(new RowStyle(SizeType.Absolute, 41));
            left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            left.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            var trackerTitle = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            var lt = new Label { Text = "追踪器", Font = Theme.Section, AutoSize = true, Margin = new Padding(0, 3, 12, 0) };
            countLabel.AutoSize = true; countLabel.ForeColor = Theme.Dim; countLabel.Margin = new Padding(0, 8, 0, 0);
            trackerTitle.Controls.AddRange(new Control[] { lt, countLabel });
            var trackerScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            trackerScroll.Controls.Add(list);
            trackerScroll.Resize += delegate { list.Width = Math.Max(1, trackerScroll.ClientSize.Width); };
            list.RowAction += OnRowAction;
            var hint = new Label { Text = "轻晃设备可在列表中定位它。待机时短按电源键唤醒。",
                ForeColor = Theme.Dim, Font = Theme.Small, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            left.Controls.Add(trackerTitle, 0, 0);
            left.Controls.Add(trackerScroll, 0, 1);
            left.Controls.Add(hint, 0, 2);

            // right container with 2 clean tabs: 地图管理 (default) | 重新扫描
            var rightHost = new TableLayoutPanel { BackColor = Theme.Panel, Padding = new Padding(16), ColumnCount = 1, RowCount = 2 };
            rightHost.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            rightHost.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var tabBar = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Theme.Panel };
            tabMapBtn = Theme.MakeButton("地图管理与融合", Theme.Accent);
            tabScanBtn = Theme.MakeButton("重新扫描房间", Theme.Surface);
            tabMapBtn.Margin = new Padding(0, 2, 8, 0);
            tabScanBtn.Margin = new Padding(0, 2, 8, 0);
            btnSync = Theme.MakeButton("点对点互传", Theme.Surface);
            btnSync.Margin = new Padding(0, 2, 0, 0);
            btnSync.Enabled = false;
            btnSync.Click += delegate
            {
                using (var dialog = new MapSyncDialog(list.Rows))
                {
                    syncDialog = dialog;
                    dialog.ShowDialog(this);
                    syncDialog = null;
                }
            };
            tabBar.Controls.AddRange(new Control[] { tabMapBtn, tabScanBtn, btnSync });

            var tabBody = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Theme.Panel };

            // === TAB 1: Map Hub & Fusion (Clean Daily View) ===
            mapHubPanel.Dock = DockStyle.Fill;
            mapHubPanel.BackColor = Theme.Panel;
            var hubLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Theme.Panel, Margin = Padding.Empty };
            hubLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            hubLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            hubLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            hubLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // Card 0: SteamVR Dashboard Overlay & Continuous Calibration toggle
            var cardVr = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, BackColor = Theme.Inset, Padding = new Padding(12, 8, 12, 8), Margin = new Padding(0, 4, 0, 8) };
            var vrTitle = new Label { Text = "SteamVR 仪表盘与持续校准", Font = Theme.Bold, ForeColor = Theme.Text, AutoSize = true, Margin = new Padding(0, 6, 10, 0) };
            btnVrOverlayToggle = Theme.MakeButton("启动 VR 仪表盘", Theme.Accent);
            btnVrOverlayToggle.Font = Theme.Small;
            chkVrAutoLaunch.Text = "随 SteamVR 自启动";
            chkVrAutoLaunch.Checked = true;
            chkVrAutoLaunch.AutoSize = true;
            chkVrAutoLaunch.ForeColor = Theme.Text;
            chkVrAutoLaunch.Font = Theme.Small;
            chkVrAutoLaunch.Margin = new Padding(8, 6, 8, 0);
            vrOverlayStatus.Text = "未启动";
            vrOverlayStatus.ForeColor = Theme.Dim;
            vrOverlayStatus.Font = Theme.Small;
            vrOverlayStatus.AutoSize = true;
            vrOverlayStatus.Margin = new Padding(4, 6, 0, 0);
            btnVrOverlayToggle.Click += delegate { ToggleVrOverlay(); };
            chkVrAutoLaunch.Click += delegate { ToggleVrAutoLaunch(); };
            cardVr.Controls.AddRange(new Control[] { vrTitle, btnVrOverlayToggle, chkVrAutoLaunch, vrOverlayStatus });

            // Card 1: One-click map evolution & fusion
            var card1 = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 4, BackColor = Theme.Inset, Padding = new Padding(14), Margin = new Padding(0, 4, 0, 10) };
            var c1Title = new Label { Text = "一键更新地图（免 USB · 免重扫）", Font = Theme.Bold, ForeColor = Theme.Text, AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
            var c1Row1 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
            btnEvolve = Theme.MakeButton("一键拉取、融合并灌回全部设备", Theme.Accent);
            btnEvolve.Padding = new Padding(12, 5, 12, 5);
            btnPcCancel = Theme.MakeButton("取消", Theme.Surface);
            btnPcCancel.Enabled = false;
            c1Row1.Controls.AddRange(new Control[] { btnEvolve, btnPcCancel });

            var c1Row2 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
            chkFusion.Text = "启用多台地图融合（合并多视角，提升定位可信度）";
            chkFusion.Checked = true; // 默认勾选
            chkFusion.AutoSize = true;
            chkFusion.ForeColor = Theme.Text;
            chkFusion.Margin = new Padding(2, 6, 10, 0);
            btnFusionToggle = Theme.MakeButton("关闭融合", Theme.Surface);
            btnFusionToggle.Font = Theme.Small;
            btnFusionToggle.Click += delegate { chkFusion.Checked = !chkFusion.Checked; };
            chkFusion.CheckedChanged += delegate { SyncFusionUi(); };
            c1Row2.Controls.AddRange(new Control[] { chkFusion, btnFusionToggle });

            var c1Row3 = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            pcStatusLabel.Text = "就绪：平时玩完点一下即可把多台视角合入同一张高可信度地图。";
            pcStatusLabel.ForeColor = Theme.Dim;
            pcStatusLabel.Font = Theme.Small;
            pcStatusLabel.AutoSize = true;
            pcStatusLabel.Margin = new Padding(0, 2, 0, 6);
            pcProgress.Dock = DockStyle.Fill;
            pcProgress.Height = 8;
            pcProgress.Style = ProgressBarStyle.Continuous;
            pcProgress.Minimum = 0; pcProgress.Maximum = 100; pcProgress.Value = 0;
            c1Row3.Controls.Add(pcStatusLabel, 0, 0);
            c1Row3.Controls.Add(pcProgress, 0, 1);

            card1.Controls.Add(c1Title, 0, 0);
            card1.Controls.Add(c1Row1, 0, 1);
            card1.Controls.Add(c1Row2, 0, 2);
            card1.Controls.Add(c1Row3, 0, 3);

            // Card 2: PC Map Library (Wi-Fi Pull / Push)
            var card2 = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 3, BackColor = Theme.Inset, Padding = new Padding(14), Margin = new Padding(0, 0, 0, 10) };
            var c2Title = new Label { Text = "电脑地图库（随时 Wi-Fi 灌图或备份）", Font = Theme.Bold, ForeColor = Theme.Text, AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
            var c2Row1 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 6) };
            pcMapCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            pcMapCombo.Width = 430; pcMapCombo.Font = Theme.Small;
            pcMapCombo.BackColor = Theme.Surface; pcMapCombo.ForeColor = Theme.Text; pcMapCombo.FlatStyle = FlatStyle.Flat;
            pcMapCombo.Margin = new Padding(0, 5, 6, 0);
            btnPcRefresh = Theme.MakeButton("刷新", Theme.Surface);
            btnPcRefresh.Font = Theme.Small;
            c2Row1.Controls.AddRange(new Control[] { pcMapCombo, btnPcRefresh });

            var c2Row2 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
            var tgtLbl = new Label { Text = "灌入目标", AutoSize = true, ForeColor = Theme.Dim, Font = Theme.Small, Margin = new Padding(0, 8, 6, 0) };
            pcTargetCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            pcTargetCombo.Width = 175; pcTargetCombo.Font = Theme.Small;
            pcTargetCombo.BackColor = Theme.Surface; pcTargetCombo.ForeColor = Theme.Text; pcTargetCombo.FlatStyle = FlatStyle.Flat;
            pcTargetCombo.Margin = new Padding(0, 5, 8, 0);
            btnPcPush = Theme.MakeButton("Wi-Fi 灌入", Theme.Accent);
            btnPcPull = Theme.MakeButton("仅拉取备份", Theme.Surface);
            c2Row2.Controls.AddRange(new Control[] { tgtLbl, pcTargetCombo, btnPcPush, btnPcPull });

            card2.Controls.Add(c2Title, 0, 0);
            card2.Controls.Add(c2Row1, 0, 1);
            card2.Controls.Add(c2Row2, 0, 2);

            // Card 3: Clean Live Log
            var card3 = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Inset, Padding = new Padding(12), Margin = Padding.Empty };
            card3.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            card3.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var c3Title = new Label { Text = "执行记录", Font = Theme.Small, ForeColor = Theme.Dim, Dock = DockStyle.Fill };
            pcLogBox.Multiline = true;
            pcLogBox.ReadOnly = true;
            pcLogBox.ScrollBars = ScrollBars.Vertical;
            pcLogBox.BorderStyle = BorderStyle.None;
            pcLogBox.BackColor = Theme.Bg;
            pcLogBox.ForeColor = Theme.Dim;
            pcLogBox.Font = Theme.Small;
            pcLogBox.Dock = DockStyle.Fill;
            pcLogBox.Text = "暂无记录。";
            card3.Controls.Add(c3Title, 0, 0);
            card3.Controls.Add(pcLogBox, 0, 1);

            hubLayout.Controls.Add(cardVr, 0, 0);
            hubLayout.Controls.Add(card1, 0, 1);
            hubLayout.Controls.Add(card2, 0, 2);
            hubLayout.Controls.Add(card3, 0, 3);
            mapHubPanel.Controls.Add(hubLayout);

            btnEvolve.Click += delegate
            {
                bool useFusion = chkFusion.Checked;
                int total = list.Rows.Count;
                int online = list.Rows.FindAll(row => row.Track != "nodata").Count;
                int ready = list.Rows.FindAll(row => row.PositionValid).Count;
                string tip;
                if (useFusion && ready < 2)
                {
                    tip = "注意：当前只有 " + ready + " / " + Math.Max(total, online) + " 台处于正常定位，无法多台融合！\n建议等其他追踪器全部变成绿色「追踪中」后再操作。\n\n仍要继续只处理当前就绪的设备吗？";
                }
                else if (ready < total || online < total)
                {
                    tip = "注意：当前仅 " + ready + " / " + total + " 台处于定位中（在线 " + online + " 台），未就绪的设备本次不会参与。\n\n确定继续吗？";
                }
                else
                {
                    tip = useFusion
                        ? "当前 " + ready + " / " + total + " 台全部就绪。\n将通过 Wi-Fi 并发拉取、融合为一张高可信度地图后同时灌回全部 " + online + " 台设备。继续？"
                        : "当前 " + ready + " / " + total + " 台全部就绪（已关闭融合）。\n将直接同步地图到全部 " + online + " 台设备。继续？";
                }
                if (!Confirm(tip)) return;
                PostAsync("/api/pc-maps/evolve", D("fusion", useFusion), "启动更新失败");
            };
            btnPcCancel.Click += delegate { PostAsync("/api/pc-maps/cancel", null, null); };
            btnPcRefresh.Click += delegate { RefreshPcMapsAsync(); };
            btnPcPull.Click += delegate { PostAsync("/api/pc-maps/pull", null, "拉取备份失败"); };
            btnPcPush.Click += delegate
            {
                if (pcMapCombo.SelectedIndex < 0 || pcMapCombo.SelectedIndex >= pcMapPaths.Count)
                {
                    MessageBox.Show(this, "请先在电脑地图库中选择一张地图。", "UTK Hub");
                    return;
                }
                string mapPath = pcMapPaths[pcMapCombo.SelectedIndex];
                string tgtIp = (pcTargetCombo.SelectedIndex >= 0 && pcTargetCombo.SelectedIndex < pcTargetIps.Count)
                    ? pcTargetIps[pcTargetCombo.SelectedIndex] : "all";
                string tgtName = pcTargetCombo.SelectedItem != null ? pcTargetCombo.SelectedItem.ToString() : "全部在线设备";
                if (!Confirm("确定通过 Wi-Fi 将所选地图灌入 [" + tgtName + "]？这会覆盖目标设备当前地图。")) return;
                var body = new Dictionary<string, object> { { "mapDir", mapPath }, { "target", tgtIp } };
                PostAsync("/api/pc-maps/push", body, "Wi-Fi 灌图失败");
            };
            SyncFusionUi();

            // === TAB 2: Room Calibration (Secondary, for new room only) ===
            scanPanel.Dock = DockStyle.Fill;
            scanPanel.BackColor = Theme.Panel;
            scanPanel.ColumnCount = 1; scanPanel.RowCount = 6;
            scanPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            scanPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            scanPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
            scanPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            scanPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            scanPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            steps.Dock = DockStyle.Fill; steps.Margin = Padding.Empty; steps.BackColor = Theme.Panel; steps.WrapContents = false;
            say.Dock = DockStyle.Fill; say.Font = Theme.Big; say.BackColor = Theme.Inset;
            say.Margin = new Padding(0, 0, 0, 8); say.Padding = new Padding(12, 5, 12, 5); say.TextAlign = ContentAlignment.MiddleLeft;
            say.Text = "换新房间时使用：选一台追踪器扫描，完成后可自动分发给其他设备。";
            var mapPanel = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            grid.Dock = DockStyle.Fill;
            transferList.Dock = DockStyle.Fill;
            transferList.View = View.Details;
            transferList.FullRowSelect = true;
            transferList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            transferList.BackColor = Theme.Inset; transferList.ForeColor = Theme.Text;
            transferList.BorderStyle = BorderStyle.None;
            transferList.Columns.Add("接收设备", 146); transferList.Columns.Add("结果", 83); transferList.Columns.Add("进度", 190);
            transferList.Resize += delegate
            {
                int w = transferList.ClientSize.Width;
                transferList.Columns[0].Width = Math.Max(109, w / 3);
                transferList.Columns[1].Width = Math.Max(76, w / 6);
                transferList.Columns[2].Width = Math.Max(100, w - transferList.Columns[0].Width - transferList.Columns[1].Width - 22);
            };
            transferList.Visible = false;
            mapPanel.Controls.Add(transferList); mapPanel.Controls.Add(grid);
            var ctrl = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Theme.Panel, Margin = new Padding(0, 4, 0, 8) };
            target.DropDownStyle = ComboBoxStyle.DropDownList; target.Width = 235; target.Font = Theme.Normal;
            target.AccessibleName = "地图源";
            target.BackColor = Theme.Surface; target.ForeColor = Theme.Text; target.FlatStyle = FlatStyle.Flat;
            target.Margin = new Padding(0, 6, 6, 0);
            var chooseLabel = new Label { Text = "地图源", AutoSize = true, Margin = new Padding(0, 8, 8, 0), ForeColor = Theme.Dim };
            btnMb = Theme.MakeButton("开始扫描", Theme.Accent);
            btnMbCancel = Theme.MakeButton("取消", Theme.Surface);
            btnMb.Enabled = false;
            btnMbCancel.Enabled = false;
            mbMsg.AutoSize = true; mbMsg.ForeColor = Theme.Warn; mbMsg.Margin = new Padding(0, 0, 0, 2);
            btnMb.Click += delegate { StartMapbuild(); };
            btnMbCancel.Click += delegate { PostAsync("/api/mapbuild/cancel", null, null); };
            ctrl.Controls.AddRange(new Control[] { chooseLabel, target, btnMb, btnMbCancel });
            var note = new Label { Text = "每个方向上、下、左、右各摆两次，约 40°。听到提示音后按语音继续。",
                ForeColor = Theme.Dim, Font = Theme.Small, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            scanPanel.Controls.Add(ctrl, 0, 0); scanPanel.Controls.Add(steps, 0, 1);
            scanPanel.Controls.Add(say, 0, 2); scanPanel.Controls.Add(mapPanel, 0, 3);
            scanPanel.Controls.Add(note, 0, 4); scanPanel.Controls.Add(mbMsg, 0, 5);
            scanPanel.Visible = false;

            tabBody.Controls.Add(scanPanel);
            tabBody.Controls.Add(mapHubPanel);
            rightHost.Controls.Add(tabBar, 0, 0);
            rightHost.Controls.Add(tabBody, 0, 1);

            tabMapBtn.Click += delegate { SwitchRightTab(true); };
            tabScanBtn.Click += delegate { SwitchRightTab(false); };
            SwitchRightTab(true);

            var split = new TableLayoutPanel();
            split.Dock = DockStyle.Fill; split.ColumnCount = 2; split.RowCount = 1;
            split.Padding = new Padding(16, 0, 16, 16); split.BackColor = Theme.Bg;
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            left.Dock = DockStyle.Fill; rightHost.Dock = DockStyle.Fill;
            left.Margin = new Padding(0, 0, 8, 0); rightHost.Margin = new Padding(8, 0, 0, 0);
            split.Controls.Add(left, 0, 0); split.Controls.Add(rightHost, 1, 0);
            Controls.Add(split);
            Controls.Add(top);
            RenderSteps("");

            Load += delegate
            {
                var work = Screen.FromControl(this).WorkingArea;
                Size = new Size(Math.Min(Width, work.Width - 24), Math.Min(Height, work.Height - 24));
                Location = new Point(work.Left + (work.Width - Width) / 2, work.Top + (work.Height - Height) / 2);
                EnsureBackend();
                new Thread(PollLoop) { IsBackground = true }.Start();
            };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (mapSyncActive || pcMapActive || roomActive || roomStarting)
                {
                    e.Cancel = true;
                    pcStatusLabel.Text = "请先等待当前操作结束，或点击取消后再关闭。";
                    mbMsg.Text = "请先等待当前操作结束，或取消后再关闭。";
                    return;
                }
                closing = true;
                try { if (backend != null && !backend.HasExited) backend.Kill(); } catch { }
            };
        }

        void SwitchRightTab(bool showMapHub)
        {
            mapHubPanel.Visible = showMapHub;
            scanPanel.Visible = !showMapHub;
            tabMapBtn.BackColor = showMapHub ? Theme.Accent : Theme.Surface;
            tabMapBtn.ForeColor = showMapHub ? Theme.AccentInk : Theme.Text;
            tabMapBtn.FlatAppearance.BorderColor = showMapHub ? Theme.Accent : Theme.Line;
            tabScanBtn.BackColor = !showMapHub ? Theme.Accent : Theme.Surface;
            tabScanBtn.ForeColor = !showMapHub ? Theme.AccentInk : Theme.Text;
            tabScanBtn.FlatAppearance.BorderColor = !showMapHub ? Theme.Accent : Theme.Line;
        }

        string FindVrOverlayExe()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string[] cands = {
                Path.Combine(dir, "overlay", "UtkVrOverlay.exe"),
                Path.Combine(dir, "..", "overlay", "UtkVrOverlay.exe"),
                Path.Combine(dir, "UtkVrOverlay.exe")
            };
            foreach (var c in cands)
            {
                try { string f = Path.GetFullPath(c); if (File.Exists(f)) return f; } catch { }
            }
            return null;
        }

        void RefreshVrOverlayStatus(bool force = false)
        {
            long nowTicks = Environment.TickCount;
            if (!force && Math.Abs(nowTicks - lastVrCheckTicks) < 1500) return;
            lastVrCheckTicks = nowTicks;
            bool running = Process.GetProcessesByName("UtkVrOverlay").Length > 0;
            bool steamVr = Process.GetProcessesByName("vrserver").Length > 0;
            string exe = FindVrOverlayExe();
            btnVrOverlayToggle.Enabled = exe != null;
            string btnTxt = running ? "关闭 VR 仪表盘" : "启动 VR 仪表盘";
            if (btnVrOverlayToggle.Text != btnTxt) btnVrOverlayToggle.Text = btnTxt;
            btnVrOverlayToggle.BackColor = running ? Color.FromArgb(26, 68, 52) : Theme.Accent;
            btnVrOverlayToggle.ForeColor = running ? Theme.Ok : Theme.AccentInk;
            string stTxt = exe == null ? "未找到 UtkVrOverlay.exe"
                : running ? "运行中（在 SteamVR 底部栏点图标打开）"
                : steamVr ? "SteamVR 已运行 · 点左侧启动" : "等待 SteamVR 启动";
            if (vrOverlayStatus.Text != stTxt) vrOverlayStatus.Text = stTxt;
            vrOverlayStatus.ForeColor = running ? Theme.Ok : steamVr ? Theme.Accent : Theme.Dim;
        }

        void ToggleVrOverlay()
        {
            var procs = Process.GetProcessesByName("UtkVrOverlay");
            if (procs.Length > 0)
            {
                foreach (var p in procs) { try { p.Kill(); } catch { } }
                RefreshVrOverlayStatus(true);
                return;
            }
            string exe = FindVrOverlayExe();
            if (exe == null) { MessageBox.Show(this, "找不到 overlay\\UtkVrOverlay.exe。", "UTK Hub"); return; }
            if (Process.GetProcessesByName("vrserver").Length == 0)
            {
                MessageBox.Show(this, "SteamVR 当前未运行。请先启动 SteamVR，之后它会自动拉起，或再点此按钮启动。", "UTK Hub");
                return;
            }
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) };
                Process.Start(psi);
            }
            catch (Exception ex) { MessageBox.Show(this, "启动 VR 仪表盘失败：" + ex.Message, "UTK Hub"); }
            RefreshVrOverlayStatus(true);
        }

        void ToggleVrAutoLaunch()
        {
            string exe = FindVrOverlayExe();
            if (exe == null) { MessageBox.Show(this, "找不到 overlay\\UtkVrOverlay.exe。", "UTK Hub"); return; }
            bool enable = chkVrAutoLaunch.Checked;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var psi = new ProcessStartInfo(exe, enable ? "--register" : "--unregister")
                    { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe) };
                    var p = Process.Start(psi);
                    p.WaitForExit(6000);
                    BeginInvoke((Action)delegate { vrOverlayStatus.Text = enable ? "已开启随 SteamVR 自启动" : "已关闭随 SteamVR 自启动"; });
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)delegate { MessageBox.Show(this, "设置自启动失败：" + ex.Message, "UTK Hub"); });
                }
            });
        }

        void SyncFusionUi()
        {
            bool on = chkFusion.Checked;
            btnFusionToggle.Text = on ? "关闭融合" : "开启融合";
            btnEvolve.Text = on ? "一键拉取、融合并灌回全部设备" : "一键同步全部设备（不融合）";
        }

        void RefreshPcMapsAsync()
        {
            if (pcMapsLoading) return;
            pcMapsLoading = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var res = Api.Get("/api/pc-maps", 4000);
                    if (res == null || !Api.Bool(res, "ok")) return;
                    var arr = res.ContainsKey("maps") ? res["maps"] as ArrayList : null;
                    var labels = new List<string>();
                    var paths = new List<string>();
                    if (arr != null)
                    {
                        foreach (var o in arr)
                        {
                            var m = o as Dictionary<string, object>;
                            if (m == null) continue;
                            labels.Add(Api.Str(m, "label"));
                            paths.Add(Api.Str(m, "path"));
                        }
                    }
                    BeginInvoke((Action)delegate
                    {
                        string prev = pcMapCombo.SelectedIndex >= 0 && pcMapCombo.SelectedIndex < pcMapPaths.Count ? pcMapPaths[pcMapCombo.SelectedIndex] : null;
                        pcMapCombo.Items.Clear();
                        pcMapPaths.Clear();
                        for (int i = 0; i < labels.Count; i++) { pcMapCombo.Items.Add(labels[i]); pcMapPaths.Add(paths[i]); }
                        if (pcMapCombo.Items.Count > 0)
                        {
                            int idx = prev != null ? pcMapPaths.IndexOf(prev) : 0;
                            pcMapCombo.SelectedIndex = idx >= 0 ? idx : 0;
                        }
                        pcMapsLoaded = true;
                    });
                }
                catch { }
                finally { pcMapsLoading = false; }
            });
        }

        static Dictionary<string, object> D(string k, object v)
        {
            var d = new Dictionary<string, object>(); d[k] = v; return d;
        }

        bool Confirm(string text)
        {
            return MessageBox.Show(this, text, "UTK Hub", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        }

        void PostAsync(string path, Dictionary<string, object> body, string failText)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var r = Api.Post(path, body);
                    if (failText != null && r != null && r.ContainsKey("ok") && !Api.Bool(r, "ok"))
                        BeginInvoke((Action)delegate { MessageBox.Show(this, failText + "：" + Api.Str(r, "error"), "UTK Hub"); });
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)delegate { MessageBox.Show(this, "后台没有响应：" + ex.Message, "UTK Hub"); });
                }
            });
        }

        void OnRowAction(TrackerRow r, string action)
        {
            if (action == "identify")
            {
                PostAsync("/api/identify", D("target", r.Ip), "闪灯失败");
                return;
            }
            if (mapSyncActive || pcMapActive || roomActive || roomStarting)
            {
                MessageBox.Show(this, "当前正在执行地图拉取/灌入或房间校准，请等待结束后再关机。", "UTK Hub");
                return;
            }
            if (Confirm("关闭追踪器 " + r.Serial + "？")) PostAsync("/api/poweroff", D("target", r.Ip), "关机失败");
        }

        void StartMapbuild()
        {
            if (roomStarting || roomActive || target.SelectedIndex < 0 || target.SelectedIndex >= targetIps.Count) return;
            string ip = targetIps[target.SelectedIndex];
            var source = list.Rows.Find(row => row.Ip == ip && row.Track != "nodata" && row.Serial.Length > 0);
            if (source == null) { mbMsg.Text = "请唤醒地图源后再试。"; return; }
            string[] receivers;
            using (var dialog = new CalibrationDialog(source, list.Rows, mapDistributionReady))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                receivers = dialog.Receivers();
            }
            roomStarting = true;
            btnMb.Enabled = false;
            mbMsg.Text = "";
            var body = new Dictionary<string, object> { { "ip", ip }, { "receivers", receivers }, { "replace", true } };
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = "";
                try
                {
                    var r = Api.Post("/api/mapbuild/start", body);
                    if (!Api.Bool(r, "ok")) error = Api.Str(r, "error");
                }
                catch (Exception ex) { error = ex.Message; }
                BeginInvoke((Action)delegate { roomStarting = false; mbMsg.Text = error; });
            });
        }

        // Start hub_server.py if nothing answers on 19010 yet.
        void EnsureBackend()
        {
            try { Api.Get("/api/mapbuild", 800); return; } catch { }
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string script = Path.Combine(dir, "hub_server.py");
            if (!File.Exists(script)) { svcText.Text = "找不到 hub_server.py（要和 UTK-Hub.exe 放在同一个文件夹）"; return; }
            // Fresh PATH from the registry, so a Python/adb installed after login is found.
            string freshPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) + ";" +
                               Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
            string python = null;
            foreach (var p in freshPath.Split(';'))
            {
                try
                {
                    if (p.Trim().Length == 0) continue;
                    string c = Path.Combine(Environment.ExpandEnvironmentVariables(p.Trim()), "python.exe");
                    if (File.Exists(c) && !c.ToLowerInvariant().Contains("windowsapps")) { python = c; break; }
                }
                catch { }
            }
            if (python == null)
            {
                string c = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Python\Python314\python.exe");
                if (File.Exists(c)) python = c;
            }
            if (python == null) { svcText.Text = "找不到 Python，后台无法启动"; return; }
            var psi = new ProcessStartInfo(python, "-I \"" + script + "\"");
            psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.WorkingDirectory = dir;
            psi.EnvironmentVariables["PATH"] = freshPath;
            try { backend = Process.Start(psi); }
            catch (Exception ex) { svcText.Text = "无法启动后台（需要 Python）：" + ex.Message; }
        }

        void PollLoop()
        {
            while (!closing)
            {
                Dictionary<string, object> dev = null, mb = null;
                try { dev = Api.Get("/api/devices", 1500); } catch { }
                try { mb = Api.Get("/api/mapbuild", 1500); } catch { }
                try { BeginInvoke((Action)delegate { Apply(dev, mb); }); } catch { return; }
                Thread.Sleep(300);
            }
        }

        void Apply(Dictionary<string, object> dev, Dictionary<string, object> mb)
        {
            RefreshVrOverlayStatus();
            if (dev == null)
            {
                svcDot.BackColor = Theme.Dim; svcText.Text = "后台启动中…";
                return;
            }
            bool service = Api.Bool(dev, "service"), debug = Api.Bool(dev, "debug");
            serviceRunning = service;
            calibrationReady = service && debug;
            mapDistributionReady = Api.Bool(dev, "mapSyncReady");
            object svcJobVal;
            var svcJob = dev.TryGetValue("serviceJob", out svcJobVal) ? svcJobVal as Dictionary<string, object> : null;
            serviceBusy = Api.Bool(svcJob, "busy");
            if (mb != null) roomActive = Api.Bool(mb, "active");
            svcDot.BackColor = !service ? Theme.Bad : mapDistributionReady ? Theme.Ok : Theme.Warn;
            string nextSvcText = serviceBusy ? "服务切换中…"
                : !service ? "服务未运行"
                : !debug ? "服务未开启调试模式"
                : !mapDistributionReady ? "服务未支持传图（请重启服务）"
                : "服务运行中";
            if (svcText.Text != nextSvcText) svcText.Text = nextSvcText;
            object syncValue;
            var sync = dev.TryGetValue("mapSync", out syncValue) ? syncValue as Dictionary<string, object> : null;
            mapSyncActive = Api.Bool(sync, "active");
            if (syncDialog != null) syncDialog.Apply(sync);

            object pcJobVal;
            var pcJob = dev.TryGetValue("pcMapJob", out pcJobVal) ? pcJobVal as Dictionary<string, object> : null;
            bool wasPcActive = pcMapActive;
            pcMapActive = Api.Bool(pcJob, "active");
            if (pcJob != null)
            {
                string ptxt = Api.Str(pcJob, "text");
                if (ptxt.Length > 0) pcStatusLabel.Text = ptxt;
                pcStatusLabel.ForeColor = Api.Str(pcJob, "error").Length > 0 ? Theme.Bad : pcMapActive ? Theme.Accent : Api.Bool(pcJob, "done") ? Theme.Ok : Theme.Dim;
                int pct = Math.Max(0, Math.Min(100, Api.Int(pcJob, "percent", 0)));
                if (pcProgress.Value != pct) pcProgress.Value = pct;
                object logsVal;
                var logsArr = pcJob.TryGetValue("logs", out logsVal) ? logsVal as ArrayList : null;
                if (logsArr != null && logsArr.Count > 0)
                {
                    var sb = new StringBuilder();
                    foreach (var line in logsArr) sb.AppendLine(line.ToString());
                    string sig = sb.ToString();
                    if (sig != lastPcLogSig)
                    {
                        lastPcLogSig = sig;
                        pcLogBox.Text = sig;
                        pcLogBox.SelectionStart = pcLogBox.TextLength;
                        pcLogBox.ScrollToCaret();
                    }
                }
            }
            if (!pcMapsLoaded || (wasPcActive && !pcMapActive)) RefreshPcMapsAsync();

            bool busy = serviceBusy || mapSyncActive || pcMapActive || roomActive || roomStarting;
            string svcBtnTxt = serviceBusy ? "切换中…" : service ? "停止服务" : "启动服务";
            if (btnSvcToggle.Text != svcBtnTxt) btnSvcToggle.Text = svcBtnTxt;
            btnSvcToggle.BackColor = service ? Theme.Inset : Theme.Surface;
            btnSvcToggle.Enabled = !busy;
            btnOffAll.Enabled = service && !busy;

            list.Rows.Clear();
            var arr = dev.ContainsKey("devices") ? dev["devices"] as ArrayList : null;
            var ips = new List<string>(); var labels = new List<string>();
            if (arr != null)
            {
                foreach (var o in arr)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    var r = new TrackerRow();
                    r.Ip = Api.Str(d, "ip"); r.Serial = Api.Str(d, "serial"); r.Firmware = Api.Str(d, "firmware");
                    r.Track = Api.Str(d, "track"); r.LastText = Api.Str(d, "lastText"); r.PositionValid = Api.Bool(d, "positionValid");
                    r.Battery = Api.Int(d, "battery", -1); r.Shaking = Api.Bool(d, "shaking");
                    list.Rows.Add(r);
                    ips.Add(r.Ip); labels.Add(r.Serial + "  ·  " + r.Ip);
                }
            }
            int total = list.Rows.Count;
            int online = list.Rows.FindAll(row => row.Track != "nodata").Count;
            int trackingCount = list.Rows.FindAll(row => row.PositionValid).Count;
            string nextCount = online + " 台在线" + (online > 0 ? " · " + trackingCount + " 台定位中" : "");
            if (countLabel.Text != nextCount) countLabel.Text = nextCount;
            if (list.Height != list.WantedHeight) list.Height = list.WantedHeight;
            list.Invalidate();
            btnSync.Enabled = mapDistributionReady && !busy && online >= 2;
            btnEvolve.Enabled = mapDistributionReady && !busy && trackingCount >= 1;
            string nextEvolveText = (chkFusion.Checked ? "一键拉取、融合并灌回" : "一键同步全部设备（不融合）")
                + (total > 0 ? "（" + trackingCount + "/" + total + "台就绪）" : "");
            if (btnEvolve.Text != nextEvolveText) btnEvolve.Text = nextEvolveText;
            btnPcPull.Enabled = !busy && trackingCount >= 1;
            btnPcPush.Enabled = mapDistributionReady && !busy && online >= 1 && pcMapPaths.Count > 0;
            btnPcCancel.Enabled = pcMapActive;
            chkFusion.Enabled = !busy;
            btnFusionToggle.Enabled = !busy;

            // keep pcTargetCombo updated ("全部在线设备" + each tracker)
            var tIps = new List<string> { "all" };
            var tLabels = new List<string> { "全部在线设备 (" + online + "台)" };
            for (int k = 0; k < ips.Count; k++) { tIps.Add(ips[k]); tLabels.Add(labels[k]); }
            string prevTgt = pcTargetCombo.SelectedIndex >= 0 && pcTargetCombo.SelectedIndex < pcTargetIps.Count ? pcTargetIps[pcTargetCombo.SelectedIndex] : "all";
            if (string.Join("|", tIps.ToArray()) != string.Join("|", pcTargetIps.ToArray()) || pcTargetCombo.Items.Count != tLabels.Count)
            {
                pcTargetCombo.Items.Clear(); pcTargetIps.Clear();
                for (int k = 0; k < tIps.Count; k++) { pcTargetCombo.Items.Add(tLabels[k]); pcTargetIps.Add(tIps[k]); }
                int tidx = pcTargetIps.IndexOf(prevTgt);
                pcTargetCombo.SelectedIndex = tidx >= 0 ? tidx : 0;
            }
            else if (pcTargetCombo.Items.Count > 0 && (string)pcTargetCombo.Items[0] != tLabels[0])
            {
                pcTargetCombo.Items[0] = tLabels[0];
            }

            // keep the selection while the list refreshes
            string selected = target.SelectedIndex >= 0 && target.SelectedIndex < targetIps.Count ? targetIps[target.SelectedIndex] : null;
            if (string.Join("|", ips.ToArray()) != string.Join("|", targetIps.ToArray()) || target.Items.Count != labels.Count)
            {
                target.Items.Clear(); targetIps.Clear();
                for (int k = 0; k < ips.Count; k++) { target.Items.Add(labels[k]); targetIps.Add(ips[k]); }
                int idx = selected == null ? list.Rows.FindIndex(row => row.PositionValid) : targetIps.IndexOf(selected);
                if (target.Items.Count > 0) target.SelectedIndex = Math.Max(0, idx);
            }
            else
            {
                for (int k = 0; k < labels.Count; k++) if ((string)target.Items[k] != labels[k]) target.Items[k] = labels[k];
            }

            if (mb != null)
            {
                string stage = Api.Str(mb, "stage");
                object receiverValue;
                var receivers = mb.TryGetValue("receivers", out receiverValue) ? receiverValue as ArrayList : null;
                bool distributing = receivers != null && receivers.Count > 0;
                RenderSteps(stage, distributing);
                string text = Api.Str(mb, "text");
                if (text.Length > 0) say.Text = text;
                say.BackColor = Api.Bool(mb, "lost") ? Color.FromArgb(67, 49, 34) : Theme.Inset;
                say.ForeColor = stage == "failed" ? Theme.Warn : Theme.Text;
                grid.Stage = stage; grid.Area = Api.Int(mb, "area", -1); grid.Marks = Api.Int(mb, "marks", 0);
                grid.Invalidate();
                bool showReceivers = distributing && (stage == "sync" || stage == "done" || stage == "failed" || stage == "cancelled");
                grid.Visible = !showReceivers;
                transferList.Visible = showReceivers;
                if (showReceivers) RenderTransfers(receivers);
            }
            target.Enabled = !busy;
            btnMb.Enabled = calibrationReady && !busy && online > 0;
            btnMbCancel.Enabled = roomActive;
        }

        string renderedReceivers = null;
        void RenderTransfers(ArrayList receivers)
        {
            var rows = new List<ListViewItem>();
            var signature = new StringBuilder();
            foreach (var value in receivers)
            {
                var receiver = value as Dictionary<string, object>;
                if (receiver == null) continue;
                string ip = Api.Str(receiver, "ip"), serial = Api.Str(receiver, "serial");
                string state = Api.Str(receiver, "state"), text = Api.Str(receiver, "text");
                signature.Append(ip).Append('|').Append(state).Append('|').Append(text).Append('\n');
                string label = state == "done" ? "已定位" : state == "received" ? "待定位" : state == "failed" ? "失败"
                    : state == "copying" ? "分发中" : state == "skipped" ? "未分发" : state == "cancelled" ? "已取消" : "等待";
                Color color = state == "done" ? Theme.Ok : state == "failed" || state == "received" ? Theme.Warn
                    : state == "copying" ? Theme.Accent : Theme.Dim;
                var item = new ListViewItem(new[] { serial.Length > 0 ? serial : ip, label, text });
                item.UseItemStyleForSubItems = false;
                item.SubItems[1].ForeColor = color;
                rows.Add(item);
            }
            string next = signature.ToString();
            if (next == renderedReceivers) return;
            renderedReceivers = next;
            transferList.BeginUpdate();
            transferList.Items.Clear();
            transferList.Items.AddRange(rows.ToArray());
            transferList.EndUpdate();
        }

        string renderedStage = null;
        void RenderSteps(string stage, bool distributing = false)
        {
            string signature = stage + (distributing ? "+" : "");
            if (signature == renderedStage) return;
            renderedStage = signature;
            string key = stage;
            if (stage == "enter" || stage == "center" || stage == "crouch" || stage == "turn" || stage == "stand") key = "scan";
            if (stage == "source_ready") key = "saving";
            int now = -1;
            for (int i = 0; i < StepNames.GetLength(0); i++) if (StepNames[i, 0] == key) now = i;
            steps.Controls.Clear();
            for (int i = 0; i < StepNames.GetLength(0); i++)
            {
                var l = new Label();
                l.Text = StepNames[i, 1]; l.AutoSize = true; l.Padding = new Padding(8, 3, 8, 3); l.Margin = new Padding(0, 0, 6, 0);
                bool done = (stage == "done" && (i < 3 || distributing)) || (now >= 0 && i < now);
                l.BackColor = i == now ? Theme.Accent : done ? Color.FromArgb(31, 69, 56) : Theme.Surface;
                l.ForeColor = i == now ? Theme.AccentInk : done ? Theme.Ok : Theme.Dim;
                steps.Controls.Add(l);
            }
        }

        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
