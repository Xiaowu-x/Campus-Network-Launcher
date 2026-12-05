#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""认证页地址发现的回归测试（全部离线，用 mock 门户模拟各种网关行为）。

背景：初次运行时程序并不知道认证服务器，只能访问候选地址让网关把请求劫持到认证页。
真实环境里见过四种情况，这里都覆盖：

1. 302 + Location（最常见）；
2. 200 + meta refresh / JS 跳转；
3. 200 + 认证页内容但没有地址（只能提示失败，不能误判成「已联网」）；
4. 200 + 正常网页内容（说明已放行，即已联网）。
"""

from __future__ import annotations

import pytest

from campus_network_launcher.portal import DISCOVERY_CANDIDATES, PortalDiscovery
from tests.mock_portal import MockPortalServer


@pytest.fixture
def portal():
    with MockPortalServer() as server:
        server.state.online = False
        yield server


def make_discovery(portal: MockPortalServer, **kwargs) -> PortalDiscovery:
    """只让 mock 一个候选：单测不访问真实外网。"""

    kwargs.setdefault('timeout', 2)
    kwargs.setdefault('candidates', [portal.base_url + '/generate_204'])
    return PortalDiscovery(probes=[portal.base_url + '/generate_204'], **kwargs)


# --------------------------------------------------------------------------- #
# 候选地址
# --------------------------------------------------------------------------- #
def test_candidates_include_public_sites_after_configured_probes(portal):
    discovery = PortalDiscovery(probes=[portal.base_url + '/generate_204'], timeout=2)

    assert discovery.candidates[0] == portal.base_url + '/generate_204'
    # 初次运行没配探测地址时也能撞出认证页：内置候选里有普通站点
    assert any('bilibili' in url for url in discovery.candidates)
    assert 'http://www.bilibili.com/' in DISCOVERY_CANDIDATES


def test_candidate_timeout_and_budget_are_bounded(portal):
    discovery = make_discovery(portal, timeout=30)

    assert discovery.candidate_timeout <= 4.0
    assert discovery.discovery_budget <= 120.0


# --------------------------------------------------------------------------- #
# 四种网关行为
# --------------------------------------------------------------------------- #
def test_redirect_location_is_used(portal):
    portal.state.portal_mode = 'redirect'
    discovery = make_discovery(portal)

    location = discovery.detect_location()

    assert location == portal.state.portal_url(portal.base_url)


def test_html_meta_refresh_portal_url_is_extracted(portal):
    portal.state.portal_mode = 'html_refresh'
    discovery = make_discovery(portal)

    location = discovery.detect_location()

    assert location == portal.state.portal_url(portal.base_url)


def test_html_js_redirect_portal_url_is_extracted(portal):
    portal.state.portal_mode = 'html_js'
    discovery = make_discovery(portal)

    location = discovery.detect_location()

    assert location == portal.state.portal_url(portal.base_url)


def test_portal_page_without_url_reports_failure(portal):
    """页面像认证页但拿不到地址：返回空串（让上层提示失败），不能当成已联网。"""

    portal.state.portal_mode = 'html_only'
    discovery = PortalDiscovery(
        probes=[portal.base_url + '/generate_204'],
        timeout=2,
        candidates=[portal.base_url + '/generate_204'],
    )

    assert discovery.detect_location() == ''


def test_plain_page_means_already_online(portal):
    """普通站点返回正常正文 → 已放行；按探测规则（无 contains、2xx）确认已联网。"""

    portal.state.portal_mode = 'pass_through'
    url = portal.base_url + '/connecttest.txt'
    discovery = PortalDiscovery(probes=[url], timeout=2, candidates=[url])

    assert discovery.detect_location() is None


def test_online_returns_none(portal):
    portal.state.online = True
    discovery = make_discovery(portal)

    assert discovery.detect_location() is None


# --------------------------------------------------------------------------- #
# 失败与兜底
# --------------------------------------------------------------------------- #
def test_unreachable_candidate_falls_through_to_next(portal):
    discovery = PortalDiscovery(
        probes=['http://127.0.0.1:1/generate_204', portal.base_url + '/generate_204'],
        timeout=1,
        candidates=['http://127.0.0.1:1/generate_204', portal.base_url + '/generate_204'],
    )

    assert discovery.detect_location() == portal.state.portal_url(portal.base_url)


def test_all_candidates_unreachable_returns_empty(portal):
    discovery = PortalDiscovery(
        probes=['http://127.0.0.1:1/generate_204'],
        timeout=1,
        candidates=['http://127.0.0.1:1/generate_204'],
    )

    assert discovery.detect_location() == ''


def test_budget_stops_extra_candidates(portal):
    """预算用完后不再继续尝试剩余候选（避免初次探测卡很久）。"""

    portal.state.online = True
    discovery = PortalDiscovery(
        probes=[portal.base_url + '/generate_204'],
        timeout=1,
        candidates=['http://127.0.0.1:1/generate_204', portal.base_url + '/generate_204'],
    )
    discovery.discovery_budget = 0.0

    assert discovery.detect_location() == ''


# --------------------------------------------------------------------------- #
# 认证页参数补全
# --------------------------------------------------------------------------- #
def test_parse_portal_params_from_html():
    html = (
        '<input type="hidden" name="wlanuserip" value="10.1.2.3">'
        '<script>var mac="aabbccddeeff00112233445566778899";</script>'
        '<a href="/eportal/index.jsp?nasid=abc123">x</a>'
    )

    params = PortalDiscovery.parse_portal_params(html)

    assert params['wlanuserip'] == '10.1.2.3'
    assert params['mac'] == 'aabbccddeeff00112233445566778899'
    assert params['nasid'] == 'abc123'


def test_parse_portal_params_merges_without_overriding_url_values():
    info = PortalDiscovery.build_info(PortalDiscovery, 'http://10.0.0.1/eportal/index.jsp?wlanuserip=url-value')

    merged = info.with_extra_params({'wlanuserip': 'html-value', 'mac': 'aabb'})

    assert merged.params['wlanuserip'] == 'url-value'
    assert merged.params['mac'] == 'aabb'

def test_extra_params_fill_missing_query_keys():
    """URL 只有部分参数时，HTML 补到的其余参数也要进入 queryString。"""

    info = PortalDiscovery.build_info(PortalDiscovery, 'http://10.1.1.1/eportal/index.jsp?wlanacname=abc')
    merged = info.with_extra_params({'wlanuserip': '1.2.3.4', 'mac': 'aabbcc'})

    assert 'wlanacname=abc' in merged.query_string     # 原有参数保留
    assert 'wlanuserip=1.2.3.4' in merged.query_string  # 补入的进入查询串
    assert merged.encoded_query
    assert merged.params['mac'] == 'aabbcc'
