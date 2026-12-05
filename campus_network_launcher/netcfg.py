#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""本机 IPv4 / DNS 配置的自动修复。

背景：不少校园网的 DNS 会屏蔽 GitHub 之类的外网站点，把本机 DNS 改成公共
DNS（223.5.5.5 等）之后，认证门户反而打不开了——认证页通常只能由网关劫持或
校内 DNS 解析出来。于是登录失败时的处理顺序是：

1. 把承载默认路由网卡的 **IP 与 DNS 都改成自动获取**（DHCP），让网关重新下发
   校内 DNS；
2. 重新登录；
3. 认证成功后把 DNS 写回公共 DNS（默认主 223.5.5.5 / 备 1.1.1.1）。

修改 IP/DNS 需要管理员权限：程序本身没提权时用 ``ShellExecuteW(runas)`` 触发
UAC；ShellExecute 拿不到子进程退出码，因此脚本会把每条 netsh 的返回码写进临时
文件，程序读回后再用 ``Get-NetIPInterface`` / ``Get-DnsClientServerAddress``
核对实际配置——两者都通过才算成功。

调用方需要遵守的约束：

* 只在 Windows 上工作，其它平台一律返回失败；
* 不要把它放在高频循环里：每次未提权调用都会弹一次 UAC；
* 网卡名来自系统，写进 PowerShell 脚本前经过 ``_safe_alias`` 过滤。
"""

from __future__ import annotations

import ctypes
import ipaddress
import json
import logging
import os
import sys
import tempfile
import time
import uuid
from dataclasses import dataclass
from typing import Any, Callable, Dict, Iterable, List, Optional, Sequence, Tuple

from . import winutil

log = logging.getLogger(__name__)

IS_WINDOWS = sys.platform.startswith('win')

# 读状态很快；执行 netsh 与等 UAC 会慢一些
READ_TIMEOUT = 20.0
EXECUTE_TIMEOUT = 90.0
REPORT_TIMEOUT = 60.0
VERIFY_TIMEOUT = 20.0
POLL_INTERVAL = 0.6

DEFAULT_DNS: List[str] = ['223.5.5.5', '1.1.1.1']

# 找「承载默认路由、且已启用」的那块网卡
DETECT_SCRIPT = (
    "$ErrorActionPreference = 'SilentlyContinue';"
    "$c = Get-NetIPConfiguration | "
    "Where-Object { $_.IPv4DefaultGateway -ne $null -and $_.NetAdapter.Status -eq 'Up' } | "
    "Select-Object -First 1;"
    "if ($c) { $c.InterfaceAlias }"
)


@dataclass(frozen=True)
class AdapterState:
    """一块网卡当前的 IPv4 配置。"""

    name: str
    dhcp: bool
    dns: Tuple[str, ...] = ()
    ipv4: Tuple[str, ...] = ()
    dns_static: bool = False

    @property
    def automatic(self) -> bool:
        """IP 由 DHCP 下发，且 DNS 不是手工填的。

        不能用「DNS 列表为空」判断：DHCP 也会下发 DNS 服务器，
        因此额外读注册表的 NameServer 值来判断 DNS 是否被手工设过。
        """

        return self.dhcp and not self.dns_static


DNS_MODE_PUBLIC = 'public'
DNS_MODE_CARRIER = 'carrier'


def describe_dns(state: Optional[AdapterState], backup_dns: Sequence[str]) -> str:
    """把网卡状态归纳成界面上的 DNS 档次。

    Returns:
        'public'（就是配置里的公共 DNS）、'carrier'（DHCP/运营商下发）、
        ''（读不到、或手工设了别的 DNS —— 界面不选中任何一项）。
    """

    if state is None:
        return ''
    servers = tuple(state.dns or ())
    wanted = tuple(backup_dns or ())
    if wanted and servers == wanted:
        return DNS_MODE_PUBLIC
    if servers and not state.dns_static:
        return DNS_MODE_CARRIER
    return ''


@dataclass
class RepairResult:
    """一次修复动作的结果。"""

    ok: bool
    message: str
    changed: bool = False


# --------------------------------------------------------------------------- #
# 小工具
# --------------------------------------------------------------------------- #
def is_admin() -> bool:
    """当前进程是否已具备管理员权限。"""

    if not IS_WINDOWS:
        return False
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception as exc:  # pragma: no cover - 极端环境
        log.debug('检测管理员权限失败：%s', exc)
        return False


def normalize_dns(values: Iterable[Any]) -> List[str]:
    """把配置里的 DNS 列表规范成合法 IPv4 地址（去重、保序）。"""

    if isinstance(values, str):
        values = [item.strip() for item in values.replace(';', ',').split(',')]
    result: List[str] = []
    for item in values or []:
        text = str(item or '').strip()
        if not text:
            continue
        try:
            parsed = ipaddress.ip_address(text)
        except ValueError:
            log.warning('忽略非法的 DNS 地址：%s', text)
            continue
        if parsed.version != 4:
            log.warning('忽略非 IPv4 的 DNS 地址：%s', text)
            continue
        canonical = str(parsed)
        if canonical not in result:
            result.append(canonical)
    return result


def _ps_literal(text: str) -> str:
    """拼成 PowerShell 单引号字符串字面量（单引号翻倍转义）。"""

    return "'%s'" % str(text).replace("'", "''")


def _safe_alias(name: str) -> bool:
    """网卡名要写进 PowerShell 双引号字符串，含特殊字符时直接拒绝。"""

    return bool(name) and not any(ch in name for ch in '"`$\r\n')


def _as_tuple(value: Any) -> Tuple[str, ...]:
    if value is None:
        return ()
    if isinstance(value, str):
        items = [value]
    elif isinstance(value, (list, tuple)):
        items = list(value)
    else:
        items = [str(value)]
    return tuple(str(item).strip() for item in items if str(item or '').strip())


def state_script(adapter: str) -> str:
    """读取网卡当前 IP/DNS 配置的 PowerShell 脚本（输出 JSON）。

    ``dns_static`` 表示 DNS 是不是手工设的：

    * ``netsh ... show dnsservers`` 里写着「通过 DHCP 配置的 DNS 服务器」时是 DHCP 下发的；
    * 注册表 ``Tcpip\\Parameters\\Interfaces\\<guid>\\NameServer`` 有值则说明手工设过。

    两者任一表明静态就按静态算——漏判静态会让「登录失败自动改自动」直接失效，
    而误判成静态只是多发一条无害的 netsh。
    """

    alias = _ps_literal(adapter)
    return (
        "$ErrorActionPreference = 'SilentlyContinue';"
        "$n = %s;"
        "$i = Get-NetIPInterface -InterfaceAlias $n -AddressFamily IPv4 | Select-Object -First 1;"
        "$dns = @(Get-DnsClientServerAddress -InterfaceAlias $n -AddressFamily IPv4 | "
        "ForEach-Object { $_.ServerAddresses } | Where-Object { $_ });"
        "$ip = @(Get-NetIPAddress -InterfaceAlias $n -AddressFamily IPv4 | ForEach-Object { $_.IPAddress });"
        "$guid = (Get-NetAdapter -Name $n).InterfaceGuid;"
        "$regDns = '';"
        "if ($guid) {"
        "  $reg = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces\\' + $guid;"
        "  $regDns = [string](Get-ItemProperty -Path $reg -Name NameServer -ErrorAction SilentlyContinue).NameServer;"
        "}"
        "$dnsInfo = ((netsh interface ipv4 show dnsservers name=\"$n\" 2>$null) -join ' ');"
        "$viaDhcp = [bool]($dnsInfo -match 'DHCP');"
        "$dnsStatic = [bool]($regDns.Trim());"
        "if (-not $dnsStatic -and $dns.Count -gt 0 -and -not $viaDhcp) { $dnsStatic = $true }"
        "@{ name = $n; dhcp = [string]$i.Dhcp; ipv4 = $ip; dns = $dns; dns_static = $dnsStatic } | "
        "ConvertTo-Json -Compress"
    ) % alias


def parse_state(output: Optional[str], adapter: str = '') -> Optional[AdapterState]:
    """解析 ``state_script`` 的 JSON 输出；解析不了返回 None。"""

    text = (output or '').strip()
    if not text:
        return None
    start = text.find('{')
    end = text.rfind('}')
    if start < 0 or end <= start:
        return None
    try:
        data = json.loads(text[start:end + 1])
    except ValueError:
        log.debug('网卡状态输出无法解析：%s', text[:200])
        return None
    if isinstance(data, list):
        data = data[0] if data else {}
    if not isinstance(data, dict):
        return None
    dhcp_raw = str(data.get('dhcp') or '').strip().lower()
    return AdapterState(
        name=str(data.get('name') or adapter),
        dhcp=dhcp_raw in ('enabled', '1', 'true'),
        dns=_as_tuple(data.get('dns')),
        ipv4=_as_tuple(data.get('ipv4')),
        dns_static=bool(data.get('dns_static')),
    )


# --------------------------------------------------------------------------- #
# 修复器
# --------------------------------------------------------------------------- #
class IPv4Repair:
    """按配置把网卡的 IP/DNS 在「自动获取」与「指定 DNS」之间切换。"""

    def __init__(
        self,
        cfg: Dict[str, Any],
        *,
        logger: Optional[logging.Logger] = None,
        runner: Optional[Callable[..., Optional[str]]] = None,
        sleeper: Optional[Callable[[float], None]] = None,
        now: Optional[Callable[[], float]] = None,
        admin: Optional[Callable[[], bool]] = None,
    ) -> None:
        ipfix = cfg.get('ipfix') or {}
        self.cfg = cfg
        self.log = logger or log
        self.enabled = bool(ipfix.get('enabled'))
        self.interface_setting = str(ipfix.get('interface') or 'auto').strip() or 'auto'
        self.backup_dns: List[str] = normalize_dns(ipfix.get('backup_dns') or DEFAULT_DNS)
        self.wait_after_reset = max(int(ipfix.get('wait_after_reset') or 0), 0)

        self._runner = runner or winutil.run_powershell
        self._sleep = sleeper or time.sleep
        self._now = now or time.monotonic
        self._admin = admin or is_admin
        self._adapter: str = ''
        self.verify_timeout = VERIFY_TIMEOUT
        self.poll_interval = POLL_INTERVAL

    # ------------------------------------------------------------------ #
    # 读
    # ------------------------------------------------------------------ #
    def adapter_name(self) -> Tuple[str, str]:
        """要操作的网卡名：``ipfix.interface`` 指定优先，否则取默认路由所在网卡。

        Returns:
            Tuple[str, str]: (网卡名, 失败原因)；失败时网卡名为空串。
        """

        if self._adapter:
            return self._adapter, ''
        configured = self.interface_setting
        if configured and configured.lower() != 'auto':
            if not _safe_alias(configured):
                return '', '配置 ipfix.interface 的网卡名无法使用：%r' % configured
            self._adapter = configured
            return configured, ''

        output = self._runner(DETECT_SCRIPT, READ_TIMEOUT)
        name = ''
        for line in (output or '').splitlines():
            if line.strip():
                name = line.strip()
                break
        if not name:
            return '', '未能自动识别承载默认路由的网卡，请在配置里填写 ipfix.interface（网卡名）'
        if not _safe_alias(name):
            return '', '识别到的网卡名无法使用：%r' % name
        self._adapter = name
        return name, ''

    def read_state(self, adapter: str = '') -> Optional[AdapterState]:
        """读取网卡当前的 IPv4 配置；读不到返回 None。"""

        name = adapter or self.adapter_name()[0]
        if not name or not IS_WINDOWS:
            return None
        return parse_state(self._runner(state_script(name), READ_TIMEOUT), name)

    # ------------------------------------------------------------------ #
    # 写
    # ------------------------------------------------------------------ #
    def to_automatic(self) -> RepairResult:
        """把 IP 与 DNS 都改成自动获取（DHCP，由网关下发校内 DNS）。

        按需下发命令：已经是 DHCP 的网卡不再 "set address source=dhcp"，
        因为 netsh 对已启用 DHCP 的接口会返回失败（实测返回码 1）。
        成功与否以**读回的实际配置**为准，单条 netsh 报错但状态已达成的按成功算。
        """

        if not IS_WINDOWS:
            return RepairResult(False, '仅支持 Windows')
        adapter, error = self.adapter_name()
        if not adapter:
            return RepairResult(False, error)

        state = self.read_state(adapter)
        if state is not None and state.automatic:
            return RepairResult(True, '%s 的 IP 与 DNS 已经是自动获取' % adapter)

        steps: List[Tuple[str, str]] = []
        if state is None or not state.dhcp:
            steps.append(('address', 'netsh interface ipv4 set address name="$name" source=dhcp'))
        steps.append(('dns', 'netsh interface ipv4 set dnsservers name="$name" source=dhcp'))

        ok, message, codes = self._execute_steps(adapter, steps)
        if not ok:
            return RepairResult(False, message)

        confirmed = self._wait_for(adapter, lambda item: item.automatic)
        if confirmed is None:
            failed = [key for key, value in codes.items() if value != 0]
            detail = ('（netsh 返回 %s）' % self._format_codes(codes, failed)) if failed else ''
            return RepairResult(False, 'IP/DNS 没能改成自动获取%s' % detail)
        return RepairResult(True, '已把 %s 的 IP 与 DNS 改为自动获取' % adapter, changed=True)

    def set_dns_automatic(self) -> RepairResult:
        """只把 DNS 改成自动获取，**不动 IP 配置**（界面手动选「运营商DNS」用这个）。

        网络修复里改 IP 是有意的（DHCP 重新下发），但用户只是切换 DNS 时
        不该顺带把静态 IP 改掉。
        """

        if not IS_WINDOWS:
            return RepairResult(False, '仅支持 Windows')
        adapter, error = self.adapter_name()
        if not adapter:
            return RepairResult(False, error)

        state = self.read_state(adapter)
        if state is not None and not state.dns_static:
            return RepairResult(True, '%s 的 DNS 已经是自动获取' % adapter)

        steps = [('dns', 'netsh interface ipv4 set dnsservers name="$name" source=dhcp')]
        ok, message, codes = self._execute_steps(adapter, steps)
        if not ok:
            return RepairResult(False, message)
        failed = [key for key, value in codes.items() if value != 0]
        if failed:
            return RepairResult(False, 'netsh 返回异常（%s）' % self._format_codes(codes, failed))
        if self._wait_for(adapter, lambda item: not item.dns_static) is None:
            return RepairResult(False, 'DNS 没有改成自动获取（请检查网卡或管理员权限）')
        return RepairResult(True, '已把 %s 的 DNS 改为自动获取' % adapter, changed=True)

    def apply_backup_dns(self) -> RepairResult:
        """把 DNS 设为配置里的地址（第一个为主 DNS，其余为备用）。"""

        if not IS_WINDOWS:
            return RepairResult(False, '仅支持 Windows')
        wanted = tuple(self.backup_dns)
        if not wanted:
            return RepairResult(False, '配置 ipfix.backup_dns 里没有可用的 DNS 地址')

        adapter, error = self.adapter_name()
        if not adapter:
            return RepairResult(False, error)

        state = self.read_state(adapter)
        if state is not None and state.dns == wanted:
            return RepairResult(True, '%s 的 DNS 已经是 %s' % (adapter, '/'.join(wanted)))

        steps = [
            (
                'primary',
                'netsh interface ipv4 set dnsservers name="$name" static %s primary validate=no' % wanted[0],
            )
        ]
        for index, server in enumerate(wanted[1:], start=2):
            steps.append(
                (
                    'alt%d' % index,
                    'netsh interface ipv4 add dnsservers name="$name" %s index=%d validate=no' % (server, index),
                )
            )
        steps.append(('flush', 'ipconfig /flushdns'))

        ok, message, codes = self._execute_steps(adapter, steps)
        if not ok:
            return RepairResult(False, message)
        failed = [key for key, value in codes.items() if value != 0]
        if failed:
            return RepairResult(False, 'netsh 返回异常（%s）' % self._format_codes(codes, failed))

        confirmed = self._wait_for(adapter, lambda item: item.dns == wanted)
        if confirmed is None:
            return RepairResult(False, 'DNS 没有改成 %s（请检查网卡选择或管理员权限）' % '/'.join(wanted))
        return RepairResult(True, '已把 %s 的 DNS 改为 %s' % (adapter, '/'.join(wanted)), changed=True)

    # ------------------------------------------------------------------ #
    # 执行与校验
    # ------------------------------------------------------------------ #
    @staticmethod
    def _format_codes(codes: Dict[str, int], failed: Sequence[str]) -> str:
        return '、'.join('%s=%s' % (key, codes.get(key)) for key in failed)

    def _build_script(self, adapter: str, steps: Sequence[Tuple[str, str]], report_path: str) -> str:
        """拼脚本：逐条执行 netsh，并把每步的返回码写进 ``report_path``。"""

        lines = [
            "$ErrorActionPreference = 'Continue'",
            '$name = %s' % _ps_literal(adapter),
            '$report = %s' % _ps_literal(report_path),
            '$result = @()',
        ]
        for key, command in steps:
            lines.append(command)
            lines.append('$result += "%s=$LASTEXITCODE"' % key)
        lines.append('$result | Set-Content -Path $report -Encoding UTF8')
        return '\n'.join(lines)

    def _execute_steps(
        self,
        adapter: str,
        steps: Sequence[Tuple[str, str]],
    ) -> Tuple[bool, str, Dict[str, int]]:
        """执行一组 netsh 步骤。

        Returns:
            Tuple[bool, str, Dict[str, int]]: (是否执行完成, 失败说明, {步骤名: 返回码})。
        """

        report_path = os.path.join(tempfile.gettempdir(), 'cnl-ipfix-%s.txt' % uuid.uuid4().hex)
        script = self._build_script(adapter, steps, report_path)
        temp_script = ''
        try:
            if self._admin():
                self.log.debug('以当前管理员权限执行 netsh 修复')
                if self._runner(script, EXECUTE_TIMEOUT) is None:
                    return False, '执行 netsh 失败（详见日志）', {}
            else:
                fd, temp_script = tempfile.mkstemp(prefix='cnl-ipfix-', suffix='.ps1')
                with os.fdopen(fd, 'w', encoding='utf-8-sig') as fp:
                    fp.write(script)
                ok, message = self._launch_elevated(temp_script)
                if not ok:
                    return False, message, {}

            codes = self._read_report(report_path, [key for key, _ in steps])
            if codes is None:
                return False, '未取得 netsh 的执行结果（可能取消了管理员授权）', {}
            return True, '', codes
        finally:
            for path in (report_path, temp_script):
                if path and os.path.isfile(path):
                    try:
                        os.remove(path)
                    except OSError as exc:  # pragma: no cover - 清理失败无关紧要
                        self.log.debug('删除临时文件 %s 失败：%s', path, exc)

    def _launch_elevated(self, script_path: str) -> Tuple[bool, str]:
        """用 UAC 提权运行 ``script_path``（不等待，结果靠读回核对）。"""

        params = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "%s"' % script_path
        try:
            result = ctypes.windll.shell32.ShellExecuteW(None, 'runas', 'powershell.exe', params, None, 0)
        except Exception as exc:  # pragma: no cover - 极端环境
            return False, '调用管理员权限失败：%s' % exc
        if int(result) <= 32:
            return False, '未能获取管理员权限（UAC 被取消），无法自动修改本机 IP/DNS'
        return True, ''

    def _read_report(self, path: str, keys: Sequence[str], timeout: float = REPORT_TIMEOUT) -> Optional[Dict[str, int]]:
        """等待并读取返回码文件；超时或内容不全时返回 None。"""

        deadline = self._now() + timeout
        while True:
            codes = self._parse_report(path)
            if codes is not None and all(key in codes for key in keys):
                return codes
            if self._now() >= deadline:
                return None
            self._sleep(self.poll_interval)

    @staticmethod
    def _parse_report(path: str) -> Optional[Dict[str, int]]:
        if not os.path.isfile(path):
            return None
        try:
            with open(path, 'r', encoding='utf-8-sig') as fp:
                text = fp.read()
        except OSError:
            return None
        codes: Dict[str, int] = {}
        for line in text.splitlines():
            name, sep, value = line.partition('=')
            if not sep:
                continue
            try:
                codes[name.strip()] = int(value.strip())
            except ValueError:
                continue
        return codes or None

    def _wait_for(
        self,
        adapter: str,
        predicate: Callable[[AdapterState], bool],
        timeout: float = 0.0,
    ) -> Optional[AdapterState]:
        """轮询读回网卡状态，直到 ``predicate`` 成立；超时返回 None。"""

        deadline = self._now() + (timeout or self.verify_timeout)
        while True:
            state = self.read_state(adapter)
            if state is not None and predicate(state):
                return state
            if self._now() >= deadline:
                return None
            self._sleep(self.poll_interval)