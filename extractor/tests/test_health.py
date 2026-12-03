from fastapi.testclient import TestClient

from talent_reservoir_extractor import main

client = TestClient(main.app)


def test_health_ok_when_all_tools_present(monkeypatch):
    monkeypatch.setattr(main.shutil, "which", lambda b: f"/usr/bin/{b}")
    r = client.get("/health")
    assert r.status_code == 200
    body = r.json()
    assert body["status"] == "ok"
    assert body["tools"] == {"libreoffice": True, "tesseract": True}


def test_health_503_when_a_tool_is_missing(monkeypatch):
    monkeypatch.setattr(main.shutil, "which", lambda b: None if b == "tesseract" else f"/usr/bin/{b}")
    r = client.get("/health")
    assert r.status_code == 503
    assert r.json()["status"] == "missing-tools"
    assert r.json()["tools"]["tesseract"] is False


def test_no_interactive_docs_exposed():
    assert client.get("/docs").status_code == 404
    assert client.get("/openapi.json").status_code == 404
