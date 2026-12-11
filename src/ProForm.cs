// GitHub 加速器 Pro — 界面
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace GhAccel
{
    public class ProForm : Form
    {
        const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        const string PfxName = @"cert\server.pfx";
        const string CerName = @"cert\ca.cer";
        const string BackupName = "proxy_backup.txt";

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
        const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
        const int INTERNET_OPTION_REFRESH = 37;

        ProxyServer proxy = new ProxyServer();
        System.Windows.Forms.Timer tick;

        Label lblBig, lblSub, lblInfo, lblCert;
        Button btnToggle, btnInstallCert, btnTest, btnRestore;
        TextBox txtLog;
        bool on = false;
        int refreshSec = 0;

        public ProForm()
        {
            Text = "GitHub 加速器 Pro  —  本地加速，浏览器直接访问";
            ClientSize = new Size(880, 600);
            MinimumSize = new Size(800, 540);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = Color.FromArgb(247, 248, 250);

            BuildUi();
            Load += delegate { RefreshCertStatus(); RefreshProxyState(); };
            FormClosing += delegate { if (on) DoOff(); };

            tick = new System.Windows.Forms.Timer();
            tick.Interval = 1000;
            tick.Tick += delegate { UpdateStats(); };
            tick.Start();

            Log("程序就绪。点「开启加速」后，浏览器直接输入 github.com 即可访问。");
        }

        void BuildUi()
        {
            Panel head = new Panel();
            head.Dock = DockStyle.Top;
            head.Height = 150;
            head.BackColor = Color.White;
            Controls.Add(head);

            lblBig = new Label();
            lblBig.Text = "未开启";
            lblBig.Font = new Font("Microsoft YaHei UI", 22F, FontStyle.Bold);
            lblBig.ForeColor = Color.FromArgb(120, 120, 130);
            lblBig.AutoSize = true;
            lblBig.Location = new Point(24, 20);
            head.Controls.Add(lblBig);

            lblSub = new Label();
            lblSub.Text = "开启后：浏览器 / git / 任何程序访问 github.com 都会自动走本地加速";
            lblSub.AutoSize = true;
            lblSub.Location = new Point(28, 72);
            lblSub.ForeColor = Color.FromArgb(110, 110, 120);
            head.Controls.Add(lblSub);

            btnToggle = new Button();
            btnToggle.Text = "开启加速";
            btnToggle.Location = new Point(28, 100);
            btnToggle.Width = 150;
            btnToggle.Height = 36;
            btnToggle.BackColor = Color.FromArgb(255, 117, 0);
            btnToggle.ForeColor = Color.White;
            btnToggle.FlatStyle = FlatStyle.Flat;
            btnToggle.FlatAppearance.BorderSize = 0;
            btnToggle.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            btnToggle.Click += delegate { if (on) DoOff(); else DoOn(); };
            head.Controls.Add(btnToggle);

            btnTest = new Button();
            btnTest.Text = "打开 github.com 测试";
            btnTest.Location = new Point(190, 100);
            btnTest.Width = 170;
            btnTest.Height = 36;
            btnTest.Click += delegate {
                try { Process.Start("https://github.com/"); }
                catch (Exception ex) { Log("打开浏览器失败：" + ex.Message); }
            };
            head.Controls.Add(btnTest);

            btnRestore = new Button();
            btnRestore.Text = "还原系统代理";
            btnRestore.Location = new Point(372, 100);
            btnRestore.Width = 130;
            btnRestore.Height = 36;
            btnRestore.Click += delegate { SysProxy.Restore(); Log("已还原系统代理设置。"); RefreshProxyState(); };
            head.Controls.Add(btnRestore);

            btnInstallCert = new Button();
            btnInstallCert.Text = "安装证书";
            btnInstallCert.Location = new Point(514, 100);
            btnInstallCert.Width = 120;
            btnInstallCert.Height = 36;
            btnInstallCert.Click += delegate { InstallCert(); };
            head.Controls.Add(btnInstallCert);

            lblCert = new Label();
            lblCert.Text = "";
            lblCert.AutoSize = true;
            lblCert.Location = new Point(650, 112);
            lblCert.ForeColor = Color.FromArgb(110, 110, 120);
            head.Controls.Add(lblCert);

            lblInfo = new Label();
            lblInfo.Dock = DockStyle.Top;
            lblInfo.Height = 40;
            lblInfo.TextAlign = ContentAlignment.MiddleLeft;
            lblInfo.Padding = new Padding(24, 0, 0, 0);
            lblInfo.BackColor = Color.FromArgb(240, 242, 245);
            lblInfo.Text = "状态：未运行";
            Controls.Add(lblInfo);
            lblInfo.BringToFront();

            Panel pad = new Panel();
            pad.Dock = DockStyle.Fill;
            pad.Padding = new Padding(16, 12, 16, 16);
            Controls.Add(pad);
            pad.BringToFront();

            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.ReadOnly = true;
            txtLog.Dock = DockStyle.Fill;
            txtLog.Font = new Font("Consolas", 9F);
            txtLog.BackColor = Color.White;
            txtLog.BorderStyle = BorderStyle.FixedSingle;
            pad.Controls.Add(txtLog);

            Label tip = new Label();
            tip.Dock = DockStyle.Bottom;
            tip.Height = 76;
            tip.BackColor = Color.White;
            tip.Padding = new Padding(24, 8, 24, 8);
            tip.ForeColor = Color.FromArgb(90, 90, 100);
            tip.Text =
                "原理：程序在本机 127.0.0.1:7890 起一个代理，用系统证书给浏览器签发本地证书，" +
                "再由程序自己以直连方式取回 GitHub 内容。\r\n" +
                "只对 GitHub 相关域名生效（PAC 分流），其他网站完全不受影响。关闭程序会自动还原系统代理。";
            Controls.Add(tip);
        }

        // ── 开关 ────────────────────────────────────────────────
        void DoOn()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string pfx = Path.Combine(dir, PfxName);
            if (!File.Exists(pfx))
            {
                Log("缺少证书文件：" + pfx);
                return;
            }
            if (!proxy.LoadCert(pfx))
            {
                Log("加载证书失败：" + proxy.CertError);
                return;
            }
            if (!IsCertTrusted())
            {
                Log("根证书还没装，正在自动安装…");
                InstallCert();
            }

            // 每次都重新探测可用 IP（GitHub 的 IP 会波动，写死必挂）
            Log("正在探测 GitHub 可用 IP（约 3-5 秒）…");
            Application.DoEvents();
            string herr;
            if (HostsUtil.Ensure(out herr)) Log("hosts 已更新 → " + herr);
            else Log("写 hosts 失败（需要用管理员运行）：" + herr);

            // GUI 模式也写文件日志，方便出问题时排查
            string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "proxy.log");
            object logGate = new object();
            try { File.WriteAllText(logPath, "=== gui on " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\r\n"); }
            catch { }
            proxy.Log = delegate(string s)
            {
                try
                {
                    lock (logGate)
                    {
                        File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + "\r\n");
                    }
                }
                catch { }
                SafeLog(s);
            };

            try { proxy.Start(); }
            catch (Exception ex)
            {
                Log("启动代理失败：" + ex.Message);
                return;
            }

            proxy.Log = delegate(string s) { SafeLog(s); };
            SysProxy.SetFixed(proxy.Port);
            on = true;
            btnToggle.Text = "关闭加速";
            btnToggle.BackColor = Color.FromArgb(90, 100, 115);
            lblBig.Text = "加速中";
            lblBig.ForeColor = Color.FromArgb(30, 150, 70);
            lblSub.Text = "现在浏览器直接输入 github.com 即可访问（新开标签页生效）";
            Log("已开启。系统代理已在 PAC 模式下指向 127.0.0.1:" + proxy.Port);
        }

        void DoOff()
        {
            on = false;
            proxy.Stop();
            RestoreProxy();
            btnToggle.Text = "开启加速";
            btnToggle.BackColor = Color.FromArgb(255, 117, 0);
            lblBig.Text = "未开启";
            lblBig.ForeColor = Color.FromArgb(120, 120, 130);
            lblSub.Text = "开启后：浏览器 / git / 任何程序访问 github.com 都会自动走本地加速";
            Log("已关闭，系统代理已还原。");
        }

        // ── 系统代理（PAC）──────────────────────────────────────
        string BackupPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, BackupName); } }

        void Backup()
        {
            if (File.Exists(BackupPath)) return;
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath, false))
            {
                if (k == null) return;
                string pac = "" + k.GetValue("AutoConfigURL", "");
                string en = "" + k.GetValue("ProxyEnable", 0);
                string srv = "" + k.GetValue("ProxyServer", "");
                File.WriteAllText(BackupPath,
                    pac + "\n" + en + "\n" + srv + "\n", Encoding.UTF8);
            }
        }

        void SetPacProxy()
        {
            Backup();
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath, true))
            {
                if (k == null) return;
                k.SetValue("AutoConfigURL", "http://127.0.0.1:" + proxy.Port + "/pac", RegistryValueKind.String);
                RefreshInet();
            }
        }

        void RestoreProxy()
        {
            if (!File.Exists(BackupPath)) return;
            string[] b = File.ReadAllText(BackupPath, Encoding.UTF8).Split('\n');
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath, true))
            {
                if (k == null) return;
                string pac = b.Length > 0 ? b[0].Trim() : "";
                if (pac.Length == 0) k.DeleteValue("AutoConfigURL", false);
                else k.SetValue("AutoConfigURL", pac, RegistryValueKind.String);

                if (b.Length > 1)
                {
                    int en;
                    if (int.TryParse(b[1].Trim(), out en)) k.SetValue("ProxyEnable", en, RegistryValueKind.DWord);
                }
                if (b.Length > 2)
                {
                    string srv = b[2].Trim();
                    if (srv.Length > 0) k.SetValue("ProxyServer", srv, RegistryValueKind.String);
                }
                RefreshInet();
            }
        }

        static void RefreshInet()
        {
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }

        void RefreshProxyState()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath, false))
                {
                    string pac = k == null ? "" : ("" + k.GetValue("AutoConfigURL", ""));
                    if (pac.Contains("127.0.0.1:" + proxy.Port))
                        lblInfo.Text = "状态：PAC 已生效（" + pac + "）";
                    else
                        lblInfo.Text = "状态：" + (on ? "运行中" : "未运行") + "　系统代理：未接管";
                }
            }
            catch { }
        }

        // ── 证书 ────────────────────────────────────────────────
        bool IsCertTrusted()
        {
            try
            {
                X509Store st = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
                st.Open(OpenFlags.ReadOnly);
                foreach (X509Certificate2 c in st.Certificates)
                {
                    if (c.Subject.IndexOf("GitHub Accel Local CA", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        st.Close();
                        return true;
                    }
                }
                st.Close();
            }
            catch { }
            return false;
        }

        void InstallCert()
        {
            string cer = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, CerName);
            if (!File.Exists(cer)) { Log("缺少 " + cer); return; }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("certutil",
                    "-addstore -f Root \"" + cer + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    Log(p.ExitCode == 0 ? "根证书已安装（受信任）" : "证书安装失败：" + o.Trim());
                }
            }
            catch (Exception ex) { Log("证书安装异常：" + ex.Message); }
            RefreshCertStatus();
        }

        void RefreshCertStatus()
        {
            bool ok = IsCertTrusted();
            lblCert.Text = ok ? "✔ 证书已信任" : "✘ 证书未信任";
            lblCert.ForeColor = ok ? Color.FromArgb(30, 150, 70) : Color.FromArgb(190, 60, 60);
            btnInstallCert.Enabled = !ok;
        }

        // ── 统计与日志 ──────────────────────────────────────────
        void UpdateStats()
        {
            if (on)
            {
                refreshSec++;
                if (refreshSec >= 300)
                {
                    refreshSec = 0;
                    ThreadPool.QueueUserWorkItem(delegate(object st)
                    {
                        string r;
                        bool ok = HostsUtil.Ensure(out r);
                        SafeLog(ok ? "定时刷新节点 → " + r : "定时刷新失败：" + r);
                    });
                }
            }
            UpdateStatsCore();
        }

        void UpdateStatsCore()
        {
            if (!on) return;
            lblInfo.Text = string.Format("状态：运行中　127.0.0.1:{0}　请求 {1}　已传 {2}　换IP {3}",
                proxy.Port, proxy.Reqs, Human(proxy.BytesOut), proxy.IpSwitches);
        }

        static string Human(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("F0") + " KB";
            if (b < 1024L * 1024 * 1024) return (b / 1024.0 / 1024.0).ToString("F1") + " MB";
            return (b / 1024.0 / 1024.0 / 1024.0).ToString("F2") + " GB";
        }

        void SafeLog(string s)
        {
            try
            {
                if (txtLog.InvokeRequired) txtLog.BeginInvoke(new MethodInvoker(delegate { SafeLog(s); }));
                else Log(s);
            }
            catch { }
        }

        void Log(string s)
        {
            if (txtLog == null) return;
            if (txtLog.Lines.Length > 800)
                txtLog.Text = string.Join("\r\n", Sub(txtLog.Lines, 400));
            txtLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s + "\r\n");
        }

        static string[] Sub(string[] a, int from)
        {
            if (a.Length <= from) return a;
            string[] r = new string[a.Length - from];
            Array.Copy(a, from, r, 0, r.Length);
            return r;
        }
    }
}
