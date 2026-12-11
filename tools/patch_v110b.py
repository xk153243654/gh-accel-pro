#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""v1.1.0 稳定性修复：轮换节流、失败阈值、超时与并发调整"""
import io

CORE = r'D:\gh-accel\src\ProxyCore.cs'
src = io.open(CORE, 'r', encoding='utf-8').read()
n = 0

# ── 1. 超时回调到 18s（12s 在并发下太紧）──────────────────────
old = '                req.Timeout = 12000;   // 短超时：留出重试时间，别让客户端先放弃'
new = '                req.Timeout = 18000;   // 并发下 GitHub 会慢一点，18s 留出余量'
if old in src:
    src = src.replace(old, new); n += 1

# ── 2. 并发闸 48 -> 16 ───────────────────────────────────────
old = 'static readonly SemaphoreSlim ConnGate = new SemaphoreSlim(48, 48);'
new = 'static readonly SemaphoreSlim ConnGate = new SemaphoreSlim(16, 16);'
if old in src:
    src = src.replace(old, new); n += 1

# ── 3. 重试逻辑：连续失败达阈值才轮换（防风暴）──────────────
old = '''                // 连接失败/超时 → 可能是当前 IP 失效：轮换 hosts 后重试一次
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
                    try { System.Threading.Thread.Sleep(300); } catch { }
                    try { return HandleOne(outStream, head, host, tls, depth + 1); }
                    catch { }
                }
'''
new = '''                // 失败处理：先重试一次；只有连续失败达到阈值才轮换 IP（避免轮换风暴）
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
'''
if old in src:
    src = src.replace(old, new); n += 1
else:
    print('WARN: retry block not matched')

# ── 4. 成功时清零失败计数 ───────────────────────────────────
old = '                Interlocked.Increment(ref ReqsOk);'
new = '''                Interlocked.Increment(ref ReqsOk);
                Interlocked.Exchange(ref ConsecutiveFails, 0);'''
if old in src:
    src = src.replace(old, new); n += 1

# ── 5. 新增 ConsecutiveFails 字段 ───────────────────────────
old = '        public long IpSwitches = 0;'
new = '        public long IpSwitches = 0;\n        static int ConsecutiveFails = 0;'
if old in src:
    src = src.replace(old, new); n += 1

# ── 6. 重写 Rotate：只搬一行 + 30 秒节流 + 幂等 ─────────────
start = src.find('        // 把 hosts 里 github.com 的第一组 IP 移到末尾')
end = src.find('        public static bool Remove()')
if start > 0 and end > start:
    new_rotate = '''        // 轮换 hosts 里 github.com 的 IP 顺序（30 秒节流，只搬一行，保证幂等）
        static readonly object RotateGate = new object();
        static DateTime LastRotate = DateTime.MinValue;

        public static bool Rotate()
        {
            lock (RotateGate)
            {
                // 节流：30 秒内最多轮换一次，防止失败风暴把 hosts 搅乱
                if ((DateTime.Now - LastRotate).TotalSeconds < 30) return false;
                LastRotate = DateTime.Now;

                try
                {
                    if (!System.IO.File.Exists(HostsPath)) return false;
                    System.Collections.Generic.List<string> lines =
                        new System.Collections.Generic.List<string>(
                            System.IO.File.ReadAllLines(HostsPath));

                    System.Collections.Generic.List<int> gh =
                        new System.Collections.Generic.List<int>();
                    for (int i = 0; i < lines.Count; i++)
                    {
                        string s = lines[i].Trim();
                        if (s.StartsWith("#", StringComparison.Ordinal)) continue;
                        if (s.EndsWith(" github.com", StringComparison.Ordinal)) gh.Add(i);
                    }
                    if (gh.Count < 2) return false;

                    int firstIdx = gh[0];
                    string moved = lines[firstIdx];
                    lines.RemoveAt(firstIdx);

                    // 找最后一个 github.com 行，插到它后面
                    int insertAt = -1;
                    for (int i = lines.Count - 1; i >= 0; i--)
                    {
                        string s = lines[i].Trim();
                        if (s.StartsWith("#", StringComparison.Ordinal)) continue;
                        if (s.EndsWith(" github.com", StringComparison.Ordinal)) { insertAt = i; break; }
                    }
                    if (insertAt < 0) return false;

                    lines.Insert(insertAt + 1, moved);

                    System.IO.File.WriteAllLines(HostsPath, lines.ToArray(),
                        new System.Text.UTF8Encoding(false));
                    Flush();
                    Log("hosts 顺序已轮换（当前首选 " + moved.Split(' ')[0] + "）");
                    return true;
                }
                catch { return false; }
            }
        }

'''
    src = src[:start] + new_rotate + src[end:]
    n += 1

io.open(CORE, 'w', encoding='utf-8', newline='').write(src)
print('applied %d patches, size=%d' % (n, len(src)))
