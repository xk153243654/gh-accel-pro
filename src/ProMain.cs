// GitHub 加速器 Pro — 程序入口 + 自检 + 静默模式
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace GhAccel
{
    static class ProProgram
    {
        [STAThread]
        static void Main(string[] args)
        {
            EnableModernTls();

            if (args.Length > 0)
            {
                string a0 = args[0];
                if (a0 == "--selftest") { SelfCheck(); return; }
                if (a0 == "--off") { SysProxy.Restore(); return; }
                if (a0 == "--on") { Environment.Exit(QuietOn()); return; }
                if (a0 == "--serve")
                {
                    int rc = QuietOn();
                    // QuietOn 返回后若还在跑说明异常，兜底阻塞
                    Thread.Sleep(Timeout.Infinite);
                    Environment.Exit(rc);
                    return;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ProForm());
        }

        static void EnableModernTls()
        {
            try
            {
                ServicePointManager.SecurityProtocol =
                    (SecurityProtocolType)3072 |    // Tls12
                    (SecurityProtocolType)12288 |   // Tls13
                    (SecurityProtocolType)768;      // Tls11
            }
            catch { }
            ServicePointManager.DefaultConnectionLimit = 64;
            ServicePointManager.Expect100Continue = false;
        }

        // ── 自检：起代理，用客户端模式经它访问 GitHub ────────────
        static void SelfCheck()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("selftest " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

            string dir = AppDomain.CurrentDomain.BaseDirectory;
            ProxyServer ps = new ProxyServer();
            ps.Port = 7891;    // 避开正式端口
            ps.Log = delegate(string s) { sb.AppendLine("  [proxy] " + s); };

            if (!ps.LoadCert(Path.Combine(dir, @"cert\server.pfx")))
            {
                sb.AppendLine("FAIL load cert: " + ps.CertError);
                WriteLog(sb);
                return;
            }
            try { ps.Start(); }
            catch (Exception ex)
            {
                sb.AppendLine("FAIL start: " + ex.Message);
                WriteLog(sb);
                return;
            }

            string[] urls = {
                "https://github.com/explore",
                "https://github.com/torvalds/linux",
                "https://api.github.com/",
                "https://raw.githubusercontent.com/torvalds/linux/master/README",
                "https://codeload.github.com/octocat/Hello-World/zip/refs/heads/master"
            };

            int ok = 0;
            foreach (string u in urls)
            {
                try
                {
                    HttpWebRequest r = (HttpWebRequest)WebRequest.Create(u);
                    r.Proxy = new WebProxy("127.0.0.1", ps.Port);
                    r.Timeout = 25000;
                    r.ReadWriteTimeout = 25000;
                    r.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131";
                    r.AllowAutoRedirect = false;
                    r.KeepAlive = false;

                    DateTime t0 = DateTime.Now;
                    using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
                    {
                        int code = (int)resp.StatusCode;
                        long len = 0;
                        string title = "";
                        using (Stream s = resp.GetResponseStream())
                        {
                            MemoryStream ms = new MemoryStream();
                            byte[] buf = new byte[32768];
                            int n;
                            while ((n = s.Read(buf, 0, buf.Length)) > 0)
                            {
                                ms.Write(buf, 0, n);
                                len += n;
                                if (len > 512 * 1024) break;
                            }
                            string txt = Encoding.UTF8.GetString(ms.ToArray());
                            int a = txt.IndexOf("<title", StringComparison.OrdinalIgnoreCase);
                            if (a >= 0)
                            {
                                int b = txt.IndexOf('>', a);
                                int c = txt.IndexOf("</title>", b, StringComparison.OrdinalIgnoreCase);
                                if (b > 0 && c > b)
                                    title = txt.Substring(b + 1, Math.Min(60, c - b - 1)).Trim();
                            }
                        }
                        double sec = (DateTime.Now - t0).TotalSeconds;
                        bool good = code == 200 && len > 100;
                        if (good) ok++;
                        sb.AppendLine(string.Format("  {0,-52} HTTP={1} {2,8} B {3,5:F1}s {4}  {5}",
                            Short(u), code, len, sec, good ? "OK" : "BAD", title));
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine(string.Format("  {0,-52} FAIL  {1}",
                        Short(u), ex.Message.Split('\n')[0]));
                }
            }

            ps.Stop();
            sb.AppendLine();
            sb.AppendLine("SUMMARY ok=" + ok + "/" + urls.Length);
            WriteLog(sb);

            Environment.Exit(ok >= 3 ? 0 : 2);
        }

        // ── 静默模式：托盘点一下，无主窗口 ──────────────────────
        static int QuietOn()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;

            ProxyServer ps = new ProxyServer();
            ps.Port = 7890;

            // 日志：加锁直写（不要用 Timer，会被 GC 回收）
            string logFile = Path.Combine(dir, "proxy.log");
            object logGate = new object();
            try { File.WriteAllText(logFile, "=== on " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\r\n"); }
            catch { }
            ps.Log = delegate(string s)
            {
                try
                {
                    lock (logGate)
                    {
                        File.AppendAllText(logFile,
                            DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + "\r\n");
                    }
                }
                catch { }
            };

            // 探测可用 IP 并写 hosts
            string herr;
            try { HostsUtil.Ensure(out herr); }
            catch { }

            if (!ps.LoadCert(Path.Combine(dir, @"cert\server.pfx"))) return 10;
            try { ps.Start(); }
            catch { return 11; }
            if (!SysProxy.SetFixed(ps.Port)) return 12;

            // 每 5 分钟重新探测一次
            System.Threading.Timer refresh = new System.Threading.Timer(delegate(object st)
            {
                try { string r; HostsUtil.Ensure(out r); }
                catch { }
            }, null, 300000, 300000);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            NotifyIcon tray = new NotifyIcon();
            tray.Icon = SystemIcons.Shield;
            tray.Text = "GitHub 加速器 Pro — 加速中 (127.0.0.1:" + ps.Port + ")";
            tray.Visible = true;

            ContextMenu menu = new ContextMenu();
            menu.MenuItems.Add("打开 github.com", delegate
            {
                try { Process.Start("https://github.com/"); } catch { }
            });
            menu.MenuItems.Add("-");
            menu.MenuItems.Add("关闭加速并退出", delegate
            {
                try { ps.Stop(); } catch { }
                SysProxy.Restore();
                tray.Visible = false;
                GC.KeepAlive(refresh);
                Application.Exit();
            });
            tray.ContextMenu = menu;
            tray.DoubleClick += delegate
            {
                try { Process.Start("https://github.com/"); } catch { }
            };

            // 用隐藏窗体做消息循环宿主：裸 Application.Run() 在没有窗体时会立即返回
            Form host = new Form();
            host.ShowInTaskbar = false;
            host.FormBorderStyle = FormBorderStyle.None;
            host.Size = new Size(1, 1);
            host.StartPosition = FormStartPosition.Manual;
            host.Location = new Point(-2000, -2000);
            host.Opacity = 0;
            host.Load += delegate { host.Hide(); };

            try
            {
                Application.Run(host);
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(dir, "proxy.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + "  FATAL " + ex + "\r\n");
                }
                catch { }
            }

            GC.KeepAlive(refresh);
            GC.KeepAlive(tray);
            return 0;
        }

        static string Short(string s)
        {
            return s.Length > 52 ? s.Substring(0, 52) : s;
        }

        static void WriteLog(StringBuilder sb)
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.log"),
                    sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }
}
