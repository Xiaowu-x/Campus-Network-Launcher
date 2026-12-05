#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""「网络恢复」开关的测试：连不上认证服务器 / 刷新不到认证地址时也触发修复。

全部离线：修复动作与探测都用替身，不会真的改本机网络。
"""

from __future__ import annotations

from typing import Optional

import pytest

from campus_network_launcher import daemon as daemon_module
from campus_network_launcher.daemon import Daemon, reset_recover_slot
from campus_network_launcher.eportal import AuthResult
from campus_network_launcher.netcfg import RepairResult
from tests.conftest import FakeClient, FakeClock, RecordingNotifier, offline_probe, online_probe


class ScriptedRepair:
    """可脚本化的修复替身：改自动 / 回写 DNS 都被记录下来。"""

    def __init__(self, *, enabled: bool = True, automatic_ok: bool = True) -> None:
        self.enabled = enabled
        self.automatic_ok = automatic_ok
        self.automatic_calls = 0
        self.full_automatic_calls = 0
        self.dns_calls = 0
        self.backup_dns = ['223.5.5.5', '1.1.1.1']
        self.wait_after_reset = 0

    def to_automatic(self) -> RepairResult:
        self.automatic_calls += 1
        self.full_automatic_calls += 1
        if not self.automatic_ok:
            return RepairResult(False, '未能获取管理员权限（UAC 被取消）')
        return RepairResult(True, '已把 以太网 的 IP 与 DNS 改为自动获取', changed=True)

    def set_dns_automatic(self) -> RepairResult:
        self.automatic_calls += 1
        if not self.automatic_ok:
            return RepairResult(False, '未能获取管理员权限（UAC 被取消）')
        return RepairResult(True, '已把 以太网 的 DNS 改为自动获取', changed=True)

    def apply_backup_dns(self) -> RepairResult:
        self.dns_calls += 1
        return RepairResult(True, '已把 以太网 的 DNS 改为 223.5.5.5/1.1.1.1', changed=True)


@pytest.fixture(autouse=True)
def _reset_rate_limit():
    reset_recover_slot()
    yield
    reset_recover_slot()


def build_daemon(cfg, *, repair, reachable, online=None, clock=None):
    clock = clock or FakeClock()
    return (
        Daemon(
            cfg,
            FakeClient([AuthResult(True, 'success', '')]),
            notifier=RecordingNotifier(),
            sleep=clock.sleep,
            now=clock.now,
            online_probe=online or (lambda: offline_probe()),
            reach_probe=reachable if callable(reachable) else (lambda: reachable),
            repair=repair,
        ),
        clock,
    )


# --------------------------------------------------------------------------- #
# recover_network 本身
# --------------------------------------------------------------------------- #
def test_recover_disabled_does_nothing(config_factory):
    cfg = config_factory(extra='ipfix:\n  enabled: false\n')
    repair = ScriptedRepair(enabled=False)
    daemon, _ = build_daemon(cfg, repair=repair, reachable=True)

    assert daemon.recover_network('测试') is False
    assert repair.automatic_calls == 0
    assert repair.dns_calls == 0


def test_recover_defers_dns_until_authenticated(config_factory):
    """稳定后先不写回公共 DNS（否则刚修好又打不开认证页）。"""

    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, _ = build_daemon(cfg, repair=repair, reachable=True)

    assert daemon.recover_network('连不上认证服务器') is True
    assert repair.automatic_calls == 1
    assert repair.dns_calls == 0
    assert daemon._dns_pending_restore is True


def test_recover_keeps_automatic_dns_when_not_stable(config_factory, monkeypatch):
    """改成自动后一直连不上：不写回公共 DNS（下次还能打开认证页）。"""

    monkeypatch.setattr(daemon_module, 'RECOVER_STABLE_TIMEOUT', 4.0)
    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, clock = build_daemon(cfg, repair=repair, reachable=False, online=lambda: offline_probe())

    assert daemon.recover_network('连不上认证服务器') is False
    assert repair.automatic_calls == 1
    assert repair.dns_calls == 0
    assert clock.sleeps                  # 确实等待过稳定


def test_recover_is_rate_limited(config_factory, monkeypatch):
    """两次修复至少间隔 10 分钟，避免反复弹 UAC。"""

    monkeypatch.setattr(daemon_module, 'RECOVER_STABLE_TIMEOUT', 4.0)
    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, clock = build_daemon(cfg, repair=repair, reachable=True)

    assert daemon.recover_network('第一次') is True
    assert daemon.recover_network('第二次') is False   # 时钟没走够 10 分钟
    assert repair.automatic_calls == 1

    # 新建一个 Daemon（界面刷新会重建实例）也必须共享同一限频
    daemon2, _clock2 = build_daemon(cfg, repair=repair, reachable=True, clock=clock)
    assert daemon2.recover_network('新实例') is False
    assert repair.automatic_calls == 1

    clock.time += daemon_module.RECOVER_MIN_INTERVAL + 1
    assert daemon2.recover_network('第三次') is True
    assert repair.automatic_calls == 2


def test_recover_reports_uac_cancel(config_factory):
    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair(automatic_ok=False)
    daemon, _ = build_daemon(cfg, repair=repair, reachable=True)

    assert daemon.recover_network('测试') is False
    assert repair.dns_calls == 0


# --------------------------------------------------------------------------- #
# 守护循环：认证服务器不可达
# --------------------------------------------------------------------------- #
def test_watch_recovers_when_auth_server_unreachable(config_factory, monkeypatch):
    monkeypatch.setattr(daemon_module, 'RECOVER_STABLE_TIMEOUT', 4.0)
    cfg = config_factory(extra='ipfix:\n  enabled: true\ndaemon:\n  check_interval: 1\n')
    repair = ScriptedRepair()
    state = {'reach': False}

    original = repair.to_automatic
    def fake_automatic():
        state['reach'] = True      # 改成自动后网络恢复
        return original()

    repair.to_automatic = fake_automatic  # type: ignore[assignment]
    daemon, clock = build_daemon(
        cfg,
        repair=repair,
        reachable=lambda: state['reach'],
        online=lambda: online_probe() if state['reach'] else offline_probe(),
    )

    daemon.run(max_iterations=2)

    assert repair.automatic_calls == 1
    # 修好后先保持自动 DNS；下一轮巡检确认已联网时再写回
    assert repair.dns_calls >= 1


def test_watch_does_not_recover_when_switch_off(config_factory, monkeypatch):
    monkeypatch.setattr(daemon_module, 'RECOVER_STABLE_TIMEOUT', 4.0)
    cfg = config_factory(extra='ipfix:\n  enabled: false\ndaemon:\n  check_interval: 1\n')
    repair = ScriptedRepair(enabled=False)
    daemon, clock = build_daemon(cfg, repair=repair, reachable=False)

    daemon.run(max_iterations=2)

    assert repair.automatic_calls == 0


def test_watch_recovers_only_once_per_failure_streak(config_factory, monkeypatch):
    """一直连不上时不要每轮都尝试修复。"""

    monkeypatch.setattr(daemon_module, 'RECOVER_STABLE_TIMEOUT', 2.0)
    cfg = config_factory(extra='ipfix:\n  enabled: true\ndaemon:\n  check_interval: 1\n')
    repair = ScriptedRepair()
    daemon, clock = build_daemon(cfg, repair=repair, reachable=False)

    daemon.run(max_iterations=4)

    assert repair.automatic_calls == 1

def test_recover_skips_when_not_on_target_wifi(config_factory, monkeypatch):
    """不在目标 Wi-Fi 上时不要动系统网络设置。"""

    class State:
        ok = True
        connected = True
        ssid = 'Xiaomi 17 Pro'
        interface = 'WLAN'

    cfg = config_factory(extra='ipfix:\n  enabled: true\nwifi:\n  ssid: ZJGM-学生\n')
    repair = ScriptedRepair()
    daemon, _ = build_daemon(cfg, repair=repair, reachable=True)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.probe_state', lambda *a, **k: State())

    assert daemon.recover_network('连不上认证服务器') is False
    assert repair.automatic_calls == 0


def test_recover_failure_does_not_mark_streak_done(config_factory, monkeypatch):
    """修复失败（例如 UAC 被取消）时，不要把这轮标记成“已修过”以后再也不修。"""

    monkeypatch.setattr(daemon_module, 'RECOVER_STABLE_TIMEOUT', 2.0)
    cfg = config_factory(extra='ipfix:\n  enabled: true\ndaemon:\n  check_interval: 1\n')
    repair = ScriptedRepair(automatic_ok=False)
    daemon, clock = build_daemon(cfg, repair=repair, reachable=False)

    daemon.run(max_iterations=2)

    assert daemon._net_reset_done is False


# --------------------------------------------------------------------------- #
# 手动切换 DNS（界面「公共DNS / 运营商DNS」）
# --------------------------------------------------------------------------- #
from campus_network_launcher import netcfg  # noqa: E402


def test_describe_dns_modes():
    backup = ['223.5.5.5', '1.1.1.1']
    public = netcfg.AdapterState('WLAN', True, ('223.5.5.5', '1.1.1.1'), (), True)
    carrier = netcfg.AdapterState('WLAN', True, ('172.18.0.1',), (), False)
    other = netcfg.AdapterState('WLAN', True, ('8.8.8.8',), (), True)

    assert netcfg.describe_dns(public, backup) == 'public'
    assert netcfg.describe_dns(carrier, backup) == 'carrier'
    assert netcfg.describe_dns(other, backup) == ''
    assert netcfg.describe_dns(None, backup) == ''


def test_force_public_dns_suppresses_auto_repair(config_factory):
    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, _ = build_daemon(cfg, repair=repair, reachable=True)

    ok, message = daemon.force_dns_mode('public')

    assert ok is True
    assert repair.dns_calls == 1
    # 手动切换后短时间内自动修复不应插手
    assert daemon.recover_network('连不上认证服务器') is False
    assert repair.automatic_calls == 0


def test_force_carrier_dns_only_touches_dns(config_factory):
    """手动选「运营商DNS」只切 DNS，不应顺带把 IP 改成 DHCP。"""

    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, _ = build_daemon(cfg, repair=repair, reachable=True)

    ok, _message = daemon.force_dns_mode('carrier')

    assert ok is True
    assert repair.automatic_calls == 1      # set_dns_automatic 被调用
    assert repair.full_automatic_calls == 0  # 没有调用 to_automatic（会改 IP）
    assert daemon._dns_pending_restore is False


def test_force_dns_rejects_unknown_mode(config_factory):
    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, _ = build_daemon(cfg, repair=repair, reachable=True)

    ok, message = daemon.force_dns_mode('weird')

    assert ok is False
    assert '未知' in message
    assert repair.automatic_calls == 0 and repair.dns_calls == 0


def test_suppression_expires_and_auto_repair_resumes(config_factory):
    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, clock = build_daemon(cfg, repair=repair, reachable=True)

    daemon.force_dns_mode('public')
    assert daemon.recover_network('连不上认证服务器') is False

    clock.time += daemon_module.DNS_SUPPRESS_SECONDS + 1
    assert daemon.recover_network('连不上认证服务器') is True
    assert repair.automatic_calls == 1


def test_login_success_respects_dns_suppression(config_factory):
    """手动选了运营商 DNS 后，认证成功也不要立刻回写公共 DNS。"""

    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, _ = build_daemon(cfg, repair=repair, reachable=True)
    daemon.force_dns_mode('carrier')
    repair.dns_calls = 0

    daemon.login_once()

    assert repair.dns_calls == 0


def test_suppression_survives_daemon_rebuild(config_factory):
    """界面刷新会重建 Daemon，但 5 分钟保护期必须继续有效。"""

    cfg = config_factory(extra='ipfix:\n  enabled: true\n')
    repair = ScriptedRepair()
    daemon, clock = build_daemon(cfg, repair=repair, reachable=True)
    daemon.force_dns_mode('public')

    daemon2, _ = build_daemon(cfg, repair=repair, reachable=True, clock=clock)

    assert daemon2.recover_network('连不上认证服务器') is False


def test_degraded_wifi_blocks_system_network_changes(config_factory):
    """Wi-Fi 降级期间（不在目标网络）不要改本机网络设置。"""

    cfg = config_factory(extra='ipfix:\n  enabled: true\nwifi:\n  ssid: ZJGM-学生\n')
    repair = ScriptedRepair()
    daemon, clock = build_daemon(cfg, repair=repair, reachable=True)
    daemon._wifi_gate_until = clock.now() + 1800

    assert daemon.recover_network('连不上认证服务器') is False
    assert repair.automatic_calls == 0
