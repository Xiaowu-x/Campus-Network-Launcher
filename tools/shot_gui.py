#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""给界面截图（开发调试用，不进打包产物）。

用法::

    python tools/shot_gui.py                                   # docs/screenshots/ui-preview.png
    python tools/shot_gui.py --out docs/screenshots/ui-preview-netfix.png
    python tools/shot_gui.py --settle 2.5 --no-config          # 让状态/日志多跑一会儿再抓

做法：用一份**临时演示配置**启动真实的界面进程（`--no-watch`，不启动守护、
不发起认证、不改系统设置），按窗口标题找到窗口、置前，再用 Pillow 抓取窗口区域。

为什么要临时配置：截图里不应该出现真实账号；演示配置里 `ipfix.enabled` 为 true，
这样「开启 / 停止自动修复」按钮显示的是开启态，但因为没有守护线程，不会真的去改
本机 IP/DNS。
"""

from __future__ import annotations

import argparse
import ctypes
import os
import subprocess
import sys
import tempfile
import time
from typing import List, Optional, Tuple

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ROOT not in sys.path:
    sys.path.insert(0, ROOT)

WINDOW_TITLE_PREFIX = 'Campus Network Launcher'

DEMO_CONFIG = '''\
main:
  version: 3

funtion:
  check_school_network: false
  disconnect_network: true

url:
  server: http://127.0.0.1:9
  login: /ePortal/InterFace.do?method=login
  logout: /ePortal/InterFace.do?method=logout

cookie: 'JSESSIONID=DEMO'

login_data:
  userId: '2023000001'
  password: 'demo'
  service: '%E4%B8%AD%E5%9B%BD%E7%94%B5%E4%BF%A1'
  queryString: 'wlanuserip%3D1'
  passwordEncrypt: true

logout_data:

headers:
  Referer: http://127.0.0.1:9/eportal/index.jsp

daemon:
  check_interval: 30
  retry_interval: 5
  probe_timeout: 1
  login_timeout: 3

network:
  probes:
    - http://127.0.0.1:9/generate_204
  timeout: 1

notify:
  toast: false
  dialog: false

auto:
  enabled: false
  user_id: '2023000001'
  password: 'demo'
  service: '中国电信'

ipfix:
  enabled: false
  interface: auto
  backup_dns: [223.5.5.5, 1.1.1.1]
  wait_after_reset: 6
'''


def _dpi_aware() -> None:
    """按物理像素取坐标，避免高 DPI 下截图被缩小。"""

    try:
        ctypes.windll.user32.SetProcessDPIAware()
    except Exception:  # pragma: no cover - 非 Windows
        pass


def _matching_windows(title_prefix: str) -> List[Tuple[int, bool]]:
    """列出标题以 ``title_prefix`` 开头的顶层窗口：[(hwnd, 是否可见)]。"""

    user32 = ctypes.windll.user32
    found: List[Tuple[int, bool]] = []

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    def _callback(hwnd, _param):
        length = user32.GetWindowTextLengthW(hwnd)
        if not length:
            return True
        buffer = ctypes.create_unicode_buffer(length + 1)
        user32.GetWindowTextW(hwnd, buffer, length + 1)
        if buffer.value.startswith(title_prefix):
            found.append((int(hwnd or 0), bool(user32.IsWindowVisible(hwnd))))
        return True

    user32.EnumWindows(_callback, None)
    return found


def _find_window(title_prefix: str, exclude: List[int], timeout: float = 25.0) -> int:
    """等一个新出现的、可见的窗口，返回 HWND（0 表示没找到）。

    之所以排除启动前就存在的窗口：本机可能有另一个界面实例在跑（标题完全一样），
    而那些窗口是用户的，不能拿来当本次截图的对象。
    """

    deadline = time.time() + timeout
    while time.time() < deadline:
        for hwnd, visible in _matching_windows(title_prefix):
            if visible and hwnd not in exclude:
                return hwnd
        time.sleep(0.2)
    return 0


def _window_pid(hwnd: int) -> int:
    """窗口所属进程的 PID。"""

    pid = ctypes.c_ulong()
    ctypes.windll.user32.GetWindowThreadProcessId(ctypes.c_void_p(hwnd), ctypes.byref(pid))
    return int(pid.value)


def _window_rect(hwnd: int) -> Tuple[int, int, int, int]:
    """窗口在屏幕上的物理像素包围盒 (left, top, right, bottom)。"""

    class RECT(ctypes.Structure):
        _fields_ = [
            ('left', ctypes.c_long),
            ('top', ctypes.c_long),
            ('right', ctypes.c_long),
            ('bottom', ctypes.c_long),
        ]

    user32 = ctypes.windll.user32
    user32.GetWindowRect.argtypes = [ctypes.c_void_p, ctypes.POINTER(RECT)]
    user32.GetWindowRect.restype = ctypes.c_bool
    rect = RECT()
    ok = user32.GetWindowRect(ctypes.c_void_p(hwnd), ctypes.byref(rect))
    if not ok:
        raise RuntimeError('读取窗口位置失败（hwnd=%s）' % hwnd)

    # 去掉不可见的边框（Win10+ 窗口左右各有几像素阴影）
    class MARGINS(ctypes.Structure):
        _fields_ = [
            ('cxLeftWidth', ctypes.c_int),
            ('cxRightWidth', ctypes.c_int),
            ('cyTopHeight', ctypes.c_int),
            ('cyBottomHeight', ctypes.c_int),
        ]

    margins = MARGINS()
    if ctypes.windll.dwmapi.DwmGetWindowAttribute(
        ctypes.c_void_p(hwnd), 9, ctypes.byref(margins), ctypes.sizeof(margins)
    ) == 0:
        left = rect.left + margins.cxLeftWidth
        top = rect.top + margins.cyTopHeight
        right = rect.right - margins.cxRightWidth
        bottom = rect.bottom - margins.cyBottomHeight
        if right > left and bottom > top:
            return (left, top, right, bottom)
    return (rect.left, rect.top, rect.right, rect.bottom)


def _bring_to_front(hwnd: int) -> None:
    user32 = ctypes.windll.user32
    user32.ShowWindow(ctypes.c_void_p(hwnd), 9)  # SW_RESTORE
    user32.SetForegroundWindow(ctypes.c_void_p(hwnd))
    user32.BringWindowToTop(ctypes.c_void_p(hwnd))


def _print_window(hwnd: int, flags: int = 2):
    """用 PrintWindow 直接把窗口画进内存位图，返回 PIL.Image（失败返回 None）。

    不用屏幕截图：本机还有其他窗口（终端、编辑器），而且后台进程常常抢不到前台，
    屏摄会拍到别的窗口。PrintWindow 不受遮挡影响。
    """

    from PIL import Image

    user32 = ctypes.windll.user32
    gdi32 = ctypes.windll.gdi32

    class BITMAPINFOHEADER(ctypes.Structure):
        _fields_ = [
            ('biSize', ctypes.c_uint32),
            ('biWidth', ctypes.c_int32),
            ('biHeight', ctypes.c_int32),
            ('biPlanes', ctypes.c_uint16),
            ('biBitCount', ctypes.c_uint16),
            ('biCompression', ctypes.c_uint32),
            ('biSizeImage', ctypes.c_uint32),
            ('biXPelsPerMeter', ctypes.c_int32),
            ('biYPelsPerMeter', ctypes.c_int32),
            ('biClrUsed', ctypes.c_uint32),
            ('biClrImportant', ctypes.c_uint32),
        ]

    class BITMAPINFO(ctypes.Structure):
        _fields_ = [('bmiHeader', BITMAPINFOHEADER), ('bmiColors', ctypes.c_uint32 * 3)]

    left, top, right, bottom = _window_rect(hwnd)
    width, height = right - left, bottom - top
    if width <= 0 or height <= 0:
        raise RuntimeError('窗口尺寸异常：%sx%s' % (width, height))

    window_dc = user32.GetWindowDC(ctypes.c_void_p(hwnd))
    memory_dc = gdi32.CreateCompatibleDC(ctypes.c_void_p(window_dc))
    bitmap = gdi32.CreateCompatibleBitmap(ctypes.c_void_p(window_dc), width, height)
    try:
        gdi32.SelectObject(ctypes.c_void_p(memory_dc), ctypes.c_void_p(bitmap))
        if not user32.PrintWindow(ctypes.c_void_p(hwnd), ctypes.c_void_p(memory_dc), flags):
            return None

        info = BITMAPINFO()
        info.bmiHeader.biSize = ctypes.sizeof(BITMAPINFOHEADER)
        info.bmiHeader.biWidth = width
        info.bmiHeader.biHeight = height  # 正数：自下而上
        info.bmiHeader.biPlanes = 1
        info.bmiHeader.biBitCount = 32
        info.bmiHeader.biCompression = 0  # BI_RGB

        buffer = ctypes.create_string_buffer(width * height * 4)
        if not gdi32.GetDIBits(
            ctypes.c_void_p(memory_dc), ctypes.c_void_p(bitmap), 0, height, buffer, ctypes.byref(info), 0
        ):
            return None
        return Image.frombuffer('RGB', (width, height), buffer, 'raw', 'BGRX', 0, -1)
    finally:
        gdi32.DeleteObject(ctypes.c_void_p(bitmap))
        gdi32.DeleteDC(ctypes.c_void_p(memory_dc))
        user32.ReleaseDC(ctypes.c_void_p(hwnd), ctypes.c_void_p(window_dc))


def _is_blank(image) -> bool:
    """整幅图只有一种颜色（PrintWindow 取不到内容时就是这样）。"""

    if image is None:
        return True
    colors = image.convert('RGB').getcolors(maxcolors=8)
    return colors is None or len(colors) <= 1


def capture(out_path: str, *, settle: float = 1.5, config_path: str = '', exe: str = '') -> str:
    """启动界面、截窗口，返回图片路径。

    ``exe`` 为空时用源码启动（``python -m campus_network_launcher``）；
    指定时直接跑打包好的 exe（单文件启动较慢，等窗口的时间要长一些）。
    """

    from PIL import ImageGrab

    workdir = tempfile.mkdtemp(prefix='cnl-shot-')
    if not config_path:
        config_path = os.path.join(workdir, 'config.yml')
        with open(config_path, 'w', encoding='utf-8') as fp:
            fp.write(DEMO_CONFIG)

    env = os.environ.copy()
    env['PYTHONIOENCODING'] = 'utf-8'
    if exe:
        command = [os.path.abspath(exe), '--config', config_path, '--no-watch', '--no-tray', '--allow-multiple']
        run_cwd = os.path.dirname(os.path.abspath(exe))
        wait_seconds = 90.0
    else:
        command = [
            sys.executable,
            '-m',
            'campus_network_launcher',
            '--config',
            config_path,
            '--no-watch',
            '--no-tray',
            '--allow-multiple',
        ]
        run_cwd = ROOT
        wait_seconds = 25.0

    existing = [hwnd for hwnd, _visible in _matching_windows(WINDOW_TITLE_PREFIX)]
    process = subprocess.Popen(
        command,
        cwd=run_cwd,
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding='utf-8',
        errors='replace',
    )
    window_pid = 0
    try:
        hwnd = _find_window(WINDOW_TITLE_PREFIX, existing, timeout=wait_seconds)
        window_pid = _window_pid(hwnd) if hwnd else 0
        if not hwnd:
            output = ''
            if process.poll() is not None:
                output = process.stdout.read() if process.stdout else ''
            raise RuntimeError('没找到界面窗口，进程输出：\n%s' % output[-1500:])

        _bring_to_front(hwnd)
        time.sleep(0.6)  # 等窗口完成首次状态刷新与重绘
        time.sleep(max(settle - 0.6, 0))

        image = None
        for flag in (2, 0):  # PW_RENDERFULLCONTENT，其次传统方式
            image = _print_window(hwnd, flag)
            if not _is_blank(image):
                break
        if _is_blank(image):
            # PrintWindow 取不到内容（极少数合成/自绘窗口）：把窗口置顶后屏摄
            user32 = ctypes.windll.user32
            user32.SetWindowPos(ctypes.c_void_p(hwnd), ctypes.c_void_p(-1), 0, 0, 0, 0, 0x0001 | 0x0002)
            _bring_to_front(hwnd)
            time.sleep(0.5)
            left, top, right, bottom = _window_rect(hwnd)
            image = ImageGrab.grab(bbox=(left, top, right, bottom), all_screens=True)

        target = os.path.abspath(out_path)
        parent = os.path.dirname(target)
        if parent and not os.path.isdir(parent):
            os.makedirs(parent, exist_ok=True)
        image.save(target, 'PNG')
        print('已保存截图：%s（%dx%d）' % (target, image.size[0], image.size[1]))
        return target
    finally:
        _kill(process, window_pid)


def _kill(process: subprocess.Popen, window_pid: int = 0) -> None:
    """关掉截图用的界面进程（包括它派生的子进程）。"""

    for pid in (window_pid, process.pid):
        if not pid:
            continue
        try:
            subprocess.run(
                ['taskkill', '/PID', str(pid), '/T', '/F'],
                capture_output=True,
                timeout=10,
            )
        except Exception:  # pragma: no cover - 进程已退出
            pass
    try:
        process.wait(timeout=8)
    except Exception:  # pragma: no cover - 进程已退出
        pass


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description='给 Campus Network Launcher 界面截图')
    parser.add_argument(
        '--out',
        default=os.path.join('docs', 'screenshots', 'ui-preview.png'),
        help='输出 PNG 路径（默认 docs/screenshots/ui-preview.png）',
    )
    parser.add_argument('--settle', type=float, default=1.5, help='窗口出现后再等几秒抓图（默认 1.5）')
    parser.add_argument('--config', default='', help='用指定配置启动界面（默认用内置演示配置）')
    parser.add_argument('--exe', default='', help='直接运行打包好的 exe（不给则从源码启动）')
    args = parser.parse_args(argv)

    if sys.platform != 'win32':
        print('仅支持 Windows')
        return 1
    _dpi_aware()
    capture(args.out, settle=args.settle, config_path=args.config, exe=args.exe)
    return 0


if __name__ == '__main__':
    sys.exit(main())