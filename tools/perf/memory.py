"""只运行隔离测试副本。--memory 测试进程只能整理它自身。"""
import os
import subprocess
from pathlib import Path

if not Path("self-only").is_file() or not Path("isolated").is_file():
    raise RuntimeError("缺少隔离标记")
app = Path("src/Plain Craft Launcher 2/bin/Plain Craft Launcher 2.exe").resolve()
os.environ.pop("PCL_PROBE_OPT_ERROR", None)
subprocess.run([str(app)], timeout=30, check=True)
output = Path("measure.tsv")
data = output.read_text(encoding="utf-8")
if "内存优化失败，继续启动游戏" not in data or not data.endswith("DONE\n"):
    raise RuntimeError("启动前失败回退未通过")
normal = subprocess.run([str(app), "--memory"], timeout=15)
failed = subprocess.run([str(app), "--memory"], timeout=15, env=dict(os.environ, PCL_PROBE_OPT_ERROR="1"))
if not 0 <= normal.returncode <= 0x7FFFFFFF or failed.returncode not in (-1, 0xFFFFFFFF):
    raise RuntimeError((normal.returncode, failed.returncode))
output.write_text(data.removesuffix("DONE\n") + f"--memory 正常返回 {normal.returncode} KiB，模拟失败返回 -1\nDONE\n",
                  encoding="utf-8", newline="\n")
