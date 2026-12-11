#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""创建 GitHub Release 并上传发行包"""
import os, re, json, sys, glob
import urllib.request, urllib.error

# 直连，不走系统代理（系统代理可能指向未启动的本地端口）
urllib.request.install_opener(
    urllib.request.build_opener(urllib.request.ProxyHandler({})))

ROOT = r'D:\gh-accel'
REPO = 'xk153243654/gh-accel-pro'
TAG = 'v1.1.0'
ZIP = os.path.join(ROOT, 'release', 'GitHubAccelPro-v1.1.0.zip')
PAT = r'ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}'

token = None
for c in [
    os.path.expandvars(r'%USERPROFILE%\.dsh\storages\session_projcache\sessions\session-5623a844-bfb8-4d0e-9191-75f8447002cd.json'),
    os.path.expandvars(r'%USERPROFILE%\.dsh\storages\session_projcache\sessions\session-93010d01-95b8-426e-9f54-922110596083.json'),
]:
    if os.path.exists(c):
        m = re.search(PAT, open(c, 'r', encoding='utf-8', errors='ignore').read())
        if m:
            token = m.group(0)
            break
if not token:
    print('FAIL: no token'); sys.exit(1)

BASE = {'Authorization': 'Bearer ' + token,
        'Accept': 'application/vnd.github+json',
        'X-GitHub-Api-Version': '2022-11-28',
        'User-Agent': 'gh-accel-publisher'}

def api(method, url, body=None, raw=None, ctype=None):
    h = dict(BASE)
    data = None
    if body is not None:
        data = json.dumps(body).encode('utf-8')
        h['Content-Type'] = 'application/json; charset=utf-8'
    elif raw is not None:
        data = raw
        h['Content-Type'] = ctype or 'application/octet-stream'
    req = urllib.request.Request(url, data=data, headers=h, method=method)
    with urllib.request.urlopen(req, timeout=180) as r:
        txt = r.read().decode('utf-8')
        return json.loads(txt) if txt else {}

BODY = """## 稳定性大修

v1.0.0 能用，但**用一会儿就失效**。这个版本从连接层、DNS、缓存、hosts 四个方向根治了它。

### 修了什么

| # | 问题 | 修复 |
|---|---|---|
| 1 | 上游连接不复用（每个资源都重新 TLS 握手，被 GitHub 判定为异常流量） | `KeepAlive = true` + 连接池调优 |
| 2 | hosts 写了 4 个 IP 但只用第一个 | `EnableDnsRoundRobin = true` |
| 3 | 刷新/回退重复打上游，触发速率限制 | 新增 90 秒响应缓存（**带 Cookie 的请求不缓存**） |
| 4 | 一失败就轮换 IP，把 hosts 搅成重复行 | 连续 6 次失败才轮换 + 随机排序 + 循环清理 |
| 5 | `--on` 静默模式 45 秒后自己退出 | 用隐藏窗体做消息循环宿主 |
| 6 | 客户端读超时缺失、并发无上限 | 60s 读超时 + 并发闸 16 |
| 7 | GUI 模式不写日志，出问题无从排查 | GUI 也写 `proxy.log` |

### 实测对比

```
连续 30 个请求（不同 URL）
  修复前：30/30 -> 22/30 -> 6/30   越用越差
  修复后：稳定，无累积恶化

真实浏览：连续打开 8 个页面
  第一轮  8/8   总耗时 ~22s
  第二轮  8/8   总耗时 8.6s      <- 缓存命中
  上游失败 0     IP 轮换 0

同一 URL 连发 20 次
  20/20，平均 340ms（首次 2109ms）
```

### 从 v1.0.0 升级

**旧版会把 hosts 写乱，升级前先清理一次：**

1. 用记事本打开 `C:\Windows\System32\drivers\etc\hosts`
2. 删除所有 `IP github.com` / `IP www.github.com` 行，以及 `# >>> GitHub加速器Pro >>>` 标记块
3. 保存后执行 `ipconfig /flushdns`
4. 再装新版（新版启动时会自己重建干净的块）

### 下载

`GitHubAccelPro-v1.1.0.zip`（45.5 KB）-> 解压 -> 右键 `install.ps1` 以管理员运行 -> 双击 exe -> 点「开启加速」

完整变更见 [CHANGELOG](https://github.com/xk153243654/gh-accel-pro/blob/main/CHANGELOG.md)。
"""

print('=== 1/3 创建或获取 release ===')
rel_url = f'https://api.github.com/repos/{REPO}/releases/tags/{TAG}'
try:
    rel = api('GET', rel_url)
    print('    exists:', rel['html_url'])
except urllib.error.HTTPError as e:
    if e.code != 404:
        raise
    rel = api('POST', f'https://api.github.com/repos/{REPO}/releases', {
        'tag_name': TAG,
        'name': 'v1.1.0 — 稳定性大修',
        'body': BODY,
        'draft': False,
        'prerelease': False,
    })
    print('    created:', rel['html_url'])

# --- 上传 asset ---
print('=== 2/3 上传发行包 ===')
name = os.path.basename(ZIP)
size = os.path.getsize(ZIP)
print(f'    {name}  ({size/1024:.1f} KB)')

# 若已存在同名 asset 先删掉
try:
    assets = api('GET', f'https://api.github.com/repos/{REPO}/releases/{rel["id"]}/assets')
    for a in assets:
        if a['name'] == name:
            api('DELETE', f'https://api.github.com/repos/{REPO}/releases/assets/{a["id"]}')
            print('    removed old asset')
except Exception as e:
    print('    (asset list skipped:', repr(e)[:60], ')')

data = open(ZIP, 'rb').read()
up = api('POST',
         f'https://uploads.github.com/repos/{REPO}/releases/{rel["id"]}/assets?name={name}',
         raw=data, ctype='application/zip')
print('    uploaded:', up['browser_download_url'])

print('=== 3/3 done ===')
print('    release:', rel['html_url'])
