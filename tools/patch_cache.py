#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""v1.1.0: 响应缓存（只缓存无 Cookie 的 GET）+ 缓存字段"""
import io, sys

CORE = r'D:\gh-accel\src\ProxyCore.cs'
src = io.open(CORE, 'r', encoding='utf-8').read()
n = 0

# ── 1. 缓存数据结构 ─────────────────────────────────────────
anchor = '        // 并发上限：避免打开几十个标签页时线程爆炸'
decl = '''        // ── 响应缓存 ────────────────────────────────────────────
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

'''+ anchor
if anchor in src and 'RespCache' not in src:
    src = src.replace(anchor, decl); n += 1

# ── 2. WriteResponse 增加 capture 参数（4 参重载）───────────
old = 'bool WriteResponse(Stream outStream, HttpWebResponse resp, bool headOnly)'
new = '''bool WriteResponse(Stream outStream, HttpWebResponse resp, bool headOnly)
        {
            return WriteResponse(outStream, resp, headOnly, null);
        }

        bool WriteResponse(Stream outStream, HttpWebResponse resp, bool headOnly, MemoryStream capture)'''
assert src.count(old) == 1
src = src.replace(old, new); n += 1

# 写头时同时捕获
old = '''            byte[] hb = Encoding.ASCII.GetBytes(sb.ToString());
            outStream.Write(hb, 0, hb.Length);'''
new = '''            byte[] hb = Encoding.ASCII.GetBytes(sb.ToString());
            outStream.Write(hb, 0, hb.Length);
            if (capture != null) capture.Write(hb, 0, hb.Length);'''
assert src.count(old) == 1
src = src.replace(old, new); n += 1

# 写体时同时捕获
old = '''                        outStream.Write(buf, 0, n);
                        Interlocked.Add(ref BytesOut, n);'''
new = '''                        outStream.Write(buf, 0, n);
                        if (capture != null) capture.Write(buf, 0, n);
                        Interlocked.Add(ref BytesOut, n);'''
assert src.count(old) == 1
src = src.replace(old, new); n += 1

# ── 3. HandleOne 主路径：查缓存 + 存缓存 ────────────────────
old = '''            string url = (tls ? "https://" : "http://") + host + path;'''
new = '''            string url = (tls ? "https://" : "http://") + host + path;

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
            }'''
assert src.count(old) == 1
src = src.replace(old, new); n += 1

# ── 4. 主路径调用 WriteResponse 时传 capture ─────────────────
old = '''                    if (LogEveryReq)
                        Log("MITM " + method + " " + host + Trunc(path, 50) + (body != null && body.Length > 0 ? "  body=" + body.Length : "") + "  → " + (int)resp.StatusCode + "  " + resp.ContentLength);
                    return WriteResponse(outStream, resp, method == "HEAD");'''
new = '''                    if (LogEveryReq)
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
                    return keep;'''
assert src.count(old) == 1
src = src.replace(old, new); n += 1

io.open(CORE, 'w', encoding='utf-8', newline='').write(src)
print('applied %d patches, size=%d' % (n, len(src)))
