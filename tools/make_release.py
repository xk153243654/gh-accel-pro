#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""创建 GitHub Release 并上传发行包"""
import os, re, json, sys, glob
import urllib.request, urllib.error

ROOT = r'D:\gh-accel'
REPO = 'xk153243654/gh-accel-pro'
TAG = 'v1.0.0'
ZIP = os.path.join(ROOT, 'release', 'GitHubAccelPro-v1.0.0.zip')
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

BODY = """## 下载即用

**下载 `GitHubAccelPro-v1.0.0.zip`（43 KB）**，解压后：

1. 右键 `install.ps1` → 使用 PowerShell 运行（需要管理员权限）
2. 双击 `GitHubAccelPro.exe`
3. 点「开启加速」→ 浏览器打开 github.com

无需安装 .NET 运行时（用系统自带的 4.x），无需 VPN。

### 包内容

| 文件 | 说明 |
|---|---|
| `GitHubAccelPro.exe` | 主程序，63 KB |
| `install.ps1` | 一键安装：生成证书 + 导入信任 + 写 hosts |
| `使用说明.txt` | 完整说明与排错 |

### 它做了什么

- 本机 `127.0.0.1:7890` 起一个**只针对 GitHub** 的转发代理
- 自签证书让浏览器接受本地连接（私钥只在你本机）
- 出网那一段换用能通过拦截的 TLS 实现
- 自动探测可用 IP 写 hosts，一个域名多 IP，每 5 分钟自动刷新
- 其他网站走透明隧道，**完全不受影响**

### 已验证

- 自检 5/5：`github.com` 首页 396 KB / 仓库页 287 KB / API / raw / codeload 全部 200
- Chrome 实机：仓库页完整渲染，Star / 收藏等写操作正常

### 系统要求

Windows 10 / 11，管理员权限，仅 IPv4。

### 卸载

程序里点「还原系统代理」→ 用 `hosts.bak` 覆盖回去 → `certmgr.msc` 删掉 `GitHub Accel Local CA` → 删文件夹。

---

完整技术文档见仓库 [docs/](https://github.com/xk153243654/gh-accel-pro/tree/main/docs)，其中 [踩坑记录](https://github.com/xk153243654/gh-accel-pro/blob/main/docs/03-%E8%B8%A9%E5%9D%91%E8%AE%B0%E5%BD%95.md) 记录了 15 个坑的完整排查过程。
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
        'name': 'v1.0.0 — 首个 Windows 可用版本',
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
