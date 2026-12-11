#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""对 ProxyCore.cs / ProForm.cs 做 v1.1.0 稳定性改造（比 PowerShell 替换更安全）"""
import io, re, sys

CORE = r'D:\gh-accel\src\ProxyCore.cs'
FORM = r'D:\gh-accel\src\ProForm.cs'

src = io.open(CORE, 'r', encoding='utf-8').read()
orig_len = len(src)

# ── 1. HandleOne 增加 depth 参数 ─────────────────────────────
old = 'bool HandleOne(Stream outStream, string head, string host, bool tls)'
new = 'bool HandleOne(Stream outStream, string head, string host, bool tls)\n        {\n            return HandleOne(outStream, head, host, tls, 0);\n        }\n\n        bool HandleOne(Stream outStream, string head, string host, bool tls, int depth)'
assert src.count(old) == 1, 'HandleOne signature not found once'
src = src.replace(old, new)

# ── 2. 在 WebException 的"无响应"分支加 IP 轮换重试 ──────────
old2 = '''                Interlocked.Increment(ref ReqsFail);'''
assert src.count(old2) == 1, 'ReqsFail marker not found once'
new2 = '''                Interlocked.Increment(ref ReqsFail);

                // 连接失败/超时 → 可能是当前 IP 失效：轮换 hosts 后重试一次
                if (depth < 1 &&
                    (we.Status == WebExceptionStatus.ConnectFailure ||
                     we.Status == WebExceptionStatus.Timeout ||
                     we.Status == WebExceptionStatus.NameResolutionFailure ||
                     we.Status == WebExceptionStatus.ConnectionClosed ||
                     we.Status == WebExceptionStatus.KeepAliveFailure))
                {
                    Interlocked.Increment(ref IpSwitches);
                    Log("上游失败(" + we.Status + ")，轮换 IP 重试 ← " + host + Trunc(path, 40));
                    try { HostsUtil.Rotate(); } catch { }
                    try { return HandleOne(outStream, head, host, tls, depth + 1); }
                    catch { }
                }
'''
src = src.replace(old2, new2)

# ── 3. 新增统计字段 ──────────────────────────────────────────
old3 = '        public long ReqsOk = 0;'
assert src.count(old3) == 1
src = src.replace(old3, old3 + '\n        public long IpSwitches = 0;')

# ── 4. HostsUtil.Rotate：把 github.com 第一组 IP 移到末尾 ────
anchor = '        public static bool Remove()'
rotate = '''        // 把 hosts 里 github.com 的第一组 IP 移到末尾（配合 DNS 轮询实现"换一个 IP 再试"）
        static readonly object RotateGate = new object();

        public static bool Rotate()
        {
            lock (RotateGate)
            {
                try
                {
                    if (!System.IO.File.Exists(HostsPath)) return false;
                    string[] lines = System.IO.File.ReadAllLines(HostsPath);
                    System.Collections.Generic.List<int> idx =
                        new System.Collections.Generic.List<int>();
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string s = lines[i].Trim();
                        if (s.EndsWith(" github.com", StringComparison.Ordinal) &&
                            !s.StartsWith("#", StringComparison.Ordinal))
                            idx.Add(i);
                    }
                    if (idx.Count < 2) return false;

                    // 第一组（github.com + www.github.com 成对）整体移到末尾
                    int keep = 2;                     // 每组 2 行
                    if (idx.Count % 2 == 0) keep = 2;
                    string[] moved = new string[keep];
                    int firstPairEnd = idx[Math.Min(keep, idx.Count) - 1];
                    for (int k = 0; k < keep && k < idx.Count; k++)
                        moved[k] = lines[idx[k]];

                    System.Collections.Generic.List<string> rest =
                        new System.Collections.Generic.List<string>();
                    for (int i = 0; i < lines.Length; i++)
                    {
                        bool skip = false;
                        for (int k = 0; k < keep && k < idx.Count; k++)
                            if (i == idx[k]) { skip = true; break; }
                        if (!skip) rest.Add(lines[i]);
                    }
                    rest.AddRange(moved);

                    System.IO.File.WriteAllLines(HostsPath, rest.ToArray(),
                        new System.Text.UTF8Encoding(false));
                    Flush();
                    return true;
                }
                catch { return false; }
            }
        }

'''
assert src.count(anchor) == 1
src = src.replace(anchor, rotate + anchor)

io.open(CORE, 'w', encoding='utf-8', newline='').write(src)
print('CORE ok  %d -> %d bytes' % (orig_len, len(src)))

# ── 5. ProForm：GUI 模式也写日志 ─────────────────────────────
form = io.open(FORM, 'r', encoding='utf-8').read()
before = len(form)

oldp = '''            try { proxy.Start(); }'''
assert form.count(oldp) == 1, 'proxy.Start marker not found'
newp = '''            // GUI 模式也写文件日志，方便出问题时排查
            string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "proxy.log");
            object logGate = new object();
            try { File.WriteAllText(logPath, "=== gui on " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\\r\\n"); }
            catch { }
            proxy.Log = delegate(string s)
            {
                try
                {
                    lock (logGate)
                    {
                        File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + "\\r\\n");
                    }
                }
                catch { }
                SafeLog(s);
            };

            try { proxy.Start(); }'''
form = form.replace(oldp, newp)

# 统计里加 IP 切换次数
olds = '''            lblInfo.Text = string.Format("状态：运行中　127.0.0.1:{0}　请求 {1}　已传 {2}",
                proxy.Port, proxy.Reqs, Human(proxy.BytesOut));'''
if olds in form:
    news = '''            lblInfo.Text = string.Format("状态：运行中　127.0.0.1:{0}　请求 {1}　已传 {2}　换IP {3}",
                proxy.Port, proxy.Reqs, Human(proxy.BytesOut), proxy.IpSwitches);'''
    form = form.replace(olds, news)

io.open(FORM, 'w', encoding='utf-8', newline='').write(form)
print('FORM ok  %d -> %d bytes' % (before, len(form)))
