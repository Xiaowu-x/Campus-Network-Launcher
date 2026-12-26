# Campus Network Launcher v2.0.6

面向锐捷 ePortal 校园网的 Windows 自动登录工具。支持托盘守护、掉线重连、指定 Wi-Fi 自动登录和开机自启。v2.0.4 起，Windows 客户端改用 C#、.NET 10 和 WinForms。

**[下载 Windows x64 程序包](https://github.com/Xiaowu-x/Campus-Network-Launcher/releases/download/v2.0.6/Campus.Network.Launcher.v2.0.6.windows-x64.zip)** · [发布记录](https://github.com/Xiaowu-x/Campus-Network-Launcher/releases) · [更新日志](CHANGELOG.md) · [反馈问题](https://github.com/Xiaowu-x/Campus-Network-Launcher/issues)

## 首次使用

1. 在 Windows 10（1809 或更高版本）/ 11 x64 上，将程序包完整解压到可写位置。打开 `Campus Network Launcher` 文件夹，双击 `Campus Network Launcher.exe`。无需安装 Python 或 .NET。
2. 连接校园网，在「账号设置」中填写学号、密码，选择服务商。认证地址可留空自动获取，也可填写学校提供的完整认证页地址。首次信任服务器时，请核对网址；HTTP 连接有信息泄露风险。
3. 点击「保存并登录」。之后可以在主页点击「连接校园网」。日志显示「认证成功」并且「登录后联网复核通过」表示本次登录通过。若原本已联网，程序保留当前连接，不重复提交。
4. 关闭主窗口后，程序默认继续在托盘运行。要完全退出，请右键托盘图标选择「退出」。

## 从旧版升级

先退出旧程序并备份原文件夹。将新版 EXE 复制到原目录替换旧 EXE，**保留原来的 `config.yml`**。支持第 3 版配置；密码由 Windows DPAPI 保护，更换电脑或 Windows 用户后可能需要重新填写。如果更改了安装路径，请重新设置开机自启。

v2.0.5 及更早的客户端仍需下载完整包升级到 v2.0.6。`.delta` 是给支持增量更新的客户端使用的附件，不能直接双击或作为 EXE 使用。请勿重命名主程序。

从 v2.0.6 开始，在「设置 → 检查更新」中确认新版后，程序会优先使用对应的增量包，并在官方发布说明提供国内备用下载链接时比较线路。下载时可查看进度、速度并取消。增量还原失败时改用完整包；检查大小、SHA-256 和版本通过后才替换程序。查找新版仍需访问 GitHub API。

## 网络和日志

- **自动登录网络**：先在 Windows 中连接并保存校园 Wi-Fi，然后在主页「自动登录网络」选择它，勾选「断线自动重连」。目前可指定一个网络。指定后，程序通过该无线网卡检测和认证，避免将 USB 共享误判为校园网已联网。若列表为空，可点击「刷新网络列表」，检查无线网卡及 Windows 的位置访问权限。
- **已经连着热点**：在「设置 → 已连其他 Wi-Fi」选择「保持当前网络」（默认）、「切换前询问」或「自动切换到指定网络」。校园 Wi-Fi 暂不可用时，守护会等待，不会反复弹窗。
- **Windows 通知**：在「设置」中启用通知并点击「测试通知」。若能看到历史记录但没有横幅，请检查系统通知权限和勿扰模式。
- **界面**：主窗口为 320 × 426 逻辑像素，可拖动标题栏移动。在「设置 → 壁纸与透明度」中选择本地 JPG、PNG 或 BMP，或恢复默认芙宁娜壁纸。图片会等比例居中裁剪，适配后的副本保存在配置旁的 `config.yml.wallpaper.png`，不会上传。面板透明度可在 5%–45% 之间调节。分享程序时请不要附带自定义壁纸或个人配置。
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

源码附件包含构建时使用的 `winforms/Launcher/Local/Furina.jpg`。若未提供该文件，构建会改用 `Assets/Breeze.jpg`。图片会嵌入主程序，无需另行安装。

## 许可

本项目基于 Red_lnn 的 [Redlnn/Ruijie-ePorta-Tool](https://github.com/Redlnn/Ruijie-ePorta-Tool) v1.6，程序代码沿用 [AGPL-3.0](LICENSE)。芙宁娜角色与《原神》相关美术素材归各自权利人所有，不随代码协议另行授权。本项目为非官方工具。[下载 v2.0.6 对应源码](https://github.com/Xiaowu-x/Campus-Network-Launcher/releases/download/v2.0.6/Campus.Network.Launcher.v2.0.6.source.zip)。Windows 包包含 .NET 运行时和 YamlDotNet，相关声明见包内 `THIRD-PARTY-NOTICES.txt`。
