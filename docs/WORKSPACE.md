# 工作区说明 · 项目开发-校园网登录自动化

本工作区的根目录**就是**项目根目录：

```
D:\Xiaowu\Documents\.qywork\项目开发-校园网登录自动化
```

后续的开发、测试、打包都在这里进行，不再使用 `D:\Xiaowu\Documents\dsh\Ruijie-ePorta-Tool`。

## 当前状态

| 项 | 值 |
| --- | --- |
| 产品名 | Campus Network Launcher（窗口标题含 `- by:Xiaowu`） |
| 版本 | v2.0.3（`pyproject.toml` / `version.txt` / `__init__.py` 一致） |
| 分支 | `main`，与 `origin/main` 同步 |
| 测试 | `.venv\Scripts\python.exe -m pytest -q` → `327 passed` |
| 部署目录 | `D:\Campus Network Launcher 2`（只放最新版，见下文「发布与部署约定」） |
| 交接文档 | [HANDOFF.md](HANDOFF.md)（原 `dsh\HANDOFF.md` 迁入本目录，仅在开头加了一条迁移注记，其余未改） |

## 目录结构

| 路径 | 用途 |
| --- | --- |
| `campus_network_launcher/` | 源码包：`portal.py` 认证协议核心、`network.py`、`daemon.py`、`config.py`、`cli.py`、`gui/` 等 |
| `tests/` | pytest 测试（327 条） |
| `tools/` | 开发调试脚本：`portal_probe.py`、`e2e_check.py`、`e2e_auto_setup.py`、`verify_auto.py`、`shot_gui.py`（界面截图）、`netfix_drill.py`（IP/DNS 修复实机演练） |
| `docs/` | 文档：`HANDOFF.md` 交接简报、本文件、`screenshots/` 界面预览与示例图 |
| `docs/screenshots/` | `ui-preview-*.png` 各阶段界面截图（含本机账号信息，不入库）、`example.png` 上游认证页示例 |
| `archive/` | 历史归档：`logs/` 迁移前的运行日志、`backups/` 迁移前的配置备份（含账号信息，不入库） |
| `dist/` | PyInstaller 成品与分享包：`Campus Network Launcher.exe`、`… Console.exe`、`share/`（分享包展开目录）、当版分享版与源码包 zip |
| `.venv/` | 项目虚拟环境（Python 3.12.10），整体复制而来，可直接使用 |
| `.local/` | 本机环境物料（不入库）：卡巴斯基根证书 `kaspersky-root-ca.pem`、证书导出脚本 `export_kaspersky_ca.ps1`、hosts 备份 `hosts.bak` |
| `.tmp/` | 会话临时目录，可随时清空；其中 `.tmp/python` 是工作区 Python 环境，清理时保留 |
| `main.py` | 打包入口脚本 |
| `Windows-Ruijie.spec` | PyInstaller 双目标配置（GUI + Console） |
| `version.txt` | 打包用的 Windows 版本资源（2.0.3.0） |
| `build.bat` / `build.ps1` | 打包脚本 |
| `README.md` / `CHANGELOG.md` / `LICENSE` | 说明、变更记录、AGPL-3.0 许可证 |
| `requirements.txt` / `requirements-dev.txt` / `pyproject.toml` | 依赖与项目元数据（含 pytest 配置：`testpaths=tests`、`pythonpath=.`） |

## 常用命令

```powershell
cd D:\Xiaowu\Documents\.qywork\项目开发-校园网登录自动化

# 测试
.venv\Scripts\python.exe -m pytest -q

# 装依赖（venv 里的 pip 入口脚本仍指向旧路径，统一用 python -m pip）
.venv\Scripts\python.exe -m pip install -r requirements-dev.txt

# 打包（产物在 dist\，exe 名带空格）
.venv\Scripts\python.exe -m PyInstaller --noconfirm --clean Windows-Ruijie.spec

# 源码运行界面（调试用，不干扰已部署的守护进程）
.venv\Scripts\python.exe -m campus_network_launcher --gui --no-watch --allow-multiple

# 界面截图（自动启一份演示配置的界面、截完关掉，存到 docs/screenshots/）
.venv\Scripts\python.exe tools\shot_gui.py --out docs\screenshots\ui-preview.png

# 用打包好的 exe 截图（验证产物界面）
.venv\Scripts\python.exe tools\shot_gui.py --exe "dist\Campus Network Launcher.exe" --out docs\screenshots\ui-preview-202.png

# IP/DNS 修复实机演练（会弹一次 UAC；默认只在未连接的「以太网」上动，不影响上网）
.venv\Scripts\python.exe tools\netfix_drill.py --adapter "以太网"
```

## 迁移记录（2026-12-04）

- 项目文件由 `D:\Xiaowu\Documents\dsh\Ruijie-ePorta-Tool` 整体复制到本工作区，内容逐文件核对一致。
- `.git` 随迁：从原目录复制过来，完整保留提交历史与 `origin`/`upstream` 远端配置。
- `.venv` 为整体复制，运行正常；`pyvenv.cfg` 里记录的创建命令仍是旧路径，仅作信息、不影响使用。
- 根目录散落文件已归纳：`ui-preview-*.png` 与 `example.png` → `docs/screenshots/`，`logs/`、`backups/` → `archive/`。
- 已清理可重建的临时产物：`pytest-of-Xiaowu/`、`.pytest_cache/`、`.tmp/_MEI000066f82`（PyInstaller 解包残留，约 39 MB）。
- `.gitignore` 相应更新：忽略 `docs/screenshots/ui-preview*.png` 与 `/archive/`。
- 原 `dsh\Ruijie-ePorta-Tool` 目录仍在（含 `.git`），确认本工作区可用后可自行删除，避免两份代码分叉。

## 整理记录（2026-12-05）

- 删除可重建产物：`build/`（PyInstaller 中间产物，42 MB，重新打包时生成）、`.pytest_cache/`、`campus_network_launcher/`、`gui/`、`tests/` 下的 `__pycache__/`。
- 清理 `.tmp/` 残留：`export_ca2.ps1`、`export_ca3.ps1`（重复的证书导出尝试）、`inspect_mcp.py`、`git-identity-check/`（一次性的 git 身份验证目录）、旧的会话目录 `cv_0mx8uh42t0000dandbs/`、空目录 `.trash/`。
- 本机环境物料并入 `.local/`：`hosts.bak`（hosts 改写前的备份）、`export_kaspersky_ca.ps1`（重新导出根证书用）。
- 工作区总体积由 187 MB 降到 144 MB，余下体积主要是 `dist/`（77 MB 成品与分享包）与 `.venv/`（64 MB）。
- `dist/` 未改动：其中的 exe 与 zip 是发布物，删了需重新打包。

## 发布记录

- **v2.0.3**（2026-12-05）：初次运行认证地址发现重写、认证服务器「刷新」按钮、右上角「自动登录网络」下拉框（只在指定 Wi-Fi 登录，可主动连接）；打包后部署到 `D:\Campus Network Launcher 2`，旧版 zip 已清掉，用户自己的 `config.yml` 保留未覆盖。
- **v2.0.3 Wi-Fi 连接优化**（2026-12-05）：显式接口、8 秒单次等待、60→120→300 秒退避、连续 3 次失败临时降级 30 分钟（降级期不改 IP/DNS，重选网络即恢复）；修正英文 disconnected 误判、已连接但无 SSID 视为未知；测试 327 项。
- **v2.0.3 增补**（2026-12-05）：「DNS自动修复」旁加「公共DNS / 运营商DNS」单选（实时同步实际 DNS、点击可强制切换、5 分钟进程级保护期、运营商 DNS 只改 DNS 不动 IP）；DNS 修复触发扩大到连不上认证服务器 / 刷新不到认证地址 / 取参失败，回写公共 DNS 延后到认证成功后；测试 316 项。
- **v2.0.3 重打包**（2026-12-05，版本号不变）：「DNS自动修复」默认改为关闭；所有配置备份统一写到 `<配置目录>/backups/`（`config.BACKUP_DIR_NAME`），部署目录里两个散落的旧 `.bak` 已移入 `backups/`；测试 292 项。
- **v2.0.2**（2026-12-05）：登录失败自动修复 IP/DNS；修复首次配置后重启导致的 `_MEI` 问题。已发布到 GitHub Releases（附件名为 ASCII 点分格式）。

## 发布与部署约定

- **远程仓库**：`origin` = https://github.com/Xiaowu-x/Campus-Network-Launcher（公开仓库）。
  源码与文档推 `main`，每个版本打同名 tag（如 `v2.0.2`）；二进制不入库，按本节下面的约定本机产出。
- **发布 Release**：用仓库外的便携版 gh（`.local\gh\bin\gh.exe`，不入库）执行；登录方式是浏览器设备码：
  `gh auth login --hostname github.com --git-protocol https --web`，token 存 Windows 凭据管理器，不需要交 PAT。
  创建命令（**必须带 `-R Xiaowu-x/Campus-Network-Launcher`**，否则 gh 会去 upstream 找 tag）：
  `.local\gh\bin\gh.exe release create v<版本> -R Xiaowu-x/Campus-Network-Launcher --title "..." --notes-file <说明.md> <附件...>`
- **Release 附件名必须用 ASCII 点分格式**（`Campus.Network.Launcher.v<版本>.windows-x64.zip` / `.source.zip`），
  沿用历史 v2.0.0 / v2.0.1；实测中文文件名上传会返回 `HTTP 404`。本机交付目录里的中文名 zip 与附件内容逐字节一致，上传前复制过去改名即可。
- **部署目录：`D:\Campus Network Launcher 2`**，当作正式安装路径用（无中文、无版本号的干净路径）。
- 该目录**只放最新版**：换成新版本时先清掉旧版文件，不允许新旧混放。
- 目录结构同安装目录，共 6 项：
  - `Campus Network Launcher.exe`（GUI 版，双击即用）
  - `config.yml`（**模板**，不含任何真实账号；首次运行填学号密码）
  - `LICENSE`
  - `使用说明.txt`
  - `Campus Network Launcher v<版本> 分享版.zip`（上面 4 个文件的压缩包，给别人用）
  - `Campus Network Launcher v<版本> 源码.zip`（AGPL-3.0 要求随分发，不含 `.venv`/`dist`/`logs`/`config.yml`）
- 真实 `config.yml`（含学号与密码密文）只留在本机运行目录与 `dist/`，**不进部署包、不进代码库**。
- 换版流程：改 `version.txt` / `__init__.py` / `pyproject.toml` → `.venv\Scripts\python.exe -m PyInstaller --noconfirm --clean Windows-Ruijie.spec` → 更新 `dist/share/` → 重打两个 zip → 复制到部署目录（覆盖旧文件）→ 核对 exe 的 `FileVersion` 与 `--version` 输出。

## 必须遵守的约定（摘要，细节见 HANDOFF 第 6 节）

- 配置只在启动时读取，改完配置必须重启进程。
- 单实例锁：`--allow-multiple` 绕过；内部参数 `--bootstrap` 用于「保存后重启」。
- `auto.password` 用 Windows DPAPI 加密（`dpapi:` 前缀），绑定当前 Windows 用户；换用户/换机解不开，程序会清空并要求重填。
- `config.yml`、`logs/`、`archive/`、`docs/screenshots/ui-preview*.png` 都在 `.gitignore` 里，不得提交，也不得外传。
- AGPL-3.0：分发二进制必须附源码。
- 发布分享包前必须跑隐私扫描。

## 本机环境注意事项

- **卡巴斯基会扫描 HTTPS 并替换证书**：`api.githubcopilot.com` 等站点返回的证书由 `Kaspersky Anti-Virus Personal Root Certificate` 签发。Windows 信任它，但 Node / Electron 只信内置 CA，会报 `SELF_SIGNED_CERT_IN_CHAIN`。已导出该根证书到 `.local\kaspersky-root-ca.pem`（不入库），并通过用户环境变量 `NODE_EXTRA_CA_CERTS` 指向它。**任何新装或重装的 Node 型工具（含 QyWork MCP）都需要这个环境变量，且只对新进程生效。**
- **hosts 被 `#S302` 类加速工具改写**：`github.com`、`www.github.com`、`docs.github.com`、`api.github.com`、`gist.github.com` 等 56 个域名指向 `127.0.0.1`。加速工具未运行时，这些地址一律连接被拒（浏览器打不开、`web_fetch` 报回环地址拒绝）。遇到与 GitHub 相关的连接问题，先确认加速工具是否在跑，或临时注释对应 hosts 条目。