#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Wi-Fi 相关的本机查询与连接（全部走 ``netsh wlan``，不需要管理员权限）。

用途：记住用户指定的「之后要自动登录的网」，只在连着这个 Wi-Fi 时才做认证；
如果该网络已保存、当前没连、而且就在附近，还可以主动连上去。

约束：

* 只能连接**本机已保存过**的 Wi-Fi（``netsh wlan show profiles`` 里有），
  没有保存过的网络需要用户自己在系统里连一次（要输密码，程序不处理密码）；
* 有多个无线接口时，以**状态为已连接**的那个接口的 SSID 为准，避免拿虚拟网卡的空白 SSID；
* 当前已经连着别的 Wi-Fi 时，只报告状态、不主动抢占（避免打断用户正在用的网络）；
* ``netsh`` 输出随系统语言变化（中文「所有用户配置文件」/英文 ``All User Profile``），
  解析时两种都认，并按系统 ANSI（中文 Windows 是 GBK）解码。
"""

from __future__ import annotations

import logging
import re
import subprocess
import sys
import time
from dataclasses import dataclass
from typing import Callable, List, Optional, Tuple

log = logging.getLogger(__name__)

IS_WINDOWS = sys.platform.startswith('win')

PROFILE_PATTERN = re.compile(r'(?:所有用户配置文件|All User Profile)\s*:\s*(.+?)\s*$', re.I)
NAME_PATTERN = re.compile(r'^\s*(?:名称|Name)\s*:\s*(.+?)\s*$', re.I)
STATE_PATTERN = re.compile(r'^\s*(?:状态|State)\s*:\s*(.+?)\s*$', re.I)
SSID_PATTERN = re.compile(r'^\s*SSID\s*:\s*(\S.*?)\s*$', re.I)
NETWORK_PATTERN = re.compile(r'^\s*SSID\s+\d+\s*:\s*(.+?)\s*$', re.I)

CONNECTED_STATES = ('已连接', 'connected')
# 注意：英文 disconnected 里含 connected，不能用子串判断
DISCONNECTED_STATES = ('已断开', '未连接', 'disconnected', 'disconnecting', '已禁用', 'disabled')
CONNECT_TIMEOUT = 8.0
CONNECT_POLL = 0.5
NETSH_TIMEOUT = 10.0
MAX_OUTPUT_HINT = 120


@dataclass(frozen=True)
class InterfaceState:
    """无线接口的状态快照。"""

    ok: bool                     # netsh 是否给出了可解析的输出
    connected: bool
    ssid: str = ''
    interface: str = ''

    @property
    def unknown(self) -> bool:
        return not self.ok


def _decode(data: bytes) -> str:
    """netsh 输出按系统 ANSI（中文 Windows 是 GBK）解码，失败再退回 UTF-8。"""

    for encoding in ('mbcs', 'utf-8'):
        try:
            return data.decode(encoding)
        except (UnicodeDecodeError, LookupError):
            continue
    return data.decode('utf-8', errors='replace')


def _run_netsh(args: List[str], timeout: float = NETSH_TIMEOUT) -> str:
    """执行一条 netsh 命令，返回输出文本；失败返回空串。"""

    if not IS_WINDOWS:
        return ''
    startupinfo = None
    if hasattr(subprocess, 'STARTUPINFO'):  # pragma: no cover - 平台相关
        startupinfo = subprocess.STARTUPINFO()
        startupinfo.dwFlags |= subprocess.STARTF_USESHOWWINDOW
    try:
        completed = subprocess.run(
            ['netsh'] + args,
            capture_output=True,
            timeout=max(timeout, 1.0),
            startupinfo=startupinfo,
            creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0),
        )
    except Exception as exc:
        log.debug('netsh %s 执行失败：%s', ' '.join(args), exc)
        return ''
    return _decode(completed.stdout or b'')


def _call(runner: Optional[Callable[[str], str]], args: List[str], timeout: float) -> str:
    """统一入口：测试可注入 runner（参数是 ``show interfaces`` 这类子命令）。"""

    if runner is not None:
        return runner(' '.join(args[1:])) if args and args[0] == 'wlan' else runner(' '.join(args))
    return _run_netsh(args, timeout=timeout)


# --------------------------------------------------------------------------- #
# 查询
# --------------------------------------------------------------------------- #
def list_profiles(runner: Optional[Callable[[str], str]] = None) -> List[str]:
    """本机已保存的 Wi-Fi 名称列表（去重保序）。"""

    text = _call(runner, ['wlan', 'show', 'profiles'], NETSH_TIMEOUT)
    names: List[str] = []
    for line in (text or '').splitlines():
        match = PROFILE_PATTERN.search(line)
        if not match:
            continue
        name = match.group(1).strip()
        if name and name not in names:
            names.append(name)
    return names


def probe_state(
    runner: Optional[Callable[[str], str]] = None,
    *,
    timeout: float = NETSH_TIMEOUT,
) -> InterfaceState:
    """读取无线接口状态：优先取「已连接」的那个接口。"""

    text = _call(runner, ['wlan', 'show', 'interfaces'], timeout)
    if not (text or '').strip():
        return InterfaceState(ok=False, connected=False)

    blocks: List[dict] = []
    current: dict = {}
    for line in text.splitlines():
        name_match = NAME_PATTERN.match(line)
        if name_match:
            if current:
                blocks.append(current)
            current = {'interface': name_match.group(1).strip(), 'ssid': '', 'state': ''}
            continue
        if not current:
            continue
        state_match = STATE_PATTERN.match(line)
        if state_match:
            current['state'] = state_match.group(1).strip()
            continue
        if 'BSSID' in line.upper():
            continue
        ssid_match = SSID_PATTERN.match(line)
        if ssid_match:
            current['ssid'] = ssid_match.group(1).strip()
    if current:
        blocks.append(current)

    if not blocks:
        return InterfaceState(ok=False, connected=False)

    for block in blocks:
        state = block['state'].strip().lower()
        if state in DISCONNECTED_STATES:
            continue
        if state in CONNECTED_STATES:
            ssid = block['ssid']
            if not ssid:
                # 已连接但读不到 SSID：当作未知，交给上层按“状态不明”处理
                return InterfaceState(ok=False, connected=False, ssid='', interface=block['interface'])
            return InterfaceState(ok=True, connected=True, ssid=ssid, interface=block['interface'])
        # 其它未知状态（正在连接/正在断开等）：继续找下一个接口
    first = blocks[0]
    return InterfaceState(ok=True, connected=False, ssid='', interface=first['interface'])


def current_ssid(runner: Optional[Callable[[str], str]] = None) -> str:
    """当前连接的 Wi-Fi 名称；未连接或读不到时返回空串。"""

    return probe_state(runner).ssid


def visible_networks(runner: Optional[Callable[[str], str]] = None) -> List[str]:
    """当前能扫到的 Wi-Fi 名称（用于判断目标是否在附近）。"""

    text = _call(runner, ['wlan', 'show', 'networks'], NETSH_TIMEOUT)
    names: List[str] = []
    for line in (text or '').splitlines():
        match = NETWORK_PATTERN.match(line)
        if match:
            name = match.group(1).strip()
            if name and name not in names:
                names.append(name)
    return names


def wireless_available(runner: Optional[Callable[[str], str]] = None) -> bool:
    """本机是否有可用的无线接口。"""

    return probe_state(runner).ok


def profile_exists(ssid: str, profiles: Optional[List[str]] = None) -> bool:
    """该 Wi-Fi 是否已保存过（只有已保存的才能由程序主动连接）。"""

    name = str(ssid or '').strip()
    if not name:
        return False
    return name in (profiles if profiles is not None else list_profiles())


# --------------------------------------------------------------------------- #
# 连接
# --------------------------------------------------------------------------- #
def connect(
    ssid: str,
    *,
    timeout: float = CONNECT_TIMEOUT,
    runner: Optional[Callable[[str], str]] = None,
    sleeper: Callable[[float], None] = time.sleep,
    now: Callable[[], float] = time.monotonic,
    should_stop: Optional[Callable[[], bool]] = None,
) -> Tuple[bool, str]:
    """连接一个已保存的 Wi-Fi，并轮询确认真的连上了。

    Args:
        should_stop: 返回 True 时尽快中止（守护被停止时用），不抛异常。

    Returns:
        Tuple[bool, str]: (是否连接成功, 给用户看的说明)
    """

    name = str(ssid or '').strip()
    if not name:
        return False, '未指定 Wi-Fi 名称'
    if not IS_WINDOWS:
        return False, '仅支持 Windows'

    if not profile_exists(name, list_profiles(runner)):
        return False, '系统里没有保存过「%s」，请先在系统里手动连接一次' % name

    deadline = now() + timeout
    state = probe_state(runner)
    interface = str(getattr(state, 'interface', '') or '').strip()
    args = ['wlan', 'connect', 'name=' + name, 'ssid=' + name]
    if interface:
        # 多网卡时不定接口可能让 netsh 挑错接口；显式指定当前无线接口更稳
        args.append('interface=' + interface)
    output = (_call(runner, args, timeout) or '').strip()
    hint = ' | '.join(line.strip() for line in output.splitlines() if line.strip())[:MAX_OUTPUT_HINT]

    while True:
        state = probe_state(runner, timeout=min(max(deadline - now(), 1.0), NETSH_TIMEOUT))
        if state.ssid == name:
            return True, '已连接到「%s」' % name
        if should_stop is not None and should_stop():
            return False, '已请求停止，取消连接「%s」' % name
        if now() >= deadline:
            break
        sleeper(CONNECT_POLL)

    state = probe_state(runner)
    if state.ssid == name:
        # 刚好在超时边缘连上，按成功处理
        return True, '已连接到「%s」' % name
    message = '连接「%s」超时（当前：%s）' % (name, state.ssid or '未连接')
    if hint and '成功' not in hint:
        message += '；netsh：%s' % hint
    return False, message