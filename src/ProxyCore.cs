// GitHub 加速器 Pro — 本地 MITM 反向代理核心
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GhAccel
{
    public class ProxyServer
    {
        // 全局连接调优：这是稳定性的关键
        static ProxyServer()
        {
            try
            {
                // 上游连接池：复用连接，避免每个请求都重新握手（GitHub 会因此限流）
                ServicePointManager.DefaultConnectionLimit = 24;
                ServicePointManager.MaxServicePoints = 64;
                ServicePointManager.MaxServicePointIdleTime = 45000;
                ServicePointManager.Expect100Continue = false;

                // 关键：让 .NET 轮询 hosts 里的多个 A 记录，而不是死用第一个
                ServicePointManager.EnableDnsRoundRobin = true;
                ServicePointManager.DnsRefreshTimeout = 30000;
            }
            catch { }
        }

        // ── 响应缓存 ────────────────────────────────────────────
        // GitHub 对同一 IP 有速率限制。刷新页面/前进后退/重复图片会导致成倍请求，
        // 缓存能砍掉大部分重复流量，显著降低触发限流的概率。
        // 安全前提：只缓存「不带 Cookie」的 GET 请求，绝不缓存登录态响应。
        static readonly System.Collections.Generic.Dictionary<string, byte[]> RespCache =
            new System.Collections.Generic.Dictionary<string, byte[]>(StringComparer.Ordinal);
        static readonly System.Collections.Generic.Dictionary<string, DateTime> RespCacheExp =
            new System.Collections.Generic.Dictionary<string, DateTime>(StringComparer.Ordinal);
        static readonly object CacheGate = new object();
        static long CacheBytes = 0;
        const long CacheMaxBytes = 80L * 1024 * 1024;
        const long CacheMaxItem = 2L * 1024 * 1024;
        const int CacheTtlSec = 90;
        public long CacheHits = 0;

        // 并发上限：避免打开几十个标签页时线程爆炸
        static readonly SemaphoreSlim ConnGate = new SemaphoreSlim(16, 16);

        public int Port = 7890;
        public volatile bool Running = false;
        public long Reqs = 0;
        public long BytesOut = 0;
        public long ReqsOk = 0;
        public long IpSwitches = 0;
        static int ConsecutiveFails = 0;
        public long ReqsFail = 0;
        public Action<string> Log = delegate { };

        TcpListener listener;
        X509Certificate2 cert;
        Thread acceptThread;

        // .NET 受限头：只能通过属性设置，不能塞进 Headers 集合
        static readonly HashSet<string> RestrictedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "accept","connection","content-length","content-type","date","expect","host",
            "if-modified-since","range","referer","transfer-encoding","user-agent",
            "proxy-connection","keep-alive","proxy-authenticate","proxy-authorization",
            "te","trailer","upgrade","cookie"
        };
        static readonly HashSet<string> DropHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "connection","keep-alive","proxy-connection","proxy-authenticate","proxy-authorization",
            "te","trailer","transfer-encoding","upgrade","host","content-length"
        };

        public string CertError = "";
        public bool LogEveryReq = true;

        public bool LoadCert(string pfxPath)
        {
            try
            {
                cert = new X509Certificate2(pfxPath, "ghaccel",
                    X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.Exportable);
                CertError = "";
                return true;
            }
            catch (Exception ex)
            {
                CertError = ex.Message;
                return false;
            }
        }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start(512);
            Running = true;
            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();
            Log("代理已启动 127.0.0.1:" + Port);
        }

        public void Stop()
        {
            Running = false;
            try { if (listener != null) listener.Stop(); } catch { }
            Log("代理已停止");
        }

        void AcceptLoop()
        {
            while (Running)
            {
                TcpClient c = null;
                try { c = listener.AcceptTcpClient(); }
                catch { if (!Running) return; continue; }

                ThreadPool.QueueUserWorkItem(delegate(object o)
                {
                    TcpClient cli = (TcpClient)o;
                    try
                    {
                        ConnGate.Wait(20000);
                        try { Handle(cli); }
                        finally { ConnGate.Release(); }
                    }
                    catch { }
                    finally { try { cli.Close(); } catch { } }
                }, c);
            }
        }

        // ── 单个连接 ────────────────────────────────────────────
        void Handle(TcpClient cli)
        {
            cli.NoDelay = true;
            cli.ReceiveTimeout = 120000;
            cli.SendTimeout = 120000;
            NetworkStream ns = cli.GetStream();

            string head = ReadHead(ns, 64 * 1024);
            if (head == null || head.Length == 0) return;

            string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string reqLine = lines[0];
            if (LogEveryReq) Log("REQ  " + Trunc(reqLine, 70));
            string[] parts = reqLine.Split(' ');
            if (parts.Length < 3) return;
            string method = parts[0];
            string target = parts[1];

            // 1) PAC
            if (method == "GET" && (target == "/pac" || target.StartsWith("/pac?")))
            {
                byte[] pac = Encoding.UTF8.GetBytes(PacText());
                string h = "HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\nContent-Length: "
                    + pac.Length + "\r\nConnection: close\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(h);
                ns.Write(hb, 0, hb.Length);
                ns.Write(pac, 0, pac.Length);
                ns.Flush();
                return;
            }

            // 2) CONNECT（HTTPS）
            if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                string hostPort = target;
                string host = hostPort;
                int port = 443;
                int colon = hostPort.LastIndexOf(':');
                if (colon > 0)
                {
                    host = hostPort.Substring(0, colon);
                    int.TryParse(hostPort.Substring(colon + 1), out port);
                }

                // 只对需要解密的主站域名做 MITM，其余（含静态资源 CDN）一律纯隧道透传
                if (!IsMitmHost(host))
                {
                    Tunnel(ns, host, port);
                    return;
                }

                byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                ns.Write(ok, 0, ok.Length);
                ns.Flush();

                if (cert == null) { Log("没有证书，无法解密 " + host); return; }

                SslStream ssl = new SslStream(ns, false);
                try
                {
                    ssl.AuthenticateAsServer(cert, false, SslProtocols.Tls12 | SslProtocols.Tls11, false);
                    ssl.ReadTimeout = 60000;    // 空闲 60 秒断开，避免线程永久挂起
                    ssl.WriteTimeout = 60000;
                }
                catch (Exception ex)
                {
                    Log("TLS 握手失败 " + host + " : " + ex.Message.Split('\n')[0]);
                    return;
                }

                // 同一连接上可能连续多个请求
                int guard = 0;
                while (Running && guard++ < 200)
                {
                    string ih = ReadHead(ssl, 128 * 1024);
                    if (string.IsNullOrEmpty(ih)) break;
                    if (!HandleOne(ssl, ih, host, true)) break;
                }
                try { ssl.Close(); } catch { }
                return;
            }

            // 3) 普通 HTTP（绝对 URL）
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                Uri u = new Uri(target);
                if (!IsMitmHost(u.Host))
                {
                    PassThrough(ns, head, u);
                    return;
                }
                HandleOne(ns, head, u.Host, false);
                return;
            }

            // 4) 未知请求
            byte[] nf = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            ns.Write(nf, 0, nf.Length);
        }

        // ── 需要 MITM 解密的域名（被 TLS 阻断的主站类）
        public static bool IsMitmHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            string h = host.ToLowerInvariant();
            // 只对「直连被阻断」的主站做解密；其余 GitHub 域名走透明隧道（更快、零风险）
            if (Environment.GetEnvironmentVariable("GHACCEL_TUNNEL_ONLY") == "1") return false;
            if (h == "github.com" || h == "www.github.com") return true;
            if (h == "gist.github.com") return true;
            if (h == "raw.githubusercontent.com") return true;   // 直连被阻断，需改写走 jsDelivr
            return false;
        }

        // ── 是否 GitHub 相关域名（走加速）────────────────────────
        public static bool IsGithubHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            string h = host.ToLowerInvariant();
            if (h == "github.com" || h.EndsWith(".github.com", StringComparison.Ordinal)) return true;
            if (h.EndsWith(".githubusercontent.com", StringComparison.Ordinal)) return true;
            if (h.EndsWith(".githubassets.com", StringComparison.Ordinal)) return true;
            if (h == "githubassets.com" || h.EndsWith(".github.io", StringComparison.Ordinal)) return true;
            if (h.EndsWith(".githubapp.com", StringComparison.Ordinal)) return true;
            if (h.EndsWith(".github.blog", StringComparison.Ordinal)) return true;
            if (h.EndsWith(".gitub.com", StringComparison.Ordinal)) return true;
            return false;
        }

        // ── 纯 TCP 隧道（非 GitHub 流量，完全透明）──────────────
        void Tunnel(NetworkStream ns, string host, int port)
        {
            TcpClient up = new TcpClient();
            try
            {
                IAsyncResult ar = up.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(10000)) { up.Close(); return; }
                up.EndConnect(ar);
            }
            catch (Exception tex) { if (LogEveryReq) Log("TUN 失败 " + host + ":" + port + " " + tex.Message.Split((char)10)[0]); try { up.Close(); } catch { } return; }

            try
            {
                byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                ns.Write(ok, 0, ok.Length);
                ns.Flush();
                if (LogEveryReq) Log("TUN  " + host + ":" + port);
            }
            catch { try { up.Close(); } catch { } return; }

            up.NoDelay = true;
            NetworkStream us = up.GetStream();
            Thread pipe = new Thread(delegate()
            {
                try
                {
                    byte[] buf = new byte[32768];
                    int n;
                    while ((n = ns.Read(buf, 0, buf.Length)) > 0)
                    {
                        us.Write(buf, 0, n);
                        us.Flush();
                        Interlocked.Add(ref BytesOut, n);
                    }
                }
                catch { }
                finally { try { us.Close(); } catch { } try { up.Close(); } catch { } }
            });
            pipe.IsBackground = true;
            pipe.Start();

            try
            {
                byte[] b2 = new byte[32768];
                int n2;
                while ((n2 = us.Read(b2, 0, b2.Length)) > 0)
                {
                    ns.Write(b2, 0, n2);
                    ns.Flush();
                }
            }
            catch { }
            finally { try { us.Close(); } catch { } try { up.Close(); } catch { } }
        }

        // ── 普通 HTTP 透传（非 GitHub）──────────────────────────
        void PassThrough(NetworkStream ns, string head, Uri u)
        {
            try
            {
                TcpClient up = new TcpClient();
                up.Connect(u.Host, u.Port);
                up.NoDelay = true;
                NetworkStream us = up.GetStream();

                string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                string[] parts = lines[0].Split(' ');
                StringBuilder sb = new StringBuilder();
                sb.Append(parts[0]).Append(' ').Append(u.PathAndQuery).Append(" HTTP/1.1\r\n");
                for (int i = 1; i < lines.Length; i++)
                {
                    string ln = lines[i];
                    if (ln.Length == 0) break;
                    string low = ln.ToLowerInvariant();
                    if (low.StartsWith("proxy-connection:") || low.StartsWith("connection:")) continue;
                    sb.Append(ln).Append("\r\n");
                }
                sb.Append("Connection: close\r\n\r\n");
                byte[] req = Encoding.ASCII.GetBytes(sb.ToString());
                us.Write(req, 0, req.Length);
                us.Flush();

                byte[] buf = new byte[32768];
                int n;
                while ((n = us.Read(buf, 0, buf.Length)) > 0)
                {
                    ns.Write(buf, 0, n);
                    ns.Flush();
                    Interlocked.Add(ref BytesOut, n);
                }
                up.Close();
            }
            catch (Exception ex)
            {
                Log("透传失败 " + u.Host + " : " + ex.Message.Split('\n')[0]);
                try
                {
                    byte[] e = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    ns.Write(e, 0, e.Length);
                }
                catch { }
            }
        }

        // ── 处理一个内层请求 ────────────────────────────────────
        bool HandleOne(Stream outStream, string head, string host, bool tls)
        {
            return HandleOne(outStream, head, host, tls, 0);
        }

        bool HandleOne(Stream outStream, string head, string host, bool tls, int depth)
        {
            string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string[] parts = lines[0].Split(' ');
            if (parts.Length < 3) return false;
            string method = parts[0];
            string path = parts[1];

            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Uri uu = new Uri(path);
                host = uu.Host;
                path = uu.PathAndQuery;
            }

            Dictionary<string, string> hdr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                string ln = lines[i];
                if (ln.Length == 0) break;
                int k = ln.IndexOf(':');
                if (k <= 0) continue;
                string key = ln.Substring(0, k).Trim();
                string val = ln.Substring(k + 1).Trim();
                if (hdr.ContainsKey(key)) hdr[key] = hdr[key] + ", " + val;
                else hdr[key] = val;
            }

            // 读 body：Content-Length 与 chunked 两种都要支持（Chrome 的 POST 常用 chunked）
            byte[] body = null;
            string cl, te2;
            if (hdr.TryGetValue("Content-Length", out cl))
            {
                int len = 0;
                if (int.TryParse(cl, out len) && len > 0 && len < 32 * 1024 * 1024)
                {
                    body = new byte[len];
                    int got = 0;
                    while (got < len)
                    {
                        int n = outStream.Read(body, got, len - got);
                        if (n <= 0) break;
                        got += n;
                    }
                }
            }
            else if (hdr.TryGetValue("Transfer-Encoding", out te2) &&
                     te2.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                body = ReadChunked(outStream);
            }

            string url = (tls ? "https://" : "http://") + host + path;

            // 缓存：只对「无 Cookie 的 GET」生效（登录态绝不缓存）
            bool cacheable = (method == "GET") && (depth == 0) && !hdr.ContainsKey("Cookie");
            string cacheKey = host + path;
            if (cacheable)
            {
                byte[] cached = null;
                lock (CacheGate)
                {
                    DateTime exp;
                    if (RespCacheExp.TryGetValue(cacheKey, out exp))
                    {
                        if (exp > DateTime.Now && RespCache.TryGetValue(cacheKey, out cached))
                        {
                            // 命中
                        }
                        else
                        {
                            byte[] dead;
                            if (RespCache.TryGetValue(cacheKey, out dead)) CacheBytes -= dead.Length;
                            RespCache.Remove(cacheKey);
                            RespCacheExp.Remove(cacheKey);
                            cached = null;
                        }
                    }
                }
                if (cached != null)
                {
                    Interlocked.Increment(ref CacheHits);
                    try
                    {
                        outStream.Write(cached, 0, cached.Length);
                        outStream.Flush();
                        return true;
                    }
                    catch { }
                }
            }

            // raw.githubusercontent.com 国内直连被阻断 → 改写走 jsDelivr（失败再退 gh-proxy）
            string mirrorUrl = null;
            if (host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                Match mm = Regex.Match(path, "^/([^/]+)/([^/]+)/([^/]+)/(.+)$");
                if (mm.Success)
                {
                    mirrorUrl = "https://cdn.jsdelivr.net/gh/" + mm.Groups[1].Value + "/" +
                                mm.Groups[2].Value + "@" + mm.Groups[3].Value + "/" + mm.Groups[4].Value;
                }
                if (mirrorUrl != null) url = mirrorUrl;
            }
            Interlocked.Increment(ref Reqs);

            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;                                 // 关键：后端直连，不走系统代理，避免自环
                req.Method = method;
                req.Timeout = 18000;   // 并发下 GitHub 会慢一点，18s 留出余量
                req.ReadWriteTimeout = 60000;
                req.AllowAutoRedirect = false;                    // 重定向交回浏览器
                req.AutomaticDecompression = DecompressionMethods.None;
                req.KeepAlive = true;      // 复用连接：这是"用一会儿就失效"的根因
                req.ServicePoint.Expect100Continue = false;
                req.ServerCertificateValidationCallback = delegate { return true; };

                string v;
                if (hdr.TryGetValue("User-Agent", out v)) req.UserAgent = v;
                else req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
                if (hdr.TryGetValue("Accept", out v)) req.Accept = v;
                if (hdr.TryGetValue("Referer", out v)) req.Referer = v;
                if (hdr.TryGetValue("Accept-Language", out v)) req.Headers["Accept-Language"] = v;
                if (hdr.TryGetValue("Accept-Encoding", out v)) req.Headers["Accept-Encoding"] = v;
                if (hdr.TryGetValue("Cookie", out v)) req.Headers["Cookie"] = v;
                if (hdr.TryGetValue("Range", out v)) req.AddRange(ParseRange(v));
                if (hdr.TryGetValue("If-None-Match", out v)) req.Headers["If-None-Match"] = v;
                if (hdr.TryGetValue("If-Modified-Since", out v)) req.IfModifiedSince = DateTime.Parse(v, CultureInfo.InvariantCulture);

                // 关键：把浏览器原始头全部转发过去（CSRF 校验依赖 Origin / X-Requested-With / X-CSRF-Token 等）
                foreach (KeyValuePair<string, string> kv in hdr)
                {
                    if (RestrictedHeaders.Contains(kv.Key)) continue;
                    try { req.Headers[kv.Key] = kv.Value; } catch { }
                }

                if (body != null && body.Length > 0 && method != "GET" && method != "HEAD")
                {
                    string ct2; if (hdr.TryGetValue("Content-Type", out ct2)) req.ContentType = ct2;
                    req.ContentLength = body.Length;
                    using (Stream rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
                }
                else if (method == "POST" || method == "PUT" || method == "PATCH")
                {
                    req.ContentLength = 0;
                }

                Interlocked.Increment(ref ReqsOk);
                Interlocked.Exchange(ref ConsecutiveFails, 0);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    if (LogEveryReq)
                        Log("MITM " + method + " " + host + Trunc(path, 50) + (body != null && body.Length > 0 ? "  body=" + body.Length : "") + "  → " + (int)resp.StatusCode + "  " + resp.ContentLength);

                    MemoryStream cap = null;
                    bool store = cacheable
                                 && (int)resp.StatusCode == 200
                                 && resp.ContentLength > 0
                                 && resp.ContentLength <= CacheMaxItem;
                    if (store) cap = new MemoryStream((int)resp.ContentLength);

                    bool keep = WriteResponse(outStream, resp, method == "HEAD", cap);

                    if (store && cap != null)
                    {
                        byte[] data = cap.ToArray();
                        lock (CacheGate)
                        {
                            if (CacheBytes + data.Length > CacheMaxBytes)
                            {
                                RespCache.Clear();
                                RespCacheExp.Clear();
                                CacheBytes = 0;
                            }
                            RespCache[cacheKey] = data;
                            RespCacheExp[cacheKey] = DateTime.Now.AddSeconds(CacheTtlSec);
                            CacheBytes += data.Length;
                        }
                    }
                    if (cap != null) cap.Dispose();
                    return keep;
                }
            }
            catch (WebException we)
            {
                HttpWebResponse er = we.Response as HttpWebResponse;
                if (er != null)
                {
                    using (er) { return WriteResponse(outStream, er, method == "HEAD"); }
                }
                Interlocked.Increment(ref ReqsFail);

                // 失败处理：先重试一次；只有连续失败达到阈值才轮换 IP（避免轮换风暴）
                bool retryable =
                    we.Status == WebExceptionStatus.ConnectFailure ||
                    we.Status == WebExceptionStatus.Timeout ||
                    we.Status == WebExceptionStatus.NameResolutionFailure ||
                    we.Status == WebExceptionStatus.ConnectionClosed ||
                    we.Status == WebExceptionStatus.KeepAliveFailure;

                if (retryable)
                {
                    int fails = Interlocked.Increment(ref ConsecutiveFails);

                    // 连续 6 次失败 → 判定当前 IP 有问题，轮换一次（内部有 30s 节流）
                    if (fails >= 6)
                    {
                        Interlocked.Exchange(ref ConsecutiveFails, 0);
                        Interlocked.Increment(ref IpSwitches);
                        Log("连续 " + fails + " 次失败，轮换 IP ← " + host);
                        try { HostsUtil.Rotate(); } catch { }
                    }
                    else
                    {
                        Log("上游失败(" + we.Status + ")，重试 ← " + host + Trunc(path, 40));
                    }

                    if (depth < 1)
                    {
                        try { return HandleOne(outStream, head, host, tls, depth + 1); }
                        catch { }
                    }
                }
                else
                {
                    Interlocked.Exchange(ref ConsecutiveFails, 0);
                }

                // raw 的兜底：改走 gh-proxy.com 通用文件代理
                if (host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        HttpWebRequest r2 = (HttpWebRequest)WebRequest.Create(
                            "https://gh-proxy.com/https://raw.githubusercontent.com" + path);
                        r2.Proxy = null;
                        r2.Timeout = 20000;
                        r2.ReadWriteTimeout = 30000;
                        r2.AllowAutoRedirect = false;
                        r2.UserAgent = "Mozilla/5.0";
                        r2.KeepAlive = false;
                        r2.ServerCertificateValidationCallback = delegate { return true; };
                        using (HttpWebResponse rp2 = (HttpWebResponse)r2.GetResponse())
                        {
                            Log("MITM raw→gh-proxy " + Trunc(path, 50) + " → " + (int)rp2.StatusCode);
                            return WriteResponse(outStream, rp2, method == "HEAD");
                        }
                    }
                    catch { }
                }
                string msg = we.Status.ToString() + " | " + we.Message.Split((char)10)[0];
                Log("上游失败 " + host + path + " : " + msg);
                byte[] e = Encoding.UTF8.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: "
                    + (msg.Length + 40) + "\r\nConnection: close\r\n\r\n上游请求失败: " + msg);
                try { outStream.Write(e, 0, e.Length); outStream.Flush(); } catch { }
                return false;
            }
            catch (Exception ex)
            {
                Log("转发异常 " + host + path + " : " + ex.Message.Split('\n')[0]);
                return false;
            }
        }

        static string Trunc(string s, int n)
        {
            if (s == null) return "";
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }
        // 读 chunked 编码的请求体
        static byte[] ReadChunked(Stream s)
        {
            MemoryStream ms = new MemoryStream();
            while (true)
            {
                string line = ReadLine(s);
                if (line == null) break;
                int semi = line.IndexOf(';');
                if (semi >= 0) line = line.Substring(0, semi);
                line = line.Trim();
                if (line.Length == 0) break;
                int size;
                if (!int.TryParse(line, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out size)) break;
                if (size <= 0) { ReadLine(s); break; }
                byte[] buf = new byte[size];
                int got = 0;
                while (got < size)
                {
                    int n = s.Read(buf, got, size - got);
                    if (n <= 0) break;
                    got += n;
                }
                ms.Write(buf, 0, got);
                ReadLine(s);
                if (ms.Length > 16 * 1024 * 1024) break;
            }
            return ms.ToArray();
        }

        static string ReadLine(Stream s)
        {
            StringBuilder sb = new StringBuilder();
            int b;
            while ((b = s.ReadByte()) >= 0)
            {
                if (b == '\r')
                {
                    int n = s.ReadByte();
                    if (n == '\n') break;
                    sb.Append('\r');
                    if (n >= 0) sb.Append((char)n);
                }
                else if (b == '\n') break;
                else sb.Append((char)b);
                if (sb.Length > 8192) break;
            }
            return sb.ToString();
        }
        static long ParseRange(string v)
        {
            // "bytes=0-" → 0
            try
            {
                string s = v.Replace("bytes=", "").Split('-')[0];
                return long.Parse(s);
            }
            catch { return 0; }
        }

        bool WriteResponse(Stream outStream, HttpWebResponse resp, bool headOnly)
        {
            return WriteResponse(outStream, resp, headOnly, null);
        }

        bool WriteResponse(Stream outStream, HttpWebResponse resp, bool headOnly, MemoryStream capture)
        {
            long len = resp.ContentLength;
            StringBuilder sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append((int)resp.StatusCode).Append(' ').Append(resp.StatusDescription).Append("\r\n");

            foreach (string key in resp.Headers.AllKeys)
            {
                if (DropHeaders.Contains(key)) continue;
                if (string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (string val in resp.Headers.GetValues(key))
                {
                    if (string.Equals(key, "Set-Cookie", StringComparison.OrdinalIgnoreCase) && val.IndexOf("Domain=.github.com", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        // 保持 Domain 不变：浏览器访问的就是 github.com，可正常保存
                    }
                    sb.Append(key).Append(": ").Append(val).Append("\r\n");
                }
            }
            if (len >= 0) sb.Append("Content-Length: ").Append(len).Append("\r\n");

            // 有明确长度就能安全地复用连接（keep-alive）；没有长度则必须关闭来界定边界
            bool keepAlive = len >= 0;
            sb.Append(keepAlive ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n");

            byte[] hb = Encoding.ASCII.GetBytes(sb.ToString());
            outStream.Write(hb, 0, hb.Length);
            if (capture != null) capture.Write(hb, 0, hb.Length);

            if (!headOnly)
            {
                using (Stream rs = resp.GetResponseStream())
                {
                    byte[] buf = new byte[65536];
                    int n;
                    while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                    {
                        outStream.Write(buf, 0, n);
                        if (capture != null) capture.Write(buf, 0, n);
                        Interlocked.Add(ref BytesOut, n);
                    }
                }
            }
            outStream.Flush();
            return keepAlive;
        }

        // ── 读 HTTP 头 ──────────────────────────────────────────
        static string ReadHead(Stream s, int max)
        {
            MemoryStream ms = new MemoryStream();
            int b;
            int state = 0;
            while ((b = s.ReadByte()) >= 0)
            {
                ms.WriteByte((byte)b);
                if (b == '\r') { if (state == 0) state = 1; }
                else if (b == '\n')
                {
                    if (state == 1) { state = 2; }
                    else if (state == 2) { break; }
                    else state = 0;
                }
                else state = 0;
                if (ms.Length > max) break;
            }
            if (ms.Length == 0) return "";
            return Encoding.ASCII.GetString(ms.ToArray());
        }

        // ── PAC ─────────────────────────────────────────────────
        public string PacText()
        {
            return
"function FindProxyForURL(url, host) {\n" +
"  var p = \"PROXY 127.0.0.1:" + Port + "; DIRECT\";\n" +
"  if (dnsDomainIs(host, \".github.com\") || host == \"github.com\") return p;\n" +
"  if (dnsDomainIs(host, \".githubusercontent.com\")) return p;\n" +
"  if (dnsDomainIs(host, \".githubassets.com\")) return p;\n" +
"  if (dnsDomainIs(host, \".github.io\")) return p;\n" +
"  if (dnsDomainIs(host, \".githubapp.com\")) return p;\n" +
"  if (host == \"codeload.github.com\") return p;\n" +
"  return \"DIRECT\";\n" +
"}\n";
        }
    }
}

namespace GhAccel
{
    // 系统代理（PAC）设置与还原，供界面和静默模式共用
    public static class SysProxy
    {
        public const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        public static string BackupPath =
            System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "proxy_backup.txt");

        [System.Runtime.InteropServices.DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr h, int opt, IntPtr buf, int len);
        const int SETTINGS_CHANGED = 39;
        const int REFRESH = 37;

        public static void Refresh()
        {
            try
            {
                InternetSetOption(IntPtr.Zero, SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, REFRESH, IntPtr.Zero, 0);
            }
            catch { }
        }

        static void BackupIfNeeded()
        {
            if (System.IO.File.Exists(BackupPath)) return;
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegPath, false))
            {
                if (k == null) return;
                string pac = "" + k.GetValue("AutoConfigURL", "");
                string en = "" + k.GetValue("ProxyEnable", 0);
                string srv = "" + k.GetValue("ProxyServer", "");
                string ovr = "" + k.GetValue("ProxyOverride", "");
                System.IO.File.WriteAllText(BackupPath, pac + "\n" + en + "\n" + srv + "\n" + ovr + "\n", System.Text.Encoding.UTF8);
            }
        }

        public static bool SetPac(int port)
        {
            try
            {
                BackupIfNeeded();
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegPath, true))
                {
                    if (k == null) return false;
                    k.SetValue("AutoConfigURL", "http://127.0.0.1:" + port + "/pac", Microsoft.Win32.RegistryValueKind.String);
                }
                Refresh();
                return true;
            }
            catch { return false; }
        }

        // 固定代理模式（兼容所有浏览器）：ProxyEnable=1 + ProxyServer=127.0.0.1:port
        public static bool SetFixed(int port)
        {
            try
            {
                BackupIfNeeded();
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegPath, true))
                {
                    if (k == null) return false;
                    k.DeleteValue("AutoConfigURL", false);
                    k.SetValue("ProxyEnable", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    k.SetValue("ProxyServer", "127.0.0.1:" + port, Microsoft.Win32.RegistryValueKind.String);
                    k.SetValue("ProxyOverride", "<local>", Microsoft.Win32.RegistryValueKind.String);
                }
                Refresh();
                return true;
            }
            catch { return false; }
        }

        public static bool Restore()
        {
            try
            {
                if (!System.IO.File.Exists(BackupPath)) return false;
                string[] b = System.IO.File.ReadAllText(BackupPath, System.Text.Encoding.UTF8).Split('\n');
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegPath, true))
                {
                    if (k == null) return false;
                    string pac = b.Length > 0 ? b[0].Trim() : "";
                    if (pac.Length == 0) k.DeleteValue("AutoConfigURL", false);
                    else k.SetValue("AutoConfigURL", pac, Microsoft.Win32.RegistryValueKind.String);
                    if (b.Length > 1)
                    {
                        int en;
                        if (int.TryParse(b[1].Trim(), out en)) k.SetValue("ProxyEnable", en, Microsoft.Win32.RegistryValueKind.DWord);
                    }
                    if (b.Length > 2)
                    {
                        string srv = b[2].Trim();
                        if (srv.Length > 0) k.SetValue("ProxyServer", srv, Microsoft.Win32.RegistryValueKind.String);
                    }
                    if (b.Length > 3)
                    {
                        string ovr = b[3].Trim();
                        if (ovr.Length > 0) k.SetValue("ProxyOverride", ovr, Microsoft.Win32.RegistryValueKind.String);
                        else k.DeleteValue("ProxyOverride", false);
                    }
                }
                Refresh();
                return true;
            }
            catch { return false; }
        }

        public static string CurrentPac()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegPath, false))
                {
                    if (k == null) return "";
                    return "" + k.GetValue("AutoConfigURL", "");
                }
            }
            catch { return ""; }
        }
    }
}
namespace GhAccel
{
    // hosts 管理：写入已验证可用的 GitHub IP（带标记块，可一键还原）
    public static class HostsUtil
    {
        public const string Begin = "# >>> GitHub加速器Pro >>>";
        public const string End = "# <<< GitHub加速器Pro <<<";

        public static string HostsPath
        {
            get { return System.IO.Path.Combine(System.Environment.SystemDirectory, @"drivers\etc\hosts"); }
        }

        // GitHub 主站候选 IP 池（覆盖官方主要段；实际只写入探测通过的）
        public static readonly string[] GithubCandidates = new string[]
        {
            "140.82.121.3","140.82.113.3","140.82.112.3","140.82.114.3",
            "20.205.243.166","20.205.243.168","20.27.177.113","20.6.7.17",
            "4.237.22.38","20.200.245.247","140.82.116.3","140.82.118.3"
        };
        public static readonly string[] ApiCandidates = new string[]
        {
            "20.205.243.168","140.82.112.6","140.82.113.6","140.82.121.6"
        };
        public static readonly string[] CodeloadCandidates = new string[]
        {
            "20.205.243.165","140.82.112.9","140.82.113.9"
        };

        public static readonly string[] StaticLines = new string[]
        {
            "185.199.108.133 objects.githubusercontent.com",
            "185.199.108.133 avatars.githubusercontent.com",
            "185.199.108.133 gist.githubusercontent.com",
            "185.199.108.133 media.githubusercontent.com",
            "185.199.108.133 user-images.githubusercontent.com",
            "185.199.108.215 github.githubassets.com",
            "185.199.109.215 github.githubassets.com",
            "140.82.112.21 collector.github.com",
            "140.82.112.26 alive.github.com"
        };

        // 探测单个 IP：TLS 握手 + 发 HEAD / 看是否得到有效状态行
        public static bool ProbeIp(string ip, string sni, int timeoutMs)
        {
            try
            {
                System.Net.Sockets.TcpClient c = new System.Net.Sockets.TcpClient();
                IAsyncResult ar = c.BeginConnect(ip, 443, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) { c.Close(); return false; }
                c.EndConnect(ar);
                c.ReceiveTimeout = timeoutMs;
                System.Net.Security.SslStream s = new System.Net.Security.SslStream(
                    c.GetStream(), false, delegate { return true; });
                s.AuthenticateAsClient(sni, null,
                    System.Security.Authentication.SslProtocols.Tls12 |
                    System.Security.Authentication.SslProtocols.Tls11, false);
                byte[] q = System.Text.Encoding.ASCII.GetBytes(
                    "HEAD / HTTP/1.1\r\nHost: " + sni +
                    "\r\nUser-Agent: Mozilla/5.0\r\nConnection: close\r\n\r\n");
                s.Write(q, 0, q.Length);
                s.Flush();
                byte[] b = new byte[256];
                int n = s.Read(b, 0, b.Length);
                string r = System.Text.Encoding.ASCII.GetString(b, 0, Math.Max(0, n));
                s.Close(); c.Close();
                return n > 8 && r.IndexOf("HTTP/1.", StringComparison.Ordinal) == 0;
            }
            catch { return false; }
        }

        // 并发探测一组候选，返回存活的（最多 max 个）
        public static System.Collections.Generic.List<string> PickAlive(
            string[] candidates, string sni, int max, int timeoutMs)
        {
            System.Collections.Generic.List<string> alive =
                new System.Collections.Generic.List<string>();
            object gate = new object();
            int pending = candidates.Length;
            foreach (string ip in candidates)
            {
                string cur = ip;
                System.Threading.ThreadPool.QueueUserWorkItem(delegate(object st)
                {
                    bool ok = ProbeIp(cur, sni, timeoutMs);
                    if (ok) { lock (gate) { if (alive.Count < max) alive.Add(cur); } }
                    lock (gate) { pending--; }
                });
            }
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                lock (gate) { if (pending <= 0 || alive.Count >= max) break; }
                if (sw.ElapsedMilliseconds > timeoutMs + 2500) break;
                System.Threading.Thread.Sleep(100);
            }
            return alive;
        }
        static readonly object EnsureGate = new object();

        public static bool Ensure(out string err)
        {
            err = "";
            lock (EnsureGate)
            {
            try
            {
                // 1) 并发探测主站 IP，取最快可用的 4 个
                System.Collections.Generic.List<string> gh =
                    PickAlive(GithubCandidates, "github.com", 4, 4000);
                gh = new System.Collections.Generic.List<string>(new System.Collections.Generic.HashSet<string>(gh));
                // 随机排序：每次 Ensure 都换一个首选 IP，等效于轮换但不会破坏 hosts 结构
                for (int i = gh.Count - 1; i > 0; i--)
                {
                    int j = new Random(i * 31 + Environment.TickCount).Next(i + 1);
                    string tmpIp = gh[i]; gh[i] = gh[j]; gh[j] = tmpIp;
                }
                if (gh.Count == 0)
                {
                    // 一个都没有时保留上一批，避免把 hosts 清空
                    if (!Present()) { err = "所有候选 IP 均不可用"; return false; }
                    gh.Add("140.82.121.3");
                }
                System.Collections.Generic.List<string> api =
                    PickAlive(ApiCandidates, "api.github.com", 2, 3500);
                if (api.Count == 0) api.Add("20.205.243.168");
                System.Collections.Generic.List<string> cdl =
                    PickAlive(CodeloadCandidates, "codeload.github.com", 2, 3500);
                if (cdl.Count == 0) cdl.Add("20.205.243.165");

                // 2) 组装 hosts 块（同域名多行 = 多 A 记录，.NET/浏览器会自动尝试下一个）
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                string txt = System.IO.File.Exists(HostsPath)
                    ? System.IO.File.ReadAllText(HostsPath) : "";
                // 循环删除：并发写可能留下多个块，非贪婪只删第一个会导致越积越多
                string blockPat = System.Text.RegularExpressions.Regex.Escape(Begin) + ".*?" +
                                  System.Text.RegularExpressions.Regex.Escape(End) + @"\r?\n?";
                int guardDel = 0;
                while (System.Text.RegularExpressions.Regex.IsMatch(txt, blockPat,
                           System.Text.RegularExpressions.RegexOptions.Singleline) && guardDel++ < 20)
                {
                    txt = System.Text.RegularExpressions.Regex.Replace(txt, blockPat, "",
                        System.Text.RegularExpressions.RegexOptions.Singleline);
                }

                sb.Append(txt.TrimEnd()).Append("\r\n\r\n").Append(Begin).Append("\r\n");
                foreach (string ip in gh)
                {
                    sb.Append(ip).Append(" github.com\r\n");
                    sb.Append(ip).Append(" www.github.com\r\n");
                }
                foreach (string ip in api) sb.Append(ip).Append(" api.github.com\r\n");
                foreach (string ip in cdl) sb.Append(ip).Append(" codeload.github.com\r\n");
                foreach (string l in StaticLines) sb.Append(l).Append("\r\n");
                sb.Append(End).Append("\r\n");

                System.IO.File.WriteAllText(HostsPath, sb.ToString(), System.Text.Encoding.UTF8);
                Flush();
                err = "主站 " + gh.Count + " 个可用 IP：" + string.Join(", ", gh.ToArray());
                return true;
            }
            catch (System.Exception ex) { err = ex.Message; return false; }
            }
        }
        // IP 轮换已改用「Ensure 时随机排序」实现，这里保留接口但不再改动 hosts
        // （早期版本在此搬移 hosts 行，会跨出标记块把结构搞坏，导致重复块累积）
        public static bool Rotate()
        {
            return false;
        }
        public static bool Remove()
        {
            try
            {
                if (!System.IO.File.Exists(HostsPath)) return false;
                string txt = System.IO.File.ReadAllText(HostsPath);
                // 循环删除：并发写可能留下多个块，非贪婪只删第一个会导致越积越多
                string blockPat = System.Text.RegularExpressions.Regex.Escape(Begin) + ".*?" +
                                  System.Text.RegularExpressions.Regex.Escape(End) + @"\r?\n?";
                int guardDel = 0;
                while (System.Text.RegularExpressions.Regex.IsMatch(txt, blockPat,
                           System.Text.RegularExpressions.RegexOptions.Singleline) && guardDel++ < 20)
                {
                    txt = System.Text.RegularExpressions.Regex.Replace(txt, blockPat, "",
                        System.Text.RegularExpressions.RegexOptions.Singleline);
                }
                System.IO.File.WriteAllText(HostsPath, txt.TrimEnd() + "\r\n", System.Text.Encoding.UTF8);
                Flush();
                return true;
            }
            catch { return false; }
        }

        public static bool Present()
        {
            try
            {
                if (!System.IO.File.Exists(HostsPath)) return false;
                return System.IO.File.ReadAllText(HostsPath).Contains(Begin);
            }
            catch { return false; }
        }

        static void Flush()
        {
            try
            {
                // 异步刷 DNS 缓存：不阻塞请求线程（WaitForExit 会拖慢数百毫秒）
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "ipconfig",
                    Arguments = "/flushdns",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            catch { }
        }
    }
}