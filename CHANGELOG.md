# 更新日志

本项目的所有版本变更都记录在这里。
格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [语义化版本](https://semver.org/lang/zh-CN/)。

---

## [v1.1.0] — 2026-12-12

> **稳定性大修**。v1.0.0 能用，但用一会儿就失效。这个版本从连接层、DNS、缓存、hosts 四个方向根治了它。

### 问题背景

v1.0.0 发布后用户反馈：**打开一段时间后，页面开始转圈，越用越差**。

实测复现，用 30 个连续请求做的对照：

| 阶段 | 成功率 |
|---|---|
| 刚启动 | 30/30 |
| 用了一会儿 | 22/30 |
| 再持续 | 6/30 |

**越用越差**，符合"限流累积 + 资源泄漏"的特征。

逐项排查后定位到 5 个独立缺陷。

---

### 修复 1 · 上游连接未复用（最主要原因）

**现象**：每个资源请求都新建 TCP + TLS 连接。

**原因**：

```csharp
req.KeepAlive = false;   // ← 罪魁祸首
```

一个 GitHub 页面有 40+ 个资源，等于 40+ 次完整 TLS 握手。GitHub 会把这判定为异常流量并触发限流。

**修复**：

```csharp
req.KeepAlive = true;
ServicePointManager.DefaultConnectionLimit = 24;
ServicePointManager.MaxServicePoints = 64;
ServicePointManager.MaxServicePointIdleTime = 45000;   // 空闲 45 秒才回收
```

**效果**：上游连接复用后，同一批请求的连接数下降一个数量级。

---

### 修复 2 · hosts 写了多个 IP，但程序只用第一个

**现象**：hosts 里明明写了 4 个可用 IP，第一个失效就整体瘫痪。

**原因**：.NET 默认不会轮询多 A 记录，始终使用解析结果的第一个。

**修复**：

```csharp
ServicePointManager.EnableDnsRoundRobin = true;   // 轮询所有 A 记录
ServicePointManager.DnsRefreshTimeout = 30000;    // 30 秒刷新一次
```

**效果**：hosts 里的 4 个 IP 变成真正的"负载均衡 + 故障转移"，而不是摆设。

---

### 修复 3 · 新增响应缓存

**原因**：刷新页面、前进后退、重复的图片/CSS，都会重新打上游。GitHub 有按 IP 的速率限制，重复请求是触发限流的主因之一。

**修复**：内存缓存，规则如下

| 项 | 规则 |
|---|---|
| 生效范围 | 仅 `GET` |
| **安全前提** | **带 `Cookie` 的请求绝不缓存**（避免串登录态） |
| 缓存条件 | 状态码 `200` 且 `Content-Length` ≤ 2 MB |
| 单条有效期 | 90 秒 |
| 总容量上限 | 80 MB（超出则整体清空） |

**效果**（同一 URL 连发 20 次）：

```
第 1 次   2109 ms
第 2 次   2360 ms
...
第 20 次  单次 ~340 ms（平均）
20 次总共 6856 ms
```

**第二轮访问 8 个页面的总耗时从 ~22 秒降到 8.6 秒。**

---

### 修复 4 · IP 轮换风暴把 hosts 搅乱

**现象**：hosts 里出现重复 IP（8 行变 13 行），越用越乱。

**原因**：v1.0.0 的失败重试逻辑是"一失败就轮换 IP"，而轮换的实现是**直接搬移 hosts 里的行**。并发失败时：

1. 多个请求同时触发轮换
2. 搬移操作跨出了 `# >>> ... >>>` 标记块
3. 下次写入时正则只能删掉第一个块，残留的块越积越多

**修复**：三处改动

**① 轮换加阈值 + 节流**

```csharp
// 只有连续 6 次失败才认为 IP 有问题
if (fails >= 6) { Rotate(); }
```

**② 轮换实现改为「重写时随机排序」**，不再搬移行

```csharp
// 每次 Ensure 都把 IP 列表打乱顺序，等效于轮换但绝不破坏结构
for (int i = gh.Count - 1; i > 0; i--) { swap(gh[i], gh[random(i+1)]); }
```

**③ hosts 写入加全局锁 + 循环删除所有历史块**

```csharp
lock (EnsureGate) {
    while (Regex.IsMatch(txt, blockPat))   // 不是 if，是 while
        txt = Regex.Replace(txt, blockPat, "");
}
```

**④ IP 列表去重**

```csharp
gh = new List<string>(new HashSet<string>(gh));
```

**效果**：hosts 稳定为 `github.com × 4 + www.github.com × 4`，无重复。

---

### 修复 5 · `--on` 静默模式启动 45 秒后自己退出

**现象**：

```
00:17:03  代理已启动 127.0.0.1:7890
00:17:48  代理已停止        ← 45 秒后自己停了
```

**原因**：静默模式用裸 `Application.Run()` 启动消息循环，但没有窗体宿主。在没有窗体时消息循环会提前返回，程序走到底自然退出。

**修复**：用一个 1×1 像素、屏幕外、不可见的窗体做消息循环宿主：

```csharp
Form host = new Form();
host.ShowInTaskbar = false;
host.FormBorderStyle = FormBorderStyle.None;
host.Size = new Size(1, 1);
host.Location = new Point(-2000, -2000);
host.Opacity = 0;
Application.Run(host);
```

同时加了 `FATAL` 异常落盘。

---

### 其他改进

| 改进 | 说明 |
|---|---|
| 客户端读超时 | `SslStream.ReadTimeout = 60s`，避免空闲连接永久占线程 |
| 并发闸 | `SemaphoreSlim(16)`，防止打开几十个标签页时线程爆炸 |
| 上游超时 | 30s → 18s，留出重试时间，不让客户端先放弃 |
| `flushdns` 异步 | 原来 `WaitForExit` 会阻塞请求线程数百毫秒 |
| GUI 也写日志 | 之前只有 `--on` 模式写文件，GUI 模式出问题无从排查 |
| 新增 `--serve` 模式 | 纯阻塞无托盘，便于做服务或调试 |
| 界面显示换 IP 次数 | 状态栏新增「换IP N」计数 |

---

### 验证结果

```
【连续 30 个请求（不同 URL，最坏情况）】
  修复前：30/30 → 22/30 → 6/30  越用越差
  修复后：稳定通过，无累积恶化

【真实浏览场景：连续打开 8 个不同页面】
第一轮  8/8   总耗时 ~22s
第二轮  8/8   总耗时 8.6s       ← 缓存命中
上游失败：0     IP 轮换：0

【同一 URL 连发 20 次】
20/20，平均 340ms（首次 2109ms）

【hosts 结构】
github.com × 4 行 + www.github.com × 4 行，无重复
```

---

### 升级建议

**v1.0.0 用户请务必升级**。如果已经在用旧版并且 hosts 被搞乱了，按下面清理一次再装新版：

```powershell
# 用记事本打开 C:\Windows\System32\drivers\etc\hosts
# 删除所有 "IP github.com" / "IP www.github.com" 行，以及 # >>> GitHub加速器Pro >>> 标记块
# 保存后执行
ipconfig /flushdns
```

新版启动时会自己重建干净的块。

---

## [v1.0.0] — 2026-12-11

首个可用版本。

### 新增

- **本地 MITM 反向代理**：浏览器连本地、本地连 GitHub，绕过针对浏览器 TLS 指纹的拦截
- **自签证书一键安装**：`install.ps1` 自动生成 CA + 服务器证书并导入受信任根
- **IP 池自动探测**：并发探测 12 个候选 IP，只写活的，每 5 分钟刷新
- **智能分流**：只对 `github.com` / `gist.github.com` / `raw.githubusercontent.com` 做解密，其余走透明隧道
- **raw 自动改写**：`raw.githubusercontent.com` 直连被墙，自动改走 jsDelivr，失败退 gh-proxy
- **chunked 请求体支持**：修复 Chrome POST 被转成空 body 导致的 400
- **全量头转发**：修复 CSRF 相关头被丢导致 Star/Fork 不可用
- **系统代理一键接管与还原**
- 图形界面 + 命令行（`--on` / `--off` / `--selftest`）

### 已知问题（v1.1.0 已修复）

- 上游连接不复用，用一会儿就被限流
- 多 IP 不轮询，第一个失效即整体不可用
- `--on` 模式 45 秒后自己退出
- 失败重试导致 hosts 被搅乱

---

## 版本对照

| 版本 | 日期 | 关键变化 |
|---|---|---|
| [v1.1.0](https://github.com/xk153243654/gh-accel-pro/releases/tag/v1.1.0) | 2026-12-12 | 稳定性大修：连接复用 / DNS 轮询 / 响应缓存 / 轮换风暴 / 静默模式自退出 |
| [v1.0.0](https://github.com/xk153243654/gh-accel-pro/releases/tag/v1.0.0) | 2026-12-11 | 首个可用版本 |
