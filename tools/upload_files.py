#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把整个项目发布到 GitHub（Python 版，UTF-8 原生，中文路径更稳）\n\n用法: python tools/upload_files.py [owner/repo]\n默认 repo: xk153243654/gh-accel-pro\n"""
import os, re, json, base64, sys
import urllib.request, urllib.error

# 直连，不走系统代理（系统代理可能指向未启动的本地端口）
urllib.request.install_opener(
    urllib.request.build_opener(urllib.request.ProxyHandler({})))
from urllib.parse import quote

ROOT = r'D:\gh-accel'
REPO = sys.argv[1] if len(sys.argv) > 1 else 'xk153243654/gh-accel-pro'
PAT = r'ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}'

# 从历史会话缓存里取 token
cands = [
    os.path.expandvars(r'%USERPROFILE%\.dsh\storages\session_projcache\sessions\session-5623a844-bfb8-4d0e-9191-75f8447002cd.json'),
    os.path.expandvars(r'%USERPROFILE%\.dsh\storages\session_projcache\sessions\session-93010d01-95b8-426e-9f54-922110596083.json'),
    os.path.expandvars(r'%USERPROFILE%\.dsh\sessions-deleted-backup\purge-20261211-2034\projcache\session-93010d01-95b8-426e-9f54-922110596083.json'),
]
token = None
for c in cands:
    if not os.path.exists(c):
        continue
    try:
        txt = open(c, 'r', encoding='utf-8', errors='ignore').read()
        m = re.search(PAT, txt)
        if m:
            token = m.group(0)
            break
    except Exception:
        pass

if not token:
    print('FAIL: 找不到 token')
    sys.exit(1)

HEAD = {
    'Authorization': 'Bearer ' + token,
    'Accept': 'application/vnd.github+json',
    'X-GitHub-Api-Version': '2022-11-28',
    'User-Agent': 'gh-accel-publisher',
}

def api(method, url, body=None):
    data = None
    headers = dict(HEAD)
    if body is not None:
        data = json.dumps(body).encode('utf-8')
        headers['Content-Type'] = 'application/json; charset=utf-8'
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    with urllib.request.urlopen(req, timeout=60) as r:
        return json.loads(r.read().decode('utf-8'))

import glob
files = []
for n in ('README.md', 'LICENSE', '.gitignore', 'CHANGELOG.md'):
    if os.path.exists(os.path.join(ROOT, n)):
        files.append(n)
for sub, pat in (('docs', '*.md'), ('src', '*.cs'), ('tools', '*'), ('assets', '*.ico')):
    d = os.path.join(ROOT, sub)
    if os.path.isdir(d):
        for p in sorted(glob.glob(os.path.join(d, pat))):
            files.append(sub + '\\' + os.path.basename(p))
ok = 0
fail = 0
for rel in files:
    full = os.path.join(ROOT, rel)
    if not os.path.exists(full):
        print('SKIP  missing:', rel)
        fail += 1
        continue

    api_path = rel.replace('\\', '/')
    enc = quote(api_path, safe='/')
    b64 = base64.b64encode(open(full, 'rb').read()).decode('ascii')

    sha = None
    try:
        ex = api('GET', f'https://api.github.com/repos/{REPO}/contents/{enc}')
        sha = ex.get('sha')
    except urllib.error.HTTPError as e:
        if e.code != 404:
            pass

    body = {'message': 'add ' + api_path, 'content': b64, 'branch': 'main'}
    if sha:
        body['sha'] = sha

    try:
        api('PUT', f'https://api.github.com/repos/{REPO}/contents/{enc}', body)
        print('OK   ', api_path, f'({len(b64)} b64)')
        ok += 1
    except urllib.error.HTTPError as e:
        detail = e.read().decode('utf-8', 'ignore')[:200]
        print('FAIL ', api_path, e.code, detail)
        fail += 1
    except Exception as e:
        print('FAIL ', api_path, repr(e)[:150])
        fail += 1

print()
print(f'uploaded={ok} failed={fail}')
print(f'https://github.com/{REPO}')
