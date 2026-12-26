# Windows 客户端更新与备用源

## 版本兼容

v2.0.5 及更早的已发布程序不会解析增量包和备用下载源。第一次装上带新更新器的版本仍需完整 ZIP；可以从可信的国内链接手动下载，退出旧版后替换 EXE 并保留 `config.yml`。新更新器从后续升级开始生效。

程序仍从 GitHub 官方 API 获取正式版版本号、附件地址、大小和 SHA-256。备用源只分发文件，不提供更新决策或摘要。若客户端完全无法访问 GitHub API，请手动核对发布页下载，勿跳过校验。

## 发布时添加增量包

1. 正式版 `Campus.Network.Launcher.v目标版本.windows-x64.zip` 始终必须保留；附件中主程序路径为 `Campus Network Launcher/Campus Network Launcher.exe`。代码签名、打包和校验完成后才生成增量包，不要再更换 EXE。
2. 取上一版实际发布的 ZIP 和本次 ZIP，运行 Python 3 标准库工具。例如从 v2.0.6 升至 v2.0.7：

   ```powershell
   python tools/make_delta.py dist/Campus.Network.Launcher.v2.0.6.windows-x64.zip dist/Campus.Network.Launcher.v2.0.7.windows-x64.zip --out dist
   ```

3. 当补丁小于完整包且已在本机验证还原 EXE 与目标 EXE 一致时，将 `Campus.Network.Launcher.v2.0.7.from-v2.0.6.windows-x64.delta` 作为同一 GitHub Release 的额外附件。需要支持多个起始版本时分别生成，不依赖补丁链。不要覆盖已发布附件。客户端缺少匹配补丁、文件摘要无效或增量不省流量时使用完整包。
4. 程序先校验附件，再校验原 EXE 和还原后 EXE 的 SHA-256、大小和版本。匹配失败时自动改用完整包；主动取消不会触发切源或回退。校验、还原均在交接目录操作，不直接修改旧文件。

## 国内备用源：Gitee 社区版

已验证的仓库为 [Xiaowu-x/Campus-Network-Launcher](https://gitee.com/Xiaowu-x/Campus-Network-Launcher/releases)。[v2.0.5 Windows x64 安装包](https://gitee.com/Xiaowu-x/Campus-Network-Launcher/releases/download/v2.0.5/Campus.Network.Launcher.v2.0.5.windows-x64.zip) 可免登录下载。旧客户端不会自动使用此地址。

2026-12-27 通过 WLAN 匿名下载 52,896,827 字节，耗时 25.06 秒，SHA-256 为 `959f5b1cc6211cbae59948f21d0fd01d1a31600827b279adfe7448d2aaaa9cf6`，与 GitHub 官方附件一致。此附件对 Range 请求返回 HTTP 200 和完整文件，不能依赖分段或断点续传。将下方格式的直链加入 GitHub v2.0.5 发布数据的本地副本后，开发版自动选中 Gitee 用时 26.89 秒；模拟 GitHub 下载失败后切换到真实 Gitee 用时 25.85 秒。两次均含下载、校验和解压，得到的 EXE 与正式包一致。此记录只适用于该附件，不代表后续版本的速度或可用性。

使用免费个人账号的公开项目发行附件，不开通付费对象存储或按量计费服务。[官方配额](https://help.gitee.com/repository/release/create)为普通项目单附件 100 MB、每仓库所有附件合计 1 GB。不要把 ZIP 提交到 Git 仓库。每次发布前核对剩余配额，不要自动删除旧版本。

链接形式为 `https://gitee.com/<用户>/<仓库>/releases/download/<标签>/<文件名>`。先验证本项目的实际附件在未登录、无 Cookie 时可返回 ZIP 文件，校验值与 GitHub 一致，再将链接加入正式发布说明。若不支持分段，客户端也可接收返回长度正确的 HTTP 200 完整响应。遇到验证码、登录页或下载限制时不要填写该链接，继续使用 GitHub。

## 启用国内备用下载

使用项目有权分发的国内 HTTPS 静态文件服务（例如已有的对象存储）。将与 GitHub 附件逐字节相同的 ZIP 和可选的 `.delta` 上传至同一目录，保持英文文件名，不允许内嵌口令、临时签名参数、登录页或跳转到网盘提取页。应支持 HTTP Range；不支持时需返回完整文件及 Content-Length。

在 GitHub Release 正文单独加一行完整包链接。以下为已验证的 v2.0.5 格式，后续发布须换成新版本实测通过的直链，标签和文件名都要对应：

```markdown
[国内备用下载](https://gitee.com/Xiaowu-x/Campus-Network-Launcher/releases/download/v2.0.5/Campus.Network.Launcher.v2.0.5.windows-x64.zip)
```

这行也方便旧版用户直接手动下载。没有可用地址时不写该行，不要使用未核实的代理。客户端只接受一个完整链接，HTTPS 默认端口、文件名必须与本版 ZIP 完全一致。补丁按同一目录对应文件名请求。

用户确认更新后，程序在两条线路上各试读最多 64 KiB，优先下载先完成有效响应的线路。试读超时为 6 秒；两条都未完成时先试 GitHub。支持分段的线路在本次下载内可从中断位置续传；线路失效或附件摘要不匹配时切换另一条线路，重新校验同一个 GitHub 摘要。即使备用源同时提供校验文件，也不会以它为准。

发布前检查两边文件长度和 SHA-256、Range 响应、备用源断开时的回退行为、用户取消，以及旧版能否正常选择完整包。不要公开个人配置、日志或带有密钥的链接。
