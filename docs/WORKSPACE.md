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
| 版本 | v2.0.1（`pyproject.toml` / `version.txt` 一致） |
| 分支 | `main`，与 `origin/main` 同步 |
| 测试 | `.venv\Scripts\python.exe -m pytest -q` → `200 passed` |
| 交接文档 | [HANDOFF.md](HANDOFF.md)（原 `dsh\HANDOFF.md` 迁入本目录，仅在开头加了一条迁移注记，其余未改） |

## 目录结构

| 路径 | 用途 |
| --- | --- |
| `campus_network_launcher/` | 源码包：`portal.py` 认证协议核心、`network.py`、`daemon.py`、`config.py`、`cli.py`、`gui/` 等 |
| `tests/` | pytest 测试（200 条） |
| `tools/` | 开发调试脚本：`portal_probe.py`、`e2e_check.py`、`e2e_auto_setup.py`、`verify_auto.py` |
| `docs/` | 文档：`HANDOFF.md` 交接简报、本文件、`screenshots/` 界面预览与示例图 |
| `docs/screenshots/` | `ui-preview-*.png` 各阶段界面截图（含本机账号信息，不入库）、`example.png` 上游认证页示例 |
| `archive/` | 历史归档：`logs/` 迁移前的运行日志、`backups/` 迁移前的配置备份（含账号信息，不入库） |
| `build/`、`dist/` | PyInstaller 构建中间产物与成品（`Campus Network Launcher.exe`、分享版与源码包 zip）；重新构建会覆盖 |
| `.venv/` | 项目虚拟环境（Python 3.12.10），整体复制而来，可直接使用 |
| `.tmp/` | 会话临时目录，可随时清空 |
| `main.py` | 打包入口脚本 |
| `Windows-Ruijie.spec` | PyInstaller 双目标配置（GUI + Console） |
| `version.txt` | 打包用的 Windows 版本资源（2.0.1.0） |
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
```

## 迁移记录（2026-12-04）

- 项目文件由 `D:\Xiaowu\Documents\dsh\Ruijie-ePorta-Tool` 整体复制到本工作区，内容逐文件核对一致。
- `.git` 随迁：从原目录复制过来，完整保留提交历史与 `origin`/`upstream` 远端配置。
- `.venv` 为整体复制，运行正常；`pyvenv.cfg` 里记录的创建命令仍是旧路径，仅作信息、不影响使用。
- 根目录散落文件已归纳：`ui-preview-*.png` 与 `example.png` → `docs/screenshots/`，`logs/`、`backups/` → `archive/`。
- 已清理可重建的临时产物：`pytest-of-Xiaowu/`、`.pytest_cache/`、`.tmp/_MEI000066f82`（PyInstaller 解包残留，约 39 MB）。
- `.gitignore` 相应更新：忽略 `docs/screenshots/ui-preview*.png` 与 `/archive/`。
- 原 `dsh\Ruijie-ePorta-Tool` 目录仍在（含 `.git`），确认本工作区可用后可自行删除，避免两份代码分叉。

## 必须遵守的约定（摘要，细节见 HANDOFF 第 6 节）

- 配置只在启动时读取，改完配置必须重启进程。
- 单实例锁：`--allow-multiple` 绕过；内部参数 `--bootstrap` 用于「保存后重启」。
- `auto.password` 用 Windows DPAPI 加密（`dpapi:` 前缀），绑定当前 Windows 用户；换用户/换机解不开，程序会清空并要求重填。
- `config.yml`、`logs/`、`archive/`、`docs/screenshots/ui-preview*.png` 都在 `.gitignore` 里，不得提交，也不得外传。
- AGPL-3.0：分发二进制必须附源码。
- 发布分享包前必须跑隐私扫描。