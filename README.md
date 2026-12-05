# Campus Network Launcher（本地迭代版 v2.0.3）

校园网自动登录工具（锐捷 ePortal 认证协议）：可视化界面 + 系统托盘 + 守护模式（掉线自动重连）
+ 登录失败自动修复 DNS/IP + 开机自启。基于
[Redlnn/Ruijie-ePorta-Tool](https://github.com/Redlnn/Ruijie-ePorta-Tool) v1.6 的**本地迭代分支**，
上游作者已毕业并停止维护；原有的 v3 配置文件**无需任何修改**即可继续使用。

| 项目 | 说明 |
| --- | --- |
| 最新版本 | v2.0.3（2026-12-05） |
| 支持系统 | Windows 10 / 11（64 位） |
| 运行方式 | 免安装单文件 EXE；也可用 Python 3.9+ 从源码运行 |
| 依赖 | PyYAML、pystray、Pillow（无可编译依赖） |
| 许可 | [AGPL-3.0](LICENSE) |
| 测试 | 241 项离线单元测试 + 端到端自检脚本 |

**本版（v2.0.3）要点**

- **新增：初次运行抓认证页地址更可靠。** 候选探测地址扩到 bilibili、baidu 等国内站点；能处理“网关返回 200 认证页 / JS 跳转 / 需要跟随重定向”的情况，并从认证页补全 `wlanuserip`、`mac`；主界面「认证服务器」右侧新增「刷新」按钮。
- **新增：只在指定 Wi-Fi 上自动登录。** 主界面右上角「自动登录网络」下拉框，选中即记住；连上该网络才认证，完全没连 Wi-Fi 时（目标已保存且在附近）会主动连接；正用着别的 Wi-Fi 时只等待、不抢占。
- **新增：登录失败自动修复本机 IP / DNS。** 校园网 DNS 屏蔽外网站点后，把 DNS 改成公共 DNS 又会让认证页打不开；现在登录失败时程序自动把本机 IP 与 DNS 改为自动获取，认证成功后写回 `223.5.5.5`（主）/ `1.1.1.1`（备）。主界面勾选框「DNS自动修复」，**默认关闭**，需要时手动勾选。
- **修复：首次配置后不再派生新进程。** 打包版此前重启会复用旧的 `_MEI` 临时目录，导致 `base_library.zip` 缺失、TLS 请求全部失败；现在改为在当前进程内重新加载配置。
- **修复：未取得认证地址时不再向模板地址 `127.0.0.1` 发送断网请求**，账号未填写时不启动守护，已联网时保留现有连接。
- **修复：手动登录 / 断网与守护不再并发执行**，手动断网不会被守护立即抵消；中文网卡名不再因 PowerShell GBK 输出而乱码。

完整变更见 [CHANGELOG.md](CHANGELOG.md)。

<h4>权责声明（沿用上游）</h4>

- 本程序仅供研究学习之用，无意对锐捷的认证机制做任何抵触性行为
- 本程序不可用于任何商业和不良用途，否则责任自负
- 本程序不保证在任何环境下能够通过，也不保证按时改进，编写及维护纯属个人爱好
- 本程序不保证经过严格测试对机器无害，由于未知的使用环境或不当的使用对机器造成的损害，责任由使用者全部承担

## 界面预览

运行后是一个原生 Windows 窗口（tkinter）：

- **顶部状态卡片**：彩色圆点 + 大字状态（已联网 / 未联网 / 未知），下面一行显示最近一次事件；
- **信息区**：认证服务器、账号、守护模式运行时长、当前探测地址；
- **按钮区**：立即登录、立即断网、刷新状态、开始/停止守护、开机自启（勾选框）、屏蔽开机弹窗（勾选框）、DNS自动修复（勾选框，默认不勾）、公共DNS / 运营商DNS（单选，实时显示并可强制切换）、打开日志、打开配置文件；
- **认证服务器行**：地址右侧有「刷新」按钮，可随时重新探测认证地址并写回配置；
- **右上角**：「自动登录网络」下拉框，选定一个 Wi-Fi 后只在该网络自动登录（见下文）；
- **运行日志**：带时间戳的滚动日志，按成功（绿）/ 失败（红）/ 警告（黄）着色；
- **底部**：当前日志文件路径。

关闭窗口不会退出程序，而是**最小化到系统托盘**；托盘图标右下角的圆点颜色表示联网状态
（绿=已联网、红=未联网、灰=未知），右键菜单可完成上面几乎所有操作，
左键单击则重新打开主界面。

> 「打开日志」「配置文件」按钮会优先调用系统默认程序；若该文件类型在本机没有关联程序
> （`.yml` 很常见），会自动改用记事本打开，再不行则在资源管理器中定位该文件，
> 并在日志区显示实际使用了哪种方式——不会出现"点了没反应"。

## 相比上游 v1.6 的变化

| 能力 | 上游 v1.6 | 本迭代版 v2.0 |
| --- | --- | --- |
| 可视化界面 | 无（仅弹窗） | **主窗口 + 系统托盘**，状态与日志可视 |
| 运行方式 | 执行一次后退出 | 界面常驻 / `--watch` 托盘后台 / `--once` 兼容旧行为 |
| 掉线恢复 | 需人工再次运行 | 自动检测并重连，失败按指数退避（默认 5s→…→300s 上限） |
| 登录失败自修复 | 无 | 登录不上时把本机 IP/DNS 改为自动获取，认证成功后再写回公共 DNS |
| 保活 | 无 | `keepalive_interval` 定期探测，维持链路活跃 |
| 开机自启 | 手工放快捷方式到启动目录 | 界面勾选或 `--install-autostart` 一键完成 |
| 界面依赖 | tkinter（体积大且自启时会弹窗阻塞） | tkinter + pystray；守护模式不弹窗，托盘常驻 |
| 第三方依赖 | pywin32、tinyWinToast(git)、PyYAML | PyYAML、pystray、Pillow（无 git 依赖） |
| 依赖管理 | poetry，Python `>=3.9,<3.11` | 标准 `pyproject.toml` + `requirements.txt`，Python `>=3.9` |
| 出错处理 | 直接抛异常退出 | 非 JSON / HTTP 错误 / 超时均给出明确提示并记录日志 |
| 可测试性 | 无 | mock ePortal 服务器 + 241 项 pytest + 端到端自检脚本 |
| 日志 | 无 | `logs/campus-network-launcher.log`，自动轮转，日志中不含密码 |

## 快速开始

仓库只存放源码与文档，二进制看 **[Releases](https://github.com/Xiaowu-x/Campus-Network-Launcher/releases)**（最新 [v2.0.2](https://github.com/Xiaowu-x/Campus-Network-Launcher/releases/tag/v2.0.2)）：

- `Campus.Network.Launcher.v2.0.2.windows-x64.zip`（分享版）：解压到任意目录（例如 `D:\Campus Network Launcher 2`）即可使用，
  目录内是 `Campus Network Launcher.exe`、`config.yml`（模板）、`README.md`、`LICENSE`、`使用说明.txt`；
- `Campus.Network.Launcher.v2.0.2.source.zip`：与本仓库同版本的源码（AGPL-3.0 要求随分发提供）；
- 覆盖升级：先右键托盘图标退出旧实例，替换 EXE 即可，**保留自己的 `config.yml`**。
- 本机自打包产物的文件名是中文的（`…v2.0.2 分享版.zip` / `…v2.0.2 源码.zip`），内容与 Release 附件逐字节一致，只是下载附件用的是历史沿用下来的 ASCII 文件名。

### 方式一：图形界面（推荐）

把 `Campus Network Launcher.exe` 和你的 `config.yml` 放在**同一个目录**，双击运行：
界面打开并**自动开始守护**（可在界面上随时停止）。

### 方式二：托盘后台（开机自启使用的就是它）

```powershell
.\Campus Network Launcher.exe --watch --quiet      # 无窗口，仅托盘图标 + 守护
.\Campus Network Launcher.exe --install-autostart  # 装机自启（默认就是 --watch --quiet）
```

### 方式三：命令行

```powershell
.\Campus Network Launcher.exe --once        # 旧版行为：检查校园网 → 已联网询问是否断网 → 未联网则登录
.\Campus Network Launcher.exe --login       # 只登录一次
.\Campus Network Launcher.exe --logout      # 只断网一次
.\Campus Network Launcher.exe --status      # 输出状态 JSON（建议用 Console 版）
```

### 方式四：从源码运行

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe -m campus_network_launcher            # 打开界面
.\.venv\Scripts\python.exe -m campus_network_launcher --watch    # 托盘后台守护
```

## 命令行用法

```text
Campus Network Launcher.exe [选项]
```

| 选项 | 说明 |
| --- | --- |
| 无参数 | **打开图形界面并自动开始守护** |
| `--gui` | 同上（显式指定） |
| `--watch` / `-w` | 守护模式：默认最小化到托盘常驻 |
| `--once` | 旧版单次流程：判断校园网 → 已联网询问是否断网 → 未联网则登录 |
| `--login` / `--logout` | 只执行一次登录 / 断网（无界面） |
| `--status` | 输出状态 JSON（无界面，Console 版可见） |
| `--install-autostart` / `--remove-autostart` | 安装 / 卸载开机自启 |
| `--no-watch` | 打开界面但不自动开始守护 |
| `--no-tray` | 不创建托盘图标（`--watch` 时为纯后台运行） |
| `--yes` / `--no` | 已联网时直接选择断网 / 不断网，不弹窗 |
| `--quiet` | 不发送系统通知，只写日志 |
| `--no-toast` / `--dialog` | 关闭 Windows 通知 / 额外弹出消息框 |
| `--config PATH` | 指定配置文件（也可用环境变量 `RUJIE_EPORTA_CONFIG`） |
| `--log-file PATH` | 指定日志文件 |
| `--verbose` / `-v` | 输出调试日志 |
| `--allow-multiple` | 允许同时运行多个实例（默认单实例） |
| `--iterations N` | 守护模式最多循环 N 次后退出（调试用） |
| `--version` | 显示版本 |

> 程序默认单实例运行。若已有实例（例如开机自启的托盘守护）在运行，
> 再次双击会提示「程序已在运行」，此时请**在系统托盘里打开主界面**。

## 免抓包模式（推荐）

不想抓包？把 `config.yml` 里的 `auto` 段填两行即可：

```yaml
auto:
  enabled: true
  user_id: '你的学号'
  password: '你的密码'
  service: '中国电信' # 留空则使用学校默认运营商
```

启用后 `url` / `cookie` / `login_data.queryString` / `headers.Referer` **都可以留空**。

程序会自动完成原来需要抓包才能拿到的步骤：

1. 访问探测地址时**不跟随重定向**，从网关返回的 `Location` 中取得认证页地址，以及
   `wlanuserip`、`mac`、`nasid`、`vid` 等参数；
2. 打开认证页，建立 `JSESSIONID` 会话；
3. 调用 `InterFace.do?method=pageInfo` 取得 RSA 公钥与运营商列表；
4. 按认证页 `security.js` 的算法加密密码：明文为 `密码>mac`，**反转**后做**原生 RSA**
   （无 PKCS#1 填充），输出十六进制；
5. 组装登录表单（`queryString` 为原始查询串的单次 URL 编码）并提交。

### 只在指定 Wi-Fi 上自动登录

有些时候电脑不会自动连上校园网（Wi-Fi 被系统切换、或你自己手动断开了），
而程序之前只要发现“未联网”就去认证，结果在别的网络里白白失败。

主界面**右上角**有「自动登录网络」下拉框：

- 列表来自本机**已保存的 Wi-Fi**（`netsh wlan show profiles`），选一个即可；
- 选完立即写入 `config.yml` 的 `wifi.ssid` 并生效，不用重启；
- 之后程序只在连着这个 Wi-Fi 时才认证；当前不是它时会一直等待，
  日志里写“当前网络为 X，不是目标网络 Y，暂不发起认证”；
- **只有“电脑完全没连 Wi-Fi”时才会主动去连它**：目标已保存、而且当前扫得到，才尝试连接
  （会显式指定无线接口；失败后按 60→120→300 秒退避，不会每轮都耗一次超时）；
- **连续 3 次连不上就临时降级**：先按“任意网络”处理 30 分钟并提示一次，避免一直卡在“等待连接”；
  降级期间**不会修改本机 IP/DNS**（不在目标网络时不动系统设置）；
  连回目标网络或**在右上角重新选择该网络**（即使选的同一个）会立刻恢复正常限制；
- **正连着别的 Wi-Fi 时只等待、不抢占**——不会把你手机热点、宿舍网络切走；
- 选「（任意网络）」等于关闭这个限制，恢复原来的行为。

注意：

- 只能连接**系统里保存过**的 Wi-Fi；没保存过的网络需要你先在系统里连一次（要输密码，程序不处理密码）；
- 主动连接会切换无线网络，如果你正在用另一个 Wi-Fi 上网，可能被切走；
  不想让程序切换就把 `wifi.auto_connect` 改成 `false`，那样它只会在连上目标网络后认证；
- 有线网络（插网线）时同样按这个规则判断：当前不是目标 Wi-Fi 就等待 / 不会发起认证。

### 初次运行拿不到认证地址？

初次运行时程序还不知道认证服务器，只能访问一些必定会被网关拦截的地址，让网关把请求
劫持到认证页。不同学校的网关行为不一样，程序对这些情况都有处理：

- 候选地址先试 `config.yml` 里的 `network.probes`，再用内置候选补齐：
  `connect.rom.miui.com`、`msftconnecttest.com`、`captive.apple.com`、
  `detectportal.firefox.com`，以及国内普通站点 `www.bilibili.com`、`www.baidu.com`
  （部分网关对专用探测域名直接 reset，但一定会劫持用户自己访问的网站）；
- 网关返回 **302 + Location** → 直接用该地址；
- 网关返回 **200 的认证页**（meta refresh / JS 跳转 / iframe）→ 从页面里提取地址；
  提不到就跟随重定向，用最终落点当认证页；
- 网关返回 **204 或正常网页内容** → 说明已放行（已联网），不需要认证；
- 认证页 URL 上没有 `wlanuserip` / `mac` 时，打开认证页后从页面 HTML 里再找一次；
- 认证页是 HTTPS 自签证书时，会自动降级重试一次（仅对本校认证页，会写一条警告）。

如果还是拿不到，可以：

1. 确认当时处于**未认证**状态（已联网时网关不会返回认证页）；
2. 点主界面「认证服务器」右侧的「**刷新**」按钮：它会重新探测并把服务器、
   `Referer`、`queryString` 写回 `config.yml`（原文件自动备份）；
3. 仍不行就在 `config.yml` 的 `network.probes` 里加上一个你确认会被网关拦截的地址
   （例如 `http://www.qq.com/`），再点「刷新」。

> 单个候选超时上限 4 秒、整轮探测有总预算（默认约 8 秒），不会因为某个域名不通而卡很久。


> ⚠️ `auto.password` 是**明文**保存的，请勿把填好密码的 `config.yml` 发给别人。
> 想确认生效情况，可看界面日志或运行 `--status`，日志里会打印实际使用的服务器与运营商。

### 自动配置：把参数固化到配置文件（`--auto-setup`）

想让探测到的参数落到 `config.yml` 里（便于查看、备份，或发给自己另一台电脑），可以执行：

```powershell
Campus Network Launcher.exe --auto-setup
```

也可以在界面上点「**自动获取参数**」按钮。它会访问学校认证页，把认证服务器、cookie、
**加密后的密码密文**、`queryString`、`Referer` 写入配置文件（原文件自动备份为
`config.yml.bak-<时间>`）。写入内容等价于一次抓包结果，所以**即使把 `auto.enabled` 关掉，
`--login` 也能直接登录**。

> 首次运行时，若 `auto.enabled: true` 且还没有抓包参数，程序会自动完成这一步。
> 这些参数与本机 IP/MAC 绑定，换网络环境后重新执行一次即可。


### 屏蔽 Windows 开机认证弹窗

Windows 的 NCSI 组件在检测到"需要登录"时，会自动弹出认证页浏览器。主界面勾选「屏蔽开机弹窗」即可关闭：

- 需要管理员权限（会弹 UAC，点"是"）；
- 重启电脑后生效，随时可以取消勾选恢复；
- 副作用：Windows 任务栏可能显示"无 Internet"（网络实际可用）。

### 登录失败自动修复 IP / DNS（校园网 DNS 屏蔽外网站点）

学校 DNS 常会屏蔽 GitHub 之类的站点，于是很多人把本机 DNS 手动改成公共 DNS
（223.5.5.5 / 1.1.1.1）。麻烦在于：认证门户往往只能由网关劫持或校内 DNS 解析出来，
改成公共 DNS 后 **认证页打不开，自动登录必然失败**。

打开本功能后（**默认关闭**，需在主界面勾选「DNS自动修复」），只要出现下面任一情况，程序都会把本机 IP/DNS 切成自动获取：

- 登录认证失败；
- **连不上认证服务器**（守护巡检时）；
- 点「刷新」探测不到认证页地址；
- 自动获取认证参数失败。

切换后会等网络稳定（能连上认证服务器或已联网，最多 30 秒）；**稳定后仍保持自动获取**，等认证成功、或巡检确认已联网之后再写回公共 DNS——否则刚修好又会被公共 DNS 打回原样。没稳定就保持自动，方便下次打开认证页。同一进程内两次修复至少间隔 10 分钟，避免反复弹 UAC；只在本校 Wi-Fi（界面右上角选的那个）下才会修改系统网络设置。

1. 把承载默认路由的网卡 **IP 与 DNS 都改为自动获取**（DHCP）；
2. 等 DHCP 重新下发校内 DNS（`ipfix.wait_after_reset` 秒）后**再登录一次**；
3. 认证成功后把 DNS 写回 `ipfix.backup_dns` 里的地址（默认 223.5.5.5 主、1.1.1.1 备）。

要点：

- **需要管理员权限**：会弹一次 UAC，点"是"即可；拒绝授权时本轮不再改动系统设置，
  日志里会写明原因；
- 同一条掉线链路里只改一次系统设置，避免反复弹窗；登录成功后重置，下次掉线还能再修；
- 结果以**读回的实际配置**为准（`Get-NetIPInterface` / `Get-DnsClientServerAddress`），
  不是"命令没报错就算成功"；
- 网卡默认自动识别（承载默认路由的那块）；识别不对时在配置里填 `ipfix.interface`（网卡名）；
- 想关掉：主界面取消勾选「DNS自动修复」（就在「屏蔽开机弹窗」右边），或把配置里 `ipfix.enabled` 设为 `false`。

> 免抓包模式（`auto.enabled: true`）下，改为自动获取后 IP 会变，
> 程序每次登录都会重新探测认证页参数，因此能直接适应新 IP；
> 抓包模式下的 `queryString` 与本机 IP 绑定，换 IP 后可能仍登录失败，
> 建议改用免抓包模式（或重新执行一次 `--auto-setup`）。

### DNS 档次单选（公共DNS / 运营商DNS）

「DNS自动修复」右边有两个单选，反映**当前实际在用**哪一种 DNS：

- **公共DNS**：本机 DNS 就是配置里的 `ipfix.backup_dns`（默认 `223.5.5.5` / `1.1.1.1`）；
- **运营商DNS**：DNS 由 DHCP（运营商/校园网）下发；
- 两个都不选中：读不到网卡状态，或手工设了别的 DNS。

它们每 2 秒在后台读一次网卡实际配置并同步，所以后台自动切换 DNS 时选中状态会跟着变。

**也可以手动点**：即使「DNS自动修复」开着，点其中一个就会立刻强制切成对应的 DNS，
并在之后 **5 分钟**内不让自动修复插手（`DNS_SUPPRESS_SECONDS`）；5 分钟后自动修复按原规则继续判断。
手动切换同样需要管理员权限（会弹 UAC）。

### 一键执行

首次设置点「一键执行」后，程序保存配置，并在当前进程中重新加载配置，无需自动重启。
未联网时获取认证参数并尝试登录；已经联网时保留当前连接，如果尚无认证参数，则等待下次需要登录时获取。初始化结束后再启动守护。

### 密码加密

`config.yml` 里的 `auto.password` 会用 Windows DPAPI 加密保存（`dpapi:` 前缀），
只有当前 Windows 用户能解密；旧配置里的明文密码会在启动时自动迁移。
换电脑或换 Windows 用户后，程序会提示你重新输入密码。

### 刷新服务商列表

主界面「服务商」一行右侧有「刷新」按钮：

- 未认证时直接抓取认证页上的服务商列表；
- **已认证（在线）时也能刷新**——会用配置里保存的认证页地址再访问一次；
- 刷新失败不会清空当前列表，也会提示原因，下拉框仍可手动输入。

> 如果你们学校的列表里没有"教师免费/学生免费"，那说明当前网络只下发那几个选项，
> 属于正常现象，可以手动输入名称。


### 服务商选错了怎么办

认证接口有时会返回成功，但实际上不了网（服务器不报错）。这时有两种改法：

1. **直接改**：主界面「服务商」下拉框里换一个，点「应用」——立即写入配置并重试；
2. **等提示**：守护模式检测到「认证成功但随后仍不通」连续 2 次时，会在日志里提示
   可能是服务商不对；点上面的下拉框切换即可。

另外，若登录失败且返回信息明确指向服务商（如"该服务商不允许此用户"），
程序会自动弹窗确认，改完立即重试。


### 首次运行向导

第一次启动时（配置里还没有账号），程序会自动弹出设置窗口：

- **学号 / 密码**：直接填写，保存即写入 `config.yml`（原文件自动备份）；
- **服务商**：下拉选择。列表来自学校认证页；抓不到时（例如已在线）会用内置常见运营商，
  也可以直接手动输入。

保存后程序会在当前进程内立即获取认证参数并尝试登录（不再重启进程），
之后每次启动都使用配置里记录的服务商。

**服务商变了怎么办？** 如果登录失败且原因指向服务商（例如"该服务商不允许此用户"），
程序会自动弹出确认窗口，下拉改选后立即重试；同一服务商只会提示一次，不会反复打扰。


## 配置文件

> 所有配置备份（`.bak-<时间>`）都放在配置文件同目录下的 **`backups/`** 子文件夹里，
> 不再散落在程序目录里。

配置文件名固定为 `config.yml`，放在 exe（或项目根目录）旁边；
新增的 `daemon` / `network` / `notify` / `autostart` 段落**全部可选**，
缺失或删除即使用默认值，因此上游的 v3 配置文件可直接沿用。

程序首次运行若找不到配置文件，会生成一份带注释的模板。

```yaml
# ===== 与上游完全相同的部分（保持不动即可）=====
main:
  version: 3            # 不要修改
funtion:
  check_school_network: true   # 是否检查校园网环境（注意：上游拼写就是 funtion）
  disconnect_network: true     # 单次模式下已联网时是否询问断网
url:
  server: http://172.18.117.201
  login: /eportal/InterFace.do?method=login
  logout: /eportal/InterFace.do?method=logout
cookie: '...'
login_data: { userId: '...', password: '...', ... }
headers: { Referer: '...' }

# ===== 本迭代版新增（可选）=====
daemon:
  check_interval: 30        # 在线时检测间隔（秒）
  keepalive_interval: 0     # >0 时在线也会定期发保活探测
  retry_interval: 5         # 掉线后首次重连等待
  max_retry_interval: 300   # 退避上限，防止被学校封禁
  cooldown_after_failures: 0  # 连续失败 N 次后进入额外冷却（0=关闭）
  cooldown: 180
  login_timeout: 10
  probe_timeout: 3
  log_file: ''              # 留空 = 程序目录 logs/campus-network-launcher.log
  log_max_bytes: 1048576
  log_backup_count: 3
network:
  probes:                   # 联网判定探测地址，按顺序尝试
    - http://connect.rom.miui.com/generate_204
    # 映射写法可校验响应正文，避免被认证门户跳转后的假页面骗过
    - url: http://www.msftconnecttest.com/connecttest.txt
      contains: Microsoft Connect Test
  timeout: 3
notify:
  toast: true               # Windows 通知中心
  dialog: false             # 是否弹消息框（守护模式建议 false）
  quiet: false              # 只通知错误
system:
  suppress_portal_popup: false  # 屏蔽开机认证弹窗（需管理员，重启生效）
ipfix:                      # 登录失败时自动修复本机 IP / DNS（需管理员授权）
  enabled: false            # 默认关闭；勾选界面「DNS自动修复」即开启
  interface: auto           # auto = 自动识别承载默认路由的网卡；也可填网卡名（如 "以太网"）
  backup_dns: [223.5.5.5, 1.1.1.1]  # 认证成功后写回的 DNS：第一个为主，其余备用
  wait_after_reset: 6       # 改成自动获取后等几秒再重试登录
wifi:                       # 只在指定 Wi-Fi 上自动登录（主界面右上角下拉框可改）
  ssid: ''                  # 目标 Wi-Fi 名称；留空 = 不限制
  auto_connect: true        # 目标已保存但当前未连时，尝试主动连接它
autostart:
  method: startup           # startup = 启动目录快捷方式；registry = 注册表 Run 项
  args: --watch --quiet     # 自启时附加参数
```

> ⚠️ `config.yml` 内含账号凭据（学号、加密后的密码密文、会话 cookie），请勿上传网盘或分享截图。

## 开机自启

```powershell
.\Campus Network Launcher.exe --install-autostart     # 安装（默认写入启动目录快捷方式）
.\Campus Network Launcher.exe --remove-autostart      # 卸载
```

也可以在界面里直接勾选/取消「开机自启」。

- 只影响当前用户，**不需要管理员权限**；
- 想改用注册表方式：在配置中设置 `autostart.method: registry`；
- 想调整自启参数（如加上 `--yes`）：修改 `autostart.args`。

## 构建

需要 Python 3.9+（推荐 3.12）与 PowerShell：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

脚本会自动：创建 `.venv` → 安装依赖 → 运行测试 → 用 PyInstaller 打包，
产物在 `dist\` 目录（`Campus Network Launcher.exe` 与 `Campus Network Launcher Console.exe`）。

常用参数：`-Clean`（先清理）、`-SkipTests`、`-SkipInstall`。也可以直接双击 `build.bat`。

## 测试

所有测试都是**离线**的：`tests/mock_eportal.py` 会启动一个本地模拟 ePortal 服务器
（同时提供 `generate_204` 探测端点），验证登录/断网、探测判定、重连状态机与界面逻辑。

```powershell
# 单元测试（配置 / 认证 / 探测 / 重连 / 界面控制器 / 托盘 / 界面冒烟）
.\.venv\Scripts\python.exe -m pytest -q

# 端到端自检（真实 CLI 对接本地模拟服务器，含掉线自动重连场景）
.\.venv\Scripts\python.exe tools\e2e_check.py

# 也可以直接验证打包产物（需用 Console 版才能看到 --status 输出）
.\.venv\Scripts\python.exe tools\e2e_check.py --exe .\dist\Campus Network Launcher Console.exe
```

## 已知问题

- 少数受限环境（例如带应用白名单的终端管控软件）下，PyInstaller 单文件程序解包临时目录会失败，
  报 `Could not create temporary directory!`。此时可在 `Windows-Ruijie.spec` 中把
  `runtime_tmpdir=None` 改为一个可写目录，或
  `pyinstaller --runtime-tmpdir "D:\some\writable\dir" Windows-Ruijie.spec` 重新打包。
- 无桌面会话（例如以服务身份运行计划任务）时无法创建窗口，程序会自动回退为命令行模式。

## 局限性

- 学校登录接口若要求图形验证码（`validcode`），本程序无法完成认证；
- 抓包参数（`cookie`、`login_data`、`headers`）仍需按各自学校填写，参数写错可能被临时禁止登录；
- 开机自启与系统托盘、Toast 通知均为 Windows 实现；
- 请遵守学校网络使用规定，本工具仅用于减少手动重复登录的操作成本。

## 反馈与问题

遇到 bug、你学校的认证页不兼容、或者想提需求，欢迎到 **[Issues](https://github.com/Xiaowu-x/Campus-Network-Launcher/issues)** 提交。
提交时如果附上这些信息会更容易定位：

- `logs\campus-network-launcher.log` 里出问题那几行（日志里**不含密码**）；
- Windows 版本、无线还是有线、是否需要网页认证；
- 如果是认证地址抓不到：`netsh wlan show interfaces` 与认证页的地址（可以打码）。

## 许可

沿用上游 [AGPL-3.0](LICENSE)。上游版权归 Red_lnn 所有，本迭代版同样以 AGPL-3.0 发布。
