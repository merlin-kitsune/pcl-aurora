"""只在 run.sh 创建的隔离目录里生成整合包样本。"""
from pathlib import Path
import json


def fixtures(jar, sha, icon):
    assert Path("isolated").exists()
    home = Path("game/versions/managed")
    sample = {"mods/a.jar": b"old", "mods/removed.jar": b"drop", "mods/custom.jar": b"initial",
              "config/yosbr/options.txt": b"player", "config/yosbr/config/controlify.json": b"old",
              "config/yosbr/config/player-options.json": b"old", "config/yosbr/config/midnightcontrols.json": b"old",
              "config/gone.cfg": b"drop", "config/user.cfg": b"old", "config/mod.toml": b"old",
              "options.txt": b"key_key.forward:w", "config/iris.properties": b"player",
              "config/keybinds.json": b"player", "shaderpacks/a.zip.txt": b"player",
              "resourcepacks/r.zip": b"old", "shaderpacks/a.zip": b"old",
              "datapacks/world.zip": b"old", "saves/B/datapacks/b.zip": b"old", "saves/B/level.dat": b"level",
              "scripts/setup.zs": b"old", "mods/off.jar": b"disabled", "mods/untouched.jar": b"stable"}
    for name, data in {**sample, "mods/extra.jar": b"custom", "untracked.txt": b"personal",
                       "PCL/Setup.ini": b"VersionArgumentIndieV2:True\r\n",
                       "PCL/config.json": b'{"user":1,"MinecraftInstallManifest":{"id":"old"}}',
                       "managed.jar": b"game", "managed.json": b"{}"}.items():
        (home / name).parent.mkdir(parents=True, exist_ok=True)
        (home / name).write_bytes(data)

    def pack(name, items, deps, files=None):
        meta = dict(formatVersion=1, game="minecraft", dependencies=deps, name="星空之旅",
                    versionId=name, files=files or [])
        entries = {"modrinth.index.json": meta, **{"overrides/" + k: v for k, v in items.items()}}
        if name != "v1":
            entries["client-overrides/config/mod.toml"] = b"client"
        Path(name + ".mrpack").write_bytes(jar(**entries))

    base = {"minecraft": "1.21.1"}
    pack("v1", sample, base)
    Path("modpack.mrpack").write_bytes(Path("v1.mrpack").read_bytes())
    cf_install = dict(name="CF", version="1", manifestType="minecraftModpack", manifestVersion=1,
                      minecraft={"version": "1.21.1", "modLoaders": []}, files=[], overrides="content")
    Path("cf-install.zip").write_bytes(jar(**{"manifest.json": cf_install, "content/config/hello.cfg": b"hello"}))
    changed = {key: b"new" for key in sample if key not in ("mods/removed.jar", "mods/custom.jar", "config/gone.cfg", "config/yosbr/config/midnightcontrols.json")}
    changed.update({"config/yosbr/config/sodium-options.json": b"added", "saves/C/datapacks/foreign.zip": b"bad", "mods/untouched.jar": b"stable", "mods/b.jar": b"add"})
    pack("v2", changed, base, [{"path": "mods/server", "env": {"client": "unsupported"}}])
    pack("v3", changed, {"minecraft": "1.21.4", "fabric-loader": "0.16.14"})
    mod_old = jar(**{"fabric.mod.json": {"id": "sky", "version": "1"}})
    mod_new = jar(**{"fabric.mod.json": {"id": "sky", "version": "2"}})
    Path("sky-new.jar").write_bytes(mod_new)
    reviewed = home.parent / "reviewed"
    (reviewed / "mods").mkdir(parents=True)
    (reviewed / "config").mkdir()
    (reviewed / "config/a.cfg").write_bytes(b"old")
    (reviewed / "config/b.cfg").write_bytes(b"old")
    (reviewed / "mods/sky-1.jar").write_bytes(mod_old)
    pack("review-1", {"mods/sky-1.jar": mod_old, "config/a.cfg": b"old", "config/b.cfg": b"old"}, base)
    pack("review-2", {"config/a.cfg": b"new", "config/b.cfg": b"new"}, base, [
        dict(path="mods/sky-2.jar", hashes={"sha1": sha(mod_new)}, downloads=["https://cdn.modrinth.com/data/xyz/versions/2/sky.jar"]),
        dict(path="config/more.ini", env={"client": "optional"}, hashes={"sha1": sha(b"more")},
             downloads=["https://cdn.modrinth.com/data/data/versions/2/more.ini"])])
    mod = "mods/sky-1.jar"
    source = home.parent / "origin"
    (source / "mods").mkdir(parents=True)
    (source / mod).write_bytes(mod_old)
    (source / "resourcepacks").mkdir()
    (source / "resourcepacks/pack-v1.zip").write_bytes(b"first")
    pack("source", {}, base, [
        dict(path=mod, hashes={"sha1": sha(mod_old)}, downloads=["https://cdn.modrinth.com/data/abc/versions/1/sky.jar"]),
        dict(path="resourcepacks/pack-v1.zip", hashes={"sha1": sha(b"first")},
             downloads=["https://cdn.modrinth.com/data/tex/versions/1/r.zip"])])
    pack("target", {"mods/sky-2.jar": mod_new}, base, [
        dict(path="resourcepacks/pack-v2.zip", hashes={"sha1": sha(b"second")},
             downloads=["https://cdn.modrinth.com/data/tex/versions/2/r.zip"])])
    Path("tex").write_bytes(b"second")
    forge = jar(**{"META-INF/mods.toml": '''[[mods]]
modId="alpha"
version="1"
[[mods]]
modId="beta"
version="1"'''})
    few = jar(**{"fabric.mod.json": {"id": "alpha", "version": "2"}})
    Path("few.jar").write_bytes(few)
    pack("renamed", {}, base, [
        dict(path="mods/sky-2.jar", hashes={"sha1": sha(few)}, downloads=["https://cdn.modrinth.com/data/abc/versions/2/sky.jar"])])
    pack("one-id", {"mods/alpha.jar": few}, base)
    multi = home.parent / "multi" / "mods"
    multi.mkdir(parents=True)
    (multi / "alpha.jar").write_bytes(forge)
    pack("duplicate", {"mods/alpha.jar": forge}, base)
    pack("same-path", {"mods/sky-1.jar": jar(**{"fabric.mod.json": {"id": "other", "version": "1"}})}, base)
    pack("unsafe", {"../bad": b"bad"}, base)
    for label, count in (("old", 0), ("new", 1)):
        cf = dict(manifestType="minecraftModpack", manifestVersion=1, name="CF fixture", version=label,
                  minecraft={"version": "1.21.1", "modLoaders": [{"id": "forge-52.0.1"}]},
                  files=[dict(projectID=22, fileID=3311 + count, required=True)], overrides="cfg")
        Path(label + ".zip").write_bytes(jar(**{"manifest.json": cf, "cfg/config/test": label}))
    entries = [dict(id=3311 + i, modId=22, gameId=432, fileName=f"test-{i}.jar", modules=[],
                    hashes=[dict(algo=1, value=sha(raw))]) for i, raw in enumerate([b"old", b"new"])]
    Path("files.json").write_text(json.dumps(entries), encoding="utf-8")
    Path("download.jar").write_bytes(b"new")
    other = home.parent / "cf"
    (other / "mods").mkdir(parents=True)
    (other / "mods/test-0.jar").write_bytes(b"old")
    (other / "config").mkdir()
    (other / "config/test").write_bytes(b"old")
    Path("runtime/PCL").mkdir(parents=True)
    Path("runtime/managed.json").write_bytes(b'{"id":"managed"}')
    Path("runtime/managed.jar").write_bytes(b"new game")
    Path("runtime/PCL/config.json").write_bytes(b'{"MinecraftInstallManifest":{"id":"new"}}')

    # 模拟一份有本地标题、图标、文件夹、设置文件以及世界数据包的离线清单。
    display = home.parent / "presentation"
    files = {
        "mods/renamed.jar": jar(**{"fabric.mod.json": {
            "id": "buildcraft", "name": "BuildCraft", "icon": {"64": "textures/logo.png"},
            "contact": {"homepage": "https://modrinth.com/mod/buildcraft"}}, "textures/logo.png": icon}),
        "mods/forge.jar": jar(**{"META-INF/mods.toml": '[[mods]]\nmodId="cottage"\ndisplayName="木屋"\nlogoFile="hut.png"', "hut.png": icon}),
        "mods/quilt.jar": jar(**{"quilt.mod.json": {"quilt_loader": {"id": "sapling",
            "metadata": {"name": "sapling", "icon": "sapling.png"}}}, "sapling.png": icon}),
        "mods/nothing.jar": b"malformed",
        "mods/badge.jar": jar(**{"fabric.mod.json": {"id": "packbadge", "name": "BackupBadge"}, "logo.png": b"corrupt", "pack.png": icon}),
        "mods/root.jar": jar(**{"fabric.mod.json": {"id": "token", "name": "RootBadge"}, "logo.png": icon}),
        "mods/case.jar": jar(**{"fabric.mod.json": {"id": "quartz", "name": "Quartz", "icon": "./ui/BADGE.png"}, "ui/badge.png": icon}),
        "saves/World/datapacks/world.zip": jar(**{"pack.mcmeta": {"pack": {"title": "遗迹", "description": "隐藏说明"}}, "pack.png": icon}),
        "resourcepacks/local/pack.mcmeta": b'{"pack":{"title":"Wildflower"}}',
        "resourcepacks/local/pack.png": icon, "resourcepacks/local/assets/other.txt": b"data",
        "resourcepacks/renamed.zip": Path("resource.old").read_bytes(),
        "shaderpacks/clouds.zip": jar(**{"shaders/shaders.properties": "name=Sky Light", "pack.png": icon}),
        "shaderpacks/clouds.zip.txt": b"settings", "config/mod.toml": b"settings",
        "shaderpacks/renamed.zip": Path("shader.old").read_bytes()
    }
    records = []
    for path, raw in files.items():
        f = display / path
        f.parent.mkdir(exist_ok=True, parents=True)
        (display / (path + ".disabled" if path == "mods/forge.jar" else path)).write_bytes(raw)
        records.append(dict(Path=path, Hash=sha(raw), Owned=True, Origin="overrides"))
    (display / "PCL/Modpack").mkdir(parents=True)
    (display / "PCL/Logo.png").write_bytes(icon)
    (display / "PCL/Modpack/manifest.json").write_text(json.dumps(dict(Format="Modrinth", Name="Test", Game="1.21.1",
        Files=records)), encoding="utf-8")
