"""Pages link their scripts and stylesheet with a hash of the file, so a
browser fetches the new copy after an update."""

from __future__ import annotations

import os
import re

from fastapi.testclient import TestClient

from app import assets
from app.main import app


def test_pages_link_static_files_with_their_hash(session):
    client = TestClient(app)
    for page in ("/", "/login"):
        links = re.findall(r'(?:src|href)="(/static/[^"]+\.(?:js|css)[^"]*)"', client.get(page).text)
        assert links
        for link in links:
            assert re.search(r"\?v=[0-9a-f]{12}$", link), link
            assert client.get(link).status_code == 200


def test_the_hash_changes_with_the_file(tmp_path, monkeypatch):
    script = tmp_path / "x.js"
    script.write_text("old")
    monkeypatch.setattr(assets, "STATIC", tmp_path)
    monkeypatch.setattr(assets, "_hashes", {})
    before = assets.asset("x.js")
    assert assets.asset("x.js") == before
    script.write_text("new")
    os.utime(script, (1, 1))
    assert assets.asset("x.js") != before
    assert assets.asset("missing.js") == "/static/missing.js"
