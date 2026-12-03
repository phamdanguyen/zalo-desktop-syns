using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// Zalo Sync — giao diện WinForms gốc. Điều phối toàn bộ logic qua Node CLI (app/cli.js).
// Biên dịch bằng csc.exe in-box (.NET Framework 4.x). Không cần SDK/runtime cài thêm.

namespace ZaloSync
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // --tray: khởi động thẳng xuống khay hệ thống (dùng khi "khởi động cùng Windows").
            bool startTray = args != null && args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try { Cli.EnsureRuntime(); }
            catch (Exception ex) { MessageBox.Show("Không chuẩn bị được runtime: " + ex.Message, "Lỗi"); return; }
            try { Application.Run(new MainForm(startTray)); }
            catch (Exception ex) { MessageBox.Show(ex.ToString(), "Lỗi khởi động"); }
        }
    }

    // ---- Cầu nối Node CLI ----
    static class Cli
    {
        static readonly JavaScriptSerializer J = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        public static string ExeDir = AppDomain.CurrentDomain.BaseDirectory;
        public static string RuntimeDir; // nơi giải nén node+app+engine (bản 1-file); null nếu chạy dev

        // Giải nén node.exe + JS + engine (nhúng trong exe) ra %LOCALAPPDATA%\ZaloSync\runtime\<ver> 1 lần.
        public static void EnsureRuntime()
        {
            var asm = Assembly.GetExecutingAssembly();
            var names = asm.GetManifestResourceNames().Where(n => n.IndexOf('/') >= 0).ToArray();
            if (names.Length == 0) return; // bản dev không nhúng → dùng đường dẫn nguồn (fallback bên dưới)

            string exe = Application.ExecutablePath;
            string ver = File.GetLastWriteTimeUtc(exe).Ticks.ToString(); // build mới → giải nén lại
            string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZaloSync", "runtime");
            RuntimeDir = Path.Combine(baseDir, ver);
            string marker = Path.Combine(RuntimeDir, ".ready");
            if (!File.Exists(marker))
            {
                foreach (var n in names)
                {
                    string dest = Path.Combine(RuntimeDir, n.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using (var rs = asm.GetManifestResourceStream(n))
                    using (var fo = File.Create(dest)) rs.CopyTo(fo);
                }
                File.WriteAllText(marker, ver);
                try { foreach (var d in Directory.GetDirectories(baseDir))
                        if (!string.Equals(d, RuntimeDir, StringComparison.OrdinalIgnoreCase)) Directory.Delete(d, true); } catch { }
            }
        }

        public static string NodeExe()
        {
            if (!string.IsNullOrEmpty(RuntimeDir)) { string r = Path.Combine(RuntimeDir, "node", "node.exe"); if (File.Exists(r)) return r; }
            string bundled = Path.Combine(ExeDir, "node", "node.exe");
            if (File.Exists(bundled)) return bundled;
            string up = Path.Combine(ExeDir, "..", "node", "node.exe");
            if (File.Exists(up)) return Path.GetFullPath(up);
            return "node"; // dựa vào PATH
        }

        public static string CliJs()
        {
            if (!string.IsNullOrEmpty(RuntimeDir)) { string r = Path.Combine(RuntimeDir, "app", "cli.js"); if (File.Exists(r)) return r; }
            string env = Environment.GetEnvironmentVariable("ZALOSYNC_CLI");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return Path.GetFullPath(env);
            string[] cands = {
                Path.Combine(ExeDir, "app", "cli.js"),
                Path.Combine(ExeDir, "cli.js"),
                Path.Combine(ExeDir, "..", "cli.js"),
                Path.Combine(ExeDir, "..", "..", "cli.js"),
            };
            foreach (var c in cands) if (File.Exists(c)) return Path.GetFullPath(c);
            throw new FileNotFoundException("Không tìm thấy cli.js (đặt biến ZALOSYNC_CLI để chỉ định).");
        }

        static ProcessStartInfo Psi(string argTail)
        {
            var psi = new ProcessStartInfo
            {
                FileName = NodeExe(),
                Arguments = "\"" + CliJs() + "\" " + argTail,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.WorkingDirectory = Path.GetDirectoryName(CliJs());
            if (!string.IsNullOrEmpty(RuntimeDir)) psi.EnvironmentVariables["ZALOSYNC_ENGINE_DIR"] = Path.Combine(RuntimeDir, "engine");
            // Để lệnh autostart đăng ký ĐÚNG đường dẫn exe hiện tại vào khóa Run của Windows.
            psi.EnvironmentVariables["ZALOSYNC_EXE"] = Application.ExecutablePath;
            return psi;
        }

        // Chạy 1 lệnh, trả về stdout (chặn — gọi trong Task.Run).
        public static string Run(string argTail)
        {
            using (var p = Process.Start(Psi(argTail)))
            {
                string o = p.StandardOutput.ReadToEnd();
                string e = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0 && string.IsNullOrWhiteSpace(o))
                    throw new Exception("Node CLI lỗi: " + e);
                return o;
            }
        }

        public static Dictionary<string, object> RunJson(string argTail)
        {
            string o = Run(argTail).Trim();
            int nl = o.LastIndexOf('\n');
            if (nl >= 0) o = o.Substring(nl + 1).Trim(); // dòng JSON cuối
            return (Dictionary<string, object>)J.DeserializeObject(o);
        }

        public static Process StartStream(string argTail) { return Process.Start(Psi(argTail)); }

        public static string Esc(string s) { return "\"" + (s ?? "").Replace("\"", "\\\"") + "\""; }
        public static string ToJson(object o) { return J.Serialize(o); }
    }

    class MainForm : Form
    {
        readonly FlowLayoutPanel header = new FlowLayoutPanel();
        readonly Label hTitle = new Label();
        readonly Label hNode = new Label();
        readonly Panel content = new Panel();

        // khay hệ thống
        NotifyIcon tray;
        bool reallyExit = false;
        bool trayHinted = false;
        readonly bool startTray; // true → khởi động ẩn xuống khay (cờ --tray, dùng cho autostart)
        Button _runNow; // tham chiếu nút "Chạy ngay" của dashboard (cho menu khay)
        string _dataDir; // thư mục lưu dữ liệu hiện tại (cho nút "Thư mục dữ liệu")

        // trạng thái thiết lập
        Dictionary<string, object> account;   // tài khoản Zalo đã chọn
        string coreDir, uid, key;
        List<Dictionary<string, object>> groups = new List<Dictionary<string, object>>();
        Dictionary<string, object> savedCfg;  // cấu hình đang dùng khi "Thiết lập lại" → wizard điền sẵn; null = thiết lập mới

        object Saved(string k) { object v; return savedCfg != null && savedCfg.TryGetValue(k, out v) ? v : null; }

        static readonly Color BG = Color.FromArgb(15, 20, 25);
        static readonly Color PANEL = Color.FromArgb(26, 34, 44);
        static readonly Color ACCENT = Color.FromArgb(255, 122, 26);
        static readonly Color TEXT = Color.FromArgb(230, 237, 243);
        static readonly Color MUTED = Color.FromArgb(139, 151, 165);

        public MainForm() : this(false) { }
        public MainForm(bool startTray)
        {
            this.startTray = startTray;
            Text = "Zalo Sync — Trình thu thập dữ liệu nhóm";
            Size = new Size(860, 640); // đủ rộng để 6 nút bảng điều khiển nằm trên 1 hàng
            MinimumSize = new Size(720, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BG; ForeColor = TEXT;
            Font = new Font("Segoe UI", 9.5f);

            // header & content cùng lề trái 18 → tiêu đề thẳng hàng với nội dung
            header.Dock = DockStyle.Top; header.AutoSize = true; header.BackColor = PANEL;
            header.FlowDirection = FlowDirection.TopDown; header.WrapContents = false; header.Padding = new Padding(18, 10, 18, 10);
            hTitle.Text = "Zalo Sync"; hTitle.Font = new Font("Segoe UI", 15f, FontStyle.Bold);
            hTitle.ForeColor = TEXT; hTitle.AutoSize = true; hTitle.Margin = Padding.Empty;
            hNode.AutoSize = true; hNode.ForeColor = MUTED; hNode.Margin = new Padding(0, 2, 0, 0);
            hNode.Text = "đang kiểm tra môi trường…";
            header.Controls.Add(hTitle); header.Controls.Add(hNode);

            content.Dock = DockStyle.Fill; content.Padding = new Padding(18);
            Controls.Add(content); Controls.Add(header);

            // app.ico nhúng nguyên file (nhiều cỡ) → thanh tiêu đề/khay lấy đúng ảnh 16 px thay vì thu nhỏ ảnh 32 px
            try { using (var ico = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")) Icon = new Icon(ico); } catch { }
            SetupTray();
            // Đóng (X) hoặc thu nhỏ → ẩn xuống khay, vẫn chạy nền. Chỉ thoát hẳn qua menu khay.
            FormClosing += (s, e) => { if (!reallyExit) { e.Cancel = true; HideToTray(); } };
            Resize += (s, e) => { if (WindowState == FormWindowState.Minimized) HideToTray(); };

            Load += async (s, e) => { if (startTray) HideToTray(); await Boot(); };
        }

        void SetupTray()
        {
            tray = new NotifyIcon();
            tray.Icon = new Icon(this.Icon ?? SystemIcons.Application, SystemInformation.SmallIconSize);
            tray.Text = "Zalo Sync — đang chạy nền";
            tray.Visible = true;
            var menu = new ContextMenuStrip();
            menu.Items.Add("Mở bảng điều khiển", null, (s, e) => ShowFromTray());
            menu.Items.Add("Chạy đồng bộ ngay", null, (s, e) => { ShowFromTray(); if (_runNow != null && _runNow.Enabled) _runNow.PerformClick(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Thoát hẳn", null, (s, e) => { reallyExit = true; if (tray != null) tray.Visible = false; Application.Exit(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => ShowFromTray();
        }

        void HideToTray()
        {
            Hide(); ShowInTaskbar = false;
            if (!trayHinted) { trayHinted = true; tray.ShowBalloonTip(2500, "Zalo Sync", "Vẫn đang chạy nền ở khay hệ thống. Bấm đúp biểu tượng để mở lại.", ToolTipIcon.Info); }
        }

        void ShowFromTray()
        {
            Show(); ShowInTaskbar = true; WindowState = FormWindowState.Normal; Activate();
        }

        // ---- helpers tạo control (bố cục co giãn theo cửa sổ — không dùng toạ độ cố định) ----
        // UseMnemonic = false: hiện đúng ký tự '&' (vd "Nơi lưu & lịch chạy") thay vì coi là phím tắt.
        Label H2(string t) { return new Label { Text = t, UseMnemonic = false, Font = new Font("Segoe UI", 14f, FontStyle.Bold), ForeColor = TEXT, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) }; }
        Label P(string t) { return new Label { Text = t, UseMnemonic = false, ForeColor = MUTED, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 4) }; }
        TextBox Input(string t = "") { return new TextBox { Text = t, BackColor = PANEL, ForeColor = TEXT, BorderStyle = BorderStyle.FixedSingle, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 4) }; }
        Button Btn(string t, bool primary = false)
        {
            var b = new Button { Text = t, UseMnemonic = false, AutoSize = true, Padding = new Padding(10, 6, 10, 6), Margin = new Padding(0, 4, 8, 4), FlatStyle = FlatStyle.Flat, ForeColor = primary ? Color.Black : TEXT };
            b.BackColor = primary ? ACCENT : Color.FromArgb(34, 44, 56);
            b.FlatAppearance.BorderColor = Color.FromArgb(45, 58, 72);
            return b;
        }

        // Hàng nút trái → phải, tự xuống dòng khi cửa sổ hẹp. Nút cuối không chừa lề phải (thẳng mép).
        FlowLayoutPanel Row(params Control[] cs)
        {
            var r = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
            var last = cs[cs.Length - 1];
            last.Margin = new Padding(last.Margin.Left, last.Margin.Top, 0, last.Margin.Bottom);
            r.Controls.AddRange(cs);
            return r;
        }

        // 2 cột cùng hàng: trái giãn hết bề ngang, phải vừa nội dung, căn giữa theo chiều dọc (ô nhập + nút, thanh điều hướng).
        TableLayoutPanel Split(Control left, Control right)
        {
            var t = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 4) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            if (left != null) { left.Anchor = AnchorStyles.Left | AnchorStyles.Right; left.Margin = new Padding(0, 0, 8, 0); t.Controls.Add(left, 0, 0); }
            right.Anchor = AnchorStyles.Right; right.Margin = Padding.Empty; t.Controls.Add(right, 1, 0);
            return t;
        }

        // Thanh điều hướng wizard: "Quay lại" bên trái, nút chính bên phải; bám đáy ô chứa nó.
        Control Nav(Button back, Button next)
        {
            var n = Split(back == null ? null : Row(back), next);
            n.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom; n.Margin = new Padding(0, 10, 0, 0);
            return n;
        }

        // Xếp các hàng từ trên xuống, giãn theo bề ngang cửa sổ; hàng `grow` nhận phần chiều cao còn dư
        // (danh sách/log giãn ra, hoặc thanh điều hướng → bị đẩy xuống đáy).
        void SetPage(Control grow, params Control[] rows)
        {
            var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows.Length };
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < rows.Length; i++)
            {
                page.RowStyles.Add(rows[i] == grow ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
                page.Controls.Add(rows[i], 0, i);
            }
            content.Controls.Clear(); content.Controls.Add(page);
        }

        async Task Boot()
        {
            try
            {
                // 1 lần: chuyển cấu hình + lịch chạy của bản cài cũ sang tên mới — TRƯỚC khi đọc cấu hình.
                var mig = await Task.Run(() => Cli.RunJson("migrate"));
                if (!(mig.ContainsKey("ok") && Convert.ToBoolean(mig["ok"])))
                    MessageBox.Show(this, "Chưa chuyển xong dữ liệu của bản cũ: " + (mig.ContainsKey("error") ? mig["error"] : "không rõ") +
                        "\r\nỨng dụng sẽ thử lại ở lần mở sau.", "Cảnh báo", MessageBoxButtons.OK, MessageBoxIcon.Warning);

                var env = await Task.Run(() => Cli.RunJson("env"));
                var node = (Dictionary<string, object>)env["node"];
                bool sqliteOk = Convert.ToBoolean(node["sqliteOk"]);
                hNode.Text = "Node " + node["version"] + (sqliteOk ? "  ✓" : "  ✗ cần ≥ " + node["minRequired"]);
                hNode.ForeColor = sqliteOk ? Color.FromArgb(46, 160, 67) : Color.FromArgb(248, 81, 73);

                var cfg = await Task.Run(() => Cli.RunJson("get-config"));
                if (cfg.ContainsKey("exists") && Convert.ToBoolean(cfg["exists"])) { await ShowDashboard(); await RefreshSchedule(); }
                else ShowStep1(env);
            }
            catch (Exception ex) { var err = P(ex.Message); SetPage(err, H2("Lỗi"), err); }
        }

        // Bản exe mới giải nén runtime vào thư mục mới (xoá runtime cũ) → ghi lại run_sync.bat của lịch chạy,
        // kẻo tác vụ hằng ngày trỏ vào node.exe không còn tồn tại.
        async Task RefreshSchedule()
        {
            try
            {
                var r = await Task.Run(() => Cli.RunJson("schedule-refresh"));
                if (!(r.ContainsKey("ok") && Convert.ToBoolean(r["ok"])))
                    AppendLog("\r\n[CẢNH BÁO] Không cập nhật được lịch chạy tự động: " + (r.ContainsKey("error") ? r["error"] : "không rõ"));
            }
            catch (Exception ex) { AppendLog("\r\n[CẢNH BÁO] Không cập nhật được lịch chạy tự động: " + ex.Message); }
        }

        // ---- BƯỚC 1: phát hiện Zalo ----
        void ShowStep1(Dictionary<string, object> env)
        {
            var accounts = ((object[])env["accounts"]).Cast<Dictionary<string, object>>().ToList();
            var title = H2("Bước 1 — Phát hiện Zalo trên máy");
            var desc = P("Ứng dụng chỉ đọc dữ liệu Zalo của chính bạn trên máy này.");

            if (accounts.Count == 0)
            {
                var reload = Btn("↻ Tải lại"); reload.Click += async (s, e) => await Boot();
                var nav0 = Nav(null, reload);
                SetPage(nav0, title, desc, P("⚠ Chưa phát hiện tài khoản Zalo. Hãy mở Zalo PC, đăng nhập, rồi bấm Tải lại."), nav0);
                return;
            }

            var lb = new ListBox { Height = 120, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0), BackColor = PANEL, ForeColor = TEXT, BorderStyle = BorderStyle.FixedSingle };
            foreach (var a in accounts)
                lb.Items.Add("Tài khoản Zalo  —  UID " + a["uid"] + "   (" + a["messageDbCount"] + " nhóm/hội thoại, hoạt động " + ShortDate(a["lastActivity"]) + ")");
            lb.SelectedIndex = 0;

            var next = Btn("Tiếp tục →", true);
            next.Click += (s, e) =>
            {
                account = accounts[lb.SelectedIndex];
                coreDir = (string)account["coreDir"];
                uid = (string)account["uid"];
                ShowStep2();
            };
            var nav = Nav(null, next);
            SetPage(nav, title, desc, lb, nav);
        }

        // ---- BƯỚC 2: tự dò khóa ----
        void ShowStep2()
        {
            var title = H2("Bước 2 — Khóa giải mã (tự động)");
            var desc = P("Ứng dụng tự dò khóa để đọc dữ liệu Zalo CỦA CHÍNH BẠN trên máy này — bạn không cần tìm hay nhập gì cả.");
            var status = new Label { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 10), Font = new Font("Segoe UI", 10f), ForeColor = MUTED, Text = "⏳ Đang tự dò khóa…" };
            var manualLbl = P("Nếu tự dò thất bại, dán khóa 32 ký tự hex vào đây:");
            var keyBox = Input();
            var verify = Btn("Kiểm tra");
            var keyRow = Split(keyBox, verify);
            var next = Btn("Tiếp tục →", true); next.Enabled = false;
            manualLbl.Visible = false; keyRow.Visible = false;

            var nav = Nav(null, next);
            SetPage(nav, title, desc, status, manualLbl, keyRow, nav);

            Action showManual = () => { manualLbl.Visible = keyRow.Visible = true; };

            verify.Click += async (s, e) =>
            {
                status.Text = "⏳ Đang kiểm tra khóa…"; status.ForeColor = MUTED;
                var r = await Task.Run(() => Cli.RunJson("verify --dir " + Cli.Esc(coreDir) + " --key " + Cli.Esc(keyBox.Text.Trim())));
                if (Convert.ToBoolean(r["ok"])) { key = keyBox.Text.Trim(); status.Text = "✔ Khóa hợp lệ (" + r["groupCount"] + " nhóm)."; status.ForeColor = Color.FromArgb(46, 160, 67); next.Enabled = true; }
                else { status.Text = "✗ " + r["error"]; status.ForeColor = Color.FromArgb(248, 81, 73); }
            };
            next.Click += (s, e) => ShowStep3();

            // chạy tự dò
            Task.Run(() => Cli.RunJson("detect-key --dir " + Cli.Esc(coreDir))).ContinueWith(t =>
            {
                this.Invoke((Action)(() =>
                {
                    if (t.IsFaulted) { status.Text = "✗ Lỗi dò khóa: " + t.Exception.GetBaseException().Message; showManual(); return; }
                    var r = t.Result;
                    if (r.ContainsKey("ok") && Convert.ToBoolean(r["ok"]))
                    {
                        key = (string)r["key"];
                        status.Text = "✔ Đã tự dò được khóa và xác minh thành công.";
                        status.ForeColor = Color.FromArgb(46, 160, 67);
                        next.Enabled = true;
                    }
                    else { status.Text = "⚠ " + (r.ContainsKey("reason") ? r["reason"] : "Không tự dò được."); status.ForeColor = Color.FromArgb(210, 153, 34); showManual(); }
                }));
            });
        }

        // ---- BƯỚC 3: chọn nhóm (có Ô TÌM KIẾM lọc theo tên) ----
        async void ShowStep3()
        {
            var title = H2("Bước 3 — Chọn nhóm cần đồng bộ");
            var info = P("Đang đọc danh sách nhóm…");
            var searchBox = Input(); // ô tìm kiếm nhóm theo tên
            var searchRow = Split(searchBox, new Label { Text = "🔎 Tìm nhóm", UseMnemonic = false, ForeColor = MUTED, AutoSize = true, Margin = new Padding(6, 4, 0, 0) });
            var clb = new CheckedListBox { Dock = DockStyle.Fill, IntegralHeight = false, Margin = new Padding(0, 4, 0, 0), BackColor = PANEL, ForeColor = TEXT, BorderStyle = BorderStyle.FixedSingle, CheckOnClick = true };
            var selAll = Btn("Chọn tất cả (đang hiện)"); var selNone = Btn("Bỏ chọn (đang hiện)");
            var next = Btn("Tiếp tục →", true); next.Enabled = false;
            var back = Btn("← Quay lại");
            SetPage(clb, title, info, searchRow, Row(selAll, selNone), clb, Nav(back, next));

            var r = await Task.Run(() => Cli.RunJson("discover --dir " + Cli.Esc(coreDir) + " --key " + Cli.Esc(key)));
            if (!Convert.ToBoolean(r["ok"])) { info.Text = "✗ " + r["error"]; info.ForeColor = Color.FromArgb(248, 81, 73); return; }
            groups = ((object[])r["groups"]).Cast<Dictionary<string, object>>().ToList();
            // "Thiết lập lại": giữ các nhóm đang đồng bộ; thiết lập mới (hoặc đổi tài khoản, không còn nhóm cũ nào): chọn tất cả.
            var saved = Saved("targetGroups") as object[];
            var keep = saved == null ? null : new HashSet<string>(saved.Cast<Dictionary<string, object>>().Select(g => Convert.ToString(g["id"])));
            int kept = keep == null ? 0 : groups.Count(g => keep.Contains(Convert.ToString(g["id"])));
            if (kept == 0) keep = null;

            // Trạng thái tích chọn theo id — GIỮ NGUYÊN khi lọc (lọc chỉ đổi danh sách hiển thị).
            var checkedIds = new HashSet<string>(groups
                .Where(g => keep == null || keep.Contains(Convert.ToString(g["id"])))
                .Select(g => Convert.ToString(g["id"])));
            var shown = new List<Dictionary<string, object>>(); // nhóm đang hiển thị, song song với clb.Items
            bool rendering = false;

            Action updateInfo = () =>
                info.Text = "Đã chọn " + checkedIds.Count + "/" + groups.Count + " nhóm"
                    + (keep != null ? " (giữ nguyên " + kept + " nhóm đang đồng bộ)" : "")
                    + (shown.Count != groups.Count ? "  ·  đang hiện " + shown.Count : "") + ".";

            Action<string> render = (filter) =>
            {
                rendering = true;
                string f = Fold(filter);
                clb.BeginUpdate();
                clb.Items.Clear(); shown.Clear();
                foreach (var g in groups)
                {
                    string name = Convert.ToString(g["name"]);
                    if (f.Length > 0 && !Fold(name).Contains(f)) continue;
                    shown.Add(g);
                    clb.Items.Add(name + "   (" + g["totalMember"] + " tv)", checkedIds.Contains(Convert.ToString(g["id"])));
                }
                clb.EndUpdate();
                rendering = false;
                updateInfo();
            };

            clb.ItemCheck += (s, e) => BeginInvoke((Action)(() =>
            {
                if (rendering) return;
                if (e.Index < 0 || e.Index >= shown.Count) return;
                string id = Convert.ToString(shown[e.Index]["id"]);
                if (e.NewValue == CheckState.Checked) checkedIds.Add(id); else checkedIds.Remove(id);
                next.Enabled = checkedIds.Count > 0;
                updateInfo();
            }));
            searchBox.TextChanged += (s, e) => render(searchBox.Text.Trim());
            selAll.Click += (s, e) => { foreach (var g in shown) checkedIds.Add(Convert.ToString(g["id"])); render(searchBox.Text.Trim()); next.Enabled = checkedIds.Count > 0; };
            selNone.Click += (s, e) => { foreach (var g in shown) checkedIds.Remove(Convert.ToString(g["id"])); render(searchBox.Text.Trim()); next.Enabled = checkedIds.Count > 0; };
            back.Click += (s, e) => ShowStep2();
            next.Enabled = checkedIds.Count > 0;
            next.Click += (s, e) =>
            {
                var picked = groups.Where(g => checkedIds.Contains(Convert.ToString(g["id"]))).ToList();
                ShowStep4(picked);
            };

            render(""); // hiển thị tất cả lúc đầu
        }

        // ---- BƯỚC 4: nơi lưu & lịch ----
        void ShowStep4(List<Dictionary<string, object>> picked)
        {
            var title = H2("Bước 4 — Nơi lưu & lịch chạy");
            var l1 = P("Tên dự án (hiển thị trong báo cáo):");
            // "Thiết lập lại" điền sẵn thiết lập đang dùng — không âm thầm đổi về mặc định khi bấm Hoàn tất.
            var projBox = Input(Convert.ToString(Saved("projectLabel") ?? "Zalo Sync — dữ liệu nhóm công trường"));
            var l2 = P("Thư mục lưu dữ liệu:");
            var savedDir = Saved("downloadDir") as string; // config lưu 'C:/…' → GetFullPath đổi về dạng Windows
            var dirBox = Input(string.IsNullOrEmpty(savedDir) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ZaloSync", "data") : Path.GetFullPath(savedDir));
            var browse = Btn("Chọn…");
            var l3 = P("Giờ chạy tự động hằng ngày (nên 04:15 để gom trọn ngày hôm trước):");
            var timePick = new DateTimePicker { Width = 120, Margin = new Padding(0, 0, 0, 4), Format = DateTimePickerFormat.Time, ShowUpDown = true };
            timePick.Value = DateTime.Today.AddHours(4).AddMinutes(15);
            var app = Saved("_app") as Dictionary<string, object>; object savedTime; TimeSpan ts;
            if (app != null && app.TryGetValue("scheduleTime", out savedTime) && TimeSpan.TryParse(Convert.ToString(savedTime), out ts)) timePick.Value = DateTime.Today + ts;
            var back = Btn("← Quay lại");
            var finish = Btn("✔ Hoàn tất & lưu", true);
            var status = new Label { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 0), ForeColor = MUTED };
            var nav = Nav(back, finish);
            SetPage(nav, title, l1, projBox, l2, Split(dirBox, browse), l3, timePick, status, nav);

            browse.Click += (s, e) => { using (var d = new FolderBrowserDialog { SelectedPath = dirBox.Text.Trim() }) { if (d.ShowDialog() == DialogResult.OK) dirBox.Text = d.SelectedPath; } };
            back.Click += (s, e) => ShowStep3();
            finish.Click += async (s, e) =>
            {
                finish.Enabled = false; status.Text = "⏳ Đang lưu cấu hình…"; status.ForeColor = MUTED;
                var tg = picked.Select(g => new Dictionary<string, object> { { "id", g["id"] }, { "code", g["id"] }, { "name", g["name"] } }).ToList();
                var payload = new Dictionary<string, object>
                {
                    { "uid", uid }, { "coreDir", coreDir }, { "key", key },
                    { "projectLabel", projBox.Text.Trim() }, { "targetGroups", tg },
                    { "downloadDir", dirBox.Text.Trim() }, { "scheduleTime", timePick.Value.ToString("HH:mm") },
                };
                string tmp = Path.Combine(Path.GetTempPath(), "zalosync_cfg_" + Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(tmp, Cli.ToJson(payload), new UTF8Encoding(false)); // KHÔNG BOM (Node JSON.parse vỡ với BOM)
                try
                {
                    var sr = await Task.Run(() => Cli.RunJson("save-config --payload " + Cli.Esc(tmp)));
                    try { File.Delete(tmp); } catch { }
                    if (sr != null && sr.ContainsKey("ok") && Convert.ToBoolean(sr["ok"])) { await ShowDashboard(); }
                    else { status.Text = "✗ Lưu cấu hình thất bại: " + (sr != null && sr.ContainsKey("error") ? sr["error"] : "không rõ"); status.ForeColor = Color.FromArgb(248, 81, 73); finish.Enabled = true; }
                }
                catch (Exception ex) { status.Text = "✗ " + ex.Message; status.ForeColor = Color.FromArgb(248, 81, 73); finish.Enabled = true; }
            };
        }

        // ---- BẢNG ĐIỀU KHIỂN ----
        TextBox logBox;
        async Task ShowDashboard()
        {
            var title = H2("Bảng điều khiển");
            var cards = new Label { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 4), ForeColor = TEXT, Font = new Font("Consolas", 10f) };
            var runNow = Btn("▶ Chạy ngay", true);
            _runNow = runNow;
            var runDry = Btn("Chạy thử");
            var toggle = Btn("⏰ Tự động");
            var autostartBtn = Btn("🪟 Khởi động cùng Win");
            var personalBtn = Btn("💬 Tin nhắn cá nhân");
            var openData = Btn("📁 Thư mục dữ liệu");
            var exportLog = Btn("📋 Xuất log");
            var recfg = Btn("⚙ Thiết lập lại");
            logBox = new TextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.FromArgb(10, 14, 18), ForeColor = Color.FromArgb(201, 212, 224), Font = new Font("Consolas", 9f), WordWrap = false };
            SetPage(logBox, title, cards, Row(runNow, runDry, toggle, autostartBtn, personalBtn, openData, exportLog, recfg), logBox);
            personalBtn.Click += (s, e) => ShowPersonal();

            Func<Task> refresh = async () =>
            {
                var st = await Task.Run(() => Cli.RunJson("status"));
                var sched = (Dictionary<string, object>)st["schedule"];
                bool on = sched.ContainsKey("exists") && Convert.ToBoolean(sched["exists"]);
                cards.Text =
                    "Số nhóm theo dõi : " + st["groupCount"] + "\n" +
                    "Tự động hằng ngày: " + (on ? "BẬT · " + st["scheduleTime"] + "   (kế tiếp " + ShortDate(sched.ContainsKey("nextRun") ? sched["nextRun"] : null) + ")" : "TẮT") + "\n" +
                    "Lần chạy cuối    : " + ShortDate(st["lastRunAt"]) + (st["lastRunExit"] != null ? (Convert.ToInt32(st["lastRunExit"]) == 0 ? "  ✓" : "  ✗") : "") + "\n" +
                    "Dữ liệu cập nhật : " + ShortDate(st["dataFresh"]) + "\n" +
                    "Thư mục dữ liệu  : " + st["dataDir"];
                toggle.Text = on ? "⏸ Tắt tự động" : "⏰ Bật tự động";
                toggle.Tag = on;
                _dataDir = Convert.ToString(st["dataDir"]);
                try
                {
                    var asr = await Task.Run(() => Cli.RunJson("autostart-get"));
                    bool au = asr.ContainsKey("enabled") && Convert.ToBoolean(asr["enabled"]);
                    autostartBtn.Text = au ? "🪟 Tắt khởi động cùng Win" : "🪟 Khởi động cùng Win";
                    autostartBtn.Tag = au;
                }
                catch { autostartBtn.Text = "🪟 Khởi động cùng Win"; autostartBtn.Tag = false; }
            };
            await refresh();
            var loadLog = await Task.Run(() => Cli.RunJson("log --tail 200"));
            if (loadLog.ContainsKey("lines")) logBox.Text = string.Join("\r\n", ((object[])loadLog["lines"]).Select(x => Convert.ToString(x)));

            runNow.Click += async (s, e) => await DoRun(true, false, runNow, runDry);
            runDry.Click += async (s, e) => await DoRun(false, true, runNow, runDry);
            openData.Click += async (s, e) => { string d = _dataDir; await Task.Run(() => Cli.Run("open-folder" + (string.IsNullOrEmpty(d) ? "" : " --path " + Cli.Esc(d)))); };
            // Gom log lượt chạy gần nhất + trạng thái + cấu hình (đã che khóa) vào 1 file rồi mở thư mục chứa nó.
            exportLog.Click += async (s, e) =>
            {
                exportLog.Enabled = false;
                try
                {
                    var r = await Task.Run(() => Cli.RunJson("export-log"));
                    if (r.ContainsKey("ok") && Convert.ToBoolean(r["ok"]))
                    {
                        string f = Convert.ToString(r["file"]);
                        AppendLog("\r\n[XUẤT LOG] Đã lưu — gửi file này cho AI để debug: " + f);
                        await Task.Run(() => Cli.Run("open-folder --path " + Cli.Esc(Path.GetDirectoryName(f))));
                    }
                    else AppendLog("\r\n[LỖI] Xuất log thất bại: " + (r.ContainsKey("error") ? r["error"] : "không rõ"));
                }
                catch (Exception ex) { AppendLog("\r\n[LỖI] Xuất log thất bại: " + ex.Message); }
                exportLog.Enabled = true;
            };
            recfg.Click += async (s, e) =>
            {
                var gc = await Task.Run(() => Cli.RunJson("get-config"));
                savedCfg = gc.ContainsKey("config") ? gc["config"] as Dictionary<string, object> : null; // wizard giữ thiết lập đang dùng
                var env = await Task.Run(() => Cli.RunJson("env")); ShowStep1(env);
            };
            toggle.Click += async (s, e) =>
            {
                toggle.Enabled = false;
                bool on = toggle.Tag != null && (bool)toggle.Tag;
                var st = await Task.Run(() => Cli.RunJson("status"));
                string tm = Convert.ToString(st["scheduleTime"]) ?? "04:15";
                await Task.Run(() => Cli.RunJson(on ? "schedule-del" : "schedule-set --time " + Cli.Esc(tm)));
                toggle.Enabled = true; await refresh();
            };
            autostartBtn.Click += async (s, e) =>
            {
                autostartBtn.Enabled = false;
                bool au = autostartBtn.Tag != null && (bool)autostartBtn.Tag;
                var r = await Task.Run(() => Cli.RunJson(au ? "autostart-del" : "autostart-set"));
                if (r != null && r.ContainsKey("ok") && !Convert.ToBoolean(r["ok"]))
                    AppendLog("\r\n[CẢNH BÁO] Không đổi được khởi động cùng Windows: " + (r.ContainsKey("error") ? r["error"] : "không rõ"));
                autostartBtn.Enabled = true; await refresh();
            };
        }

        // ---- TAB TIN NHẮN CÁ NHÂN: liệt kê hội thoại 1-1, lọc theo tên, tìm từ khóa, xuất ra tệp ----
        Label MutedLabel(string t) { return new Label { Text = t, UseMnemonic = false, ForeColor = MUTED, AutoSize = true, Margin = new Padding(6, 4, 0, 0) }; }

        async void ShowPersonal()
        {
            var title = H2("Tin nhắn cá nhân");
            var desc = P("Tải & tìm kiếm tin nhắn hội thoại 1-1 CỦA CHÍNH BẠN (chỉ đọc, không gửi đi đâu).");
            var convSearch = Input();
            var convSearchRow = Split(convSearch, MutedLabel("🔎 Lọc theo tên / SĐT"));
            var list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, Margin = new Padding(0, 4, 0, 0), BackColor = PANEL, ForeColor = TEXT, BorderStyle = BorderStyle.FixedSingle };
            var kw = Input();
            var kwRow = Split(kw, MutedLabel("🔎 Từ khóa trong tin nhắn (để trống = tải tất cả)"));
            var exportBtn = Btn("⬇ Xuất ra tệp", true); exportBtn.Enabled = false;
            var back = Btn("← Quay lại");
            var status = new Label { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0), ForeColor = MUTED };
            SetPage(list, title, desc, convSearchRow, list, kwRow, Row(exportBtn, back), status);

            back.Click += async (s, e) => { await ShowDashboard(); };

            // Lấy coreDir/key/uid từ cấu hình đang dùng.
            var gc = await Task.Run(() => Cli.RunJson("get-config"));
            var cfg = gc.ContainsKey("config") ? gc["config"] as Dictionary<string, object> : null;
            if (cfg == null) { status.Text = "✗ Chưa có cấu hình. Hãy hoàn tất Thiết lập trước."; status.ForeColor = Color.FromArgb(248, 81, 73); return; }
            string pcore = Convert.ToString(cfg.ContainsKey("zaloDataDir") ? cfg["zaloDataDir"] : null);
            string pkey = Convert.ToString(cfg.ContainsKey("key") ? cfg["key"] : null);
            string dataDir = cfg.ContainsKey("downloadDir") ? Path.GetFullPath(Convert.ToString(cfg["downloadDir"])) : _dataDir;
            string ownUid = "0";
            var ap = cfg.ContainsKey("_app") ? cfg["_app"] as Dictionary<string, object> : null;
            if (ap != null && ap.ContainsKey("uid")) ownUid = Convert.ToString(ap["uid"]);

            status.Text = "⏳ Đang đọc danh sách hội thoại cá nhân…";
            var r = await Task.Run(() => Cli.RunJson("discover-personal --dir " + Cli.Esc(pcore) + " --key " + Cli.Esc(pkey)));
            if (!Convert.ToBoolean(r["ok"])) { status.Text = "✗ " + r["error"]; status.ForeColor = Color.FromArgb(248, 81, 73); return; }
            var convs = ((object[])r["conversations"]).Cast<Dictionary<string, object>>().ToList();
            var shown = new List<Dictionary<string, object>>();

            Action<string> render = (filter) =>
            {
                string f = Fold(filter);
                list.BeginUpdate(); list.Items.Clear(); shown.Clear();
                foreach (var c in convs)
                {
                    string name = Convert.ToString(c["name"]);
                    string phone = Convert.ToString(c["phone"]);
                    bool hasDb = c.ContainsKey("hasDb") && Convert.ToBoolean(c["hasDb"]);
                    if (!hasDb) continue; // chỉ hiện hội thoại có dữ liệu trên máy
                    if (f.Length > 0 && !Fold(name + " " + phone).Contains(f)) continue;
                    shown.Add(c);
                    list.Items.Add(name + "   (" + c["numMsg"] + " tin" + (string.IsNullOrEmpty(phone) ? "" : ", " + phone) + ")");
                }
                list.EndUpdate();
                status.Text = "Có " + convs.Count(x => x.ContainsKey("hasDb") && Convert.ToBoolean(x["hasDb"])) + " hội thoại cá nhân có dữ liệu" + (shown.Count != list.Items.Count ? "" : "") + "  ·  đang hiện " + shown.Count + ". Chọn 1 hội thoại để xuất.";
                status.ForeColor = MUTED;
            };
            convSearch.TextChanged += (s, e) => render(convSearch.Text.Trim());
            list.SelectedIndexChanged += (s, e) => exportBtn.Enabled = list.SelectedIndex >= 0;
            render("");

            exportBtn.Click += async (s, e) =>
            {
                int i = list.SelectedIndex;
                if (i < 0 || i >= shown.Count) return;
                exportBtn.Enabled = false;
                var conv = shown[i];
                string convId = Convert.ToString(conv["id"]);
                string name = Convert.ToString(conv["name"]);
                string keyword = kw.Text.Trim();
                string safe = name;
                foreach (char bad in Path.GetInvalidFileNameChars()) safe = safe.Replace(bad, '_');
                if (safe.Length > 40) safe = safe.Substring(0, 40);
                string baseDir = string.IsNullOrEmpty(dataDir) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ZaloSync", "data") : dataDir;
                string outDir = Path.Combine(baseDir, "TinNhanCaNhan");
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string outFile = Path.Combine(outDir, safe + "_" + convId + (keyword.Length > 0 ? "_tim_" + Fold(keyword).Replace(' ', '-') : "") + "_" + stamp + ".jsonl");
                status.Text = "⏳ Đang xuất" + (keyword.Length > 0 ? " (lọc “" + keyword + "”)" : "") + "…"; status.ForeColor = MUTED;
                string tail = "export-personal --dir " + Cli.Esc(pcore) + " --key " + Cli.Esc(pkey)
                    + " --conv " + Cli.Esc(convId) + " --own " + Cli.Esc(ownUid) + " --peer " + Cli.Esc(name)
                    + (keyword.Length > 0 ? " --search " + Cli.Esc(keyword) : "")
                    + " --out " + Cli.Esc(outFile);
                try
                {
                    var er = await Task.Run(() => Cli.RunJson(tail));
                    if (er.ContainsKey("ok") && Convert.ToBoolean(er["ok"]))
                    {
                        status.Text = "✔ Đã xuất " + er["matched"] + "/" + er["total"] + " tin → " + Convert.ToString(er["file"]);
                        status.ForeColor = Color.FromArgb(46, 160, 67);
                        await Task.Run(() => Cli.Run("open-folder --path " + Cli.Esc(outDir)));
                    }
                    else { status.Text = "✗ " + (er.ContainsKey("error") ? er["error"] : "Xuất thất bại."); status.ForeColor = Color.FromArgb(248, 81, 73); }
                }
                catch (Exception ex) { status.Text = "✗ " + ex.Message; status.ForeColor = Color.FromArgb(248, 81, 73); }
                exportBtn.Enabled = true;
            };
        }

        async Task DoRun(bool all, bool dry, Button runNow, Button runDry)
        {
            runNow.Enabled = runDry.Enabled = false;
            logBox.AppendText("\r\n");
            string tail = "run" + (all ? " --all" : "") + (dry ? " --dry-run" : "");
            try
            {
                var p = Cli.StartStream(tail);
                p.OutputDataReceived += (s, e) => { if (e.Data != null) AppendLog(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) AppendLog(e.Data); };
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                await Task.Run(() => p.WaitForExit());
                AppendLog("\r\n[HOÀN TẤT] exit=" + p.ExitCode);
            }
            catch (Exception ex) { AppendLog("\r\n[LỖI] " + ex.Message); }
            runNow.Enabled = runDry.Enabled = true;
        }

        void AppendLog(string line)
        {
            if (logBox.InvokeRequired) { logBox.BeginInvoke((Action)(() => AppendLog(line))); return; }
            logBox.AppendText(line + "\r\n");
        }

        // Bỏ dấu tiếng Việt + thường hóa → tìm kiếm không phân biệt dấu/hoa thường (khớp lib Node).
        static string Fold(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var d = s.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (var ch in d)
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
                    sb.Append(ch);
            return sb.ToString().Replace('đ', 'd').Replace('Đ', 'D').ToLowerInvariant();
        }

        static string ShortDate(object iso)
        {
            var s = Convert.ToString(iso);
            if (string.IsNullOrEmpty(s)) return "—";
            DateTime d;
            if (DateTime.TryParse(s, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out d))
                return d.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
            return s;
        }
    }
}
