"""使用 PATH 上的 JDK 重新构建内嵌的试启动辅助程序。"""
from pathlib import Path
import subprocess
import tempfile
import zipfile

launch = Path(__file__).resolve().parents[2] / "PCLCS/Launch"
with tempfile.TemporaryDirectory() as build:
    subprocess.run(["javac", "--release", "8", "-encoding", "UTF-8", "-g:none", "-d", build,
                    str(launch / "McpTrialAgent.java")], check=True)
    with zipfile.ZipFile(launch / "McpTrialAgent.jar", "w") as jar:
        jar.writestr(zipfile.ZipInfo("META-INF/MANIFEST.MF"),
                     "Manifest-Version: 1.0\r\nPremain-Class: pcl.trial.McpTrialAgent\r\n\r\n")
        for path in sorted(Path(build).rglob("*.class")):
            jar.writestr(zipfile.ZipInfo(path.relative_to(build).as_posix()), path.read_bytes())
