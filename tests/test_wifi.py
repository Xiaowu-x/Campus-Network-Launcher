#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Wi-Fi 门禁测试：解析 netsh 输出、按目标网络决定是否登录。

全部离线：netsh 调用用固定文本替身，不触碰本机无线网卡。
"""

from __future__ import annotations

import pytest

from campus_network_launcher import wifi
from campus_network_launcher.daemon import Daemon
from campus_network_launcher.eportal import AuthResult
from tests.conftest import FakeClient, FakeClock, RecordingNotifier, offline_probe, online_probe

PROFILES_ZH = """
接口 WLAN 上的配置文件:

组策略配置文件 (只读)
---------------------------------
    所有用户配置文件 : ZJGM-学生
    所有用户配置文件 : Xiaomi 17 Pro
    所有用户配置文件 : ZJGM-学生
"""

INTERFACES_ZH = """
    名称                   : WLAN
    描述                   : Intel(R) Wi-Fi 6E AX211 160MHz
    状态                   : 已连接
    SSID                   : ZJGM-学生
    BSSID                  : 00:11:22:33:44:55
    网络类型               : 基础结构
"""

INTERFACES_DISCONNECTED = """
    名称                   : WLAN
    状态                   : 已断开
    SSID                   :
    BSSID                  :
"""

NETWORKS_ZH = """
接口 WLAN 上有 2 个网络

SSID 1 : ZJGM-学生
    网络类型            : 基础结构
SSID 2 : ZJGM-教师
    网络类型            : 基础结构
"""

PROFILES_EN = """
Profiles on interface Wi-Fi:

All User Profile     : CampusNet
All User Profile     : HomeNet
"""


class FakeNetsh:
    """按子命令返回固定输出，并可模拟连接切换。"""

    def __init__(self, *, profiles: str = PROFILES_ZH, interfaces: str = INTERFACES_ZH, networks: str = NETWORKS_ZH):
        self.profiles = profiles
        self.interfaces = interfaces
        self.networks = networks
        self.calls = []

    def __call__(self, args: str) -> str:
        self.calls.append(args)
        if args == 'show profiles':
            return self.profiles
        if args == 'show interfaces':
            return self.interfaces
        if args == 'show networks':
            return self.networks
        return ''


# --------------------------------------------------------------------------- #
# netsh 解析
# --------------------------------------------------------------------------- #
def test_list_profiles_parses_chinese_and_dedupes():
    assert wifi.list_profiles(FakeNetsh()) == ['ZJGM-学生', 'Xiaomi 17 Pro']


def test_list_profiles_parses_english():
    assert wifi.list_profiles(FakeNetsh(profiles=PROFILES_EN)) == ['CampusNet', 'HomeNet']


def test_current_ssid_reads_connected_interface():
    assert wifi.current_ssid(FakeNetsh()) == 'ZJGM-学生'


def test_current_ssid_is_empty_when_disconnected():
    assert wifi.current_ssid(FakeNetsh(interfaces=INTERFACES_DISCONNECTED)) == ''


def test_visible_networks():
    assert wifi.visible_networks(FakeNetsh()) == ['ZJGM-学生', 'ZJGM-教师']


def test_profile_exists():
    netsh = FakeNetsh()

    assert wifi.profile_exists('ZJGM-学生', wifi.list_profiles(netsh)) is True
    assert wifi.profile_exists('不存在的网络', wifi.list_profiles(netsh)) is False
    assert wifi.profile_exists('', wifi.list_profiles(netsh)) is False


# --------------------------------------------------------------------------- #
# 连接
# --------------------------------------------------------------------------- #
def test_connect_rejects_unsaved_profile():
    ok, message = wifi.connect('无此网络', runner=FakeNetsh())

    assert ok is False
    assert '没有保存过' in message


def test_connect_succeeds_when_ssid_switches():
    state = {'calls': 0}
    netsh = FakeNetsh()

    def runner(args: str) -> str:
        if args.startswith('wlan connect'):
            state['calls'] += 1
            netsh.interfaces = INTERFACES_ZH  # 模拟连上
            return ''
        return netsh(args)

    clock = FakeClock()
    ok, message = wifi.connect('ZJGM-学生', runner=runner, sleeper=clock.sleep, now=clock.now, timeout=5)

    assert ok is True
    assert '已连接' in message


def test_connect_reports_timeout():
    netsh = FakeNetsh(interfaces=INTERFACES_DISCONNECTED)
    clock = FakeClock()

    ok, message = wifi.connect('ZJGM-学生', runner=netsh, sleeper=clock.sleep, now=clock.now, timeout=2)

    assert ok is False
    assert '超时' in message


# --------------------------------------------------------------------------- #
# 守护门禁
# --------------------------------------------------------------------------- #
def patch_state(monkeypatch, *, ssid: str = '', connected: bool = True, ok: bool = True) -> None:
    state = wifi.InterfaceState(ok=ok, connected=connected, ssid=ssid, interface='WLAN')
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.probe_state', lambda *a, **k: state)


def build_daemon(cfg, *, clock=None, probes=None, client=None):
    clock = clock or FakeClock()
    queue = list(probes or [])
    daemon = Daemon(
        cfg,
        client or FakeClient([AuthResult(True, 'success', '')]),
        notifier=RecordingNotifier(),
        sleep=clock.sleep,
        now=clock.now,
        online_probe=lambda: queue.pop(0) if queue else offline_probe(),
        reach_probe=lambda: True,
    )
    return daemon, clock, client


def test_daemon_skips_login_when_on_other_network(config_factory, monkeypatch):
    """正连着别的 Wi-Fi：只等待，不抢占、不认证。"""

    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    client = FakeClient([AuthResult(True, 'success', '')])
    daemon, clock, _ = build_daemon(cfg, client=client, probes=[offline_probe()] * 4)
    patch_state(monkeypatch, ssid='Xiaomi 17 Pro', connected=True)
    attempts = []
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.connect', lambda *a, **k: attempts.append(1) or (True, 'ok'))

    daemon.run(max_iterations=3)

    assert client.login_calls == 0
    assert attempts == []        # 不把用户正在用的网络切走
    assert clock.sleeps


def test_daemon_logs_in_when_on_target_network(config_factory, monkeypatch):
    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    client = FakeClient([AuthResult(True, 'success', '')])
    daemon, clock, _ = build_daemon(cfg, client=client, probes=[offline_probe(), online_probe()])
    patch_state(monkeypatch, ssid='ZJGM-学生', connected=True)

    daemon.run(max_iterations=2)

    assert client.login_calls == 1


def test_daemon_connects_when_no_wifi_and_target_nearby(config_factory, monkeypatch):
    """没连任何 Wi-Fi，目标已保存且在附近 → 主动连接，连上后认证。"""

    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\ndaemon:\n  check_interval: 1\n')
    client = FakeClient([AuthResult(True, 'success', '')])
    daemon, clock, _ = build_daemon(cfg, client=client, probes=[offline_probe()] * 4)
    patch_state(monkeypatch, ssid='', connected=False)
    attempts = []

    def fake_connect(ssid, **kwargs):
        attempts.append(ssid)
        patch_state(monkeypatch, ssid=ssid, connected=True)
        return True, '已连接'

    monkeypatch.setattr('campus_network_launcher.daemon.wifi.connect', fake_connect)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.profile_exists', lambda ssid: True)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.visible_networks', lambda: ['ZJGM-学生'])

    daemon.run(max_iterations=3)

    assert attempts == ['ZJGM-学生']
    assert client.login_calls >= 1


def test_daemon_does_not_connect_when_target_not_nearby(config_factory, monkeypatch):
    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()] * 3)
    patch_state(monkeypatch, ssid='', connected=False)
    attempts = []
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.connect', lambda *a, **k: attempts.append(1) or (True, ''))
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.profile_exists', lambda ssid: True)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.visible_networks', lambda: ['别的网络'])

    daemon.run(max_iterations=3)

    assert attempts == []


def test_daemon_rate_limits_connect_attempts(config_factory, monkeypatch):
    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\ndaemon:\n  check_interval: 1\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()] * 6)
    patch_state(monkeypatch, ssid='', connected=False)
    attempts = []
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.connect', lambda *a, **k: attempts.append(1) or (False, '超时'))
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.profile_exists', lambda ssid: True)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.visible_networks', lambda: ['ZJGM-学生'])

    daemon.run(max_iterations=5)

    assert len(attempts) == 1     # 60 秒内只尝试一次


def test_daemon_gives_up_when_target_changes_during_connect(config_factory, monkeypatch):
    """连接期间用户改了目标网络：这次连接不算数。"""

    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    client = FakeClient([AuthResult(True, 'success', '')])
    daemon, clock, _ = build_daemon(cfg, client=client, probes=[offline_probe()] * 3)
    patch_state(monkeypatch, ssid='', connected=False)

    def fake_connect(ssid, **kwargs):
        daemon.set_wifi_ssid('另一个校园网')
        return True, '已连接'

    monkeypatch.setattr('campus_network_launcher.daemon.wifi.connect', fake_connect)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.profile_exists', lambda ssid: True)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.visible_networks', lambda: ['ZJGM-学生'])

    daemon.run(max_iterations=2)

    assert client.login_calls == 0


def test_daemon_unrestricted_without_target(config_factory, monkeypatch):
    cfg = config_factory()
    client = FakeClient([AuthResult(True, 'success', '')])
    daemon, clock, _ = build_daemon(cfg, client=client, probes=[offline_probe(), online_probe()])
    patch_state(monkeypatch, ssid='随便什么网络', connected=True)

    daemon.run(max_iterations=2)

    assert client.login_calls == 1


def test_daemon_releases_after_repeated_probe_failures(config_factory, monkeypatch):
    """连续读不到 Wi-Fi 状态时放行，避免永久卡住。"""

    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    client = FakeClient([AuthResult(True, 'success', '')])
    daemon, clock, _ = build_daemon(cfg, client=client, probes=[offline_probe()] * 6)
    patch_state(monkeypatch, ok=False, connected=False)

    daemon.run(max_iterations=4)

    assert client.login_calls >= 1


def test_run_once_skips_when_on_other_network(config_factory, monkeypatch):
    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    client = FakeClient([AuthResult(True, 'success', '')])
    daemon, clock, _ = build_daemon(cfg, client=client, probes=[offline_probe()])
    patch_state(monkeypatch, ssid='其他网络', connected=True)

    from campus_network_launcher.daemon import EXIT_OK

    assert daemon.run_once() == EXIT_OK
    assert client.login_calls == 0


MULTI_INTERFACE = """
    名称                   : WLAN 2
    描述                   : Intel(R) Wi-Fi 6E AX211 160MHz
    状态                   : 已连接
    SSID                   : ZJGM-学生
    BSSID                  : 00:11:22:33:44:55

    名称                   : 本地连接* 3
    描述                   : Microsoft Wi-Fi Direct Virtual Adapter
    状态                   : 已断开
    SSID                   :
"""


def test_probe_state_prefers_connected_interface():
    state = wifi.probe_state(FakeNetsh(interfaces=MULTI_INTERFACE))

    assert state.ok is True
    assert state.connected is True
    assert state.ssid == 'ZJGM-学生'
    assert state.interface == 'WLAN 2'


def test_probe_state_reports_unknown_when_netsh_empty():
    state = wifi.probe_state(FakeNetsh(interfaces=''))

    assert state.unknown is True


def test_connect_issues_netsh_connect_command():
    """从未连接状态开始：应真的发出 connect 命令，然后确认切换成功。"""

    netsh = FakeNetsh(interfaces=INTERFACES_DISCONNECTED)
    commands = []

    def runner(args: str) -> str:
        commands.append(args)
        if args.startswith('connect'):
            netsh.interfaces = INTERFACES_ZH  # 模拟切换成功
            return ''
        return netsh(args)

    clock = FakeClock()
    ok, message = wifi.connect('ZJGM-学生', runner=runner, sleeper=clock.sleep, now=clock.now, timeout=5)

    assert ok is True
    assert any('connect' in item for item in commands)
    assert '已连接' in message


# --------------------------------------------------------------------------- #
# 连接失败：退避与临时降级
# --------------------------------------------------------------------------- #
def test_connect_failure_backs_off(config_factory, monkeypatch):
    """连接失败后按退避间隔再试，不要每轮都耗一次超时。"""

    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\ndaemon:\n  check_interval: 1\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()] * 8)
    patch_state(monkeypatch, ssid='', connected=False)
    attempts = []
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.connect', lambda *a, **k: attempts.append(1) or (False, '超时'))
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.profile_exists', lambda ssid: True)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.visible_networks', lambda: ['ZJGM-学生'])

    daemon.run(max_iterations=5)

    assert len(attempts) == 1          # 第一次失败后进入退避，不会再连
    assert daemon._wifi_connect_failures == 1
    assert daemon._wifi_connect_backoff == 120


def test_connect_failures_degrade_to_any_network(config_factory, monkeypatch):
    """连续失败达到上限后临时按“任意网络”处理，避免一直卡住。"""

    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()])
    patch_state(monkeypatch, ssid='', connected=False)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.connect', lambda *a, **k: (False, '超时'))
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.profile_exists', lambda ssid: True)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.visible_networks', lambda: ['ZJGM-学生'])

    results = []
    for _ in range(3):
        results.append(daemon.wifi_ready())
        clock.time += daemon._wifi_connect_backoff + 1   # 越过退避，模拟下一轮

    assert results[-1] is True               # 第三次失败后降级放行
    assert daemon._wifi_gate_until > clock.time
    assert daemon.wifi_ready() is True       # 降级期内继续放行（照常认证）


def test_connect_success_resets_failure_state(config_factory, monkeypatch):
    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()] * 4)
    daemon._wifi_connect_failures = 2
    daemon._wifi_connect_backoff = 240
    patch_state(monkeypatch, ssid='ZJGM-学生', connected=True)

    assert daemon.wifi_ready() is True
    assert daemon._wifi_connect_failures == 0
    assert daemon._wifi_connect_backoff == 60


def test_reselect_network_clears_degraded_state(config_factory, monkeypatch):
    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()])
    daemon._wifi_gate_until = clock.now() + 600
    daemon._wifi_connect_failures = 2

    daemon.set_wifi_ssid('另一个网络')

    assert daemon._wifi_gate_until == float('-inf')
    assert daemon._wifi_connect_failures == 0


# --------------------------------------------------------------------------- #
# 状态解析与降级边界
# --------------------------------------------------------------------------- #
DISCONNECTED_EN = """
    名称                   : Wi-Fi
    状态                   : disconnected
    SSID                   :
"""

CONNECTED_NO_SSID = """
    名称                   : Wi-Fi
    状态                   : connected
    SSID                   :
"""


def test_probe_state_english_disconnected_is_not_connected():
    """英文 disconnected 里含 connected，不能被当成本已连接。"""

    state = wifi.probe_state(FakeNetsh(interfaces=DISCONNECTED_EN))

    assert state.connected is False
    assert state.ssid == ''


def test_probe_state_connected_without_ssid_is_unknown():
    state = wifi.probe_state(FakeNetsh(interfaces=CONNECTED_NO_SSID))

    assert state.unknown is True


def test_connect_succeeds_when_linked_at_timeout(config_factory):
    """刚好在超时边缘连上，也算成功。"""

    netsh = FakeNetsh(interfaces=INTERFACES_DISCONNECTED)
    state = {'done': False}

    def runner(args: str) -> str:
        if args.startswith('connect'):
            state['done'] = True
            return ''
        if state['done']:
            netsh.interfaces = INTERFACES_ZH
        return netsh(args)

    clock = FakeClock()
    ok, message = wifi.connect('ZJGM-学生', runner=runner, sleeper=clock.sleep, now=clock.now, timeout=0)

    assert ok is True
    assert '已连接' in message


def test_degraded_gate_recovers_when_back_on_target(config_factory, monkeypatch):
    """降级期内连回目标网络，要立刻恢复限制，而不是等 30 分钟。"""

    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()])
    daemon._wifi_gate_until = clock.now() + 1800
    patch_state(monkeypatch, ssid='ZJGM-学生', connected=True)

    assert daemon.wifi_ready() is True
    assert daemon._wifi_gate_until == float('-inf')


def test_reselect_same_network_resets_degraded(config_factory, monkeypatch):
    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()])
    daemon._wifi_gate_until = clock.now() + 1800

    daemon.set_wifi_ssid('ZJGM-学生')     # 用户重选同一个网络

    assert daemon._wifi_gate_until == float('-inf')


def test_connect_failure_ignored_when_target_changed(config_factory, monkeypatch):
    """连接期间换了目标网络：旧任务失败不应计入新目标。"""

    cfg = config_factory(extra='wifi:\n  ssid: ZJGM-学生\n')
    daemon, clock, _ = build_daemon(cfg, probes=[offline_probe()])
    patch_state(monkeypatch, ssid='', connected=False)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.profile_exists', lambda ssid: True)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.visible_networks', lambda: ['ZJGM-学生'])

    def fake_connect(ssid, **kwargs):
        daemon.wifi_ssid = '另一个网络'
        return False, '超时'

    monkeypatch.setattr('campus_network_launcher.daemon.wifi.connect', fake_connect)

    assert daemon.wifi_ready() is False
    assert daemon._wifi_connect_failures == 0
