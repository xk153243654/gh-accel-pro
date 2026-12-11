# GitHub 加速器 Pro

> 一个 **67 KB 的单文件 Windows 程序**。点一下开关，浏览器直接输入 `github.com` 就能正常访问——不用改链接、不用粘网址、不用装 VPN。

## ⬇️ 直接下载使用

**[GitHubAccelPro-v1.1.0.zip](https://github.com/xk153243654/gh-accel-pro/releases/download/v1.1.0/GitHubAccelPro-v1.1.0.zip)** · 46 KB

```
解压 → 右键 install.ps1「使用 PowerShell 运行」(管理员) → 双击 GitHubAccelPro.exe → 点「开启加速」
```

安装脚本会自动生成证书、导入受信任根、写好 hosts。**不需要装 .NET，不需要 VPN。**

> **从 v1.0.0 升级的用户注意**：旧版会把 hosts 写乱。升级前先清掉 `hosts` 里所有 `IP github.com` 行和 `# >>> GitHub加速器Pro >>>` 标记块，再装新版。详见 [CHANGELOG](CHANGELOG.md)。

每个版本的详细改动见 **[CHANGELOG.md](CHANGELOG.md)**。

---

[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-blue)]()
[![.NET](https://img.shields.io/badge/.NET%20Framework-4.x-purple)]()
[![Size](https://img.shields.io/badge/size-67%20KB-green)]()
[![Version](https://img.shields.io/badge/version-v1.1.0-orange)]()
[![Changelog](https://img.shields.io/badge/changelog-v1.1.0-blue)](CHANGELOG.md)
[![License](https://img.shields.io/badge/license-MIT-orange)]()

---

## 它解决什么问题

在国内，`github.com` 主站的访问经常中断。常见的"加速"办法都有明显缺陷：

| 方案 | 问题 |
|---|---|
| 改 hosts | IP 会失效，今天能用明天就断 |
| 镜像站（gh-proxy / ghfast） | **只转发下载路径**，访问页面返回 404 |
| 浏览器插件改链接 | 页面内的相对资源和 XHR 仍然走原域名，页面残缺 |
| 公共 CORS 代理 | 要么要 API Key，要么限流 429 |
| VPN / 机场 | 要花钱，很多还要折腾订阅 |

这个程序走的是另一条路：**在本机做一次 MITM（中间人）转发**。

```
浏览器 ──TLS(本地证书)──> 127.0.0.1:7890 ──TLS(真实连接)──> github.com
         ↑ 浏览器完全信任              ↑ 用 .NET 的 TLS 指纹出网
```

浏览器的请求在本地被解开、转发、再交回去，因此**浏览器看到的就是原汁原味的 github.com**，页面、CSS、JS、AJAX、Cookie、登录态、Star/Fork 全部照常。

---

## 为什么必须这么做（关键发现）

实测发现：**同一个 IP，不同客户端的命运完全不同。**

```powershell
# curl 直连 —— 超时
curl --resolve github.com:443:20.205.243.166 https://github.com/       →  超时 8s

# .NET SslStream 直连同一 IP —— 200 OK
SslStream.AuthenticateAsClient("github.com", ...)                      →  200 OK
```

结论：**阻断是按 TLS 指纹（ClientHello 特征）做的，不是封 IP、不是 DNS 污染。**

由此推出唯一可行路径：

1. 浏览器不能被拦 → 让它连**本地**，本地给一张它信任的证书
2. 出网那段用**能通过的指纹**（.NET 的 TLS 栈）
3. 中间那一跳由程序自己做，对浏览器透明

---

## 特性

- **系统级生效**：改系统代理，Chrome / Edge / 任何程序都走，不限于浏览器
- **只影响 GitHub**：非 `github.com` 的域名走纯 TCP 隧道透传，其他网站零影响
- **IP 自动维护**：每次开启并发探测 12 个候选 IP，只把真正能通的写进 hosts；运行期每 5 分钟自动刷新
- **一个域名多个 IP**：hosts 里写多行，坏一个自动用下一个
- **智能分流**：只有被阻断的主站域名做 MITM，静态资源 CDN 走透明隧道（更快）
- **raw 自动改写**：`raw.githubusercontent.com` 直连被墙，自动改走 jsDelivr，失败再退 gh-proxy
- **完整 HTTP 支持**：GET / POST / chunked / keep-alive / Range，保证登录态下的写操作（Star、Fork、评论）可用
- **一键还原**：关闭时还原系统代理；提供 hosts 备份和证书卸载说明
- **响应缓存**：无 Cookie 的 GET 响应缓存 90 秒，刷新/回退时大幅减少上游请求
- **连接复用与 DNS 轮询**：上游 keep-alive + 轮询 hosts 里的多个 IP，避免被限流
- **零依赖**：单文件 exe，只依赖 Windows 自带的 .NET Framework 4.x

---

## 快速开始

### 方式一：直接用编译好的 exe

1. 下载 `GitHub加速器Pro.exe` 和 `cert\` 目录（或自己生成证书，见下）
2. **右键 → 以管理员身份运行**（改 hosts、绑端口、装证书都需要）
3. 点「开启加速」，等左上角变绿
4. 浏览器打开 `github.com`

### 方式二：自己编译

需要 Windows 自带的 `csc.exe`（.NET Framework 4.x 自带，无需安装）。

```powershell
# 1. 生成证书（会导入到「受信任的根证书颁发机构」）
powershell -ExecutionPolicy Bypass -File tools\gen-cert.ps1

# 2. 编译
powershell -ExecutionPolicy Bypass -File tools\build.ps1

# 输出：build\GitHub加速器Pro.exe
```

或者手动一行：

```powershell
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /target:winexe /platform:anycpu /optimize+ /codepage:65001 `
  /win32icon:assets\app.ico `
  /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll `
  /out:build\GitHub加速器Pro.exe `
  src\ProxyCore.cs src\ProForm.cs src\ProMain.cs
```

---

## 命令行参数

| 参数 | 作用 |
|---|---|
| （无） | 启动图形界面 |
| `--on` | 静默开启，最小化到托盘（适合开机自启） |
| `--off` | 还原系统代理 |
| `--selftest` | 起临时代理，经它访问 5 个 GitHub 地址，结果写 `selftest.log` |

---

## 实测数据

测试环境：Windows 11 / 无任何 VPN / 2026-12-11

```
自检 SUMMARY ok=5/5

github.com/explore                      HTTP 200   396 KB   2.3s
github.com/torvalds/linux               HTTP 200   287 KB   1.7s
api.github.com                          HTTP 200     2.2 KB 0.4s
raw.githubusercontent.com（经 jsDelivr）  HTTP 200     6.0 KB 0.5s
codeload.github.com（仓库 zip）           HTTP 200     351 B  0.6s

Chrome 实机：仓库页文件列表、Star 数、Commit 历史、导航栏全部正常渲染
Chrome 实机：Star / 收藏 / 登录态写操作正常
```

IP 可用性抽样（同一时刻）：

| IP | 状态 |
|---|---|
| 140.82.121.3 | 200 OK |
| 140.82.113.3 | 200 OK |
| 140.82.112.3 | 200 OK |
| 20.6.7.17 | 200 OK |
| 20.205.243.166 | **超时**（半小时前还是通的） |

最后一行就是「为什么不能把 IP 写死」的最好证据。

---

## 工作原理

```
┌──────────┐   ①系统代理指向 127.0.0.1:7890
│  浏览器  │ ─────────────────────────────────────┐
└──────────┘                                      │
                                                  ▼
                                        ┌──────────────────┐
                                        │  ProxyServer     │
① CONNECT github.com:443 ──────────────>│  判断域名         │
                                        │                  │
                            ┌───────────┴───────────┐      │
                            │                       │      │
                    GitHub 主站域名          其他所有域名    │
                            │                       │      │
                            ▼                       ▼      │
                   ② MITM 解密               ③ 纯 TCP 隧道 │
                   （本地证书）              （完全透明）     │
                            │                       │      │
                            ▼                       ▼      │
                   ④ .NET 直连真实 IP        原始流量直通   │
                   （跳过指纹拦截）                        │
                            │                              │
                            ▼                              │
                    ⑤ 响应回写给浏览器                      │
└──────────────────────────────────────────────────────────┘

配套：hosts 写真实 IP（多行）、每 5 分钟重新探测
```

详细实现说明见 [docs/02-技术原理.md](docs/02-技术原理.md)。

---

## 已知限制

- **需要管理员权限**（改 hosts / 绑 127.0.0.1:443 或 7890 / 装根证书）
- **少数实时接口**（WebSocket / streaming）可能不完整
- **`gist.github.com` 国内直连被阻断**，目前未做特殊处理
- **IP 池会过期**：某天全部候选都失效时，需要更新 `ProxyCore.cs` 里的 `GithubCandidates`
- **只针对 github.com 生态**，不做通用翻墙

---

## 安全与隐私

这个程序会往你系统里写三样东西，都可以完整还原：

| 改动 | 位置 | 还原方式 |
|---|---|---|
| 根证书 | `Cert:\LocalMachine\Root` 下 `GitHub Accel Local CA` | `certmgr.msc` 删除该条目 |
| hosts 条目 | `C:\Windows\System32\drivers\etc\hosts` 标记块内 | 程序提供备份 `hosts.bak`，或手动删标记块 |
| 系统代理 | `HKCU\...\Internet Settings` | 程序「还原系统代理」按钮，或 `--off` |

**证书用途**：只在本机给 `github.com` 签一张临时证书，让浏览器接受本地转发。证书私钥**只存在于你本机**，不联网、不上传。

**本仓库不包含任何私钥**。`cert/*.pfx` 已在 `.gitignore` 中排除，请用 `tools/gen-cert.ps1` 自行生成。

---

## 踩过的坑

这个项目耗费最多的不是写代码，而是排查。14 个坑的完整记录：

**[docs/03-踩坑记录.md](docs/03-踩坑记录.md)**

摘要：

1. curl 超时但 .NET 通 → TLS 指纹识别
2. 镜像站只转发下载，页面 404
3. 整站镜像全挂
4. 公共 CORS 代理全要 Key
5. hosts 单 IP 失效
6. Chrome 不读 PAC，必须用固定代理
7. Chrome 白屏 → 静态资源要单独走隧道
8. raw 直连被墙 → 改走 jsDelivr
9. chunked 请求体没处理 → POST 变空 body → GitHub 400
10. 白名单头丢掉 CSRF → Star 点不动
11. Timer 被 GC 回收 → 日志不写
12. 多线程写日志冲突被静默吞掉
13. `Start-Process -RedirectStandardOutput` 导致 GUI 窗口不创建
14. 把 GitHub 的 2FA 公告误当成报错

---

## 目录结构

```
.
├── README.md
├── LICENSE
├── .gitignore
├── docs/
│   ├── 01-问题背景.md
│   ├── 02-技术原理.md
│   ├── 03-踩坑记录.md        ← 重点
│   ├── 04-实测数据.md
│   └── 05-故障排查.md
├── src/
│   ├── ProxyCore.cs          代理核心（MITM / 隧道 / 改写 / hosts / 系统代理）
│   ├── ProForm.cs            界面
│   └── ProMain.cs            入口 + 自检 + 静默模式
├── tools/
│   ├── gen-cert.ps1          生成根 CA 与服务器证书
│   ├── build.ps1             一键编译
│   ├── publish.ps1           发布到 GitHub（REST API，无需 git）
│   ├── upload_files.py       同上，Python 版（中文路径更稳）
│   └── mkicon.py             生成程序图标
└── assets/
    └── app.ico
```

---

## 贡献

欢迎提交 Issue 分享新的可用 IP 段，或者补充镜像源。IP 池在 `src/ProxyCore.cs` 的 `GithubCandidates` 数组里。

## License

[MIT](LICENSE)
