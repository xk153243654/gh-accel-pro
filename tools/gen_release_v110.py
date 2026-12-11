#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""生成 v1.1.0 的 release 脚本"""
import io

src_path = r'D:\gh-accel\tools\make_release.py'
dst_path = r'D:\gh-accel\tools\make_release_v110.py'
src = io.open(src_path, 'r', encoding='utf-8').read()

src = src.replace("TAG = 'v1.0.0'", "TAG = 'v1.1.0'")
src = src.replace("'GitHubAccelPro-v1.0.0.zip'", "'GitHubAccelPro-v1.1.0.zip'")
src = src.replace("'name': 'v1.0.0 — 首个 Windows 可用版本'", "'name': 'v1.1.0 — 稳定性大修'")

NEW_BODY = '''BODY = """## 稳定性大修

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

1. 用记事本打开 `C:\\Windows\\System32\\drivers\\etc\\hosts`
2. 删除所有 `IP github.com` / `IP www.github.com` 行，以及 `# >>> GitHub加速器Pro >>>` 标记块
3. 保存后执行 `ipconfig /flushdns`
4. 再装新版（新版启动时会自己重建干净的块）

### 下载

`GitHubAccelPro-v1.1.0.zip`（45.5 KB）-> 解压 -> 右键 `install.ps1` 以管理员运行 -> 双击 exe -> 点「开启加速」

完整变更见 [CHANGELOG](https://github.com/xk153243654/gh-accel-pro/blob/main/CHANGELOG.md)。
"""'''

i1 = src.find('BODY = """')
i2 = src.find('"""', i1 + 10)
assert i1 > 0 and i2 > i1
src = src[:i1] + NEW_BODY + src[i2 + 3:]

io.open(dst_path, 'w', encoding='utf-8', newline='\n').write(src)
print('written:', dst_path)
