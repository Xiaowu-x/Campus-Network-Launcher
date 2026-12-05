#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""实机演练：在真实 Windows 上验证「改自动获取 / 写回 DNS」这套动作（开发验证用）。

会真实修改本机某张网卡的 IP/DNS，因此：

* 默认只在**没有承载默认路由**的网卡上演练（默认 `以太网`），
  想对正在上网的网卡演练必须显式加 `--force`；
* 需要管理员权限：非管理员时用 UAC 提权启动自己（只弹一次），
  演练步骤在提权后的进程里跑，结果写进报告文件再由前台读回；
* 演练完会尽量把网卡恢复成「自动获取」，不留静态 DNS。

用法::

    python tools/netfix_drill.py                     # 默认演练「以太网」
    python tools/netfix_drill.py --adapter "以太网"
    python -m campus_network_launcher --version      # 顺便确认版本
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import subprocess
import sys
import tempfile
import time
from typing import Any, Dict, List, Optional

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ROOT not in sys.path:
    sys.path.insert(0, ROOT)

from campus_network_launcher import netcfg  # noqa: E402

DEFAULT_ADAPTER = '以太网'
DEFAULT_DNS = ['223.5.5.5', '1.1.1.1']


def _default_route_adapter() -> str:
    """当前承载默认路由的网卡名（为空表示查不到）。"""

    probe = netcfg.IPv4Repair({'ipfix': {'enabled': True}})
    return probe.adapter_name()[0]


def _elevate(argv: List[str]) -> int:
    """用 UAC 提权重跑自己（只弹一次 UAC）。"""

    params = subprocess.list2cmdline([os.path.abspath(__file__)] + argv)
    result = ctypes.windll.shell32.ShellExecuteW(None, 'runas', sys.executable, params, None, 1)
    if int(result) <= 32:
        print('未能获取管理员权限（UAC 被拒绝），演练未执行。')
        return 1
    print('已请求管理员权限，等待演练结束…')
    return 0


def _run_drill(adapter: str, report_path: str) -> int:
    """在提权进程中执行演练，返回退出码。"""

    repair = netcfg.IPv4Repair(
        {
            'ipfix': {
                'enabled': True,
                'interface': adapter,
                'backup_dns': DEFAULT_DNS,
                'wait_after_reset': 0,
            }
        }
    )
    steps: List[Dict[str, Any]] = []

    def record(name: str, result: netcfg.RepairResult) -> None:
        state = repair.read_state(adapter)
        steps.append(
            {
                'step': name,
                'ok': result.ok,
                'changed': result.changed,
                'message': result.message,
                'state': None
                if state is None
                else {
                    'dhcp': state.dhcp,
                    'dns': list(state.dns),
                    'ipv4': list(state.ipv4),
                    'dns_static': state.dns_static,
                    'automatic': state.automatic,
                },
            }
        )

    record('初始状态', netcfg.RepairResult(True, '仅读取'))
    record('写回公共 DNS', repair.apply_backup_dns())
    record('改为自动获取', repair.to_automatic())
    record('再次写回公共 DNS', repair.apply_backup_dns())
    record('恢复自动获取', repair.to_automatic())

    report = {
        'adapter': adapter,
        'admin': netcfg.is_admin(),
        'steps': steps,
        'time': time.strftime('%Y-%m-%d %H:%M:%S'),
    }
    with open(report_path, 'w', encoding='utf-8') as fp:
        json.dump(report, fp, ensure_ascii=False, indent=2)
    return 0


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description='实机演练 IP/DNS 自动修复')
    parser.add_argument('--adapter', default=DEFAULT_ADAPTER, help='演练目标网卡（默认 以太网）')
    parser.add_argument('--force', action='store_true', help='允许对承载默认路由（正在上网）的网卡演练')
    parser.add_argument('--report', default='', help='报告文件路径（提权后的进程会写入）')
    parser.add_argument('--_run', action='store_true', help=argparse.SUPPRESS)
    args = parser.parse_args(argv)

    if sys.platform != 'win32':
        print('仅支持 Windows')
        return 1

    report_path = args.report or os.path.join(tempfile.gettempdir(), 'cnl-drill-report.json')

    if not netcfg.is_admin():
        active = _default_route_adapter()
        if active and active.lower() == args.adapter.lower() and not args.force:
            print('「%s」正在承载默认路由（就是当前上网用的网卡），为安全起见不演练。' % args.adapter)
            print('换一张未连接的网卡（--adapter），或确认要演练时加 --force。')
            return 1
        if os.path.isfile(report_path):
            os.remove(report_path)
        _elevate(['--_run', '--adapter', args.adapter, '--report', report_path])
        deadline = time.time() + 180
        while time.time() < deadline:
            if os.path.isfile(report_path):
                break
            time.sleep(1.0)
        if not os.path.isfile(report_path):
            print('没有拿到演练报告（可能取消了 UAC）。')
            return 1
        with open(report_path, 'r', encoding='utf-8') as fp:
            report = json.load(fp)
        _print_report(report)
        os.remove(report_path)
        return 0

    if not args._run:
        # 直接以管理员身份运行时（--_run 由提权后的进程带）：照样跑一遍
        pass
    return _run_drill(args.adapter, report_path)


def _print_report(report: Dict[str, Any]) -> None:
    print('演练网卡：%s（管理员：%s，时间：%s）' % (report.get('adapter'), report.get('admin'), report.get('time')))
    for item in report.get('steps') or []:
        state = item.get('state') or {}
        print(
            '  [%s] %-14s %s | DHCP=%s DNS=%s 手工DNS=%s 自动=%s'
            % (
                'PASS' if item.get('ok') else 'FAIL',
                item.get('step'),
                item.get('message'),
                state.get('dhcp'),
                '/'.join(state.get('dns') or []) or '-',
                state.get('dns_static'),
                state.get('automatic'),
            )
        )


if __name__ == '__main__':
    sys.exit(main())