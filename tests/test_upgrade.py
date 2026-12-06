"""Existing deployments keep working across an update of Grid Backups, and back
(SE-2282). The backups are written by the released version, a checkout of it
in GB_RELEASED_REPO, and then read by this working copy:

- a standalone server: the GridBackups tree in the Quasar data folder, with
  the side files, the owner markers and the loss log
- two cluster nodes on one shared directory, first with one node on each
  version, then both on this one

Each time the new version reads the data in place: no existing file changes
when it loads, lists or backs up (a start takes a first backup of every grid,
as it always did), the backups are listed and a grid is restored from one.
Then the released version starts on what the new one added and reads that too.

The servers run without clients and are driven from the console through the
probe of the checkout they load. Without GB_RELEASED_REPO the tests are
skipped.
"""

from __future__ import annotations

import hashlib
import os
import re
import time
from pathlib import Path

import grids
import nodes
import pytest
import rig
import session
from conftest import wait_idle
from grids import ALPHA_STATION, CHARLIE_BASE

RELEASED = os.environ.get("GB_RELEASED_REPO")
pytestmark = pytest.mark.skipif(not RELEASED, reason="GB_RELEASED_REPO is not set")

# No scan of its own: a start must not write a backup before the test looked
CONFIG = {
    **session.DEFAULT_CONFIG,
    "ScanIntervalSeconds": 86400,
    "NumberOfBackupSaves": 50,
}
RESTORED = re.compile(r"Restored (\S+\.sbc) successfully\.")
AWAY = (0.0, 50000.0, 0.0)


def tree(root: Path) -> dict[str, str]:
    """Every file in the folders below the root with a hash of its content.
    Lock files are left out: they are empty and taking a lock may create one.
    So are the files in the root itself: on a standalone server those are
    GridBackups.cfg and its schema, which a load rewrites with the options
    the version has."""
    return {
        str(path.relative_to(root)): hashlib.sha256(path.read_bytes()).hexdigest()
        for path in sorted(root.rglob("*"))
        if path.is_file() and path.suffix != ".lock" and path.parent != root
    }


def setup(node: rig.Server) -> None:
    session.prepare_world(node)
    node.write_config(**CONFIG)


def start(servers: dict[rig.Server, str | Path]) -> None:
    for server in servers:
        server.stop()
    for server, repo in servers.items():
        server.use_plugin(Path(repo))
        server.start()
        wait_idle(server, timeout=120)


def run(server: rig.Server) -> None:
    assert server.console("!gridbackup run") == "Backup creation started."
    time.sleep(0.5)
    wait_idle(server, timeout=60)


def backups(root: Path, g: grids.Grid = ALPHA_STATION) -> list[str]:
    folder = root / str(g.owner) / g.folder
    return sorted(p.name for p in folder.glob("*.sbc")) if folder.exists() else []


def listed(server: rig.Server, g: grids.Grid = ALPHA_STATION) -> int:
    """How many backups of the grid the list command shows"""
    reply = server.console(f"!gridbackup list Alpha {g.entity_id}")
    return len(reply.splitlines()) - 1


def restore(server: rig.Server, number: int) -> None:
    """Restores Alpha's station in place from this backup, 1 the latest, with
    the station moved away. Forced: an earlier restore's copy is still there."""
    server.probe("place", ALPHA_STATION.entity_id, *AWAY)
    try:
        reply = server.console(f"!gridbackup restore Alpha {ALPHA_STATION.entity_id} {number} true true")
        assert RESTORED.fullmatch(reply.splitlines()[0]), reply
    finally:
        server.probe("place", ALPHA_STATION.entity_id, *ALPHA_STATION.position)


def kept(root: Path, written: dict[str, str]) -> bool:
    """Whether every file written before is still there, unchanged"""
    now = tree(root)
    return all(now.get(name) == digest for name, digest in written.items())


def count(root: Path) -> int:
    return len(backups(root))


def test_standalone_backups_of_the_released_version():
    server = rig.Server(1)
    server.stop()
    server.prepare([])
    setup(server)
    root = server.backups
    try:
        # The released version writes the backups, and a loss
        start({server: RELEASED})
        run(server)
        time.sleep(1.1)
        run(server)
        server.probe("delete", CHARLIE_BASE.entity_id)
        wait_idle(server)
        server.stop()
        written = tree(root)
        old = count(root)
        assert old >= 2
        assert any(name.startswith(".losses/") for name in written), sorted(written)
        assert any(name.startswith(".owners/") for name in written), sorted(written)

        # This version reads them in place
        start({server: rig.REPO})
        assert kept(root, written), "loading rewrote the backups"
        assert listed(server) == count(root) >= old
        assert kept(root, written), "listing rewrote the backups"
        restore(server, count(root))  # the oldest, written by the released version
        time.sleep(1.1)
        before = count(root)
        run(server)
        assert count(root) == before + 1
        assert kept(root, written)
        new = count(root)

        # The released version reads what this one added
        start({server: RELEASED})
        assert listed(server) == count(root) >= new
        restore(server, count(root) - new + 1)  # the last one this version wrote
        assert kept(root, written)
    finally:
        server.stop()


def test_cluster_directory_of_the_released_version():
    cluster = nodes.Cluster([1, 2], setup)
    old, new = cluster.nodes
    root = cluster.shared_dir(rig.GRID_BACKUPS_ID) / "GridBackups"
    for node in cluster.nodes:
        node.backups = root
    try:
        # Both nodes on the released version write the backups
        for node in cluster.nodes:
            node.use_plugin(Path(RELEASED))
        cluster.start()
        for node in cluster.nodes:
            wait_idle(node, timeout=120)
            run(node)
            time.sleep(1.1)
        cluster.stop()
        written = tree(root)
        assert count(root) >= 2

        # One node on each version shares the directory
        start({old: RELEASED, new: rig.REPO})
        assert kept(root, written), "loading rewrote the backups"
        assert listed(new) == listed(old) == count(root)
        assert kept(root, written), "listing rewrote the backups"
        before = count(root)
        run(new)
        assert listed(old) == count(root) == before + 1
        time.sleep(1.1)
        run(old)
        assert listed(new) == count(root) == before + 2
        restore(new, count(root))  # the oldest, written by the released version
        restore(old, 2)  # the one the new node wrote
        assert kept(root, written)

        # Both nodes on this version, then back on the released one
        start({old: rig.REPO, new: rig.REPO})
        assert listed(old) == count(root)
        before = count(root)
        run(old)
        assert listed(new) == count(root) == before + 1
        start({old: RELEASED, new: RELEASED})
        assert listed(old) == listed(new) == count(root)
        restore(old, 1)
        assert kept(root, written)
    finally:
        cluster.stop()
