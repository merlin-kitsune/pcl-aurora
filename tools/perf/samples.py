"""创建只含合成数据的轻量与大型实例，以及两种平台指纹的测试文件。"""
import json
import zipfile
from pathlib import Path

game = Path("game")
for tag, count in [("lite", 15), ("many", 20_000)]:
    instance = game / "versions" / tag
    instance.mkdir(parents=True)
    data = {
        "mainClass": "net.minecraft.client.main.Main",
        "id": "1.20.1",
        "clientVersion": "1.20.1",
        "type": "release",
        "releaseTime": "2024-01-01T00:00:00Z",
        "libraries": [
            {"name": f"org.pcl:test{i}:1.0",
             "downloads": {"artifact": {"url": "https://example.invalid/placeholder"}}}
            for i in range(160)
        ],
    }
    (instance / f"{tag}.json").write_text(json.dumps(data), encoding="utf-8")
    with zipfile.ZipFile(instance / f"{tag}.jar", "w") as jar:
        jar.writestr("version.json", '{"name":"1.20.1","id":"1.20.1"}')
        for i in range(count):
            jar.writestr(f"sample/Class{i}.class", b"")

folder = game / "mods800"
folder.mkdir()
for i in range(800):
    (folder / f"mod{i}-1.0.jar").write_bytes(f"{i}the-quick-brown-fox".encode() * 512)
