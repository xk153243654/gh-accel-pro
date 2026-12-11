#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""v1.1.0 核心修复：响应缓存（降低上游请求量）+ hosts 并发去重"""
import io

CORE = r'D:\gh-accel\src\ProxyCore.cs'
src = io.open(CORE, 'r', encoding='utf-8').read()
n = 0

# ── 1. 新增缓存类与存储 ─────────────────────────────────────
anchor = '        // 并发上限：避免打开几十个标签页时线程爆炸'
cache_decl = '''        // ── 响应缓存 ────────────────────────────────────────────
        // GitHub 对同一 IP 有速率限制，反复请求相同资源会触发。
        // 命中缓存能砍掉绝大部分重复请求（刷新页面、前进后退、图片/CSS 重复加载）。
        class CacheEntry
        {
            public byte[] Head;
            public byte[] Body;
            public DateTime Expire;
            public int Size;
        }

        static readonly System.Collections.Generic.Dictionary<string, CacheEntry> RespCache =
            new System.Collections.Generic.Dictionary<string, CacheEntry>(StringComparer.Ordinal);
        static readonly object CacheGate = new object();
        static long CacheBytes = 0;
        const long CacheMaxBytes = 96L * 1024 * 1024;   // 总容量上限
        const int CacheTtlSec = 90;                     // 单条有效期

'''+ anchor
if anchor in src and 'class CacheEntry' not in src:
    src = src.replace(anchor, cache_decl); n += 1

# ── 2. HandleOne 里加缓存查找 ───────────────────────────────
old = '''            string url = (tls ? "https://" : "http://") + host + path;'''
new = '''            string url = (tls ? "https://" : "http://") + host + path;

            // 缓存命中：GET 请求且未过期 → 直接回，不打上游
            bool cacheable = (method == "GET");
            string cacheKey = host + path;
            if (cacheable && depth == 0)
            {
                CacheEntry hit = null;
                lock (CacheGate)
                {
                    if (RespCache.TryGetValue(cacheKey, out hit))
                    {
                        if (hit.Expire < DateTime.Now)
                        {
                            CacheBytes -= hit.Size;
                            RespCache.Remove(cacheKey);
                            hit = null;
                        }
                    }
                }
                if (hit != null)
                {
                    Interlocked.Increment(ref CacheHits);
                    try
                    {
                        outStream.Write(hit.Head, 0, hit.Head.Length);
                        if (!headOnlyCache) outStream.Write(hit.Body, 0, hit.Body.Length);
                        outStream.Flush();
                        return true;
                    }
                    catch { }
                }
            }'''
if old in src and 'CacheHits' not in src:
    src = src.replace(old, new); n += 1

io.open(CORE, 'w', encoding='utf-8', newline='').write(src)
print('phase1: %d patches' % n)
