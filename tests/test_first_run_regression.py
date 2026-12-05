"""First-run regressions using the local mock portal; no OS network changes."""

import time

from campus_network_launcher import config
from campus_network_launcher.daemon import Daemon, EXIT_AUTH_FAILED
from campus_network_launcher.gui.controller import AppController
from tests.conftest import RecordingNotifier
from tests.mock_portal import MockPortalServer


def make_config(tmp_path, server, *, configured=True):
    path = tmp_path / 'config.yml'
    config.write_template(str(path))
    cfg = config.load_config(str(path), allow_incomplete=True)
    if configured:
        cfg['auto'].update(enabled=True, user_id=server.state.user_id, password=server.state.password, service='中国电信')
    cfg['network'].update(probes=[server.base_url + '/generate_204'], timeout=2)
    cfg['notify'].update(toast=False, dialog=False)
    cfg['daemon']['check_interval'] = 1
    cfg['ipfix']['enabled'] = False
    config.save_config(str(path), cfg, backup=False)
    return config.load_config(str(path), allow_incomplete=True)


def wait_worker(controller):
    deadline = time.monotonic() + 15
    while controller.busy and time.monotonic() < deadline:
        time.sleep(0.02)
    assert not controller.busy


def test_online_first_run_preserves_connection_then_authenticates_after_drop(tmp_path):
    with MockPortalServer() as server:
        server.state.online = True
        cfg = make_config(tmp_path, server)
        controller = AppController(cfg)
        assert controller.user_id == server.state.user_id
        assert not controller.daemon.has_saved_server
        assert controller.bootstrap_first_run()
        wait_worker(controller)
        assert server.state.online
        assert server.state.login_calls == 0
        assert controller.logout_now()
        wait_worker(controller)
        assert server.state.online  # template address never used for logout
        server.state.online = False
        try:
            assert controller.start_watch()
            deadline = time.monotonic() + 15
            while not server.state.online and time.monotonic() < deadline:
                time.sleep(0.05)
            assert server.state.online
            assert server.state.login_calls == 1
            assert controller.server == server.base_url
        finally:
            controller.shutdown()
        loaded = config.load_config(cfg['_config_path'])
        assert loaded['url']['server'] == server.base_url
        assert loaded['ipfix']['enabled'] is False
        assert loaded['network']['probes'] == cfg['network']['probes']


def test_offline_first_run_applies_discovery_in_current_process(tmp_path):
    with MockPortalServer() as server:
        server.state.online = False
        cfg = make_config(tmp_path, server)
        controller = AppController(cfg)
        assert controller.bootstrap_first_run()
        wait_worker(controller)
        assert server.state.online
        assert server.state.login_calls == 1
        assert controller.server == server.base_url
        assert controller.daemon.server == server.base_url
        assert controller.cfg['ipfix']['enabled'] is False


def test_empty_profile_does_not_start_guard_or_send_logout(tmp_path):
    with MockPortalServer() as server:
        cfg = make_config(tmp_path, server, configured=False)
        controller = AppController(cfg)
        assert controller.needs_profile
        assert not controller.start_watch()
        daemon = Daemon(cfg, notifier=RecordingNotifier())
        assert daemon.login_once() == EXIT_AUTH_FAILED
        assert daemon.logout_once() == EXIT_AUTH_FAILED
        assert server.state.login_calls == 0
