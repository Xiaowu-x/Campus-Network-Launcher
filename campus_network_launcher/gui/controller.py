#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""界面与守护逻辑之间的控制器。

线程模型：

* **主线程**：tkinter 事件循环（只做界面刷新，绝不阻塞）；
* **守护线程**：``Daemon.run()`` 常驻循环，通过 ``stop_event`` 可被立即打断；
* **工作线程**：一次性的登录/断网/状态查询；
* **托盘线程**：pystray 自带消息循环（仅投递请求，不直接碰 tkinter）。

所有跨线程通信都通过 ``queue.Queue`` 完成，界面在 ``poll()`` 中消费。
"""

from __future__ import annotations

import logging
import os
import queue
import threading
import time
from dataclasses import dataclass, field
from typing import Any, Callable, Dict, List, Optional, Tuple

from .. import autostart
from .. import config as config_module
from ..daemon import (
    EVENT_KEEPALIVE,
    EVENT_LOGIN_FAIL,
    EVENT_LOGIN_OK,
    EVENT_LOGOUT_FAIL,
    EVENT_LOGOUT_OK,
    EVENT_NET_REPAIR,
    EVENT_SERVICE_REJECTED,
    EVENT_SERVICE_SUSPECTED,
    EVENT_STATE,
    EVENT_WATCH_STARTED,
    EVENT_WATCH_STOPPED,
    EXIT_OK,
    Daemon,
)
from ..notify import Notifier

log = logging.getLogger(__name__)

# 下拉框里表示“不限制网络”的那一项
WIFI_ANY_LABEL = '（任意网络）'

# 界面请求（由托盘或其它线程发起，主线程执行）
UI_SHOW = 'show'
UI_QUIT = 'quit'
UI_TOGGLE_WATCH = 'toggle_watch'
UI_LOGIN = 'login'
UI_LOGOUT = 'logout'


@dataclass
class UiEvent:
    """投递给界面的事件。"""

    kind: str
    message: str = ''
    data: Dict[str, Any] = field(default_factory=dict)
    timestamp: float = field(default_factory=time.time)

    @property
    def clock(self) -> str:
        return time.strftime('%H:%M:%S', time.localtime(self.timestamp))


class AppController:
    """把 Daemon 的能力包装成界面友好的异步接口。"""

    def __init__(self, cfg: Dict[str, Any], *, logger: Optional[logging.Logger] = None) -> None:
        self.cfg = cfg
        self.log = logger or log
        self.events: 'queue.Queue[UiEvent]' = queue.Queue()
        self.ui_requests: 'queue.Queue[str]' = queue.Queue()

        self._stop_event = threading.Event()
        self._state_lock = threading.Lock()
        self._watch_thread: Optional[threading.Thread] = None
        self._closing = False
        self._worker: Optional[threading.Thread] = None

        self.watch_started_at: Optional[float] = None
        self.online: Optional[bool] = None
        self.online_detail = ''
        self.last_message = '就绪'
        self.failures = 0
        # 界面「公共DNS / 运营商DNS」单选展示的当前档次（'public' / 'carrier' / ''）
        self.dns_mode = ''
        # 手动切换进行中：界面先不要用旧缓存把单选顶回去
        self.dns_switching = False
        self._dns_polling = False
        self._pending_services_done: Optional[Callable[[List[str], str], None]] = None

        notify_cfg = cfg.get('notify', {})
        self.notifier = Notifier(
            toast=bool(notify_cfg.get('toast', True)),
            dialog=False,  # 界面已有提示，不再弹模态框
            quiet=bool(notify_cfg.get('quiet', False)),
            logger=self.log,
        )
        self.daemon = Daemon(cfg, notifier=self.notifier, logger=self.log, listener=self._on_daemon_event)

    # ------------------------------------------------------------------ #
    # 状态
    # ------------------------------------------------------------------ #
    @property
    def server(self) -> str:
        return str(self.cfg['url']['server'])

    @property
    def user_id(self) -> str:
        auto = self.cfg.get('auto') or {}
        if auto.get('enabled'):
            return str(auto.get('user_id') or (self.cfg.get('login_data') or {}).get('userId') or '')
        return str((self.cfg.get('login_data') or {}).get('userId') or '')

    @property
    def config_path(self) -> str:
        return str(self.cfg.get('_config_path') or '')

    def log_file_path(self) -> str:
        """当前使用的日志文件路径。"""

        configured = (self.cfg.get('daemon') or {}).get('log_file')
        if configured:
            return os.path.abspath(str(configured))
        from ..logging_setup import default_log_path

        return default_log_path()

    @property
    def watching(self) -> bool:
        return self._watch_thread is not None and self._watch_thread.is_alive()

    @property
    def busy(self) -> bool:
        return self._worker is not None and self._worker.is_alive()

    @property
    def watch_uptime(self) -> str:
        if not self.watching or self.watch_started_at is None:
            return '-'
        seconds = int(time.time() - self.watch_started_at)
        hours, remainder = divmod(seconds, 3600)
        minutes, secs = divmod(remainder, 60)
        if hours:
            return '%d 小时 %02d 分' % (hours, minutes)
        if minutes:
            return '%d 分 %02d 秒' % (minutes, secs)
        return '%d 秒' % secs

    def state_text(self) -> str:
        if self.online is None:
            return '未知'
        return '已联网' if self.online else '未联网'

    # ------------------------------------------------------------------ #
    # 事件投递
    # ------------------------------------------------------------------ #
    def _post(self, kind: str, message: str = '', **data: Any) -> None:
        self.events.put(UiEvent(kind, message, data))

    def _on_daemon_event(self, event: str, payload: Dict[str, Any]) -> None:
        """Daemon 回调（运行在守护线程）。"""

        with self._state_lock:
            if event == EVENT_STATE:
                self.online = bool(payload.get('online'))
                self.online_detail = str(payload.get('detail') or '')
                self.last_message = '网络' + ('已连接' if self.online else '已断开')
            elif event == EVENT_LOGIN_OK:
                self.online = True
                self.failures = 0
                self.last_message = '认证成功：%s' % (payload.get('message') or '已联网')
            elif event == EVENT_LOGIN_FAIL:
                self.failures = int(payload.get('failures') or 0)
                self.last_message = '认证失败：%s' % (payload.get('message') or '未知错误')
            elif event == EVENT_LOGOUT_OK:
                self.online = False
                self.last_message = '已断网'
            elif event == EVENT_LOGOUT_FAIL:
                self.last_message = '断网失败：%s' % (payload.get('message') or '未知错误')
            elif event == EVENT_WATCH_STARTED:
                self.last_message = '守护模式已启动'
            elif event == EVENT_WATCH_STOPPED:
                self.watch_started_at = None
                self.last_message = '守护模式已停止'
            elif event == EVENT_KEEPALIVE:
                self.last_message = '保活探测完成'
            elif event == EVENT_SERVICE_REJECTED:
                self.last_message = '疑似服务商不正确：%s' % (payload.get('message') or '')
            elif event == EVENT_SERVICE_SUSPECTED:
                self.last_message = '认证成功但网络仍不通，可能是服务商不正确'
            elif event == 'dns_mode':
                self.dns_mode = str(payload.get('mode') or '')
                label = {'public': '公共 DNS（%s）' % '/'.join(self.daemon.repair.backup_dns or []),
                         'carrier': '运营商 DNS（自动获取）'}.get(self.dns_mode, '未知')
                self.last_message = '当前 DNS：%s' % label
            elif event == 'wifi':
                if payload.get('ok'):
                    self.last_message = '已连接到目标网络：%s' % (payload.get('ssid') or '')
                else:
                    self.last_message = '等待连接「%s」（当前：%s）' % (
                        payload.get('ssid') or '',
                        payload.get('current') or '未连接',
                    )
            elif event == EVENT_NET_REPAIR:
                stage = str(payload.get('stage') or '')
                label = '把 IP/DNS 改为自动获取' if stage == 'automatic' else '写回公共 DNS'
                if payload.get('ok'):
                    self.last_message = '已%s：%s' % (label, payload.get('message') or '完成')
                else:
                    self.last_message = '%s失败：%s' % (label, payload.get('message') or '未知原因')

        # payload 里可能自带 message 字段，需要与 _post 的形参区分开
        data = dict(payload)
        summary = str(data.pop('message', '') or self.last_message)
        self._post(event, summary, **data)

    def request_show(self) -> None:
        self.ui_requests.put(UI_SHOW)

    def request_quit(self) -> None:
        self.ui_requests.put(UI_QUIT)

    def request_toggle_watch(self) -> None:
        self.ui_requests.put(UI_TOGGLE_WATCH)

    def poll_ui_request(self) -> Optional[str]:
        try:
            return self.ui_requests.get_nowait()
        except queue.Empty:
            return None

    def poll_event(self) -> Optional[UiEvent]:
        try:
            return self.events.get_nowait()
        except queue.Empty:
            return None

    # ------------------------------------------------------------------ #
    # 后台任务
    # ------------------------------------------------------------------ #
    def _run_worker(self, target: Callable[[], None], name: str, *, pause_watch: bool = False, resume_watch: bool = True) -> bool:
        """启动一次性后台任务；已有任务在跑时返回 False。"""

        if self.busy:
            self.log.debug('已有任务在执行，忽略本次 %s 请求', name)
            return False
        def work() -> None:
            was_watching = pause_watch and self.watching
            watch_thread = self._watch_thread
            if was_watching and watch_thread is not None:
                self.stop_watch()
                watch_thread.join()
                if self._closing:
                    return
                self.daemon = Daemon(self.cfg, notifier=self.notifier, logger=self.log, listener=self._on_daemon_event)
            if self._closing:
                return
            try:
                target()
            except Exception:
                self.log.exception('后台任务异常：%s', name)
                self._post('error', '后台任务执行失败，请查看日志')
            finally:
                if was_watching and resume_watch and not self._closing:
                    self.start_watch()

        self._worker = threading.Thread(target=work, name=name, daemon=True)
        self._worker.start()
        return True

    def login_now(self) -> bool:
        def task() -> None:
            self._post('info', '正在登录认证…')
            code = self.daemon.login_once()
            self._post('done', '登录完成' if code == EXIT_OK else '登录失败')

        return self._run_worker(task, 'eporta-login', pause_watch=True)

    def logout_now(self) -> bool:
        def task() -> None:
            self._post('info', '正在执行断网…')
            code = self.daemon.logout_once()
            self._post('done', '断网完成' if code == EXIT_OK else '断网失败')

        return self._run_worker(task, 'eporta-logout', pause_watch=True, resume_watch=False)

    def refresh_status(self) -> bool:
        def task() -> None:
            info = self.daemon.status()
            with self._state_lock:
                self.online = bool(info.get('online'))
                self.online_detail = str(info.get('online_detail') or '')
                self.last_message = '状态已刷新：%s' % ('已联网' if self.online else '未联网')
            self._post('status', '状态已刷新', **info)

        return self._run_worker(task, 'eporta-status')

    def start_watch(self) -> bool:
        if self.watching or self.needs_profile or self._closing:
            return False
        if self.busy and threading.current_thread() is not self._worker:
            return False
        self._stop_event.clear()
        self.daemon = Daemon(
            self.cfg,
            notifier=self.notifier,
            logger=self.log,
            listener=self._on_daemon_event,
            stop_event=self._stop_event,
        )
        self.daemon.failures = self.failures
        self.watch_started_at = time.time()

        def task() -> None:
            try:
                self.daemon.run()
            except Exception as exc:  # pragma: no cover - 兜底
                self.log.exception('守护线程异常退出')
                self._post('error', '守护模式异常退出：%s' % exc)
            finally:
                self.watch_started_at = None
                self._post('watch_stopped', '守护模式已停止')

        self._watch_thread = threading.Thread(target=task, name='eporta-watch', daemon=True)
        self._watch_thread.start()
        self.last_message = '守护模式已启动'
        self._post('watch_started', '守护模式已启动')
        return True

    def stop_watch(self) -> bool:
        if not self.watching:
            return False
        self.daemon.request_stop()
        return True

    def toggle_watch(self) -> None:
        if self.watching:
            self.stop_watch()
        else:
            self.start_watch()

    # ------------------------------------------------------------------ #
    # 首次设置向导
    # ------------------------------------------------------------------ #
    @property
    def needs_profile(self) -> bool:
        """配置里是否还没有账号信息（需要弹首次设置向导）。"""

        return bool(self.cfg.get('_needs_profile')) or config_module.is_profile_incomplete(self.cfg)

    def current_service(self) -> str:
        return str((self.cfg.get('auto') or {}).get('service') or '').strip()

    def service_options(self) -> List[str]:
        """可选服务商列表：优先用配置里缓存的，否则用内置兜底。"""

        auto = self.cfg.get('auto') or {}
        options = [str(item).strip() for item in (auto.get('service_options') or []) if str(item or '').strip()]
        if options:
            return options
        from .dialogs import FALLBACK_SERVICES

        return list(FALLBACK_SERVICES)

    def _remember_service_options(self, services: List[str]) -> None:
        auto = self.cfg.setdefault('auto', {})
        cleaned = [str(item).strip() for item in (services or []) if str(item or '').strip()]
        if cleaned:
            auto['service_options'] = cleaned

    def fetch_services_async(self, done: Callable[[List[str], str], None]) -> bool:
        """后台抓取服务商列表；完成后在主线程调用 ``done(services, error)``。

        实现方式：工作线程把结果投递成事件，界面在 _pump 里通过 ``poll_service_result`` 取走，
        这里额外记录 ``done`` 回调，由界面的 _handle_event 消费。
        """

        def task() -> None:
            from ..portal import fetch_service_options

            try:
                services, error = fetch_service_options(self.cfg, logger=self.log)
            except Exception as exc:  # pragma: no cover - 兜底
                services, error = [], '%s: %s' % (type(exc).__name__, exc)
            if services:
                self._remember_service_options(services)
            with self._state_lock:
                self._pending_services_done = done
            self._post(
                'services',
                ('已获取 %d 个服务商' % len(services)) if services else ('获取服务商失败：%s' % error),
                services=list(services),
                error=error,
            )

        return self._run_worker(task, 'eporta-services')

    def take_services_callback(self) -> Optional[Callable[[List[str], str], None]]:
        """取出并清空等待中的服务商列表回调（界面收到 services 事件时调用）。"""

        with self._state_lock:
            callback = self._pending_services_done
            self._pending_services_done = None
        return callback

    def save_profile(self, user_id: str, password: str, service: str, options: List[str]) -> str:
        """保存首次设置填写的账号信息（含服务商），返回给用户看的提示。"""

        from .. import config as config_module

        fields = config_module.build_profile_fields(user_id, password, service, options)
        try:
            _path, backup = config_module.update_auto_fields(self.config_path, fields)
        except config_module.ConfigError as exc:
            self.log.error('保存账号信息失败：%s', exc)
            return '保存失败：%s' % exc

        self.cfg.setdefault('auto', {}).update(fields)
        login_data = self.cfg.get('login_data')
        if isinstance(login_data, dict):
            login_data['userId'] = fields['user_id']
        self.cfg['_needs_profile'] = False
        self.log.info('已保存账号信息（服务商：%s）', service or '默认')
        suffix = '，原配置已备份' if backup else ''
        return '已保存账号信息（服务商：%s）%s' % (service or '默认', suffix)

    def apply_service(self, service: str) -> str:
        """把用户新选的服务商写入配置，并在守护中立即重试。"""

        from .. import config as config_module

        try:
            _path, _backup = config_module.update_auto_fields(self.config_path, {'service': service})
        except config_module.ConfigError as exc:
            self.log.error('保存服务商失败：%s', exc)
            return '保存服务商失败：%s' % exc

        self.cfg.setdefault('auto', {})['service'] = str(service or '').strip()
        was_watching = self.watching
        if was_watching:
            self.stop_watch()
        self.daemon.update_service(service)
        if was_watching:
            self.start_watch()
        self.log.info('服务商已切换为「%s」%s', service, '，正在重新连接' if was_watching else '')
        return '服务商已改为「%s」%s' % (service, '，正在重新连接…' if was_watching else '，将在下次登录时生效')

    def reload_config(self) -> str:
        """重新加载配置文件并重建守护（首次设置保存后调用）。"""

        from .. import config as config_module

        if self.watching:
            return '重新加载配置失败：请先停止守护'
        try:
            new_cfg = config_module.load_config(self.config_path, allow_incomplete=True)
        except config_module.ConfigError as exc:
            self.log.error('重新加载配置失败：%s', exc)
            return '重新加载配置失败：%s' % exc

        self.cfg = new_cfg
        self.daemon = Daemon(new_cfg, notifier=self.notifier, logger=self.log, listener=self._on_daemon_event)
        self.log.info('配置已重新加载（需要首次设置：%s）', new_cfg.get('_needs_profile'))
        return '配置已重新加载'

    # ------------------------------------------------------------------ #
    # 自动配置（首次运行自动获取参数并写回 config.yml）
    # ------------------------------------------------------------------ #
    def needs_auto_setup(self) -> bool:
        """是否需要首次自动获取参数：启用了免抓包、有密码、但还没有抓包参数。"""

        auto = self.cfg.get('auto') or {}
        if not bool(auto.get('enabled')):
            return False
        if not str(auto.get('password') or '').strip():
            return False
        if not str(auto.get('user_id') or (self.cfg.get('login_data') or {}).get('userId') or '').strip():
            return False
        return not str((self.cfg.get('login_data') or {}).get('queryString') or '').strip()

    def auto_setup(self) -> bool:
        """在后台执行自动配置，成功后会覆盖写入 config.yml（带备份）。"""

        def task() -> None:
            from .. import config as config_module
            from ..portal import PortalDiscovery

            auto = self.cfg.get('auto') or {}
            login_data = self.cfg.get('login_data') or {}
            user_id = str(auto.get('user_id') or login_data.get('userId') or '')
            password = str(auto.get('password') or '')
            service = str(auto.get('service') or '')
            self._post('info', '正在访问学校认证页，自动获取参数…')
            try:
                discovery = PortalDiscovery(
                    probes=self.cfg['network']['probes'],
                    timeout=self.cfg['network']['timeout'],
                    logger=self.log,
                )
                from ..portal import _portal_url_from_config

                try:
                    discovered = discovery.setup_config(
                        user_id, password, service, portal_url=_portal_url_from_config(self.cfg)
                    )
                except Exception as exc:
                    if not (self.daemon.repair.enabled and self.daemon.recover_network('获取认证参数失败')):
                        raise
                    self._post('info', '已把 IP/DNS 改为自动获取，重新获取认证参数…')
                    discovered = discovery.setup_config(user_id, password, service)
                new_cfg = config_module.build_config_from_discovery(discovered, auto_cfg=auto, base_cfg=self.cfg)
                path, backup = config_module.save_config(
                    self.config_path,
                    new_cfg,
                    header=config_module.discovered_header(discovered),
                )
            except Exception as exc:
                self.log.warning('自动配置失败：%s', exc)
                self._post('error', '自动获取参数失败：%s' % exc)
                return

            reload_message = self.reload_config()
            if '失败' in reload_message:
                self._post('error', reload_message)
                return
            details = discovered.get('details') or {}
            message = '已自动获取参数并写入配置（服务器 %s，运营商 %s，备份 %s）' % (
                (discovered.get('url') or {}).get('server', '-'),
                details.get('service_used') or '-',
                backup or '无',
            )
            self.log.info('%s', message)
            self._post('auto_setup_ok', message, path=path, backup=backup)

        return self._run_worker(task, 'eporta-auto-setup', pause_watch=True)

    # ------------------------------------------------------------------ #
    # 系统设置：屏蔽开机认证弹窗
    # ------------------------------------------------------------------ #
    def suppress_portal_popup_enabled(self) -> bool:
        """当前是否已屏蔽 Windows 开机认证弹窗（以注册表为准）。"""

        from .. import winutil

        value = winutil.active_probing_enabled()
        return value is False

    def set_suppress_portal_popup(self, enabled: bool) -> Tuple[bool, str]:
        """开/关屏蔽开机弹窗。返回 (是否成功, 提示文本)。"""

        from .. import winutil

        ok, message = winutil.set_active_probing(not enabled)
        if ok:
            self.cfg.setdefault('system', {})['suppress_portal_popup'] = bool(enabled)
            self.log.info('屏蔽开机弹窗：%s', '已开启' if enabled else '已关闭')
        return ok, message

    # ------------------------------------------------------------------ #
    # 系统设置：登录失败时自动修复 IP / DNS
    # ------------------------------------------------------------------ #
    def net_repair_enabled(self) -> bool:
        """是否启用「登录失败自动把 IP/DNS 改为自动获取」。"""

        return bool((self.cfg.get('ipfix') or {}).get('enabled'))

    def set_net_repair(self, enabled: bool) -> str:
        """开关自动修复并写入配置文件（不重启，立即生效）。"""

        try:
            _path, backup = config_module.update_option_field(
                self.config_path, 'ipfix', 'enabled', bool(enabled)
            )
        except config_module.ConfigError as exc:
            self.log.error('保存自动修复设置失败：%s', exc)
            return '保存失败：%s' % exc

        self.cfg.setdefault('ipfix', {})['enabled'] = bool(enabled)
        self.daemon.set_net_repair_enabled(enabled)
        suffix = '，原配置已备份' if backup else ''
        if enabled:
            servers = '/'.join((self.cfg.get('ipfix') or {}).get('backup_dns') or [])
            return ('已开启自动修复：登录失败 / 连不上认证服务器 / 刷新不到认证地址时，'
                    '把 IP/DNS 改为自动获取，认证成功后再写回 DNS %s%s') % (
                servers or '-',
                suffix,
            )
        return '已关闭登录失败自动修复 IP/DNS%s' % suffix

    # ------------------------------------------------------------------ #
    # 手动切换 DNS（公共 / 运营商）与实时展示当前档次
    # ------------------------------------------------------------------ #
    def refresh_dns_mode_async(self) -> bool:
        """后台读一次当前 DNS 档次（界面定时调用；读的是网卡实际配置）。

        用独立线程，不占用 ``busy`` 通道，避免每 2 秒的轮询把登录/切换按钮顶成不可用；
        只有档次真的变化时才发事件（避免日志被刷屏）。
        """

        if self._dns_polling or self.dns_switching:
            return False

        def task() -> None:
            try:
                mode = self.daemon.dns_mode()
            except Exception as exc:  # pragma: no cover - 环境异常
                self.log.debug('读取 DNS 档次失败：%s', exc)
                return
            finally:
                self._dns_polling = False
            if mode != self.dns_mode:
                self.dns_mode = mode
                self._post('dns_mode', mode=mode)

        self._dns_polling = True
        threading.Thread(target=task, name='eporta-dns-mode', daemon=True).start()
        return True

    def force_dns_async(self, mode: str) -> bool:
        """后台强制切换 DNS：'public' 写回公共 DNS，'carrier' 改为自动获取。"""

        def task() -> None:
            try:
                ok, message = self.daemon.force_dns_mode(mode)
                self.dns_mode = self.daemon.dns_mode()
                self._post('dns_force', message, ok=ok, mode=mode)
            finally:
                self.dns_switching = False

        # 暂停守护再切，避免守护同时也在改网卡（两边抢着写 DNS）
        if not self._run_worker(task, 'eporta-dns-force', pause_watch=True):
            return False
        self.dns_switching = True
        return True

    # ------------------------------------------------------------------ #
    # 只在指定 Wi-Fi 上自动登录
    # ------------------------------------------------------------------ #
    def wifi_ssid(self) -> str:
        """配置里记下的目标 Wi-Fi（空串 = 不限制）。"""

        return str((self.cfg.get('wifi') or {}).get('ssid') or '').strip()

    def current_ssid(self) -> str:
        """当前连接的 Wi-Fi 名称（读不到返回空串）。"""

        from .. import wifi

        try:
            return wifi.current_ssid()
        except Exception as exc:  # pragma: no cover - 环境异常
            self.log.debug('读取当前 Wi-Fi 失败：%s', exc)
            return ''

    def wifi_options(self) -> List[str]:
        """下拉框选项：不限网络 + 本机已保存的 Wi-Fi（当前目标即使没保存也列出来）。"""

        from .. import wifi

        options = [WIFI_ANY_LABEL]
        try:
            profiles = wifi.list_profiles()
        except Exception as exc:  # pragma: no cover - 环境异常
            self.log.debug('枚举已保存的 Wi-Fi 失败：%s', exc)
            profiles = []
        target = self.wifi_ssid()
        if target and target not in profiles:
            profiles.insert(0, target)
        options.extend(profiles)
        return options

    def set_wifi_ssid(self, ssid: str) -> str:
        """记住目标 Wi-Fi 并立即生效（写 config.yml，原文件备份）。"""

        name = '' if str(ssid or '').strip() in ('', WIFI_ANY_LABEL) else str(ssid).strip()
        try:
            _path, backup = config_module.update_sections(self.config_path, {'wifi': {'ssid': name}})
        except config_module.ConfigError as exc:
            self.log.error('保存自动登录网络失败：%s', exc)
            return '保存自动登录网络失败：%s' % exc

        self.cfg.setdefault('wifi', {})['ssid'] = name
        self.daemon.set_wifi_ssid(name)
        suffix = '，原配置已备份' if backup else ''
        if not name:
            return '已改为在任意网络自动登录%s' % suffix
        return '已记住「%s」：电脑连上这个 Wi-Fi 时自动登录%s' % (name, suffix)

    # ------------------------------------------------------------------ #
    # 重新探测认证地址（初次运行拿不到地址、或换网络后地址变了）
    # ------------------------------------------------------------------ #
    def refresh_portal_async(self) -> bool:
        """后台重新探测认证页地址，成功后写回配置并重建守护。

        Returns:
            bool: 是否已启动后台任务（已有任务在执行时返回 False）。
        """

        def task() -> None:
            from ..portal import PortalDiscovery

            self._post('info', '正在重新探测校园网认证地址…')
            discovery = PortalDiscovery(
                probes=self.cfg.get('network', {}).get('probes'),
                timeout=self.cfg.get('network', {}).get('timeout', 3),
                logger=self.log,
            )
            try:
                location = discovery.detect_location()
            except Exception as exc:  # pragma: no cover - 探测异常
                self._post('portal_refresh_fail', '探测认证地址失败：%s' % exc)
                return

            if location is None:
                self._post('portal_refresh_fail', '当前已联网，网关不会返回认证页；断网后再刷新即可')
                return
            if not location:
                # 开关开启时：连不上网关多半是 DNS 被改成公共 DNS，改自动后再试一次
                if self.daemon.repair.enabled and self.daemon.recover_network('刷新不到认证地址'):
                    self._post('info', '已把 IP/DNS 改为自动获取，重新探测认证地址…')
                    try:
                        location = discovery.detect_location()
                    except Exception:
                        location = ''
                if not location:
                    self._post(
                        'portal_refresh_fail',
                        '未能从网关获取认证页地址：请确认已连接校园网且尚未认证；'
                        '已开启「DNS自动修复」时可稍后重试（会自动改回自动获取 DNS）',
                    )
                    return

            info = discovery.build_info(location)
            # 先真打开一次认证页：验证地址可用，并把 HTML 里的 wlanuserip / mac 补全
            try:
                page = discovery.open_portal(info)
            except Exception as exc:
                self._post('portal_refresh_fail', '已探测到认证页地址，但打不开认证页：%s' % exc)
                return
            extra = discovery.parse_portal_params(page)
            if extra:
                info = info.with_extra_params(extra)
            updates: Dict[str, Dict[str, Any]] = {
                'url': {'server': info.server},
                'headers': {'Referer': info.portal_url},
                # 新地址拿不到查询串时也要清空旧的，避免与上一网络环境的参数混用
                'login_data': {'queryString': info.encoded_query},
            }
            try:
                _path, backup = config_module.update_sections(self.config_path, updates)
            except config_module.ConfigError as exc:
                self._post('portal_refresh_fail', '已探测到认证地址，但写入配置失败：%s' % exc)
                return

            self.cfg.setdefault('url', {})['server'] = info.server
            self.cfg.setdefault('headers', {})['Referer'] = info.portal_url
            self.cfg.setdefault('login_data', {})['queryString'] = info.encoded_query
            self.daemon = Daemon(self.cfg, notifier=self.notifier, logger=self.log, listener=self._on_daemon_event)
            self.daemon.failures = self.failures
            message = '已更新认证地址：%s%s' % (info.server, '（原配置已备份）' if backup else '')
            self.log.info('%s', message)
            self._post('portal_refresh_ok', message, server=info.server, portal_url=info.portal_url)

        return self._run_worker(task, 'eporta-portal-refresh', pause_watch=True)

    # ------------------------------------------------------------------ #
    # 一键执行（保存配置后在当前进程内初始化）
    # ------------------------------------------------------------------ #
    def bootstrap_first_run(self) -> bool:
        """一键执行：获取并应用认证配置；已在线时不主动断网。"""

        def task() -> None:
            from .. import config as config_module
            from ..portal import PortalDiscovery, _portal_url_from_config

            auto = self.cfg.get('auto') or {}
            login_data = self.cfg.get('login_data') or {}
            user_id = str(auto.get('user_id') or login_data.get('userId') or '')
            password = str(auto.get('password') or '')
            service = str(auto.get('service') or '')
            if not user_id or not password:
                self._post('bootstrap_fail', '一键执行失败：缺少学号或密码')
                return

            if self.daemon.wifi_ssid and not self.daemon.wifi_ready():
                self._post(
                    'bootstrap_fail',
                    '当前不在目标 Wi-Fi「%s」，已跳过自动初始化；连上该网络后再点「一键执行」' % self.daemon.wifi_ssid,
                )
                return

            self._post('bootstrap_progress', '一键执行：检测当前网络状态…')
            try:
                online = bool(self.daemon.status().get('online'))
            except Exception as exc:  # pragma: no cover - 探测异常
                self.log.warning('检测网络状态失败：%s', exc)
                online = False

            discovery = PortalDiscovery(
                probes=self.cfg['network']['probes'],
                timeout=self.cfg['network']['timeout'],
                logger=self.log,
            )

            discovered = None
            if online and not _portal_url_from_config(self.cfg):
                self._post('bootstrap_ok', '当前已联网，账号已保存；下次需要认证时自动获取参数。')
                return
            if online:
                self._post('bootstrap_progress', '一键执行：已联网，尝试在线获取认证参数…')
                try:
                    discovered = discovery.setup_config(
                        user_id, password, service, portal_url=_portal_url_from_config(self.cfg)
                    )
                except Exception:
                    self._post('bootstrap_ok', '当前已联网，暂未取得认证参数；保留连接，等待下次认证。')
                    return
            else:
                self._post('bootstrap_progress', '一键执行：未联网，直接获取认证参数…')
                try:
                    discovered = discovery.setup_config(user_id, password, service)
                except Exception as exc:
                    # 开关开启时：连不上网关通常是 DNS 被改成公共 DNS，改自动后重试一次
                    if not (self.daemon.repair.enabled and self.daemon.recover_network('获取认证参数失败')):
                        self._post('bootstrap_fail', '一键执行失败：%s' % exc)
                        return
                    self._post('bootstrap_progress', '一键执行：已把 IP/DNS 改为自动获取，重试获取参数…')
                    try:
                        discovered = discovery.setup_config(user_id, password, service)
                    except Exception as retry_exc:
                        self._post('bootstrap_fail', '一键执行失败：%s' % retry_exc)
                        return

            self._post('bootstrap_progress', '一键执行：写入认证参数…')
            try:
                new_cfg = config_module.build_config_from_discovery(discovered, auto_cfg=auto, base_cfg=self.cfg)
                _path, backup = config_module.save_config(
                    self.config_path,
                    new_cfg,
                    header=config_module.discovered_header(discovered),
                )
            except Exception as exc:
                self._post('bootstrap_fail', '一键执行失败：写入配置出错：%s' % exc)
                return

            message = self.reload_config()
            if '失败' in message:
                self._post('bootstrap_fail', message)
                return
            if online:
                self._post('bootstrap_ok', '一键执行完成：认证参数已保存，保留现有联网状态。')
                return
            self._post('bootstrap_progress', '一键执行：正在登录认证…')
            try:
                code = self.daemon.login_once()
            except Exception as exc:  # pragma: no cover
                self._post('bootstrap_fail', '一键执行失败：登录异常：%s' % exc)
                return

            details = discovered.get('details') or {}
            if code == EXIT_OK:
                source = '在线取参' if details.get('source') == 'online' else '断网取参'
                self._post(
                    'bootstrap_ok',
                    '一键执行完成：已联网（%s，服务商 %s，备份 %s）'
                    % (source, details.get('service_used') or '-', backup or '无'),
                )
            else:
                self._post('bootstrap_fail', '一键执行：参数已写入，但登录未成功，可稍后点「立即登录」重试')

        return self._run_worker(task, 'eporta-bootstrap', pause_watch=True)

    # ------------------------------------------------------------------ #
    # 开机自启
    # ------------------------------------------------------------------ #
    def autostart_method(self) -> str:
        return autostart.current_method(self.cfg)

    def autostart_enabled(self) -> bool:
        try:
            return autostart.is_installed(self.autostart_method())
        except Exception as exc:  # pragma: no cover
            self.log.debug('查询开机自启状态失败：%s', exc)
            return False

    def set_autostart(self, enabled: bool) -> str:
        """开启/关闭开机自启，返回给用户看的提示文本。"""

        method = self.autostart_method()
        try:
            if enabled:
                where = autostart.install(method, args=autostart.current_args(self.cfg))
                return '已设置开机自启（%s）\n%s' % (method, where)
            removed = autostart.uninstall(method)
            return '已取消开机自启（%s）' % ('成功' if removed else '未找到自启项')
        except Exception as exc:
            self.log.error('设置开机自启失败：%s', exc)
            return '设置开机自启失败：%s' % exc

    # ------------------------------------------------------------------ #
    # 关闭
    # ------------------------------------------------------------------ #
    def shutdown(self, timeout: float = 5.0) -> None:
        """停止守护线程并等待退出。"""

        self._closing = True
        self.stop_watch()
        thread = self._watch_thread
        if thread is not None and thread.is_alive():
            thread.join(timeout=timeout)
        self._watch_thread = None


def summarize_probes(probes: List[Any]) -> str:
    """把探测配置整理成一行可读文本。"""

    parts = []
    for item in probes:
        if isinstance(item, dict):
            parts.append(str(item.get('url') or ''))
        else:
            parts.append(str(item))
    return ' / '.join(part for part in parts if part)
