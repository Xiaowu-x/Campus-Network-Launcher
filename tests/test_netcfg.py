#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""本机 IP / DNS 修复逻辑测试（全部离线：用假 PowerShell 代替真实 netsh）。"""

from __future__ import annotations

import json
import os
import re

import pytest
from typing import Any, Dict, List, Optional

from campus_network_launcher import config
from campus_network_launcher.netcfg import (
    AdapterState,
    IPv4Repair,
    normalize_dns,
    parse_state,
    state_script,
)
from tests.conftest import FakeClock


class FakeWindows:
    """模拟一台 Windows：维护一块网卡的 IP/DNS 状态，并按脚本内容改状态。

    真实环境里状态由 ``Get-NetIPInterface`` / ``Get-DnsClientServerAddress``
    读取、由 netsh 修改，这里用同一份脚本文本做判断，从而验证程序是不是发出了
    正确的 netsh 命令。
    """

    def __init__(
        self,
        adapter: str = '以太网',
        *,
        dhcp: bool = True,
        dns: Optional[List[str]] = None,
        dns_static: Optional[bool] = None,
        codes: Optional[Dict[str, int]] = None,
        apply_state: bool = True,
        detect_failure: bool = False,
    ) -> None:
        self.adapter = adapter
        self.dhcp = dhcp
        self.dns = list(dns or [])
        self.dns_static = bool(self.dns) if dns_static is None else dns_static
        self.ipv4 = ['10.1.2.3']
        self.codes = dict(codes or {})
        self.apply_state = apply_state
        self.detect_failure = detect_failure
        self.scripts: List[str] = []

    def __call__(self, script: str, timeout: float = 20.0) -> Optional[str]:
        self.scripts.append(script)
        if 'Get-NetIPConfiguration' in script:
            return '' if self.detect_failure else self.adapter + '\r\n'
        if 'ConvertTo-Json' in script:
            payload = {
                'name': self.adapter,
                'dhcp': 'Enabled' if self.dhcp else 'Disabled',
                'ipv4': list(self.ipv4),
                'dns': list(self.dns),
                'dns_static': self.dns_static,
            }
            return json.dumps(payload) + '\r\n'
        self._run_netsh(script)
        return ''

    # ------------------------------------------------------------------ #
    def _run_netsh(self, script: str) -> None:
        report_match = re.search(r"\$report = '([^']*)'", script)
        keys = re.findall(r'\$result \+= "([^=]+)=\$LASTEXITCODE"', script)
        if self.apply_state:
            for line in script.splitlines():
                line = line.strip()
                if 'set address' in line and 'source=dhcp' in line:
                    self.dhcp = True
                elif 'set dnsservers' in line and 'source=dhcp' in line:
                    self.dns = []
                    self.dns_static = False
                else:
                    static = re.search(r'static (\S+) primary', line)
                    if static:
                        self.dns = [static.group(1)]
                        self.dns_static = True
                        continue
                    extra = re.search(r'add dnsservers name="\$name" (\S+) index=(\d+)', line)
                    if extra:
                        self.dns.append(extra.group(1))
                        self.dns_static = True
        if not report_match:
            return
        path = report_match.group(1)
        with open(path, 'w', encoding='utf-8') as fp:
            for key in keys:
                fp.write('%s=%d\n' % (key, self.codes.get(key, 0)))

    # ------------------------------------------------------------------ #
    @property
    def executed_scripts(self) -> List[str]:
        """只返回真正执行 netsh 的脚本（读状态的脚本也有同名关键字，靠 ``$report`` 区分）。"""

        return [item for item in self.scripts if '$report =' in item]


def build_repair(
    windows: FakeWindows,
    *,
    clock: Optional[FakeClock] = None,
    admin: bool = True,
    **ipfix: Any,
) -> IPv4Repair:
    clock = clock or FakeClock()
    settings: Dict[str, Any] = {
        'enabled': True,
        'interface': 'auto',
        'backup_dns': ['223.5.5.5', '1.1.1.1'],
        'wait_after_reset': 3,
    }
    settings.update(ipfix)
    repair = IPv4Repair(
        {'ipfix': settings},
        runner=windows,
        sleeper=clock.sleep,
        now=clock.now,
        admin=lambda: admin,
    )
    repair.verify_timeout = 2.0
    return repair


# --------------------------------------------------------------------------- #
# 纯函数
# --------------------------------------------------------------------------- #
def test_normalize_dns_filters_invalid_and_dedupes():
    assert normalize_dns(['223.5.5.5', '1.1.1.1', '223.5.5.5', 'abc', '::1', '']) == ['223.5.5.5', '1.1.1.1']


def test_normalize_dns_accepts_string():
    assert normalize_dns('223.5.5.5, 8.8.8.8') == ['223.5.5.5', '8.8.8.8']


def test_parse_state_reads_json_payload():
    payload = json.dumps(
        {'name': '以太网', 'dhcp': 'Enabled', 'ipv4': ['10.1.2.3'], 'dns': ['223.5.5.5'], 'dns_static': True}
    )
    state = parse_state(payload)

    assert state == AdapterState('以太网', True, ('223.5.5.5',), ('10.1.2.3',), True)
    assert state.automatic is False


def test_parse_state_dhcp_dns_is_automatic():
    """DHCP 下发 DNS 时 DNS 列表不为空，但仍算「自动获取」。"""

    payload = json.dumps(
        {'name': 'WLAN 2', 'dhcp': 'Enabled', 'ipv4': ['172.18.202.20'], 'dns': ['172.18.0.1'], 'dns_static': False}
    )
    state = parse_state(payload)

    assert state is not None
    assert state.dns == ('172.18.0.1',)
    assert state.automatic is True


def test_parse_state_tolerates_noise_and_empty_dns():
    state = parse_state('警告：xx\n{"name":"WLAN","dhcp":"Disabled","dns":[],"ipv4":[]}\n')

    assert state is not None
    assert state.dhcp is False
    assert state.dns == ()
    assert state.automatic is False


def test_parse_state_returns_none_for_garbage():
    assert parse_state('') is None
    assert parse_state('powershell 报错信息') is None


def test_state_script_quotes_adapter_name():
    assert "$n = '以太网'" in state_script('以太网')


# --------------------------------------------------------------------------- #
# 网卡选择
# --------------------------------------------------------------------------- #
def test_adapter_auto_detect_uses_default_route():
    windows = FakeWindows('WLAN')
    repair = build_repair(windows)

    assert repair.adapter_name() == ('WLAN', '')


def test_adapter_detect_failure_explains_config_option():
    repair = build_repair(FakeWindows(detect_failure=True))
    name, error = repair.adapter_name()

    assert name == ''
    assert 'ipfix.interface' in error


def test_adapter_from_config_skips_detection():
    windows = FakeWindows('以太网')
    repair = build_repair(windows, interface='WLAN')

    assert repair.adapter_name() == ('WLAN', '')
    assert all('Get-NetIPConfiguration' not in script for script in windows.scripts)


# --------------------------------------------------------------------------- #
# 改成自动获取
# --------------------------------------------------------------------------- #
def test_to_automatic_skips_when_already_automatic():
    windows = FakeWindows('以太网', dhcp=True, dns=[])
    repair = build_repair(windows)

    result = repair.to_automatic()

    assert result.ok is True
    assert result.changed is False
    assert windows.executed_scripts == []


def test_to_automatic_runs_netsh_and_confirms_state():
    windows = FakeWindows('以太网', dhcp=False, dns=['223.5.5.5'])
    repair = build_repair(windows)

    result = repair.to_automatic()

    assert result.ok is True
    assert result.changed is True
    assert windows.dhcp is True
    assert windows.dns == []
    script = windows.executed_scripts[-1]
    assert 'netsh interface ipv4 set address name="$name" source=dhcp' in script
    assert 'netsh interface ipv4 set dnsservers name="$name" source=dhcp' in script


def test_to_automatic_reports_netsh_codes_when_state_not_reached():
    """状态没改成功时，报错信息里带上网卡对应的 netsh 返回码。"""

    windows = FakeWindows('以太网', dhcp=False, dns=['223.5.5.5'], codes={'dns': 1}, apply_state=False)
    repair = build_repair(windows)

    result = repair.to_automatic()

    assert result.ok is False
    assert 'dns=1' in result.message


def test_to_automatic_reports_unconfirmed_state():
    windows = FakeWindows('以太网', dhcp=False, dns=['223.5.5.5'], apply_state=False)
    repair = build_repair(windows)

    result = repair.to_automatic()

    assert result.ok is False
    assert '自动获取' in result.message


def test_to_automatic_tolerates_netsh_error_when_state_matches():
    """netsh 某一步报错、但读回状态已经满足时按成功算（真机上 set address 对已是 DHCP 的网卡会返回 1）。"""

    windows = FakeWindows('以太网', dhcp=True, dns=['223.5.5.5'], codes={'dns': 0})
    repair = build_repair(windows)

    result = repair.to_automatic()

    assert result.ok is True
    assert windows.dns_static is False


def test_to_automatic_skips_address_step_when_already_dhcp():
    windows = FakeWindows('以太网', dhcp=True, dns=['223.5.5.5'])
    repair = build_repair(windows)

    result = repair.to_automatic()

    assert result.ok is True
    script = windows.executed_scripts[-1]
    assert 'set address' not in script  # 已 DHCP 的网卡不下发这条，避免 netsh 报错
    assert 'set dnsservers name="$name" source=dhcp' in script


def test_to_automatic_skips_when_dns_comes_from_dhcp():
    """DNS 由 DHCP 下发（列表非空但不是手工设的）→ 已经算自动获取。"""

    windows = FakeWindows('以太网', dhcp=True, dns=['172.18.0.1'], dns_static=False)
    repair = build_repair(windows)

    result = repair.to_automatic()

    assert result.ok is True
    assert result.changed is False
    assert windows.executed_scripts == []


def test_to_automatic_requires_admin_and_reports_cancelled_uac(monkeypatch):
    windows = FakeWindows('以太网', dhcp=False, dns=['223.5.5.5'])
    repair = build_repair(windows, admin=False)
    monkeypatch.setattr(repair, '_launch_elevated', lambda _path: (False, '未能获取管理员权限（UAC 被取消）'))

    result = repair.to_automatic()

    assert result.ok is False
    assert 'UAC' in result.message
    assert windows.executed_scripts == []


# --------------------------------------------------------------------------- #
# 写回指定 DNS
# --------------------------------------------------------------------------- #
def test_apply_backup_dns_sets_primary_and_alternate():
    windows = FakeWindows('以太网', dhcp=True, dns=[])
    repair = build_repair(windows)

    result = repair.apply_backup_dns()

    assert result.ok is True
    assert result.changed is True
    assert windows.dns == ['223.5.5.5', '1.1.1.1']
    script = windows.executed_scripts[-1]
    assert 'static 223.5.5.5 primary' in script
    assert '1.1.1.1 index=2' in script
    assert 'ipconfig /flushdns' in script


def test_apply_backup_dns_skips_when_already_set():
    windows = FakeWindows('以太网', dhcp=True, dns=['223.5.5.5', '1.1.1.1'])
    repair = build_repair(windows)

    result = repair.apply_backup_dns()

    assert result.ok is True
    assert result.changed is False
    assert windows.executed_scripts == []


def test_apply_backup_dns_reports_unconfirmed_state():
    windows = FakeWindows('以太网', dhcp=True, dns=[], apply_state=False)
    repair = build_repair(windows)

    result = repair.apply_backup_dns()

    assert result.ok is False
    assert '223.5.5.5' in result.message


def test_apply_backup_dns_without_valid_addresses_fails():
    windows = FakeWindows('以太网')
    repair = build_repair(windows, backup_dns=['abc'])

    result = repair.apply_backup_dns()

    assert result.ok is False
    assert 'backup_dns' in result.message
    assert windows.executed_scripts == []


# --------------------------------------------------------------------------- #
# 配置
# --------------------------------------------------------------------------- #
def _write_config(directory: str, ipfix_block: str = '') -> str:
    """写一份最小配置，``ipfix_block`` 为 ipfix 段的 YAML 正文（可为空）。"""

    text = 'main:\n  version: 3\n\nfuntion:\n  check_school_network: true\n  disconnect_network: true\n'
    text += '\nurl:\n  server: http://127.0.0.1:9\n  login: /l\n  logout: /lo\n\n'
    text += "cookie: ''\n\nlogin_data:\n  userId: '2023000001'\n  password: 'x'\n  queryString: 'a%3D1'\n\n"
    text += 'headers:\n  Referer: null\n\nauto:\n  enabled: false\n  user_id: \'2023000001\'\n  password: \'x\'\n\n'
    if ipfix_block:
        text += 'ipfix:\n' + ipfix_block
    path = os.path.join(directory, 'config.yml')
    with open(path, 'w', encoding='utf-8') as fp:
        fp.write(text)
    return path


def test_config_normalizes_ipfix_section(tmp_path):
    path = _write_config(
        str(tmp_path),
        '  enabled: true\n  interface: ""\n  backup_dns: [223.5.5.5, 1.1.1.1, abc]\n  wait_after_reset: 9\n',
    )

    cfg = config.load_config(path)

    assert cfg['ipfix']['enabled'] is True
    assert cfg['ipfix']['interface'] == 'auto'
    assert cfg['ipfix']['backup_dns'] == ['223.5.5.5', '1.1.1.1']
    assert cfg['ipfix']['wait_after_reset'] == 9


def test_config_ipfix_defaults_when_missing(tmp_path):
    cfg = config.load_config(_write_config(str(tmp_path)))

    assert cfg['ipfix']['enabled'] is False  # 默认关闭：需要的用户在主界面勾选
    assert cfg['ipfix']['backup_dns'] == ['223.5.5.5', '1.1.1.1']
    assert cfg['ipfix']['wait_after_reset'] == 6


def test_update_option_field_replaces_value_and_keeps_other_content(tmp_path):
    path = tmp_path / 'config.yml'
    path.write_text(
        'main:\n  version: 3\n\n# 说明注释\nipfix:\n  enabled: true\n  interface: auto\n',
        encoding='utf-8',
    )

    _target, backup = config.update_option_field(str(path), 'ipfix', 'enabled', False)

    text = path.read_text(encoding='utf-8')
    assert 'enabled: false' in text
    assert '# 说明注释' in text
    assert 'interface: auto' in text
    assert backup and os.path.isfile(backup)


def test_update_option_field_creates_missing_section(tmp_path):
    path = tmp_path / 'config.yml'
    path.write_text('main:\n  version: 3\n', encoding='utf-8')

    config.update_option_field(str(path), 'ipfix', 'enabled', True)

    loaded = config.load_config(str(path), allow_incomplete=True)
    assert loaded['ipfix']['enabled'] is True

def test_update_sections_keeps_other_fields(tmp_path):
    from campus_network_launcher import config as config_module

    path = tmp_path / 'config.yml'
    path.write_text(
        'url:\n  server: http://old\n  login: /l\nlogin_data:\n  userId: a\n  queryString: q\n',
        encoding='utf-8',
    )

    config_module.update_sections(str(path), {'url': {'server': 'http://new'}})

    import yaml

    loaded = yaml.safe_load(path.read_text(encoding='utf-8'))
    assert loaded['url']['server'] == 'http://new'
    assert loaded['url']['login'] == '/l'
    assert loaded['login_data']['userId'] == 'a'


def test_update_sections_refuses_when_layout_would_lose_fields(tmp_path):
    """行内映射这种非标准写法按行编辑会误伤，宁可报错也不写坏配置。"""

    from campus_network_launcher import config as config_module

    path = tmp_path / 'config.yml'
    original = 'url: {server: http://old, login: /l}\nlogin_data: {userId: a}\n'
    path.write_text(original, encoding='utf-8')

    with pytest.raises(config_module.ConfigError):
        config_module.update_sections(str(path), {'url': {'server': 'http://new'}})

    assert path.read_text(encoding='utf-8') == original


def test_build_config_from_discovery_keeps_wifi_selection():
    """自动配置写回时不能把用户选的目标 Wi-Fi 清掉。"""

    from campus_network_launcher import config as config_module

    discovered = {
        'url': {'server': 'http://10.0.0.1'},
        'login_data': {'userId': '2023000001', 'queryString': 'q'},
        'headers': {},
    }
    base = {'wifi': {'ssid': 'ZJGM-学生', 'auto_connect': True}, 'ipfix': {'enabled': False}}

    cfg = config_module.build_config_from_discovery(discovered, auto_cfg={'enabled': True}, base_cfg=base)

    assert cfg['wifi']['ssid'] == 'ZJGM-学生'
    assert cfg['ipfix']['enabled'] is False


def test_backups_go_to_backups_subdirectory(tmp_path):
    """所有配置备份统一放在 <配置目录>/backups/ 下，不和程序文件混在一起。"""

    from campus_network_launcher import config as config_module

    path = tmp_path / 'config.yml'
    path.write_text('main:\n  version: 3\nipfix:\n  enabled: true\n', encoding='utf-8')

    _target, backup = config_module.update_option_field(str(path), 'ipfix', 'enabled', False)

    assert backup.startswith(str(tmp_path / 'backups'))
    assert os.path.isfile(backup)
    assert (tmp_path / 'backups').is_dir()
    # 配置目录里不应再出现散落的 .bak 文件
    assert not list(tmp_path.glob('config.yml.bak-*'))


def test_save_config_backup_also_uses_backups_dir(tmp_path):
    from campus_network_launcher import config as config_module

    path = tmp_path / 'config.yml'
    path.write_text('main:\n  version: 3\n', encoding='utf-8')
    cfg = config_module.load_config(str(path), allow_incomplete=True)

    _target, backup = config_module.save_config(str(path), cfg)

    assert backup.startswith(str(tmp_path / 'backups'))
    assert os.path.isfile(backup)


def test_update_auto_fields_backup_uses_backups_dir(tmp_path):
    from campus_network_launcher import config as config_module

    path = tmp_path / 'config.yml'
    path.write_text('main:\n  version: 3\nauto:\n  enabled: false\n', encoding='utf-8')

    _target, backup = config_module.update_auto_fields(str(path), {'enabled': True})

    assert backup.startswith(str(tmp_path / 'backups'))
    assert os.path.isfile(backup)
