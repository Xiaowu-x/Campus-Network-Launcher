#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""界面冒烟测试：真实创建 tkinter 窗口但不进入 mainloop。

无桌面会话（例如纯 SSH / 服务环境）时自动跳过。
"""

from __future__ import annotations

import pytest

tk = pytest.importorskip('tkinter')


def _can_create_window() -> bool:
    try:
        root = tk.Tk()
        root.withdraw()
        root.destroy()
        return True
    except Exception:
        return False


pytestmark = pytest.mark.skipif(not _can_create_window(), reason='当前环境无法创建图形窗口')


def test_window_smoke(config_factory):
    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(extra='notify:\n  toast: false\n')
    controller = AppController(cfg)
    window = AppWindow(controller, start_watching=False, start_hidden=True)

    try:
        assert window.root.title().startswith('Campus Network Launcher')
        window._append_log('测试日志', 'ok')
        window._refresh_dynamic()
        assert window.watch_btn.cget('text') == '开始守护'

        # 触发一次状态刷新（指向不可达地址，会快速失败，不影响测试）
        window._on_refresh()
        window._pump()

        window.show()
        window.hide()
    finally:
        window.quit()

    assert window._closing is True


def test_window_start_watching_flag(config_factory):
    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(extra='notify:\n  toast: false\n')
    controller = AppController(cfg)
    window = AppWindow(controller, start_watching=False, start_hidden=True)

    try:
        window._on_toggle_watch()
        assert controller.watching is True
        window._refresh_dynamic()
        assert window.watch_btn.cget('text') == '停止守护'

        window._on_toggle_watch()
    finally:
        window.quit()

    assert controller.watching is False


def test_gui_available_helper():
    from campus_network_launcher.gui.app import gui_available

    assert gui_available() is True


def test_open_config_reports_notepad_fallback(config_factory, monkeypatch):
    """点击「配置文件」时必须有明确反馈（系统未关联 .yml 也要能打开）。"""

    from campus_network_launcher.gui import app as app_module
    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(extra='notify:\n  toast: false\n')
    controller = AppController(cfg)
    window = AppWindow(controller, start_watching=False, start_hidden=True)

    try:
        monkeypatch.setattr(app_module.winutil, 'open_path', lambda path, **kwargs: 'notepad')
        window._on_open_config()
        text = window.log_text.get('1.0', 'end')
        assert '记事本' in text
        assert '配置文件' in text
    finally:
        window.quit()


def test_open_config_missing_path_is_reported(config_factory, monkeypatch):
    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(extra='notify:\n  toast: false\n')
    controller = AppController(cfg)
    window = AppWindow(controller, start_watching=False, start_hidden=True)

    try:
        window._open_path_with_feedback('', '配置文件')
        assert '找不到配置文件' in window.log_text.get('1.0', 'end')
    finally:
        window.quit()


def test_net_repair_checkbox_toggles_feature(config_factory):
    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(extra='notify:\n  toast: false\n')
    controller = AppController(cfg)
    window = AppWindow(controller, start_watching=False, start_hidden=True)

    try:
        # conftest 模板里 ipfix 默认关闭，所以两边的初始值都是「未勾选」
        assert window.netfix_check.cget('text') == 'DNS自动修复'
        assert bool(window.netfix_var.get()) is False

        window.netfix_var.set(True)
        window._on_toggle_net_repair()
        assert controller.net_repair_enabled() is True
        assert bool(window.netfix_var.get()) is True

        window.netfix_var.set(False)
        window._on_toggle_net_repair()
        assert controller.net_repair_enabled() is False
        assert bool(window.netfix_var.get()) is False

        # 勾选框应排在「屏蔽开机弹窗」右边
        window.root.update_idletasks()
        assert window.netfix_check.winfo_rootx() > window.suppress_check.winfo_rootx()
    finally:
        window.quit()


def test_net_repair_checkbox_checked_by_default(config_factory):
    """没写过 ipfix 段的配置（默认值 enabled=true）里，勾选框应该是勾上的。"""

    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(ipfix_enabled=True)
    controller = AppController(cfg)
    window = AppWindow(controller, start_watching=False, start_hidden=True)

    try:
        assert controller.net_repair_enabled() is True
        assert bool(window.netfix_var.get()) is True
    finally:
        window.quit()


def test_portal_refresh_button_next_to_server(config_factory, monkeypatch):
    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(extra='notify:\n  toast: false\n')
    controller = AppController(cfg)
    window = AppWindow(controller, start_watching=False, start_hidden=True)
    called = {}

    def fake_refresh() -> bool:
        called['ok'] = True
        return True

    try:
        # 「认证服务器」一行右边有「刷新」按钮
        assert window.portal_refresh_btn.cget('text') == '刷新'
        monkeypatch.setattr(controller, 'refresh_portal_async', fake_refresh)
        window._on_refresh_portal()
        assert called.get('ok') is True
        assert '正在探测认证地址' in window.log_text.get('1.0', 'end')
    finally:
        window.quit()


def test_wifi_selector_present_and_persists(config_factory, monkeypatch):
    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(extra='notify:\n  toast: false\n')
    controller = AppController(cfg)
    monkeypatch.setattr(
        'campus_network_launcher.wifi.list_profiles', lambda: ['ZJGM-学生']
    )
    window = AppWindow(controller, start_watching=False, start_hidden=True)
    saved = {}

    def fake_set(ssid: str) -> str:
        saved['ssid'] = ssid
        return '已记住「%s」：电脑连上这个 Wi-Fi 时自动登录' % ssid

    try:
        assert str(window.wifi_combo.cget('state')) == 'readonly'
        assert 'ZJGM-学生' in window.wifi_combo['values']
        monkeypatch.setattr(controller, 'set_wifi_ssid', fake_set)
        window.wifi_var.set('ZJGM-学生')
        window._on_wifi_selected()
        assert saved.get('ssid') == 'ZJGM-学生'
        assert '已记住' in window.log_text.get('1.0', 'end')
    finally:
        window.quit()


def test_dns_mode_radios_next_to_net_repair(config_factory, monkeypatch):
    from campus_network_launcher.gui.app import AppWindow
    from campus_network_launcher.gui.controller import AppController

    cfg = config_factory(extra='notify:\n  toast: false\n')
    controller = AppController(cfg)
    window = AppWindow(controller, start_watching=False, start_hidden=True)
    forced = []

    def fake_force(mode: str) -> bool:
        forced.append(mode)
        return True

    try:
        assert window.dns_public_radio.cget('text') == '公共DNS'
        assert window.dns_carrier_radio.cget('text') == '运营商DNS'
        # 与「DNS自动修复」同一行、在其右侧
        assert window.dns_public_radio.winfo_rooty() == window.netfix_check.winfo_rooty()
        assert window.dns_public_radio.winfo_rootx() > window.netfix_check.winfo_rootx()

        monkeypatch.setattr(controller, 'force_dns_async', fake_force)
        window.dns_mode_var.set('public')
        window.dns_public_radio.invoke()
        assert forced == ['public']
    finally:
        window.quit()
