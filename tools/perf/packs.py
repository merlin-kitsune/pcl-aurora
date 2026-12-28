"""在临时实例运行资源更新。两个平台和下载地址都只指向本机。"""
import _winapi
import modpacks
import base64
import hashlib
import io
import json
import os
import subprocess
import threading
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

assert Path("isolated").exists()
root = Path("game/versions/packs")
root.mkdir(parents=True)
base = ""
old, new = {}, {}
icon = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")
seen = set()
kinds = {"resource": ("resourcepacks", 12, ["minecraft"], "assets"),
         "shader": ("shaderpacks", 6552, ["iris", "optifine"], "shaders")}


def sha(raw):
    return hashlib.sha1(raw).hexdigest()


def fingerprint(raw):
    data = raw.translate(None, b"\t\n\r ")
    h, m = 1 ^ len(data), 0x5BD1E995
    for i in range(0, len(data), 4):
        k = int.from_bytes(data[i:i + 4], "little")
        if i + 4 <= len(data):
            k = k * m & 0xffffffff
            k = (k ^ k >> 24) * m & 0xffffffff
            h = h * m & 0xffffffff ^ k
        else:
            h = (h ^ k) * m & 0xffffffff
    h = (h ^ h >> 13) * m & 0xffffffff
    return h ^ h >> 15


for i, (key, (name, _, loaders, folder)) in enumerate(kinds.items()):
    target = root / name
    target.mkdir(parents=True)
    for version, output in enumerate([old, new]):
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w") as archive:
            if version == 1 and key == "resource":
                archive.writestr("pack.mcmeta", json.dumps({"pack": {"description": [
                    {"text": "§a简中", "extra": [{"text": "资源包§r"}]}, "\n打包时间：2026-12-12"]}}))
            elif version == 1:
                archive.writestr("shaders/shaders.properties", "# name=comment\n" + r"shaderPack.name = \u661F\u6F9C光影")
            else:
                archive.writestr("pack.mcmeta", json.dumps({"pack": {"description": "Local description"}}))
            if key == "resource":
                archive.writestr("pack.png", icon)
            archive.writestr(folder + "/x", bytes(range(256)) * 264 + bytes([version]) + b"X" * i)
        output[key] = buf.getvalue()
    (target / "renamed.zip").write_bytes(old[key])
    Path(key + ".old").write_bytes(old[key])
    Path(key + ".new").write_bytes(new[key])
(root / "saves/B/datapacks").mkdir(parents=True)
(root / "saves/B/datapacks/renamed.zip").write_bytes(b"unchanged")
(root / "resourcepacks/local").mkdir()
(root / "resourcepacks/local/pack.png").write_bytes(icon)
(root / "resourcepacks/second.zip").write_bytes(old["resource"])

(root / "options.txt").write_text('resourcePacks:["file/renamed.zip","file/second.zip"]', encoding="utf-8")
(root / "shaderpacks/renamed.zip.txt").write_bytes(b"settings")


def jar(**entries):
    result = io.BytesIO()
    with zipfile.ZipFile(result, "w") as archive:
        for name, content in entries.items():
            archive.writestr(name, json.dumps(content) if isinstance(content, dict) else content)
    return result.getvalue()


(root / "resourcepacks/Minecraft-Mod-Language-Modpack-Converted-1.21.1.zip").write_bytes(jar(**{
    "pack.mcmeta": {"pack": {"pack_format": 34, "description": "该包由1.21和1.20和1.19版本合并\n作者：CFPA团队及汉化项目贡献者"}},
    "pack.png": b"corrupted" * 15,
}))

modpacks.fixtures(jar, sha, icon)
titles = Path("titles")
titles.mkdir()
(titles / "renamed.v2.ZIP").write_bytes(jar(**{"pack.mcmeta": {"pack": {
    "name": {"text": "§l暮色", "extra": ["之森"]}, "description": "介绍"}}}))
(titles / "partial.zip").write_bytes(jar(**{"pack.mcmeta": b"bad", "metadata.json": {"display_name": "冬雪"}}))
(titles / "too-large.zip").write_bytes(jar(**{"pack.mcmeta": {"pack": {"name": "A" * 140000}}}))
(titles / "long-name.zip").write_bytes(jar(**{"pack.mcmeta": {"pack": {"name": "A" * 100000}}}))
(titles / "bad-unicode.zip").write_bytes(jar(**{"shaderpack.properties": r"name=Faulty\uXY"}))
(titles / "broken.zip").write_bytes(b"invalid")
(titles / "shader.v1" / "shaders").mkdir(parents=True)
(titles / "shader.v1" / "shaders/shaders.properties").write_text("screen = test\n" + r"pack.name: \u6708\u5149", encoding="utf-8")
(titles / "literal.zip").write_bytes(jar(**{"shaderpack.properties": r"name Test\\u5149"}))
(titles / "folder.v2").mkdir()
(titles / "folder.zip").mkdir()
(titles / "pack.zip.ZIP").write_bytes(jar(**{"pack.mcmeta": {"pack": {"title": "包内别名", "description": "不是标题"}}}))
(titles / "simple.zip").write_bytes(jar(**{"pack.mcmeta": {"pack": {"description": "§f汉化万用包\n打包时间：样本"}}}))
(titles / "novalue.zip").write_bytes(jar(**{"pack.mcmeta": {"pack": {"name": "§r  ", "description": {"translate": "missing.title"}}}}))

fallback = Path("fallback")
fallback.mkdir()
(fallback / "inline.jar").write_bytes(jar(**{"META-INF/neoforge.mods.toml": """
mods = [
  { modId = 'inline', version = '2.0', description = "comma, {modId = 'fake'} # test" },
  { modId = 'inline_sibling', version = '1.1' },
]
dependencies.inline = [{modId = 'inline_sibling', type = 'required', versionRange = '[1,2)'}]
"""}))
(fallback / "locator.jar").write_bytes(jar(**{
    "META-INF/services/net.minecraftforge.forgespi.locating.IModLocator": "sample.Locator",
    "transmog-mod.jar": jar(**{"META-INF/mods.toml": "[[mods]]" + chr(10) + "modId='located'"})}))

for host, version in [("low", "1.0.0"), ("high", "2.0.0")]:
    bundled = jar(**{"fabric.mod.json": {"id": "shared_lib", "version": version}})
    (fallback / (host + ".jar")).write_bytes(jar(**{"fabric.mod.json": {
        "id": host, "version": "1", "jars": [{"file": "lib.jar"}]}, "lib.jar": bundled}))
(fallback / "consumer.jar").write_bytes(jar(**{"fabric.mod.json": {
    "id": "consumer", "version": "1", "depends": {"shared_lib": ">=1.0"}}}))

for name, spec in [("strict", ">=2.0"), ("legacy", "<2.0")]:
    (fallback / (name + ".jar")).write_bytes(jar(**{"fabric.mod.json": {
        "id": name, "version": "1", "depends": {"shared_lib": spec}}}))

(fallback / "empty.jar").write_bytes(jar())
(fallback / "no_id.jar").write_bytes(jar(**{"fabric.mod.json": {}}))
(fallback / "wrapper.jar").write_bytes(jar(**{"fabric.mod.json": {"jars": [{"file": "lib.jar"}]}, "lib.jar": bundled}))

for outer, inner in [("1.0.0", "2.0.0"), ("2.0.0", "1.0.0")]:
    lib = jar(**{"fabric.mod.json": {"id": "shared_lib", "version": inner}})
    wrap = jar(**{"fabric.mod.json": {"id": "wrap", "version": outer, "jars": [{"file": "lib.jar"}]}, "lib.jar": lib})
    (fallback / ("branch" + outer[0] + ".jar")).write_bytes(jar(**{"fabric.mod.json": {
        "id": "branch" + outer[0], "version": "1", "jars": [{"file": "wrap.jar"}]}, "wrap.jar": wrap}))

(fallback / "standalone.jar").write_bytes(jar(**{"fabric.mod.json": {"id": "shared_lib", "version": "2.0.0"}}))
(fallback / "guard.jar").write_bytes(jar(**{"fabric.mod.json": {"id": "guard", "version": "1",
    "depends": {"shared_lib": ">=2"}, "breaks": {"shared_lib": "<2"}}}))
for host, version, spec in [("forge_one", "1.5", "[1,2)"), ("forge_two", "2.5", "[2,3)")]:
    desc = {"identifier": {"group": "fixture", "artifact": "jar_lib"},
            "version": {"range": spec, "artifactVersion": version}, "path": "META-INF/jarjar/lib.jar"}
    (fallback / (host + ".jar")).write_bytes(jar(**{
        "META-INF/mods.toml": f'[[mods]]\nmodId="{host}"\nversion="1"',
        "META-INF/jarjar/metadata.json": {"jars": [desc]},
        "META-INF/jarjar/lib.jar": jar(**{"META-INF/mods.toml": f'[[mods]]\nmodId="jar_lib"\nversion="{version}"'})}))

server = jar(**{"fabric.mod.json": {"id": "dedicated", "version": "1", "environment": "server",
    "depends": {"server_lib": "*"}, "breaks": {"clientonly": "*"}}})
(fallback / "dedicated.jar").write_bytes(server)
(fallback / "clientonly.jar").write_bytes(jar(**{"fabric.mod.json": {
    "id": "clientonly", "version": "1", "environment": "client", "jars": [{"file": "dedicated.jar"}]}, "dedicated.jar": server}))

mods = root / "mods"
mods.mkdir()
nested = jar(**{"fabric.mod.json": {"id": "inside", "version": "2.0.0", "depends": {"minecraft": "1.21.x", "lib": "^1.2.0"}}})
incompatible = jar(**{"fabric.mod.json": {"id": "old", "version": "1", "depends": {"minecraft": "<1.19", "wrong": "*"}}})
(mods / "main.jar").write_bytes(jar(**{"fabric.mod.json": {
    "id": "main", "name": "Main Mod", "version": "1.0.0",
    "depends": {"inside": ">=2.0", "lib_alias": "^1.2.0", "absent": "*", "off": "*", "too_old": ">=1.5.0"},
    "suggests": {"optional": "*"}, "breaks": {"conflict": "<2.0.0"},
    "jars": [{"file": "nested.jar"}, {"file": "other.jar"}]},
    "nested.jar": nested, "other.jar": incompatible}))
for name in ["lib", "off", "too_old", "conflict", "client"]:
    item = {"id": name, "version": "1.2.1"}
    if name == "lib":
        item["provides"] = ["lib_alias"]
    if name == "client":
        item["depends"] = {"main": "*"}
    (mods / (name + ".jar" + (".disabled" if name == "off" else ""))).write_bytes(jar(**{"fabric.mod.json": item}))
forge = """
[[mods]]
modId="forge_host"
displayName="Forge #1"
version="1.0"
[[mods]]
modId="sibling"
version="3.1"
[[dependencies.forge_host]]
modId="sibling"
mandatory=true
versionRange="[3.0,4.0)"
[[dependencies.forge_host]]
modId="server_only"
side="SERVER"
[[dependencies.forge_host]]
modId="too_old"
versionRange="[2,)"
mandatory=true
[[dependencies.sibling]]
modId="client"
type="discouraged"
"""
(mods / "forge.jar").write_bytes(jar(**{"META-INF/neoforge.mods.toml": forge}))
(mods / "bad.jar").write_bytes(b"not a jar")


def metadata(path, body):
    path, _, scenario = path.partition("?")
    if scenario == "retry":
        if path == "/v2/version_files":
            assert body["hashes"] == [sha(old["resource"])]
        if path == "/v1/fingerprints/432":
            assert body["fingerprints"] == [fingerprint(old["resource"])]
    # 光影包仅在 CurseForge 找到，资源包来自两个平台。
    if path.startswith("/v2/"):
        found = {}
        for key in (["shader"] if scenario in ("reverse", "cross") else ["resource"]):
            update = path.endswith("update_individual")
            h = sha(old[key])
            requested = {e["hash"]: e for e in body["hashes"]} if update else body["hashes"]
            if h not in requested:
                continue
            if update:
                assert requested[h]["loaders"] == (["iris"] if scenario == "cross" else kinds[key][2])
                assert requested[h]["game_versions"] == ["1.21.1"]
            seen.add((key, path))
            raw = new[key] if update else old[key]
            num = "2" if update else "1"
            found[h] = dict(name=key + num, id="v" + num, project_id=key, version_number=num,
                            date_published="2025-02-0" + num + "T00:00:00Z", version_type="release", downloads=4,
                            loaders=kinds[key][2], game_versions=["1.21.1"],
                            files=[dict(primary=False, filename="wrong.jar"),
                                   dict(primary=True, filename=key + num + ".zip", url=base + "/" + key,
                                        size=len(raw), hashes=dict(sha1=sha(raw)))])
            if scenario == "cross":
                if update:
                    del found[h]
                else:
                    found[h]["loaders"] = ["iris"]
                continue
            if update:
                if scenario == "wrong-game":
                    found[h]["game_versions"] = ["1.21.2"]
                if scenario == "wrong-project":
                    found[h]["project_id"] = "other"
                if scenario == "downgrade":
                    found[h]["date_published"] = "2024-02-01T00:00:00Z"
                if scenario in ("wrong-loader", "fallback"):
                    found[h]["loaders"] = ["fabric"]
                if scenario == "equal-hash":
                    found[h]["files"][1]["hashes"]["sha1"] = h
        return found
    matches, projects, files = [], [], []
    for index, key in enumerate(["resource", "shader"], 1):
        if scenario == "reverse" and key == "shader":
            continue
        if key == "resource" and scenario in ("wrong-loader", "downgrade", "equal-hash", "fallback"):
            continue
        project = 50000 + index
        ident = 10000000 + index
        fp = fingerprint(old[key])
        for update, raw in enumerate([old[key], new[key]]):
            num = str(update + 1)
            data = dict(id=ident if update else ident - 10, gameId=432, isAvailable=True, modId=project,
                        displayName=key + num, fileName=key + num + ".zip", fileLength=len(raw), fileFingerprint=fp,
                        hashes=[dict(algo=1, value=sha(raw))], fileDate="2025-02-0" + num + "T00:00:00Z",
                        downloadUrl=base + "/" + key, downloadCount=1, releaseType=1, gameVersions=["1.21.1"] + kinds[key][2])
            if not update and fp in body.get("fingerprints", []):
                if scenario in ("optifine", "cross"):
                    data["gameVersions"] = ["1.21.1"]
                if scenario == "collision":
                    data["hashes"][0]["value"] = "0" * 40
                matches.append(dict(id=project, file=data))
                seen.add((key, path))
            if update and ident in body.get("fileIds", []):
                if scenario == "wrong-game":
                    data["gameVersions"] = ["1.21.2"] + kinds[key][2]
                if scenario == "wrong-project":
                    data["modId"] += 80
                if scenario == "optifine":
                    data["gameVersions"] = ["1.21.1", "Iris"]
                if scenario in ("unavailable", "cross"):
                    data["id"] = ident
                    data["displayName"] = "wrong version"
                    data["fileDate"] = "2025-02-03T00:00:00Z"
                    data["isAvailable"] = scenario != "unavailable"
                if scenario in ("shader-loader", "fallback", "cross"):
                    data["gameVersions"] = ["1.21.1", "optifine"]
                files.append(data)
                seen.add((key, path))
        if project in body.get("modIds", []):
            projects.append(dict(id=project, isAvailable=True, classId=6 if scenario == "wrong-class" else kinds[key][1],
                                 slug=key, name="CF " + key, summary="hidden description", downloadCount=23,
                                 dateReleased="2025-02-02T00:00:00Z", categories=[dict(id=6553 if key == "shader" else 394)],
                                 logo=dict(thumbnailUrl=base + "/icon.png") if key == "shader" else None,
                                 links=dict(websiteUrl="https://www.curseforge.com/minecraft/" +
                                            ("shaders/" if key == "shader" else "texture-packs/") + key),
                                 latestFilesIndexes=[dict(fileId=ident, gameVersion="1.21.1")]))
    if "modIds" in body:
        return dict(data=projects)
    if "fileIds" in body:
        return dict(data=files)
    return dict(data=dict(exactMatches=matches))


class Local(BaseHTTPRequestHandler):
    def reply(self, payload, content_type):
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def reply_range(self, payload, content_type, etag=None, last_modified="Wed, 05 Feb 2025 00:00:00 GMT"):
        hdr = self.headers.get("Range")
        if hdr and hdr.startswith("bytes="):
            spec = hdr[6:].split(",")[0].strip()
            s_part, _, e_part = spec.partition("-")
            if s_part == "":
                count = int(e_part)
                start = max(0, len(payload) - count)
                end = len(payload) - 1
            else:
                start = int(s_part)
                end = len(payload) - 1 if e_part == "" else min(len(payload) - 1, int(e_part))
            chunk = payload[start:end + 1]
            self.send_response(206)
            self.send_header("Content-Type", content_type)
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Range", f"bytes {start}-{end}/{len(payload)}")
            self.send_header("Content-Length", str(len(chunk)))
            if etag:
                self.send_header("ETag", etag)
            if last_modified:
                self.send_header("Last-Modified", last_modified)
            self.end_headers()
            self.wfile.write(chunk)
            return
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Length", str(len(payload)))
        if etag:
            self.send_header("ETag", etag)
        if last_modified:
            self.send_header("Last-Modified", last_modified)
        self.end_headers()
        self.wfile.write(payload)

    def do_HEAD(self):
        key = self.path.split("?")[0].strip("/")
        if key == "head-403/v2.mrpack":
            self.send_error(403)
            return
        if key in ("v1.mrpack", "v2.mrpack"):
            raw = Path(key).read_bytes()
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Length", str(len(raw)))
            self.send_header("ETag", f'"{key}-etag"')
            self.send_header("Last-Modified", "Wed, 05 Feb 2025 00:00:00 GMT")
            self.end_headers()
            return
        self.send_error(404)

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.reply(json.dumps(metadata(self.path, body)).encode(), "application/json")

    def do_GET(self):
        key = self.path.split("?")[0].strip("/")
        scenario = self.path.partition("?")[2]
        if key == "404-not-found":
            self.send_error(404)
            return
        if key in ("resume-last", "resume-two", "resume-full", "resume-no-range", "resume-empty"):
            if key == "resume-empty":
                if self.headers.get("Range") or getattr(self.server, "empty_sent", False):
                    self.send_response(204)
                    self.send_header("Content-Length", "1")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.close_connection = True
                    return
                self.server.empty_sent = True
            if key == "resume-no-range" and (self.headers.get("Range") or getattr(self.server, "retry_sent", False)):
                return self.reply(b"0123456789ABCDEF" * 70000, "application/octet-stream")
            if key == "resume-no-range":
                self.server.retry_sent = True
            data = b"0123456789ABCDEF" * 70000
            if self.headers.get("Range") or key == "resume-full":
                self.reply_range(data, "application/octet-stream")
            else:
                self.send_response(200)
                self.send_header("Content-Length", str(len(data)))
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(data[:-1 if key in ("resume-last", "resume-empty") else -2])
                self.close_connection = True
            return
        if key == "v2/project/testpack/version":
            docs = []
            for i in [1, 2]:
                raw = Path(f"v{i}.mrpack").read_bytes()
                docs.append(dict(name=f"Starlight v{i}", id=f"mr{i}", project_id="testpack", version_number=str(i),
                                 date_published=f"2025-02-0{i}T00:00:00Z", version_type="release", downloads=1,
                                 loaders=["minecraft"], game_versions=["1.21.1"], dependencies=[],
                                 files=[dict(primary=False, filename="server.zip"),
                                        dict(primary=True, filename=f"v{i}.mrpack", url=base + f"/v{i}.mrpack",
                                             size=len(raw), hashes=dict(sha1=sha(raw)))]))
            docs.extend([dict(docs[0], name=None), dict(docs[0], version_type=None), dict(docs[0], game_versions=None)])
            return self.reply(json.dumps(docs).encode(), "application/json")
        if key == "v1/mods/22/files":
            data = [dict(id=12345, gameId=432, modId=22, displayName="v1", fileName="test.zip", fileLength=100,
                         fileDate="2025-02-02T00:00:00Z", releaseType=1, gameVersions=["1.21.4", "Forge"],
                         downloadCount=1, hashes=[dict(algo=1, value="a"*40)], dependencies=[], isServerPack=False)]
            data.extend([{k: v for k, v in data[0].items() if k != "gameId"}, dict(data[0], gameVersions=None),
                         dict(data[0], hashes=[{}]), dict(data[0], dependencies=[{}])])
            return self.reply(json.dumps(dict(data=data, pagination=dict(totalCount=len(data)))).encode(), "application/json")
        if key == "redirect-308/v2.mrpack":
            self.send_response(308)
            self.send_header("Location", base + "/v2.mrpack")
            self.end_headers()
            return
        if key == "head-403/v2.mrpack":
            return self.reply_range(Path("v2.mrpack").read_bytes(), "application/octet-stream", etag='"head403-etag"')
        if key == "html-error.zip":
            return self.reply(b"<html><body>404 Not Found</body></html>", "text/html")
        if key in ("v1.mrpack", "v2.mrpack"):
            return self.reply_range(Path(key).read_bytes(), "application/octet-stream", etag=f'"{key}-etag"')
        if key == "custom-feed.json":
            v2_raw = Path("v2.mrpack").read_bytes()
            payload = dict(versions=[
                dict(version="1.0.0", name="Pack 1.0.0", downloadUrl="/v1.mrpack", releaseDate="2025-02-01T00:00:00Z", releaseType="release"),
                dict(version="2.0.0", name="Pack 2.0.0", downloadUrl="/v2.mrpack", releaseDate="2025-02-05T00:00:00Z",
                     releaseType="release", sha1=sha(v2_raw), changelog="Added new mods")
            ])
            return self.reply(json.dumps(payload).encode(), "application/json")
        if key == "gh-releases.json":
            payload = [
                dict(id=1, tag_name="v2.1.0-beta", name="Beta 2.1.0", prerelease=True, draft=False,
                     published_at="2025-02-10T00:00:00Z", html_url="https://github.com/test/pack/releases/tag/v2.1.0-beta",
                     body="Beta changelog", assets=[
                         dict(name="pack-server.zip", browser_download_url=base + "/v1.mrpack"),
                         dict(name="pack-client.mrpack", browser_download_url=base + "/v2.mrpack")
                     ]),
                dict(id=2, tag_name="v2.0.0", name="Release 2.0.0", prerelease=False, draft=False,
                     published_at="2025-02-05T00:00:00Z", html_url="https://github.com/test/pack/releases/tag/v2.0.0",
                     body="Stable changelog", assets=[
                         dict(name="pack-server.zip", browser_download_url=base + "/v1.mrpack"),
                         dict(name="pack-client.mrpack", browser_download_url=base + "/v2.mrpack")
                     ]),
                dict(id=3, tag_name="v3.0.0-draft", name="Draft", prerelease=False, draft=True,
                     published_at="2025-03-01T00:00:00Z", assets=[
                         dict(name="pack.mrpack", browser_download_url=base + "/v2.mrpack")
                     ])
            ]
            return self.reply(json.dumps(payload).encode(), "application/json")
        if key == "broken.png":
            return self.reply(b"<html>unavailable</html>", "text/html")
        if key in ("icon.png", "late-icon.png"):
            return self.reply(icon, "image/png")
        if key == "v2/projects" and "fixtureMod" in scenario:
            docs = [dict(id="fixtureMod", title="Mock Project", slug="fixture", project_type="mod", description="",
                         game_versions=["1.21.1"], downloads=2, categories=["fabric"],
                         icon_url=base + "/icon.png", updated="2025-02-02T00:00:00Z")]
            return self.reply(json.dumps(docs).encode(), "application/json")
        if key == "v2/projects":
            item = "shader" if scenario in ("cross", "reverse") else "resource"
            docs = [dict(id=item, title="MR " + item, slug=item, description="hidden description",
                         project_type="shader" if item == "shader" else "resourcepack",
                         game_versions=["1.21.1"], downloads=8, categories=["realistic", "32x"],
                         icon_url=base + "/icon.png", updated="2025-02-02T00:00:00Z")]
            return self.reply(json.dumps(docs).encode(), "application/json")
        if key == "v2/project/resource/version":
            docs = []
            if scenario == "detail-old":
                docs = list(metadata("/v2/version_files", {"hashes": [sha(old["resource"])]}).values())
            if scenario in ("fallback", "detail"):
                docs = list(metadata("/v2/version_files/update_individual", {"hashes": [
                    {"hash": sha(old["resource"]), "loaders": ["minecraft"], "game_versions": ["1.21.1"]}]}).values())
            return self.reply(json.dumps(docs).encode(), "application/json")
        if key in ("v1/mods/50001/files", "v1/mods/50002/files"):
            docs = {"data": []}
            if scenario.startswith("detail&"):
                file_id = 10000001 if key == "v1/mods/50001/files" else 10000002
                docs = metadata("/v1/mods/files", {"fileIds": [file_id]})
                docs["pagination"] = dict(resultCount=1, totalCount=1)
            if scenario in ("unavailable", "cross", "fallback"):
                docs = metadata("/v1/mods/files", {"fileIds": [10000002]})
                docs["data"][0]["id"] = 9999998
            return self.reply(json.dumps(docs).encode(), "application/json")
        if key == "missing":
            return self.send_error(404)
        self.reply(new[key], "application/octet-stream")


with ThreadingHTTPServer(("127.0.0.1", 0), Local) as server:
    threading.Thread(target=server.serve_forever, daemon=True).start()
    base = os.environ["BENCH_URL"] = f"http://127.0.0.1:{server.server_port}"
    os.environ["NO_PROXY"] = "127.0.0.1,localhost"
    alias = root.parent / "alias"
    linked = root.parent / "linked-world"
    linked.mkdir()
    linked_path = linked / "saves"
    _winapi.CreateJunction(str((root / "saves").resolve()), str(linked_path.absolute()))
    _winapi.CreateJunction(str(root.resolve()), str(alias.absolute()))
    try:
        subprocess.run([str(Path("src/Plain Craft Launcher 2/bin/Plain Craft Launcher 2.exe").resolve())],
                       timeout=90, check=True)
    finally:
        server.shutdown()
        assert alias.is_junction() and alias.resolve() == root.resolve()
        alias.rmdir()
        assert linked_path.is_junction() and linked_path.resolve() == (root / "saves").resolve()
        linked_path.rmdir()
    assert ("resource", "/v1/mods/files") in seen and ("resource", "/v2/version_files/update_individual") in seen
    for key, (name, *_) in kinds.items():
        assert (root / name / "renamed.zip").read_bytes() == new[key]
    assert Path("game/resourcepacks/renamed.zip").read_bytes() == new["resource"]
    assert (root / "saves/B/datapacks/renamed.zip").read_bytes() == b"unchanged"
    assert (root / "shaderpacks/renamed.zip.txt").read_bytes() == b"settings"
    assert (root / "options.txt").read_text() == 'resourcePacks:["file/renamed.zip","file/second.zip"]'
    assert not any(Path("tmp").rglob("PackUpdates/*.zip"))
    assert not any(root.rglob("*.pcltmp")) and not any(root.rglob("*.pclbak"))
