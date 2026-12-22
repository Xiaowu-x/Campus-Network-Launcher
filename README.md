# Campus Network Launcher v2.0.4

面向锐捷 ePortal 校园网的 Windows 自动登录工具。支持托盘守护、掉线重连、指定 Wi-Fi 自动登录和开机自启。v2.0.4 起，Windows 客户端改用 C#、.NET 10 和 WinForms。

**[下载 Windows x64 程序包](https://github.com/Xiaowu-x/Campus-Network-Launcher/releases/download/v2.0.4/Campus.Network.Launcher.v2.0.4.windows-x64.zip)** · [发布记录](https://github.com/Xiaowu-x/Campus-Network-Launcher/releases) · [更新日志](CHANGELOG.md) · [反馈问题](https://github.com/Xiaowu-x/Campus-Network-Launcher/issues)

## 首次使用

1. 在 Windows 10 / 11 x64 上，将程序包完整解压到可写位置。打开 `Campus Network Launcher` 文件夹，双击 `Campus Network Launcher.exe`。无需安装 Python 或 .NET。
2. 连接校园网，在「账号设置」中填写学号、密码，选择服务商。认证地址可留空自动获取，也可填写学校提供的完整认证页地址。首次信任服务器时，请核对网址；HTTP 连接有信息泄露风险。
3. 点击「一键执行」。日志显示「认证成功」并且「登录后联网复核通过」表示本次登录通过。若原本已联网，程序保留当前连接，不重复提交。
4. 关闭主窗口后，程序默认继续在托盘运行。要完全退出，请右键托盘图标选择「退出」。

## 从旧版升级

先退出旧程序并备份原文件夹。将新版 EXE 复制到原目录替换旧 EXE，**保留原来的 `config.yml`**。支持第 3 版配置；密码由 Windows DPAPI 保护，更换电脑或 Windows 用户后可能需要重新填写。如果更改了安装路径，请重新设置开机自启。

v2.0.4 可从主界面或托盘选择「检查更新」。发现更新时会先展示 GitHub 正式版说明，经确认后才下载。程序检查附件大小、SHA-256 和文件版本，再替换主程序。请勿重命名 EXE。

## 网络和日志

- **连接了其他网络**：可在「自动登录网络」中指定已保存的校园 Wi-Fi。使用手机 USB 共享或有线网络时，其他接口的外网连接可能影响检测结果。
- **获取不到认证参数**：在校园网未认证时点击「刷新认证地址」或「自动获取参数」。若跳转异常，可在程序目录用 PowerShell 运行 `& '.\Campus Network Launcher.exe' --diagnose-portal`，查看生成的 `portal-diagnostic.log`。该模式不提交账号；双网测试时可加 `--wifi-only`。
- **DNS 自动修复**：默认关闭。启用后可能改动网络设置并触发管理员权限提示；使用固定 IP 或专用 DNS 时请先核对配置。
- **隐私**：默认配置在 `config.yml`，日志在 `logs/`，配置备份在 `backups/`。请勿分享个人配置和备份。反馈故障时请提供 Windows 版本、网络类型及脱敏后的相关日志片段。

## 从源码构建

在 Windows x64 上安装 .NET 10 SDK，在仓库根目录执行：

```powershell
dotnet run --project winforms/Launcher.Tests -c Release
dotnet publish winforms/Launcher/Launcher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false -o dist/win-x64
```

当前客户端位于 `winforms/Launcher/`，离线回归测试位于 `winforms/Launcher.Tests/`，应用图标沿用 `campus_network_launcher/assets/wangluo.ico`。根目录的 Python 入口、PyInstaller 脚本和 Python 版本号属于保留的旧实现，不用于构建本版 Windows 客户端。[旧版使用与开发文档](https://github.com/Xiaowu-x/Campus-Network-Launcher/blob/v2.0.3/README.md)。

## 许可

本项目基于 Red_lnn 的 [Redlnn/Ruijie-ePorta-Tool](https://github.com/Redlnn/Ruijie-ePorta-Tool) v1.6，沿用 [AGPL-3.0](LICENSE)。[下载 v2.0.4 对应源码](https://github.com/Xiaowu-x/Campus-Network-Launcher/releases/download/v2.0.4/Campus.Network.Launcher.v2.0.4.source.zip)。Windows 包包含 .NET 运行时和 YamlDotNet，相关声明见包内 `THIRD-PARTY-NOTICES.txt`。
