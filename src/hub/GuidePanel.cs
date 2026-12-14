// "新手向导" page of UTK-Hub.exe: shows the one thing to do next, with a button for it wherever possible.
// What is done and what comes next is decided in setup_guide.py; only a missing backend (no Python) is handled here.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace UtkHub
{
    class GuidePanel : Panel
    {
        const string Help = "https://github.com/Kanaeasda-cloud/UTK-WiFi-MapHub";

        public Action<int> OpenTab = delegate { };
        public Action StartService = delegate { }, RetryBackend = delegate { }, OpenUsb = delegate { };
        public Func<Dictionary<string, object>> Calibration = delegate { return null; };    // state of the VR overlay, null without it

        readonly TableLayoutPanel stack, now, list;
        readonly Label head = new Label(), title = new Label(), help = new Label(), note = new Label();
        readonly FluentProgressBar progress = new FluentProgressBar();
        readonly TableLayoutPanel lines;
        readonly FlowLayoutPanel buttons;
        Dictionary<string, object> state;
        string backendProblem = "", shown = "", picked = "";
        bool needPython, busy;
        volatile bool closing;

        public GuidePanel()
        {
            BackColor = Theme.Panel;
            AutoScroll = true;
            Theme.ApplyDarkControlTheme(this);
            stack = Table(3, Theme.Panel); stack.AutoSizeMode = AutoSizeMode.GrowAndShrink; stack.Dock = DockStyle.None; stack.Location = Point.Empty; stack.Padding = new Padding(0, 4, 2, 4);

            now = new FluentCardTable { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 7, BackColor = Theme.Inset, Padding = new Padding(16, 14, 16, 12), Margin = new Padding(0, 0, 0, 8) };
            now.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            head.Font = Theme.Small; head.ForeColor = Theme.Dim; head.AutoSize = true; head.Margin = new Padding(0, 0, 0, 4);
            title.Font = Theme.Big; title.ForeColor = Theme.Text; title.AutoSize = true; title.Margin = new Padding(0, 0, 0, 8);
            progress.Dock = DockStyle.Fill; progress.Height = 6; progress.Minimum = 0; progress.Maximum = 100; progress.Margin = new Padding(0, 0, 0, 10);
            lines = Table(1, Theme.Inset); lines.ColumnCount = 2; lines.ColumnStyles.Clear();
            lines.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); lines.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, BackColor = Theme.Inset, Margin = new Padding(0, 8, 0, 4) };
            note.Font = Theme.Normal; note.AutoSize = true; note.Margin = new Padding(0, 4, 0, 4); note.ForeColor = Theme.Warn;
            help.Font = Theme.Small; help.ForeColor = Theme.Dim; help.AutoSize = true; help.Margin = new Padding(0, 4, 0, 0); note.Visible = false;
            now.Controls.Add(head, 0, 0); now.Controls.Add(title, 0, 1); now.Controls.Add(progress, 0, 2); now.Controls.Add(lines, 0, 3);
            now.Controls.Add(buttons, 0, 4); now.Controls.Add(note, 0, 5); now.Controls.Add(help, 0, 6);

            list = new FluentCardTable { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, BackColor = Theme.Inset, Padding = new Padding(12, 10, 12, 10), Margin = new Padding(0, 0, 0, 8) };
            list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var more = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, BackColor = Theme.Panel, Margin = new Padding(0, 0, 0, 8) };
            more.Controls.Add(Small("打开图文教程", delegate { Open(Help + "/blob/main/docs/%E6%96%B0%E6%89%8B%E6%95%99%E7%A8%8B.md"); }));
            more.Controls.Add(Small("复制诊断信息", delegate { CopyReport(); }));
            more.Controls.Add(Small("去 GitHub 提问", delegate { Open(Help + "/issues/new/choose"); }));
            stack.Controls.Add(now, 0, 0); stack.Controls.Add(more, 0, 1); stack.Controls.Add(list, 0, 2);
            Controls.Add(stack);
            Resize += delegate { FitWidth(); };
            Disposed += delegate { closing = true; };
            Render();
        }

        static TableLayoutPanel Table(int rows, Color back)
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = rows, BackColor = back, Margin = Padding.Empty };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return t;
        }

        FluentButton Small(string text, Action click)
        {
            var b = (FluentButton)Theme.MakeButton(text, Theme.Surface);
            b.Font = Theme.Small; b.MinimumSize = new Size(0, 30); b.Margin = new Padding(0, 0, 8, 0);
            b.Click += delegate { click(); };
            return b;
        }

        void FitWidth()
        {
            int w = Math.Max(240, Width - SystemInformation.VerticalScrollBarWidth);      // the same with and without the scroll bar
            if (stack.MaximumSize.Width == w) return;
            stack.SuspendLayout();
            stack.MinimumSize = new Size(w, 0); stack.MaximumSize = new Size(w, 0);
            int text = w - 40;
            foreach (var l in new[] { head, title, help, note }) l.MaximumSize = new Size(text, 0);
            foreach (Control c in lines.Controls) if (lines.GetColumn(c) == 1) c.MaximumSize = new Size(text - 34, 0);
            stack.ResumeLayout(true);
        }

        public void Start() { new Thread(Loop) { IsBackground = true }.Start(); }

        // The backend is not there: say why, and what helps. "" when it is.
        public void SetBackend(string problem, bool python)
        {
            if (problem == backendProblem && python == needPython) return;
            backendProblem = problem; needPython = python;
            Render();
        }

        public static string Query(Dictionary<string, object> cal)
        {
            bool vr = Process.GetProcessesByName("vrserver").Length > 0, hub = Process.GetProcessesByName("ViveTrackerServer").Length > 0;
            string q = "/api/guide?vr=" + (vr ? 1 : 0) + "&viveHub=" + (hub ? 1 : 0) + "&applied=" + Math.Max(0, Api.Int(cal, "applied", 0));
            var t = cal != null && cal.ContainsKey("trackers") ? cal["trackers"] as ArrayList : null;
            return vr && t != null ? q + "&vrTrackers=" + t.Count : q;
        }

        void Loop()
        {
            while (!closing)
            {
                bool visible = false;
                try { Invoke((Action)delegate { visible = Visible; }); } catch { if (closing || IsDisposed) return; }
                if (visible && !busy)
                {
                    Dictionary<string, object> s = null;
                    try { s = Api.Get(Query(Calibration()), 4000); } catch { }
                    try { BeginInvoke((Action)delegate { if (s != null && Api.Bool(s, "ok")) { state = s; Render(); } }); } catch { return; }
                }
                Thread.Sleep(visible ? 1000 : 300);
            }
        }

        // ---- what is on screen

        public void Show(Dictionary<string, object> s) { state = s; Render(); }        // for tests and pictures

        static ArrayList Arr(Dictionary<string, object> d, string k) { return d != null && d.ContainsKey(k) && d[k] != null ? d[k] as ArrayList ?? new ArrayList() : new ArrayList(); }

        void Render()
        {
            var steps = Arr(state, "steps");
            int current = Api.Int(state, "current", -1);
            string key, headText, titleText, helpText = ""; var texts = new List<string>(); var acts = new ArrayList(); int percent = 0, at = -1;
            if (backendProblem.Length > 0)
            {
                headText = "先做这一步";
                titleText = needPython ? "安装 Python" : "后台没有启动";
                if (needPython)
                {
                    texts.Add("点“打开下载页”，下载最新版 Python（黄色的大按钮）。");
                    texts.Add("打开安装程序，先勾选最下面的“Add python.exe to PATH”，再点“Install Now”。");
                    texts.Add("装好后回到这里，点“装好了，重试”。");
                    acts.Add(Act("url", "打开下载页", "https://www.python.org/downloads/"));
                    helpText = backendProblem + " Python 是免费的，UTK Hub 的后台要靠它运行。";
                }
                else { texts.Add(backendProblem); texts.Add("点“重试”。还是不行就点下面的“去 GitHub 提问”，把这段文字贴上去。"); }
                acts.Add(Act("retry", needPython ? "装好了，重试" : "重试", ""));
            }
            else if (state == null) { headText = "请稍候"; titleText = "正在检查…"; }
            else
            {
                int found = -1;
                for (int i = 0; i < steps.Count; i++) if (Api.Str(steps[i] as Dictionary<string, object>, "id") == picked) found = i;
                if (found == current) { picked = ""; found = -1; }
                at = found >= 0 ? found : current;
                int done = 0;
                foreach (var o in steps) if (Api.Bool(o as Dictionary<string, object>, "done")) done++;
                percent = steps.Count == 0 ? 0 : done * 100 / steps.Count;
                if (at < 0)
                {
                    headText = "全部完成"; titleText = "可以开始玩了";
                    foreach (var l in Arr(state, "doneLines")) texts.Add(l.ToString());
                }
                else
                {
                    var s = steps[at] as Dictionary<string, object>;
                    headText = "第 " + (at + 1) + " 步，共 " + steps.Count + " 步" + (Api.Bool(s, "done") ? "（已完成）" : at == current ? "，现在做这一步" : "（还没轮到）");
                    titleText = Api.Str(s, "title"); helpText = Api.Str(s, "help");
                    foreach (var l in Arr(s, "lines")) texts.Add(l.ToString());
                    acts.AddRange(Arr(s, "actions"));
                }
                if (found >= 0) acts.Add(Act("back", current < 0 ? "返回" : "回到现在的步骤", ""));
            }

            // Only build the controls again when something changed: no flicker, and no click gets lost
            key = headText + "|" + titleText + "|" + helpText + "|" + string.Join("|", texts.ToArray()) + "|" + busy + "|" + percent;
            foreach (var a in acts) key += "|" + Api.Str(a as Dictionary<string, object>, "label") + Api.Str(a as Dictionary<string, object>, "url");
            foreach (var o in steps) key += Api.Bool(o as Dictionary<string, object>, "done") ? "1" : "0";
            if (key == shown) return;
            if (!shown.StartsWith(headText + "|" + titleText + "|")) Say("", false);
            shown = key;

            var scroll = AutoScrollPosition;
            stack.SuspendLayout(); now.SuspendLayout(); lines.SuspendLayout(); buttons.SuspendLayout(); list.SuspendLayout();
            head.Text = headText; title.Text = titleText; help.Text = helpText; help.Visible = helpText.Length > 0;
            progress.Value = percent;
            Clear(lines); Clear(buttons); Clear(list);
            int text = Math.Max(200, stack.MaximumSize.Width - 74);
            for (int i = 0; i < texts.Count; i++)
            {
                lines.Controls.Add(new Label { Text = texts.Count > 1 ? (i + 1) + "." : "", Font = Theme.Bold, ForeColor = Theme.Accent, AutoSize = true, Margin = new Padding(0, 2, 6, 6) }, 0, i);
                lines.Controls.Add(new Label { Text = texts[i], Font = Theme.Normal, ForeColor = Theme.Text, AutoSize = true, MaximumSize = new Size(text, 0), Margin = new Padding(0, 2, 0, 6) }, 1, i);
            }
            bool first = true;
            foreach (var o in acts)
            {
                var a = o as Dictionary<string, object>;
                var b = (FluentButton)Theme.MakeButton(Api.Str(a, "label"), first ? Theme.Accent : Theme.Surface);
                b.MinimumSize = new Size(0, 38); b.Margin = new Padding(0, 0, 8, 6); b.Enabled = !busy;
                b.Click += delegate { Do(a); };
                buttons.Controls.Add(b);
                first = false;
            }
            for (int i = 0; i < steps.Count && backendProblem.Length == 0; i++)
            {
                var s = steps[i] as Dictionary<string, object>;
                bool done = Api.Bool(s, "done"); string id = Api.Str(s, "id");
                var row = new Label { Text = (done ? "✓   " : i == current ? "▶   " : "○   ") + (i + 1) + ". " + Api.Str(s, "title"), AutoSize = false, Height = 26, Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty, Cursor = Cursors.Hand, Font = i == at ? Theme.Bold : Theme.Normal,
                    ForeColor = i == at ? Theme.Accent : done ? Theme.Ok : i == current ? Theme.Text : Theme.Dim };
                row.Click += delegate { picked = id; Render(); };
                list.Controls.Add(row, 0, i);
            }
            list.Visible = list.Controls.Count > 0;
            list.ResumeLayout(); buttons.ResumeLayout(); lines.ResumeLayout(); now.ResumeLayout(); stack.ResumeLayout(true);
            AutoScrollPosition = new Point(0, -scroll.Y);
        }

        static void Clear(Control c)
        {
            while (c.Controls.Count > 0) { var x = c.Controls[0]; c.Controls.RemoveAt(0); x.Dispose(); }
        }

        static Dictionary<string, object> Act(string id, string label, string url)
        {
            var d = new Dictionary<string, object>(); d["id"] = id; d["label"] = label; d["url"] = url; return d;
        }

        // ---- buttons

        void Open(string url)
        {
            try { Process.Start(url); }
            catch { Say(url.StartsWith("steam:") ? "没有找到 Steam，请先安装 Steam。" : "浏览器没有打开，请手动打开：" + url, true); }
        }

        void Say(string text, bool bad) { note.Text = text; note.Visible = text.Length > 0; note.ForeColor = bad ? Theme.Warn : Theme.Ok; }

        void Do(Dictionary<string, object> a)
        {
            string id = Api.Str(a, "id");
            Say("", false);
            // A click disposes of the button it came from when the page is built again: do that after the click
            BeginInvoke((Action)delegate
            {
                if (id == "url") Open(Api.Str(a, "url"));
                else if (id == "back") { picked = ""; Render(); }
                else if (id == "retry") { SetBackend("", false); state = null; Render(); RetryBackend(); }
                else if (id == "service") StartService();
                else if (id == "usb") OpenUsb();
                else if (id == "tab") OpenTab(Api.Int(a, "tab", 1));
                else if (id == "firewall") Firewall(Api.Str(a, "python"));
                else if (Api.Str(a, "show").Length > 0) { picked = Api.Str(a, "show"); Render(); }
                else if (id == "pickBridge") Pick("installBridge", "选择下载的桥接压缩包");
                else if (id == "pickAdb") Pick("installAdb", "选择下载的 platform-tools 压缩包");
                else Post(id, "");
            });
        }

        void Pick(string action, string caption)
        {
            using (var d = new OpenFileDialog { Title = caption, Filter = "ZIP 压缩包 (*.zip)|*.zip" })
                if (d.ShowDialog(FindForm()) == DialogResult.OK) Post(action, d.FileName);
        }

        void Post(string action, string path)
        {
            busy = true; Say(action.StartsWith("install") ? "正在安装，请稍候…" : "请稍候…", false); Render();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = ""; Dictionary<string, object> next = null;
                try
                {
                    var body = new Dictionary<string, object> { { "action", action }, { "path", path } };
                    var r = Api.Post("/api/guide", body, 120000);
                    if (!Api.Bool(r, "ok")) error = Api.Str(r, "error").Length > 0 ? Api.Str(r, "error") : "没有完成，请再试一次。";
                    next = Api.Get(Query(Calibration()), 4000);
                }
                catch (Exception ex) { if (error.Length == 0) error = "没有完成：" + ex.Message; }
                try { BeginInvoke((Action)delegate { busy = false; if (error.Length == 0) picked = ""; if (next != null) state = next; Render(); Say(error, true); }); } catch { }
            });
        }

        void Firewall(string python)
        {
            string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "allow_firewall.ps1");
            if (!File.Exists(script)) { Say("程序文件不完整，缺少 allow_firewall.ps1。请重新解压。", true); return; }
            string args = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"";
            if (python.Length > 0 && python.IndexOf('"') < 0 && File.Exists(python)) args += " -Python \"" + python + "\"";
            busy = true; Say("请在弹出的窗口里点“是”…", false); Render();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = "";
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo("powershell.exe", args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
                    {
                        if (!p.WaitForExit(60000)) error = "Windows 没有响应，请再点一次。";
                        else if (p.ExitCode != 0) error = "没有设置成功。如果电脑装了别的安全软件，请在那里允许 python.exe。";
                    }
                }
                catch { error = "没有得到允许。请再点一次，并在弹出的窗口里点“是”。"; }
                try { BeginInvoke((Action)delegate { busy = false; Render(); Say(error.Length > 0 ? error : "已经允许。现在短按 UTK 的电源键，等 20 秒。", error.Length > 0); }); } catch { }
            });
        }

        void CopyReport()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text = "";
                try { text = Api.Str(Api.Get(Query(Calibration()) + "&report=1", 5000), "report"); } catch { }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (text.Length == 0) text = "UTK Hub 诊断信息\r\n后台没有运行：" + (backendProblem.Length > 0 ? backendProblem : "没有响应").Replace(Environment.UserName, "***");
                        try { Clipboard.SetText(text.Replace("\r\n", "\n").Replace("\n", "\r\n")); Say("诊断信息已复制，已去掉 IP、序列号和用户名。提问时粘贴（Ctrl+V）即可。", false); }
                        catch { Say("没有复制成功，请再点一次。", true); }
                    });
                }
                catch { }
            });
        }
    }
}
