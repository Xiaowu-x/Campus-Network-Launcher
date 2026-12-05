#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""守护循环：掉线自动重连 + 保活 + 失败指数退避。

设计要点（针对真实校园网环境）：

* **不在离线时盲目重试**：先确认认证服务器可达，避免无意义的请求；
* **指数退避**：登录失败后等待时间翻倍递增，默认上限 5 分钟，
  避免因参数错误被学校认证系统临时封禁（上游 README 提到过 3-5 分钟封禁）；
* **可注入时钟与 sleep**：便于单元测试在不联网的情况下验证状态机；
* **可注入 stop_event 与 listener**：供可视化界面即时停止并接收状态事件；
* **单次模式保留上游行为**：已联网时询问是否断网。
"""

from __future__ import annotations

import logging
import threading
import time
from typing import Any, Callable, Dict, List, Optional

from . import config as config_module, network, wifi, winutil
from .eportal import AuthResult, EportalClient
from .netcfg import DNS_MODE_CARRIER, DNS_MODE_PUBLIC, IPv4Repair, describe_dns
from .notify import Notifier

log = logging.getLogger(__name__)

EXIT_OK = 0
EXIT_AUTH_FAILED = 2

_MAX_BACKOFF_EXPONENT = 20

# 事件名（界面/托盘据此展示状态）
EVENT_STATE = 'state'
EVENT_WATCH_STARTED = 'watch_started'
EVENT_WATCH_STOPPED = 'watch_stopped'
EVENT_LOGIN_OK = 'login_ok'
EVENT_LOGIN_FAIL = 'login_fail'
EVENT_LOGOUT_OK = 'logout_ok'
EVENT_LOGOUT_FAIL = 'logout_fail'
EVENT_KEEPALIVE = 'keepalive'
EVENT_SERVICE_REJECTED = 'service_rejected'
EVENT_SERVICE_SUSPECTED = 'service_suspected'
# 本机 IP / DNS 的自动修复（登录失败 → 改自动；认证成功 → 写回指定 DNS）
EVENT_NET_REPAIR = 'net_repair'
# Wi-Fi 门禁：只在用户指定的网络上自动登录
EVENT_WIFI = 'wifi'
# 界面上的 DNS 档次变化（公共 DNS / 运营商 DNS）
EVENT_DNS_MODE = 'dns_mode'
# 用户手动强制切 DNS 后，暂停自动修复的时长（秒）
DNS_SUPPRESS_SECONDS = 300.0
# 尝试主动连接目标 Wi-Fi 的最小间隔（秒）
WIFI_CONNECT_INTERVAL = 60.0
# 连接失败后的退避上限（秒）与连续失败多少次后临时不再限制网络
WIFI_CONNECT_BACKOFF_MAX = 300.0
WIFI_CONNECT_FAILURE_LIMIT = 3
# 临时降级（按任意网络处理）的时长（秒）
WIFI_DEGRADE_SECONDS = 1800.0
# “当前不在目标网络”日志的最小间隔（秒），避免刷屏
WIFI_NOTE_INTERVAL = 300.0
# 两次自动网络修复之间的最小间隔（秒）：修复要提权，不能频繁弹 UAC
RECOVER_MIN_INTERVAL = 600.0
# 改成自动获取后，等“能连上认证服务器/联网”的最长时间（秒）
RECOVER_STABLE_TIMEOUT = 30.0
RECOVER_STABLE_POLL = 2.0

# 进程级限频：None 个 Daemon 实例（界面刷新会重建 Daemon）共用同一个名额，
# 否则“刷新 → 重建 → 再刷新”会绕过间隔限制、反复弹 UAC。
_RECOVER_LOCK = threading.Lock()
_LAST_RECOVER_AT = float('-inf')


def _reserve_recover_slot(now: float) -> bool:
    """占用一次修复名额；距上次不足 ``RECOVER_MIN_INTERVAL`` 时返回 False。"""

    global _LAST_RECOVER_AT
    with _RECOVER_LOCK:
        if (now - _LAST_RECOVER_AT) < RECOVER_MIN_INTERVAL:
            return False
        _LAST_RECOVER_AT = now
        return True


_DNS_SUPPRESS_LOCK = threading.Lock()
_DNS_SUPPRESS_UNTIL = float('-inf')


def suppress_dns_auto(now: float, seconds: float = 300.0) -> None:
    """手动切 DNS 后暂停自动改 DNS（进程级，Daemon 重建也有效）。"""

    global _DNS_SUPPRESS_UNTIL
    with _DNS_SUPPRESS_LOCK:
        _DNS_SUPPRESS_UNTIL = now + max(seconds, 0.0)


def dns_auto_suppressed(now: float) -> float:
    """返回距抑制结束还剩多少秒（<=0 表示未抑制）。"""

    with _DNS_SUPPRESS_LOCK:
        return _DNS_SUPPRESS_UNTIL - now


def reset_dns_suppress() -> None:
    """清空抑制记录（测试用）。"""

    global _DNS_SUPPRESS_UNTIL
    with _DNS_SUPPRESS_LOCK:
        _DNS_SUPPRESS_UNTIL = float('-inf')


def reset_recover_slot() -> None:
    """清空限频记录（测试用，正式流程不需要）。"""

    global _LAST_RECOVER_AT
    with _RECOVER_LOCK:
        _LAST_RECOVER_AT = float('-inf')
# 认证成功后多久内仍不通，才认定为疑似服务商不对（秒）
SUSPECT_WINDOW_SECONDS = 90


class Daemon:
    """认证守护进程。"""

    def __init__(
        self,
        cfg: Dict[str, Any],
        client: Optional[EportalClient] = None,
        *,
        notifier: Optional[Notifier] = None,
        logger: Optional[logging.Logger] = None,
        sleep: Callable[[float], None] = time.sleep,
        now: Callable[[], float] = time.monotonic,
        online_probe: Optional[Callable[[], network.ProbeResult]] = None,
        reach_probe: Optional[Callable[[], bool]] = None,
        ask_disconnect: Optional[Callable[[], bool]] = None,
        listener: Optional[Callable[[str, Dict[str, Any]], None]] = None,
        stop_event: Optional[threading.Event] = None,
        repair: Optional[Any] = None,
    ) -> None:
        daemon_cfg = cfg.get('daemon', {})
        self.cfg = cfg
        self.log = logger or log
        self._client = client or EportalClient(cfg, logger=self.log)
        self._notifier = notifier or Notifier(
            toast=cfg.get('notify', {}).get('toast', True),
            dialog=cfg.get('notify', {}).get('dialog', False),
            quiet=cfg.get('notify', {}).get('quiet', False),
            logger=self.log,
        )
        # 提供了 stop_event 时，等待过程可被立即打断（界面点击"停止守护"）
        self._sleep = stop_event.wait if stop_event is not None else sleep
        self._now = now
        self._stop = False
        self._stop_event = stop_event
        self.listener = listener
        self._last_online: Optional[bool] = None

        self.server = str(cfg['url']['server'])
        self.probes = list(cfg.get('network', {}).get('probes') or network.DEFAULT_PROBES)
        self.probe_timeout = float(cfg.get('network', {}).get('timeout', 3) or 3)

        self.check_school_network = bool(cfg.get('funtion', {}).get('check_school_network', True))
        self.disconnect_network = bool(cfg.get('funtion', {}).get('disconnect_network', True))

        # 免抓包模式：登录时自动从认证页发现参数，不依赖抓包得到的 cookie/queryString
        self.auto_enabled = bool((cfg.get('auto') or {}).get('enabled'))
        self._auto_portal: Optional[Any] = None
        if self.auto_enabled:
            from .portal import PortalDiscovery

            self._auto_portal = PortalDiscovery(probes=self.probes, timeout=self.probe_timeout, logger=self.log)

        self.check_interval = float(daemon_cfg.get('check_interval', 30) or 30)
        self.keepalive_interval = float(daemon_cfg.get('keepalive_interval', 0) or 0)
        self.retry_interval = float(daemon_cfg.get('retry_interval', 5) or 5)
        self.max_retry_interval = float(daemon_cfg.get('max_retry_interval', 300) or 300)
        self.cooldown_after_failures = int(daemon_cfg.get('cooldown_after_failures', 0) or 0)
        self.cooldown = float(daemon_cfg.get('cooldown', 180) or 0)

        self._online_probe = online_probe or self._default_online_probe
        self._reach_probe = reach_probe or self._default_reach_probe
        self._ask_disconnect = ask_disconnect or self._default_ask_disconnect

        self.failures = 0
        self._last_keepalive = self._now()
        # 已提示过的服务商（避免反复弹窗）与最近一次的服务商列表
        self._service_prompted: set = set()
        self._last_services: List[str] = []
        self._service_suspected: set = set()
        self._login_ok_at: Optional[float] = None
        self._unreachable_after_login = 0

        # 本机 IP/DNS 修复：同一轮连续失败里只动一次系统设置，避免反复弹 UAC；
        # 一旦登录成功就重置，下次掉线可以再修一次。
        self.repair = repair if repair is not None else IPv4Repair(cfg, logger=self.log)
        self._net_reset_done = False

        # 只在指定 Wi-Fi 上自动登录（ssid 为空 = 不限制）
        wifi_cfg = cfg.get('wifi') or {}
        self.wifi_ssid = str(wifi_cfg.get('ssid') or '').strip()
        self.wifi_auto_connect = bool(wifi_cfg.get('auto_connect', True))
        self._last_wifi_attempt = float('-inf')
        self._last_wifi_note = float('-inf')
        self._wifi_probe_failures = 0
        # 连接目标网络的连续失败次数、上次退避时长、临时降级截止时间
        self._wifi_connect_failures = 0
        self._wifi_connect_backoff = WIFI_CONNECT_INTERVAL
        self._wifi_gate_until = float('-inf')
        self._last_recover_at = float('-inf')
        # 已经改成自动获取、但还没到“认证成功/确认已联网”的时候，公共 DNS 先不写回
        self._dns_pending_restore = False
        # 用户手动点「公共DNS / 运营商DNS」后，在这之前不自动改 DNS
        self._dns_suppressed_until = float('-inf')

    # ------------------------------------------------------------------ #
    # 默认探测实现
    # ------------------------------------------------------------------ #
    def _default_online_probe(self) -> network.ProbeResult:
        return network.is_online(self.probes, self.probe_timeout)

    @property
    def has_saved_server(self) -> bool:
        """模板中的地址不是认证服务器，不能用于认证或断网请求。"""
        return bool(self.server and self.server.rstrip('/') != 'http://127.0.0.1')

    def _default_reach_probe(self) -> bool:
        return self.has_saved_server and network.can_reach(self.server, self.probe_timeout)

    def _default_ask_disconnect(self) -> bool:
        return winutil.ask_yes_no('设备目前已联网，是否需要断网？', '网络已连接')

    # ------------------------------------------------------------------ #
    # 生命周期与事件
    # ------------------------------------------------------------------ #
    def request_stop(self) -> None:
        """请求退出守护循环（供信号处理与界面调用）。"""

        self._stop = True
        if self._stop_event is not None:
            try:
                self._stop_event.set()
            except Exception:  # pragma: no cover
                pass
        self.log.info('收到停止请求，正在退出守护循环…')

    @property
    def stopping(self) -> bool:
        return self._stop

    def _emit(self, event: str, **payload: Any) -> None:
        """把事件推送给外部监听者（界面/托盘）。"""

        if self.listener is None:
            return
        try:
            self.listener(event, payload)
        except Exception as exc:  # pragma: no cover - 监听者异常不影响守护逻辑
            self.log.debug('事件回调异常：%s', exc)

    def _emit_state(self, probe: network.ProbeResult) -> None:
        """状态发生变化时才通知外部，避免刷屏。"""

        if self._last_online != probe.online:
            self._last_online = probe.online
            self._emit(EVENT_STATE, online=probe.online, detail=probe.detail)

    # ------------------------------------------------------------------ #
    # 登录入口（自动选择免抓包或抓包配置）
    # ------------------------------------------------------------------ #
    def _login(self) -> AuthResult:
        """执行一次登录；免抓包模式下会先自动发现认证参数。"""

        if config_module.is_profile_incomplete(self.cfg):
            return AuthResult(False, error='请先完成账号设置')
        if self._auto_portal is None:
            if not self.has_saved_server:
                return AuthResult(False, error='尚未获取认证服务器地址，请先完成自动配置')
            return self._client.login()

        auto = self.cfg.get('auto') or {}
        user_id = str(auto.get('user_id') or (self.cfg.get('login_data') or {}).get('userId') or '')
        password = str(auto.get('password') or '')
        service = str(auto.get('service') or '')
        try:
            if not self.has_saved_server:
                if self._online_probe().online:
                    return AuthResult(True, 'success', '当前已联网，待下次需要认证时获取参数')
                discovered = self._auto_portal.setup_config(user_id, password, service)
                new_cfg = config_module.build_config_from_discovery(discovered, auto_cfg=auto, base_cfg=self.cfg)
                path = self.cfg.get('_config_path')
                if path:
                    config_module.save_config(path, new_cfg, header=config_module.discovered_header(discovered))
                self.cfg.update(new_cfg)
                self.server = str(self.cfg['url']['server'])
                self._client = EportalClient(self.cfg, logger=self.log)
            return self._auto_portal.login(user_id, password, service)
        except Exception as exc:
            message = '%s: %s' % (type(exc).__name__, exc)
            self.log.warning('免抓包登录失败：%s', message)
            return AuthResult(False, status=None, error=message)

    # ------------------------------------------------------------------ #
    # 登录失败时的本机 IP / DNS 自修复
    # ------------------------------------------------------------------ #
    def _login_with_repair(self) -> AuthResult:
        """登录；失败时先把本机 IP 与 DNS 改成自动获取，再重试一次。

        背景：校园网 DNS 会屏蔽 GitHub 等站点，把 DNS 换成公共 DNS 后认证页又
        打不开，于是自动登录会一直失败。这里的顺序是：登录失败 → 改成自动获取
        → 等 DHCP 重新下发配置 → 再登录一次 → 成功后把 DNS 写回公共 DNS。

        同一条失败链只改一次系统设置（``_net_reset_done``），避免参数错误时
        反复弹 UAC；登录成功后会清掉标记，下次掉线可以再修一次。
        """

        result = self._login()
        if not self.has_saved_server or config_module.is_profile_incomplete(self.cfg):
            return result
        if result.ok:
            self._net_reset_done = False
            self._apply_backup_dns()
            return result

        if not self.repair.enabled or self._net_reset_done:
            return result
        if self._auto_repair_suppressed():
            return result
        if not _reserve_recover_slot(self._now()):
            self.log.debug('距上次自动修复不足 %.0f 秒，本轮不重复修改系统设置', RECOVER_MIN_INTERVAL)
            return result

        self._net_reset_done = True
        self.log.warning(
            '登录失败（%s），尝试把本机 IP 与 DNS 改为自动获取后重试',
            result.error or result.message or '未知原因',
        )
        repair = self.repair.to_automatic()
        if not repair.ok:
            self.log.warning('把 IP/DNS 改为自动获取失败：%s', repair.message)
            self._notifier.warn(
                '未能自动修复网络',
                '%s\n可手动把网卡 IP 与 DNS 改为自动获取后重试。' % repair.message,
            )
            self._emit(EVENT_NET_REPAIR, stage='automatic', ok=False, message=repair.message)
            return result

        self.log.info('%s，%.0f 秒后重试登录', repair.message, self.repair.wait_after_reset)
        self._emit(EVENT_NET_REPAIR, stage='automatic', ok=True, message=repair.message)
        if self._stop:
            return result
        self._sleep(self.repair.wait_after_reset)
        if self._stop:
            return result

        retry = self._login()
        if retry.ok:
            self._net_reset_done = False
            self._apply_backup_dns()
        return retry

    # ------------------------------------------------------------------ #
    # 手动切换 DNS（界面「公共DNS / 运营商DNS」单选）
    # ------------------------------------------------------------------ #
    def dns_mode(self) -> str:
        """当前实际 DNS 档次：'public' / 'carrier' / ''（未知）。"""

        return describe_dns(self.repair.read_state(), self.repair.backup_dns)

    def suppress_auto_repair(self, seconds: float = DNS_SUPPRESS_SECONDS) -> None:
        """用户手动切 DNS 后暂停自动改 DNS（进程级，Daemon 重建也有效）。"""

        suppress_dns_auto(self._now(), seconds)
        self._net_reset_done = False
        self.log.info('已暂停自动修复 %.0f 秒（手动切换 DNS 优先）', seconds)

    def _auto_repair_suppressed(self) -> bool:
        remaining = dns_auto_suppressed(self._now())
        if remaining > 0:
            self.log.debug('手动切换 DNS 后的 %.0f 秒内不自动调整', remaining)
            return True
        return False

    def force_dns_mode(self, mode: str) -> Tuple[bool, str]:
        """强制把 DNS 切成公共 DNS 或运营商（自动获取）。

        Args:
            mode: ``'public'`` → 写回配置里的公共 DNS；
                ``'carrier'`` → 改为自动获取（由运营商 DHCP 下发）。
        """

        if mode == DNS_MODE_PUBLIC:
            result = self.repair.apply_backup_dns()
        elif mode == DNS_MODE_CARRIER:
            # 只切 DNS，保留原来的 IP 配置（手动操作不该顺带改静态 IP）
            result = self.repair.set_dns_automatic()
        else:
            return False, '未知的 DNS 目标：%s' % mode

        if result.ok:
            if mode == DNS_MODE_CARRIER:
                self._dns_pending_restore = False
            self.suppress_auto_repair()
        self.log.info('手动切换 DNS → %s：%s', mode, result.message)
        if result.ok:
            self._emit(EVENT_DNS_MODE, mode=mode, ok=True, message=result.message)
        else:
            # 失败时不报 mode，界面仍以网卡实际状态为准
            self._emit(EVENT_DNS_MODE, ok=False, message=result.message)
        return result.ok, result.message

    def recover_network(self, reason: str) -> bool:
        """把本机 IP/DNS 切成自动获取，等网络稳定后再写回公共 DNS。

        触发场景（``ipfix.enabled`` 开启时）：登录失败、连不上认证服务器、
        刷新不到认证地址、自动获取认证参数失败。开关是全局的，不只看登录结果。

        取舍：

        * 同一进程内 ``RECOVER_MIN_INTERVAL`` 内最多修一次，避免频繁弹 UAC；
        * 切成自动后最多等 ``RECOVER_STABLE_TIMEOUT`` 秒，能连上认证服务器
          或联网探测通过就算稳定，稳定后才写回公共 DNS；
        * 没稳定就不写回（保持自动获取，下次还能打开认证页），并记日志。

        Returns:
            bool: 是否完成了「改自动 → 稳定 → 回写 DNS」这一整套。
        """

        if not self.repair.enabled:
            return False
        if self._stop:
            return False
        if self._auto_repair_suppressed():
            return False
        if self._now() < self._wifi_gate_until:
            self.log.info('目标网络限制暂缓中（不在目标 Wi-Fi），不自动修改系统网络设置')
            return False

        # 只在本校 Wi-Fi 上动系统设置：在别的网络里改 IP/DNS 只会添乱
        if self.wifi_ssid:
            state = wifi.probe_state()
            if state.ok and state.ssid != self.wifi_ssid:
                self.log.info(
                    '当前不在目标网络「%s」（现在：%s），不修改本机网络设置（原因：%s）',
                    self.wifi_ssid,
                    state.ssid or '未连接',
                    reason,
                )
                return False

        now = self._now()
        if not _reserve_recover_slot(now):
            self.log.debug('距上次自动修复不足 %.0f 秒，本次跳过（原因：%s）', RECOVER_MIN_INTERVAL, reason)
            return False

        self.log.warning('网络异常（%s），把本机 IP 与 DNS 改为自动获取…', reason)
        result = self.repair.to_automatic()
        self._emit(EVENT_NET_REPAIR, stage='automatic', ok=result.ok, message=result.message)
        if not result.ok:
            self.log.warning('把 IP/DNS 改为自动获取失败：%s', result.message)
            self._notifier.warn(
                '未能自动修复网络',
                '%s\n可手动把网卡 IP 与 DNS 改为自动获取后重试。' % result.message,
            )
            return False

        if self._stop:
            return False
        if not self._wait_network_stable():
            self.log.warning(
                '改为自动获取后 %.0f 秒内仍连不上认证服务器，暂不写回公共 DNS', RECOVER_STABLE_TIMEOUT
            )
            return False

        # 关键取舍：先不写回公共 DNS。刷新地址 / 取参 / 登录都还要访问认证页，
        # 提前切回公共 DNS 很可能又打不开；等认证成功或巡检确认已联网后再写回。
        self._dns_pending_restore = True
        self._emit(EVENT_DNS_MODE, mode=DNS_MODE_CARRIER, ok=True, message='已改为自动获取（运营商 DNS）')
        self.log.info('网络已稳定；公共 DNS 等认证成功（或巡检确认已联网）后再写回')
        return True

    def _wait_network_stable(self) -> bool:
        """轮询到「能连上认证服务器或已联网」为止。"""

        deadline = self._now() + RECOVER_STABLE_TIMEOUT
        while True:
            if self._stop:
                return False
            try:
                if self._reach_probe() or self._online_probe().online:
                    return True
            except Exception as exc:  # pragma: no cover - 探测异常
                self.log.debug('等待网络稳定时探测失败：%s', exc)
            if self._now() >= deadline:
                return False
            self._sleep(RECOVER_STABLE_POLL)

    def _apply_backup_dns(self) -> None:
        """认证成功后把 DNS 写回配置里的公共 DNS（已经是就不动）。"""

        servers = '/'.join(getattr(self.repair, 'backup_dns', None) or [])
        if not self.repair.enabled or not servers:
            return
        if self._auto_repair_suppressed():
            # 用户手动选了运营商 DNS：认证成功也不回写公共 DNS，等抑制期结束再判断
            self._dns_pending_restore = False
            return

        repair = self.repair.apply_backup_dns()
        if repair.ok:
            self._dns_pending_restore = False
        if repair.ok and not repair.changed:
            self.log.debug('%s', repair.message)
            return
        if repair.ok:
            self.log.info('%s', repair.message)
        else:
            self.log.warning('把 DNS 设为 %s 失败：%s', servers, repair.message)
            self._notifier.warn(
                '未能恢复 DNS 设置',
                '%s\n可手动把 DNS 改为 %s。' % (repair.message, servers),
            )
        self._emit(
            EVENT_NET_REPAIR,
            stage='backup_dns',
            ok=repair.ok,
            message=repair.message,
            dns=list(self.repair.backup_dns),
        )

    def set_net_repair_enabled(self, enabled: bool) -> None:
        """开关自动修复 IP/DNS（界面勾选框调用，立即生效）。

        开启后不只看登录结果：连不上认证服务器、刷新不到认证地址、获取参数失败
        都会走统一的 ``recover_network()``。
        """

        self.repair.enabled = bool(enabled)
        if not enabled:
            self._net_reset_done = False
        self.log.info('登录失败自动修复 IP/DNS：%s', '已开启' if enabled else '已关闭')

    # ------------------------------------------------------------------ #
    # 只在指定 Wi-Fi 上自动登录
    # ------------------------------------------------------------------ #
    def set_wifi_ssid(self, ssid: str, *, reset: bool = True) -> None:
        """设置目标 Wi-Fi（空串 = 不限制），立即生效。

        Args:
            reset: 用户主动重选时清空失败计数与降级（即使在降级期内重选同一网络）。
        """

        name = str(ssid or '').strip()
        if reset:
            self._reset_wifi_connect_state()
            self._wifi_probe_failures = 0
            self._net_reset_done = False
        if name != self.wifi_ssid:
            # 只有在目标真的变化时才重置状态，避免反复重置导致频繁切换网络
            self._last_wifi_attempt = float('-inf')
            self._last_wifi_note = float('-inf')
            self._wifi_probe_failures = 0
            self._reset_wifi_connect_state()
            self._net_reset_done = False
        self.wifi_ssid = name
        self.log.info('目标自动登录网络：%s', self.wifi_ssid or '（任意网络）')

    def wifi_ready(self) -> bool:
        """当前是否在目标 Wi-Fi 上；满足条件时可以主动连上去。

        策略（按用户需求，同时避免打断正在使用的网络）：

        * 未限定网络（``wifi.ssid`` 为空）→ 放行；
        * 已连着目标 Wi-Fi → 放行，并清空失败/降级状态；
        * 正连着别的 Wi-Fi → 只等待，不抢占；
        * 没连任何 Wi-Fi → 目标已保存且就在附近时主动连接（失败按指数退避）；
        * 连续连接失败达到上限 → 临时按“任意网络”放行 30 分钟（此时不修改系统网络设置）；
        * 读不到 Wi-Fi 状态且连续失败 3 次 → 警告并放行，避免永久卡死。

        Returns:
            bool: True 表示可以进行认证（或未限定网络）。
        """

        target = self.wifi_ssid
        if not target:
            return True

        now = self._now()
        state = wifi.probe_state()

        # 先看是不是已经连回目标网络：连回来就立刻恢复正常限制（即使处在降级期）
        if state.ok and state.ssid == target:
            if self._wifi_gate_until > float('-inf'):
                self.log.info('已连回目标网络「%s」，恢复网络限制', target)
                self._emit(EVENT_WIFI, ok=True, ssid=target, current=state.ssid, message='已连回「%s」' % target)
            self._reset_wifi_connect_state()
            return True

        if now < self._wifi_gate_until:
            remaining = int(self._wifi_gate_until - now)
            self.log.debug('目标网络限制暂缓中（还剩 %ds），先按任意网络处理', remaining)
            return True

        if state.unknown:
            self._wifi_probe_failures += 1
            if self._wifi_probe_failures >= 3:
                self.log.warning('连续 %d 次读不到 Wi-Fi 状态（可能无线服务未启动），暂不限制网络', self._wifi_probe_failures)
                return True
            self.log.debug('读不到 Wi-Fi 状态（第 %d 次），本轮不认证', self._wifi_probe_failures)
            return False
        self._wifi_probe_failures = 0

        if state.connected:
            # 用户正用着别的网络：不抢占，只等
            self._note_waiting(now, target, state.ssid, '正在使用其他网络，等待切回「%s」' % target)
            return False

        if self.wifi_auto_connect and (now - self._last_wifi_attempt) >= self._wifi_connect_backoff:
            self._last_wifi_attempt = now
            if not wifi.profile_exists(target):
                self._note_waiting(now, target, '', '系统里没有保存「%s」的配置，需先手动连接一次' % target)
                return False
            visible = wifi.visible_networks()
            if visible and target not in visible:
                self._note_waiting(now, target, '', '目标网络「%s」当前不在附近' % target)
                return False
            self.log.info('当前未连接 Wi-Fi，尝试连接「%s」…', target)
            ok, message = wifi.connect(target, should_stop=lambda: self._stop)

            if self.wifi_ssid != target:
                # 连接期间用户换了目标：这次结果作废，不要污染新目标的状态
                self.log.info('连接期间目标网络已变更，丢弃本次连接结果（%s）', message)
                return False

            if ok:
                self._reset_wifi_connect_state()
                self.log.info('连接目标网络：%s', message)
                self._emit(EVENT_WIFI, ok=True, ssid=target, current=state.ssid, message=message)
                return True

            self._wifi_connect_failures += 1
            self.log.warning('连接目标网络失败（第 %d 次）：%s', self._wifi_connect_failures, message)
            if self._wifi_connect_failures >= WIFI_CONNECT_FAILURE_LIMIT:
                self._wifi_gate_until = now + WIFI_DEGRADE_SECONDS
                self._wifi_connect_failures = 0
                self._wifi_connect_backoff = WIFI_CONNECT_INTERVAL
                minutes = int(WIFI_DEGRADE_SECONDS // 60)
                note = (
                    '「%s」连续连接失败 %d 次，先按“任意网络”处理 %d 分钟（期间不改 IP/DNS）；'
                    '在右上角重新选择该网络可立刻恢复限制'
                    % (target, WIFI_CONNECT_FAILURE_LIMIT, minutes)
                )
                self.log.warning('%s', note)
                self._notifier.warn('自动登录网络暂时失效', note)
                self._emit(EVENT_WIFI, ok=False, ssid=target, current=state.ssid, message=note, degraded=True)
                return True

            self._wifi_connect_backoff = min(self._wifi_connect_backoff * 2, WIFI_CONNECT_BACKOFF_MAX)
            self.log.info('%.0f 秒后再尝试连接「%s」', self._wifi_connect_backoff, target)
            self._emit(
                EVENT_WIFI, ok=False, ssid=target, current=state.ssid, message=message,
                failures=self._wifi_connect_failures,
            )
            return False

        self._note_waiting(now, target, state.ssid, '未连接目标网络「%s」' % target)
        return False

    def _reset_wifi_connect_state(self) -> None:
        """连上目标网络或用户重新选择网络时清空失败计数与降级状态。"""

        self._wifi_connect_failures = 0
        self._wifi_connect_backoff = WIFI_CONNECT_INTERVAL
        self._wifi_gate_until = float('-inf')

    def _note_waiting(self, now: float, target: str, current: str, reason: str) -> None:
        """限频记录“在等目标网络”，避免日志刷屏。"""

        if (now - self._last_wifi_note) < WIFI_NOTE_INTERVAL:
            return
        self._last_wifi_note = now
        self.log.info('%s（当前：%s，目标：%s），暂不发起认证', reason, current or '未连接', target)
        self._emit(EVENT_WIFI, ok=False, ssid=target, current=current, message='等待连接「%s」' % target)

    # ------------------------------------------------------------------ #
    # 服务商相关（失败重试）
    # ------------------------------------------------------------------ #
    def _maybe_emit_service_rejected(self, message: str) -> None:
        """疑似服务商不匹配时通知界面（同一服务商只提示一次）。"""

        from .portal import is_service_error

        if not is_service_error(message):
            return
        service = str((self.cfg.get('auto') or {}).get('service') or '').strip()
        if service in self._service_prompted:
            return
        self._service_prompted.add(service)
        services = list(getattr(self._auto_portal, 'last_services', None) or self._last_services or [])
        self.log.info('疑似服务商不匹配（当前：%s），等待用户确认', service or '(未设置)')
        self._emit(EVENT_SERVICE_REJECTED, message=message, service=service, services=services)

    def _maybe_emit_service_suspected(self) -> None:
        """认证成功但网络仍不通，提示可能是服务商选错（同一服务商只提示一次）。

        这种情况服务器通常不会报错，只是上网被限制，因此需要由程序自己发现。
        """

        if self._login_ok_at is None:
            self._unreachable_after_login = 0
            return
        if (self._now() - self._login_ok_at) > SUSPECT_WINDOW_SECONDS:
            self._unreachable_after_login = 0
            return

        self._unreachable_after_login += 1
        if self._unreachable_after_login < 2:
            return

        service = str((self.cfg.get('auto') or {}).get('service') or '').strip()
        if service in self._service_suspected:
            return
        self._service_suspected.add(service)
        self.log.info(
            '认证成功但网络仍不通（当前服务商：%s），提示用户检查服务商',
            service or '(未设置)',
        )
        self._emit(
            EVENT_SERVICE_SUSPECTED,
            message='认证成功但网络仍然不通，可能是服务商选择不正确',
            service=service,
        )

    def update_service(self, service: str) -> None:
        """更新当前使用的服务商（下次登录生效），并允许再次提示。"""

        auto = self.cfg.get('auto')
        if isinstance(auto, dict):
            auto['service'] = str(service or '').strip()
        self._service_prompted.clear()
        self._service_suspected.clear()
        self._unreachable_after_login = 0
        self.log.info('服务商已更新为：%s', service or '(未设置)')

    # ------------------------------------------------------------------ #
    # 单次动作
    # ------------------------------------------------------------------ #
    def login_once(self) -> int:
        """执行一次登录认证。"""

        self.log.info('开始登录认证：%s', self.server)
        result = self._login_with_repair()
        if result.ok:
            self.failures = 0
            message = result.message or '已联网'
            self.log.info('认证成功：%s', message)
            self._notifier.info('联网成功', result.message or '网络已连接！')
            self._service_prompted.clear()
            self._login_ok_at = self._now()
            self._emit(EVENT_LOGIN_OK, message=message)
            return EXIT_OK
        message = result.error or result.message or '未知错误'
        self.log.error('认证失败：%s', message)
        self._notifier.error('联网失败', message)
        self._emit(EVENT_LOGIN_FAIL, message=message, failures=1)
        self._maybe_emit_service_rejected(message)
        return EXIT_AUTH_FAILED

    def logout_once(self) -> int:
        """执行一次断网（下线）。"""

        self.log.info('开始断网请求：%s', self.server)
        if not self.has_saved_server or config_module.is_profile_incomplete(self.cfg):
            message = '尚未获取认证参数，请通过原校园网认证页面下线，勿向模板地址发送断网请求。'
            self._emit(EVENT_LOGOUT_FAIL, message=message)
            self.log.warning('%s', message)
            return EXIT_AUTH_FAILED
        result = self._client.logout()
        if result.ok:
            message = result.message or '断网成功！'
            self.log.info('断网成功：%s', message)
            self._notifier.info('已断网', message)
            self._emit(EVENT_LOGOUT_OK, message=message)
            return EXIT_OK
        message = result.error or result.message or '未知错误'
        self.log.error('断网失败：%s', message)
        self._notifier.error('断网失败', message)
        self._emit(EVENT_LOGOUT_FAIL, message=message)
        return EXIT_AUTH_FAILED

    def status(self) -> Dict[str, Any]:
        """收集当前状态信息（供 --status 与界面使用）。"""

        probe = self._online_probe()
        reachable = self._reach_probe()
        return {
            'config_path': self.cfg.get('_config_path'),
            'server': self.server,
            'user_id': (self.cfg.get('login_data') or {}).get('userId'),
            'online': probe.online,
            'online_detail': probe.detail,
            'school_network': reachable,
            'probes': self.probes,
        }

    # ------------------------------------------------------------------ #
    # 单次模式（保持上游行为）
    # ------------------------------------------------------------------ #
    def run_once(self, *, auto_disconnect: Optional[bool] = None) -> int:
        """兼容旧版的一次性执行流程。

        Args:
            auto_disconnect: True/False 直接决定联网时是否断网；
                None 表示弹出对话框询问用户（旧版行为）。
        """

        if not self.wifi_ready():
            self._notifier.info('不在目标 Wi-Fi', '当前不在「%s」，跳过本次自动登录' % self.wifi_ssid)
            return EXIT_OK

        if config_module.is_profile_incomplete(self.cfg):
            self.log.warning('账号未配置，暂不启动认证守护')
            return EXIT_AUTH_FAILED
        if self.check_school_network and not (self.auto_enabled and not self.has_saved_server) and not self._reach_probe():
            self._notifier.warn(
                '非校园网环境',
                '当前不在校园网环境，10 秒后重新检测\n'
                '若系统刚启动可能还没连上网络，属正常现象',
            )
            self._sleep(10)
            if not self._reach_probe():
                self._notifier.info('非校园网环境', '当前不在校园网环境，程序退出')
                return EXIT_OK

        probe = self._online_probe()
        self._emit_state(probe)
        if probe.online:
            if self.disconnect_network:
                if auto_disconnect is None:
                    auto_disconnect = bool(self._ask_disconnect())
                if auto_disconnect:
                    return self.logout_once()
                self.log.info('用户选择不断网，程序退出')
                return EXIT_OK
            self._notifier.info('设备已联网', '网络本来就是通的噢~')
            return EXIT_OK

        self.log.info('检测到未联网（%s），尝试认证', probe.detail)
        return self.login_once()

    # ------------------------------------------------------------------ #
    # 守护模式
    # ------------------------------------------------------------------ #
    def run(self, max_iterations: Optional[int] = None) -> int:
        """常驻循环：网络掉线自动重连，在线时按需保活。"""

        self.log.info(
            '守护模式启动：检测间隔 %.0fs / 重连间隔 %.0fs（上限 %.0fs）/ 保活 %s',
            self.check_interval,
            self.retry_interval,
            self.max_retry_interval,
            '%.0fs' % self.keepalive_interval if self.keepalive_interval > 0 else '关闭',
        )
        self._emit(
            EVENT_WATCH_STARTED,
            check_interval=self.check_interval,
            keepalive_interval=self.keepalive_interval,
        )

        if config_module.is_profile_incomplete(self.cfg):
            self.log.warning('账号未配置，暂不启动认证守护')
            return EXIT_AUTH_FAILED
        self._net_reset_done = False
        if self.wifi_ssid:
            self.log.info('仅限在 Wi-Fi「%s」上自动登录（可在界面右上角修改）', self.wifi_ssid)
        iterations = 0
        while not self._stop:
            iterations += 1
            if max_iterations is not None and iterations > max_iterations:
                self.log.debug('已达到最大循环次数 %s，退出守护循环', max_iterations)
                break

            if not self.wifi_ready():
                self._sleep(self.check_interval)
                continue

            probe = self._online_probe()
            self._emit_state(probe)

            if probe.online:
                if self.failures:
                    self.log.info('网络已恢复（%s）', probe.detail)
                    self._notifier.info('网络已恢复', '设备已重新联网')
                    self.failures = 0
                self._unreachable_after_login = 0
                self._net_reset_done = False
                if self._dns_pending_restore:
                    self._apply_backup_dns()
                self._maybe_keepalive()
                self._sleep(self.check_interval)
                continue

            if self._stop:
                break

            # 认证成功但网络仍不通 → 可能是服务商选错（服务器不会报错）
            self._maybe_emit_service_suspected()

            if self.check_school_network and not (self.auto_enabled and not self.has_saved_server) and not self._reach_probe():
                if self.repair.enabled and not self._net_reset_done:
                    if self.recover_network('连不上认证服务器 %s' % self.server):
                        self._net_reset_done = True
                        # 修好了就立刻重来一轮（重新探测 + 尽快认证）
                        continue
                self.log.info(
                    '未检测到校园网认证服务器（%s），%.0fs 后重新检测（不发起认证）',
                    self.server,
                    self.check_interval,
                )
                self._sleep(self.check_interval)
                continue

            self._reconnect_once()

        self.log.info('守护模式已退出')
        self._emit(EVENT_WATCH_STOPPED)
        return EXIT_OK

    def _reconnect_once(self) -> AuthResult:
        """掉线后的一次重连尝试，内部完成退避等待。"""

        self.log.info('检测到未联网，开始第 %d 次重连尝试…', self.failures + 1)
        result = self._login_with_repair()

        if result.ok:
            self.failures = 0
            message = result.message or '已联网'
            self.log.info('认证成功：%s', message)
            self._notifier.info('联网成功', result.message or '网络已连接！')
            self._service_prompted.clear()
            self._login_ok_at = self._now()
            self._emit(EVENT_LOGIN_OK, message=message)
            self._sleep(self.check_interval)
            return result

        self.failures += 1
        delay = self.backoff_delay(self.failures)
        message = result.error or result.message or '未知错误'
        self.log.warning('第 %d 次重连失败：%s（%.0fs 后重试）', self.failures, message, delay)
        if self.failures == 1 or self.failures % 5 == 0:
            self._notifier.warn(
                '联网失败',
                '%s\n已连续失败 %d 次，程序会继续尝试（等待 %.0f 秒）' % (message, self.failures, delay),
            )
        self._emit(EVENT_LOGIN_FAIL, message=message, failures=self.failures, delay=delay)
        self._maybe_emit_service_rejected(message)
        self._sleep(delay)
        return result

    def backoff_delay(self, failures: int) -> float:
        """根据连续失败次数计算下一次重试等待时间。"""

        exponent = min(max(failures - 1, 0), _MAX_BACKOFF_EXPONENT)
        delay = self.retry_interval * (2**exponent)
        delay = min(delay, self.max_retry_interval)
        if self.cooldown_after_failures and failures >= self.cooldown_after_failures:
            delay = max(delay, self.cooldown)
        return delay

    def _maybe_keepalive(self) -> None:
        if self.keepalive_interval <= 0:
            return
        if self._now() - self._last_keepalive < self.keepalive_interval:
            return
        self.log.debug('发送保活探测，维持链路活跃')
        probe = self._online_probe()
        self._last_keepalive = self._now()
        self._emit(EVENT_KEEPALIVE, online=probe.online, detail=probe.detail)
