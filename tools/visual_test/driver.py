"""Minimal MCP stdio driver for GUO visual testing.

Spawns tools/guo_mcp/run.py as a child with GUO_MCP_PORT/TOKEN env,
speaks JSON-RPC (MCP 2025-06-18) over its stdio, exposes helpers:
  state()       -> guo_state result
  ui()          -> guo_ui result
  shot(path)    -> guo_screenshot saved to path, returns (w,h)
  key(name)     -> press+release named key
  typ(text)     -> type unicode text into focused field
  click(x,y)    -> left click at viewport px
  waitf(n)      -> guo_wait n frames
  quit()        -> guo_quit
Usage: import driver; d = driver.connect(); d.shot("a.png"); d.close()
"""
import base64
import json
import os
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RUN_PY = os.path.join(ROOT, "guo_mcp", "run.py")


class Driver:
    def __init__(self, proc):
        self.proc = proc
        self._id = 0

    def _req(self, method, params=None, timeout=120):
        self._id += 1
        rid = self._id
        msg = {"jsonrpc": "2.0", "id": rid, "method": method}
        if params is not None:
            msg["params"] = params
        self.proc.stdin.write(json.dumps(msg) + "\n")
        self.proc.stdin.flush()
        import time
        t0 = time.time()
        while True:
            if time.time() - t0 > timeout:
                raise TimeoutError(f"MCP {method} timed out after {timeout}s")
            line = self.proc.stdout.readline()
            if not line:
                raise RuntimeError(f"MCP bridge closed during {method}")
            line = line.strip()
            if not line:
                continue
            try:
                resp = json.loads(line)
            except json.JSONDecodeError:
                continue
            if resp.get("id") != rid:
                continue
            if "error" in resp:
                raise RuntimeError(f"MCP {method} error: {resp['error']}")
            return resp.get("result")

    def call(self, name, arguments=None, timeout=120):
        return self._req("tools/call", {"name": name, "arguments": arguments or {}}, timeout)

    def state(self):
        return self.call("guo_state")

    def ui(self):
        return self.call("guo_ui")

    def waitf(self, n):
        return self.call("guo_wait", {"frames": n})

    def shot(self, path):
        res = self.call("guo_screenshot")
        content = res.get("content", res) if isinstance(res, dict) else res
        items = content if isinstance(content, list) else [content]
        for item in items:
            if isinstance(item, dict) and item.get("type") == "image":
                data = base64.b64decode(item["data"])
                with open(path, "wb") as f:
                    f.write(data)
                return path
        raise RuntimeError(f"no image in screenshot result keys: {list(res.keys()) if isinstance(res, dict) else type(res)}")

    def key(self, name, ctrl=False, shift=False, alt=False):
        base = {"kind": "key", "key": name}
        if ctrl:
            base["ctrl"] = True
        if shift:
            base["shift"] = True
        if alt:
            base["alt"] = True
        self.call("guo_input", dict(base, pressed=True))
        self.call("guo_input", dict(base, pressed=False))

    def clear_chat(self):
        self.key("A", ctrl=True)
        self.key("Backspace")

    def typ(self, text):
        self.call("guo_input", {"kind": "text", "text": text})

    def click(self, x, y):
        self.call("guo_input", {"kind": "motion", "x": int(x), "y": int(y)})
        self.call("guo_input", {"kind": "button", "button": "Left", "pressed": True})
        self.call("guo_input", {"kind": "button", "button": "Left", "pressed": False})

    def close(self):
        try:
            self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.terminate()
        except Exception:
            pass


def connect():
    port = os.environ.get("GUO_MCP_PORT")
    token = os.environ.get("GUO_MCP_TOKEN")
    if not port or not token:
        raise RuntimeError("set GUO_MCP_PORT and GUO_MCP_TOKEN first")
    proc = subprocess.Popen(
        [sys.executable, RUN_PY],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL,
        text=True,
        bufsize=1,
        env=dict(os.environ),
    )
    d = Driver(proc)
    d._req("initialize", {
        "protocolVersion": "2025-06-18",
        "capabilities": {},
        "clientInfo": {"name": "visual-test", "version": "1.0"},
    })
    proc.stdin.write(json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}) + "\n")
    proc.stdin.flush()
    return d


if __name__ == "__main__":
    d = connect()
    print("state:", json.dumps(d.state())[:500])
    d.close()
    print("driver OK")
