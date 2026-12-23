"""只监听本机随机端口，以固定速度返回可校验的 64 KiB 样本。"""
import hashlib
import os
import subprocess
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

data = b"PCL_OFFLINE_TEST" * 4096
icon = Path("src/Plain Craft Launcher 2/Images/Icons/NoIcon.png").read_bytes()


class Local(BaseHTTPRequestHandler):
    def do_GET(self):
        path = self.path.split("?")[0]
        if path == "/icon.png":
            time.sleep(0.4)
            payload = icon
        elif path == "/probe.jar":
            payload = data
        else:
            return self.send_error(404)
        self.send_response(200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        for i in range(0, len(payload), 4096):
            time.sleep(0.055)
            self.wfile.write(payload[i:i + 4096])
            self.wfile.flush()


with ThreadingHTTPServer(("127.0.0.1", 0), Local) as server:
    threading.Thread(target=server.serve_forever, daemon=True).start()
    os.environ["BENCH_URL"] = f"http://127.0.0.1:{server.server_port}/probe.jar"
    os.environ["BENCH_HASH"] = hashlib.sha1(data).hexdigest()
    os.environ["NO_PROXY"] = "127.0.0.1,localhost"
    launcher = Path("src/Plain Craft Launcher 2/bin/Plain Craft Launcher 2.exe").resolve()
    try:
        subprocess.run([str(launcher)], timeout=90, check=True)
    finally:
        server.shutdown()
    if Path("game/received.jar").read_bytes() != data:
        raise ValueError("本地下载文件内容不匹配")
