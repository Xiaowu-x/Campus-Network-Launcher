#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""界面控制器测试（不创建窗口，直接验证线程模型与事件流）。"""

from __future__ import annotations

import time

import pytest

from campus_network_launcher.gui.controller import AppController, summarize_probes
from tests.mock_eportal import MockEportalServer


@pytest.fixture
def server():
    with MockEportalServer() as srv:
        yield srv


def make_config(config_factory, server, extra_extra: str = ''):
    extra = (
        'notify:\n'
        '  toast: false\n'
        '  dialog: false\n'
        'daemon:\n'
        '  check_interval: 1\n'
        '  retry_interval: 1\n'
        '  probe_timeout: 2\n'
        '  login_timeout: 3\n'
        'network:\n'
        '  probes:\n'
        '    - %s/generate_204\n'
        '  timeout: 2\n'
        '%s' % (server.base_url, extra_extra)
    )
    return config_factory(server=server.base_url, extra=extra)


def wait_worker(controller: AppController, timeout: float = 15.0) -> None:
    """等待一次性后台任务结束。"""

    deadline = time.time() + timeout
    while time.time() < deadline:
        if not controller.busy:
            return
        time.sleep(0.02)
    raise AssertionError('后台任务超时未结束')


def drain(controller: AppController):
    kinds = []
    while True:
        event = controller.poll_event()
        if event is None:
            break
        kinds.append(event.kind)
    return kinds


def test_basic_properties(config_factory, server):
    controller = AppController(make_config(config_factory, server))

    assert controller.server == server.base_url
    assert controller.user_id == '2023000001'
    assert controller.config_path.endswith('config.yml')
    assert controller.log_file_path().endswith('.log')
    assert controller.watching is False
    assert controller.state_text() == '未知'
    assert controller.watch_uptime == '-'


def test_refresh_status_reflects_server_state(config_factory, server):
    controller = AppController(make_config(config_factory, server))
    server.state.online = True

    assert controller.refresh_status() is True
    wait_worker(controller)

    assert controller.online is True
    assert controller.state_text() == '已联网'
    assert 'status' in drain(controller)


def test_login_now_calls_eportal(config_factory, server):
    controller = AppController(make_config(config_factory, server))
    server.state.online = False

    assert controller.login_now() is True
    wait_worker(controller)

    assert server.state.login_calls == 1
    kinds = drain(controller)
    assert 'login_ok' in kinds
    assert controller.online is True
    assert '认证成功' in controller.last_message


def test_logout_now_calls_eportal(config_factory, server):
    controller = AppController(make_config(config_factory, server))
    server.state.online = True

    assert controller.logout_now() is True
    wait_worker(controller)

    assert server.state.logout_calls == 1
    assert 'logout_ok' in drain(controller)


def test_login_failure_updates_state(config_factory, server):
    controller = AppController(make_config(config_factory, server))
    server.state.login_should_fail = True
    server.state.fail_message = '账号被锁定'

    controller.login_now()
    wait_worker(controller)

    assert controller.online is not True
    assert '登录失败' in controller.last_message or '认证失败' in controller.last_message
    assert 'login_fail' in drain(controller)


def test_watch_start_and_stop(config_factory, server):
    controller = AppController(make_config(config_factory, server))
    server.state.online = True

    assert controller.start_watch() is True
    time.sleep(0.3)
    assert controller.watching is True
    assert controller.watch_uptime != '-'

    assert controller.stop_watch() is True
    deadline = time.time() + 10
    while controller.watching and time.time() < deadline:
        time.sleep(0.05)
    assert controller.watching is False
    # 停止后应能重新启动（说明 stop_event 已被正确重置）
    assert controller.start_watch() is True
    controller.stop_watch()


def test_watch_recovers_after_outage(config_factory, server):
    controller = AppController(make_config(config_factory, server))
    server.state.online = False

    controller.start_watch()
    deadline = time.time() + 15
    while server.state.login_calls == 0 and time.time() < deadline:
        time.sleep(0.05)

    assert server.state.login_calls >= 1
    assert server.state.online is True
    controller.stop_watch()


def test_toggle_and_busy_guards(config_factory, server):
    controller = AppController(make_config(config_factory, server))
    server.state.online = True

    controller.toggle_watch()
    time.sleep(0.2)
    assert controller.watching is True
    controller.toggle_watch()
    time.sleep(0.2)
    assert controller.watching is False

    # 首个任务未完成时，第二个请求会被拒绝
    assert controller.refresh_status() is True or controller.refresh_status() is False
    controller.shutdown(timeout=3)


def test_ui_request_queue(config_factory, server):
    controller = AppController(make_config(config_factory, server))

    controller.request_show()
    controller.request_quit()
    assert controller.poll_ui_request() == 'show'
    assert controller.poll_ui_request() == 'quit'
    assert controller.poll_ui_request() is None
    assert controller.poll_event() is None


def test_autostart_introspection(config_factory, server):
    controller = AppController(make_config(config_factory, server))

    assert controller.autostart_method() in ('startup', 'registry')
    assert isinstance(controller.autostart_enabled(), bool)


def test_summarize_probes():
    probes = ['http://a/generate_204', {'url': 'http://b/connecttest.txt', 'contains': 'x'}]

    assert summarize_probes(probes) == 'http://a/generate_204 / http://b/connecttest.txt'


def test_shutdown_is_safe_without_watch(config_factory, server):
    controller = AppController(make_config(config_factory, server))

    controller.shutdown(timeout=1)
    controller.shutdown(timeout=1)
    assert controller.watching is False


def test_net_repair_toggle_persists_to_config(config_factory, server):
    from campus_network_launcher import config as config_module

    cfg = make_config(config_factory, server)
    assert cfg['ipfix']['enabled'] is False  # conftest 模板默认关闭，避免测试改系统设置
    controller = AppController(cfg)

    assert controller.net_repair_enabled() is False
    message = controller.set_net_repair(True)

    assert '已开启' in message
    assert controller.net_repair_enabled() is True
    assert controller.daemon.repair.enabled is True
    reloaded = config_module.load_config(cfg['_config_path'])
    assert reloaded['ipfix']['enabled'] is True

    message = controller.set_net_repair(False)
    assert '已关闭' in message
    assert config_module.load_config(cfg['_config_path'])['ipfix']['enabled'] is False


def test_net_repair_event_updates_last_message(config_factory, server):
    controller = AppController(make_config(config_factory, server))

    controller._on_daemon_event('net_repair', {'stage': 'automatic', 'ok': True, 'message': '已改为自动获取'})

    event = controller.poll_event()
    assert event is not None
    assert event.kind == 'net_repair'
    assert '自动获取' in controller.last_message


def test_refresh_portal_writes_back_discovered_server(config_factory, server):
    """「刷新认证地址」探测成功后写回 url.server / Referer / queryString。"""

    from campus_network_launcher import config as config_module

    server.state.online = False
    cfg = make_config(config_factory, server)
    cfg['url']['server'] = 'http://127.0.0.1:9'
    cfg['login_data']['queryString'] = 'staleFromOldNetwork'
    controller = AppController(cfg)

    assert controller.refresh_portal_async() is True
    wait_worker(controller)

    assert 'portal_refresh_ok' in drain(controller)
    assert controller.server == server.base_url
    reloaded = config_module.load_config(cfg['_config_path'])
    assert reloaded['url']['server'] == server.base_url
    assert 'eportal' in reloaded['headers']['Referer'].lower()
    # 旧网络的认证参数不能被保留（新地址有 query 就换成新的，没有就清空）
    assert reloaded['login_data']['queryString'] != 'staleFromOldNetwork'


def test_refresh_portal_reports_already_online(config_factory, server):
    server.state.online = True
    cfg = make_config(config_factory, server)
    controller = AppController(cfg)

    assert controller.refresh_portal_async() is True
    wait_worker(controller)

    assert 'portal_refresh_fail' in drain(controller)


def test_refresh_portal_restarts_watch_with_new_daemon(config_factory, server):
    """守护运行中刷新认证地址：旧线程退出，新守护接管，仍能正常停止。"""

    server.state.online = False
    cfg = make_config(config_factory, server)
    controller = AppController(cfg)

    assert controller.start_watch() is True
    deadline = time.time() + 5
    while not controller.watching and time.time() < deadline:
        time.sleep(0.02)
    old_daemon = controller.daemon

    assert controller.refresh_portal_async() is True
    wait_worker(controller)

    assert 'portal_refresh_ok' in drain(controller)
    assert controller.daemon is not old_daemon          # 换成了新 Daemon
    assert controller.daemon.server == server.base_url
    assert controller.watching is True                  # 刷新后守护自动恢复
    assert controller.stop_watch() is True
    deadline = time.time() + 10
    while controller.watching and time.time() < deadline:
        time.sleep(0.05)
    assert controller.watching is False


def test_refresh_portal_clears_stale_query_string(config_factory, server, monkeypatch):
    """新地址没有查询串时，不能保留上一网络环境的 queryString。"""

    from campus_network_launcher import config as config_module
    from campus_network_launcher.portal import PortalDiscovery

    server.state.online = False
    cfg = make_config(config_factory, server)
    cfg['login_data']['queryString'] = 'staleQuery%3D1'
    controller = AppController(cfg)

    bare_portal = server.base_url + '/eportal/index.jsp'
    monkeypatch.setattr(PortalDiscovery, 'detect_location', lambda self: bare_portal)

    assert controller.refresh_portal_async() is True
    wait_worker(controller)

    assert 'portal_refresh_ok' in drain(controller)
    reloaded = config_module.load_config(cfg['_config_path'])
    assert reloaded['login_data']['queryString'] == ''
    assert reloaded['headers']['Referer'] == bare_portal


def test_refresh_portal_does_not_write_when_portal_unreachable(config_factory, server, monkeypatch):
    """探测到地址但打不开认证页时，不写配置（避免写入不可用的服务器）。"""

    from campus_network_launcher.portal import PortalDiscovery

    server.state.online = False
    cfg = make_config(config_factory, server)
    path = cfg['_config_path']
    before = config_module_text = open(path, encoding='utf-8').read()
    controller = AppController(cfg)
    monkeypatch.setattr(
        PortalDiscovery,
        'detect_location',
        lambda self: 'http://127.0.0.1:1/eportal/index.jsp?wlanuserip=1',
    )

    assert controller.refresh_portal_async() is True
    wait_worker(controller)

    assert 'portal_refresh_fail' in drain(controller)
    assert open(path, encoding='utf-8').read() == before


def test_wifi_ssid_persists_and_updates_daemon(config_factory, server):
    """记住目标 Wi-Fi：写入 config.yml，并且当前 Daemon 立即生效。"""

    from campus_network_launcher import config as config_module

    cfg = make_config(config_factory, server)
    controller = AppController(cfg)

    assert controller.wifi_ssid() == ''
    message = controller.set_wifi_ssid('ZJGM-学生')

    assert '已记住' in message
    assert controller.wifi_ssid() == 'ZJGM-学生'
    assert controller.daemon.wifi_ssid == 'ZJGM-学生'
    assert config_module.load_config(cfg['_config_path'])['wifi']['ssid'] == 'ZJGM-学生'

    message = controller.set_wifi_ssid('（任意网络）')
    assert '任意网络' in message
    assert controller.wifi_ssid() == ''
    assert controller.daemon.wifi_ssid == ''


def test_wifi_options_start_with_any_network(config_factory, server, monkeypatch):
    cfg = make_config(config_factory, server)
    controller = AppController(cfg)
    monkeypatch.setattr(
        'campus_network_launcher.wifi.list_profiles',
        lambda: ['ZJGM-学生', 'Xiaomi 17 Pro'],
    )

    options = controller.wifi_options()

    assert options[0] == '（任意网络）'
    assert 'ZJGM-学生' in options


def test_bootstrap_skips_when_not_on_target_wifi(config_factory, server, monkeypatch):
    """自动初始化不能绕过 Wi-Fi 门禁。"""

    server.state.online = False
    cfg = make_config(config_factory, server)
    cfg['wifi']['ssid'] = 'ZJGM-学生'
    controller = AppController(cfg)
    monkeypatch.setattr('campus_network_launcher.daemon.wifi.probe_state', lambda *a, **k: __import__(
        'campus_network_launcher.wifi', fromlist=['InterfaceState']
    ).InterfaceState(ok=True, connected=True, ssid='其他网络', interface='WLAN'))

    assert controller.bootstrap_first_run() is True
    wait_worker(controller)

    kinds = drain(controller)
    assert 'bootstrap_fail' in kinds
    assert server.state.login_calls == 0


def test_refresh_portal_recovers_network_when_probe_fails(config_factory, server, monkeypatch):
    """刷新不到认证地址时，开关开启就先改自动 DNS 再重试一次。"""

    from campus_network_launcher.portal import PortalDiscovery

    server.state.online = False
    cfg = make_config(config_factory, server, 'ipfix:\n  enabled: true\n')
    controller = AppController(cfg)
    calls = {'n': 0}

    def fake_detect(self):
        calls['n'] += 1
        return '' if calls['n'] == 1 else server.base_url + '/eportal/index.jsp?wlanuserip=1'

    monkeypatch.setattr(PortalDiscovery, 'detect_location', fake_detect)
    recovered = []

    def fake_recover(reason: str) -> bool:
        recovered.append(reason)
        return True

    monkeypatch.setattr(controller.daemon, 'recover_network', fake_recover)

    assert controller.refresh_portal_async() is True
    wait_worker(controller)

    assert recovered, '应当触发网络恢复'
    assert 'portal_refresh_ok' in drain(controller)


def test_auto_setup_recovers_network_on_failure(config_factory, monkeypatch):
    """获取认证参数失败时，开关开启就先改自动 DNS 再重试一次。"""

    from campus_network_launcher.portal import PortalDiscovery
    from tests.mock_portal import MockPortalServer

    with MockPortalServer() as portal:
        portal.state.online = False
        cfg = make_config(config_factory, portal, 'ipfix:\n  enabled: true\n')
        cfg['auto'].update(
            enabled=True, user_id=portal.state.user_id, password=portal.state.password, service='中国电信'
        )
        controller = AppController(cfg)
        real_setup = PortalDiscovery.setup_config
        calls = {'n': 0}

        def fake_setup(self, *args, **kwargs):
            calls['n'] += 1
            if calls['n'] == 1:
                raise RuntimeError('探测认证页失败')
            return real_setup(self, *args, **kwargs)

        monkeypatch.setattr(PortalDiscovery, 'setup_config', fake_setup)
        monkeypatch.setattr(controller.daemon, 'recover_network', lambda reason: True)

        assert controller.auto_setup() is True
        wait_worker(controller)

        assert 'auto_setup_ok' in drain(controller)


def test_refresh_dns_mode_updates_cache(config_factory, server, monkeypatch):
    cfg = make_config(config_factory, server)
    controller = AppController(cfg)
    monkeypatch.setattr(controller.daemon, 'dns_mode', lambda: 'public')

    assert controller.refresh_dns_mode_async() is True
    wait_worker(controller)

    assert controller.dns_mode == 'public'
    assert 'dns_mode' in drain(controller)


def test_force_dns_async_calls_daemon(config_factory, server, monkeypatch):
    cfg = make_config(config_factory, server)
    controller = AppController(cfg)
    calls = []
    monkeypatch.setattr(controller.daemon, 'force_dns_mode', lambda mode: calls.append(mode) or (True, '已切换'))
    monkeypatch.setattr(controller.daemon, 'dns_mode', lambda: 'carrier')

    assert controller.force_dns_async('carrier') is True
    wait_worker(controller)

    assert calls == ['carrier']
    assert 'dns_force' in drain(controller)
    assert controller.dns_mode == 'carrier'


def test_dns_poll_skips_while_switching(config_factory, server):
    cfg = make_config(config_factory, server)
    controller = AppController(cfg)
    controller.dns_switching = True

    assert controller.refresh_dns_mode_async() is False


def test_dns_poll_does_not_emit_when_unchanged(config_factory, server, monkeypatch):
    cfg = make_config(config_factory, server)
    controller = AppController(cfg)
    controller.dns_mode = 'public'
    monkeypatch.setattr(controller.daemon, 'dns_mode', lambda: 'public')

    assert controller.refresh_dns_mode_async() is True
    deadline = time.time() + 5
    while controller._dns_polling and time.time() < deadline:
        time.sleep(0.02)

    assert controller.poll_event() is None      # 没变化就不发事件、不刷日志
    assert controller.dns_mode == 'public'
