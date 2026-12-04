# 交接文档 · Campus Network Launcher（锐捷 ePortal 校园网自动登录工具）

> 给接手 Agent（QY Work）的简报。**先读这份**，需要细节再读会话导出。
> 本文件已脱敏，不包含账号、密码、token、服务器地址。
>
> **迁移注记（2026-12-04）**：仓库已整体迁至 `D:\Xiaowu\Documents\.qywork\项目开发-校园网登录自动化`
> （工作区根即项目根），下文出现的旧路径仅作历史记录。目录结构与命令见 [WORKSPACE.md](WORKSPACE.md)。

## 1. 项目定位

| 项 | 值 |
| --- | --- |
| 仓库路径 | `D:\Xiaowu\Documents\dsh\Ruijie-ePorta-Tool`（git 仓库，分支 `main`，工作区干净） |
| 当前版本 | **v2.0.1** |
| 产品名 | **Campus Network Launcher**（窗口标题含 `- by:Xiaowu`） |
| 上游 | [Redlnn/Ruijie-ePorta-Tool](https://github.com/Redlnn/Ruijie-ePorta-Tool) v1.6（AGPL-3.0） |
| 本地部署目录 | `D:\Ruijie_ePorta_Tool\现作者\Campus Network Launcher v2.0.1\`（托盘守护运行中） |
| 用户配置 | 同目录 `config.yml`（**含账号信息，勿提交/外传**；密码已用 Windows DPAPI 加密为 `dpapi:` 前缀） |
| GitHub | https://github.com/Xiaowu-x/Campus-Network-Launcher（公开；Release v2.0.1 含 Windows 包 + 源码包；账号 2026-12-04 由 `icecream0245` 改名而来，仓库旧地址 301 跳转到新地址，个人主页旧地址已失效） |
| 测试 | `200 passed`（`.venv\Scripts\python.exe -m pytest -q`） |

## 2. 代码地图（`campus_network_launcher/`）

| 文件 | 职责 | 平台依赖 |
| --- | --- | --- |
| `portal.py` | **核心协议**：探测网关 302 → 认证页 → pageInfo → 原生 RSA 加密密码 → 登录表单；含 `setup_config`（抓参）、`fetch_service_options`（服务商列表，支持在线） | 纯 stdlib |
| `network.py` | 连通性探测（204/text 探测） | 纯 stdlib |
| `eportal.py` | 抓包模式客户端（账号密码密文登录） | 纯 stdlib |
| `config.py` | 配置加载/校验/写回；`auto` 段；DPAPI 密码加解密；`update_auto_fields` 行级写回 | 依赖 `winutil`(DPAPI) |
| `daemon.py` | 守护循环、断线重连、保活；事件：`login_ok/fail`、`service_rejected`、`service_suspected` | 1 处 `winutil.ask_yes_no` |
| `notify.py` | 系统通知（Toast/消息框） | Windows |
| `winutil.py` | DPAPI、NCSI 开关、单实例锁、消息框、打开文件 | Windows |
| `autostart.py` | 开机自启（启动目录快捷方式 / 注册表 Run） | Windows |
| `cli.py` | 命令行入口（`--gui/--watch/--once/--login/--logout/--status/--auto-setup/--bootstrap` 等） | — |
| `gui/app.py` | tkinter 主窗口（状态、服务商切换/刷新、屏蔽弹窗开关、日志） | tkinter |
| `gui/controller.py` | 控制器：后台任务、事件转发、`bootstrap_first_run`（一键执行）、`apply_service` | — |
| `gui/dialogs.py` | 首次设置向导（按钮「一键执行」）、服务商确认弹窗 | tkinter |
| `gui/tray.py` | pystray 托盘 | pystray |
| `Windows-Ruijie.spec` | PyInstaller 打包（双目标：GUI + Console） | — |

## 3. 已实现功能（本地迭代 v1.7 → v2.0.1）

- 免抓包登录：只需学号+密码，自动发现 `wlanuserip/mac/公钥/queryString`
- 守护模式：掉线自动重连（退避上限 300s）、可选保活
- 开机自启（启动目录快捷方式 / 注册表）
- 可视化界面 + 系统托盘 + 实时日志
- 首次运行向导：填学号/密码、选服务商；**「一键执行」= 保存后自动重启，新进程自动判断在线状态→取参→写配置→登录**
- 服务商：主界面下拉可切换/刷新（**在线也能刷新**，显示名优先）
- 服务商失败处理：服务器明确报"服务商不允许"→弹窗确认；"认证成功但网不通"连续 2 次→日志提示
- 密码加密：`auto.password` 用 Windows DPAPI（`dpapi:` 前缀），旧明文启动自动迁移
- 屏蔽 Windows 开机认证弹窗：主界面复选框 → 改 `HKLM\...\NlaSvc\Parameters\Internet\EnableActiveProbing=0`（需 UAC，重启生效，副作用：任务栏可能显示无 Internet）
- 分享包 + 隐私扫描（12 类特征串）；GitHub Release 发布

## 4. 待办 / 未决

1. **Android 版**（用户想做，已完成可行性评估，等待 6 个决策项）：
   - 手机型号/安卓版本、是否有真机、技术选型（Chaquopy / Kotlin / Flutter）、分发方式、能否接受"屏蔽弹窗"做不到、先做 P0 还是 P1
   - 结论：协议核心 776 行纯 Python 可复用；界面/守护/权限/保活需重写；详见上一轮评估
2. `is_service_error` 的关键词可能需按实际错误文案补充
3. 配置热重载未做（当前靠重启；一键执行已绕开）
4. 旧的明文备份/旧版本目录建议用户自行清理（`v1.8.1/v1.11.0/v1.12.0/v2.0.0` 与 `config.yml.bak-*`）

## 5. 常用命令

```powershell
cd D:\Xiaowu\Documents\dsh\Ruijie-ePorta-Tool

# 测试
.venv\Scripts\python.exe -m pytest -q

# 构建 exe（产物在 dist\，名字带空格：Campus Network Launcher.exe）
.venv\Scripts\python.exe -m PyInstaller --noconfirm --clean Windows-Ruijie.spec

# 源码运行界面（调试用，不干扰已部署的守护）
.venv\Scripts\python.exe -m campus_network_launcher --gui --no-watch --allow-multiple

# 部署：停进程 → 复制 exe/config.yml → 启动
#   Start-Process "<目录>\Campus Network Launcher.exe" -ArgumentList @('--watch','--quiet') -WorkingDirectory "<目录>"

# 发布：git push origin main；Release 用 GitHub API（可复用系统 git 凭据）
```

## 6. 关键约定与坑

- **exe 名带空格**：命令行调用一律加引号。
- **单实例锁**：`--allow-multiple` 可绕过；`--bootstrap`（内部参数）也跳过锁，用于"保存后重启"。
- **配置只在启动时读取**：改配置后必须重启（这是「一键执行」要重启的原因）。
- **DPAPI 绑定 Windows 用户**：换用户/电脑解不开，程序会清空密码并要求重填。
- **NCSI 副作用**：屏蔽后任务栏可能显示"无 Internet"，网络实际可用；可随时取消勾选恢复。
- **AGPL-3.0**：分发二进制必须附源码（README/License 已处理，分享包含源码包）。
- **隐私**：`config.yml`、`logs/`、`ui-preview*.png`、`backups/`、`dbg-*/` 已在 `.gitignore`；分享包发布前必须跑隐私扫描。
- **会话原文含敏感信息**：之前某次工具输出里出现过用户密码明文，**导出的会话 Markdown 不要直接外传**，交接请以本文件为准。

## 7. 用户偏好

- 中文交流；务实，要求**真实环境验证**（曾要求"在线测试"而不是只跑单测）
- 署名固定为 `by:Xiaowu`（窗口标题 + 主界面右下角）
- 喜欢"一键化"体验（向导一键执行、服务商可切换/刷新）
- 对隐私敏感（要求分享包脱敏、密码加密、清理明文备份）

## 8. 交接记录

- 交接原因：用户希望 QY Work 接手后续（Android 版等）
- 交接材料：**本文件（首选）** + 会话「复制为 Markdown」（仅供追溯，注意脱敏）
- 交接时的状态：v2.0.1 已部署运行、git 干净、GitHub Release 已发布
