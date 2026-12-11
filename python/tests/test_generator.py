"""End-to-end generate loop with a fake Claude client (no network)."""
from pathlib import Path
from types import SimpleNamespace

from zspec2py.generator import generate

HERE = Path(__file__).parent
EX = HERE.parent.parent / "examples"


class FakeClient:
    def __init__(self, replies):
        self.replies = list(replies)
        self.requests = []
        self.beta = SimpleNamespace(messages=SimpleNamespace(stream=self._stream))

    def _stream(self, **kw):
        self.requests.append({**kw, "messages": list(kw["messages"])})
        code = self.replies.pop(0)
        msg = SimpleNamespace(
            content=[SimpleNamespace(type="text", text=f"Here it is.\n```python\n{code}```")],
            stop_reason="end_turn", model=kw["model"],
            usage=SimpleNamespace(input_tokens=1, output_tokens=1))
        return _Ctx(msg)


class _Ctx:
    def __init__(self, msg):
        self.msg = msg

    def __enter__(self):
        return SimpleNamespace(get_final_message=lambda: self.msg)

    def __exit__(self, *a):
        return False


def test_repair_loop(tmp_path):
    bad = (HERE / "impls" / "queue_lifo.py").read_text()
    good = (HERE / "impls" / "queue_good.py").read_text()
    client = FakeClient([bad, good])
    out = tmp_path / "queue.py"
    rep = generate(EX / "bounded_queue.z", out, client=client, log=lambda m: None)
    assert rep["ok"] and rep["rounds"] == 2
    assert out.read_text() == good
    assert (tmp_path / "test_queue.py").exists() and (tmp_path / "queue.z").exists()
    second = client.requests[1]["messages"]
    assert second[-1]["role"] == "user" and "head items" in second[-1]["content"]
    assert client.requests[0]["model"] == "claude-opus-5-5"
    assert "identical" not in second[-1]["content"]


def test_identical_code_is_called_out(tmp_path):
    bad = (HERE / "impls" / "queue_lifo.py").read_text()
    good = (HERE / "impls" / "queue_good.py").read_text()
    client = FakeClient([bad, bad, good])
    logs = []
    rep = generate(EX / "bounded_queue.z", tmp_path / "queue.py", client=client,
                   log=logs.append)
    assert rep["ok"] and rep["rounds"] == 3
    third = client.requests[2]["messages"][-1]["content"]
    assert third.startswith("Your last reply is identical") and "expected" in third
    assert any("identical to the previous round" in m for m in logs)


def test_ollama_backend(tmp_path):
    """Generate loop against a fake Ollama /api/chat server."""
    import json
    import threading
    from http.server import BaseHTTPRequestHandler, HTTPServer

    from zspec2py.generator import OllamaBackend

    replies = [(HERE / "impls" / "queue_lifo.py").read_text(),
               (HERE / "impls" / "queue_good.py").read_text()]
    seen = []

    class H(BaseHTTPRequestHandler):
        def do_POST(self):
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            seen.append((self.path, body))
            code = replies.pop(0)
            out = json.dumps({"message": {"role": "assistant",
                                          "content": f"```python\n{code}```"},
                              "done": True, "prompt_eval_count": 100, "eval_count": 50})
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(out.encode())

        def log_message(self, *a):
            pass

    srv = HTTPServer(("127.0.0.1", 0), H)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    try:
        backend = OllamaBackend("qwen3-coder", f"127.0.0.1:{srv.server_port}",
                                temperature=0.3)
        rep = generate(EX / "bounded_queue.z", tmp_path / "queue.py", backend=backend,
                       log=lambda m: None)
    finally:
        srv.shutdown()
    assert rep["ok"] and rep["rounds"] == 2
    path, body = seen[1]
    assert path == "/api/chat" and body["model"] == "qwen3-coder" and not body["stream"]
    roles = [m["role"] for m in body["messages"]]
    assert roles == ["system", "user", "assistant", "user"]
    assert body["options"]["num_ctx"] == 32768
    # the repair round runs hotter than the first
    assert seen[0][1]["options"]["temperature"] == 0.3
    assert body["options"]["temperature"] == 0.5


def test_driver_annotation_and_main_required(tmp_path):
    from zspec2py import load_spec
    from zspec2py.generator import driver_prompt, has_main

    spec = load_spec((EX / "guess_game.z").read_text())
    assert spec.driver.startswith("GuessingGame.") and "You got it in" in spec.driver
    assert "s? at random" in driver_prompt(spec)
    no_main = (HERE / "impls" / "guess_good.py").read_text()
    with_main = (HERE / "impls" / "guess_with_main.py").read_text()
    assert not has_main(no_main) and has_main(with_main)
    client = FakeClient([no_main, with_main])
    rep = generate(EX / "guess_game.z", tmp_path / "guess.py", client=client,
                   log=lambda m: None)
    assert rep["ok"] and rep["rounds"] == 2
    first = client.requests[0]["messages"][0]["content"]
    assert "<driver>" in first
    assert "missing def main()" in client.requests[1]["messages"][-1]["content"]



def test_no_driver_no_main(tmp_path):
    client = FakeClient([(HERE / "impls" / "queue_good.py").read_text()])
    rep = generate(EX / "bounded_queue.z", tmp_path / "q.py", client=client,
                   log=lambda m: None, max_rounds=1)
    assert rep["ok"] and "main()" not in client.requests[0]["messages"][0]["content"]


def test_objectz_prompt_and_repair(tmp_path):
    bad = (HERE / "impls" / "bank_partial_transfer.py").read_text()
    good = (HERE / "impls" / "bank_good.py").read_text()
    client = FakeClient([bad, good])
    out = tmp_path / "bank.py"
    logs = []
    rep = generate(EX / "bank.oz", out, client=client, log=logs.append)
    assert rep["ok"] and rep["rounds"] == 2
    assert (tmp_path / "bank.oz").exists()
    first = client.requests[0]["messages"][0]["content"]
    assert "Object-Z specification" in first and "Object-Z rules" in first
    assert "class Savings(Account):" in first
    assert "def transfer(self, from_, to, amt)" in first
    assert "Bank.Transfer: explicit precondition" in first
    repair = client.requests[1]["messages"][-1]["content"]
    assert "changed the state before refusing" in repair
    passed = [m for m in logs if "PASS" in m]
    assert passed and "(0 steps" not in passed[0]
