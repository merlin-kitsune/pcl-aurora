"""MCP 冒烟。实际服务、HTTP 请求、WPF 控件，隔离凭据、测试平台及实例。"""
import _winapi
import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import shutil
import threading
import time
import zipfile
from urllib.parse import parse_qs, urlsplit
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

assert Path("isolated").exists()
if os.environ.get("PCL_PERF_MCP_JAVA") == "1":
    os.environ["PCL_TRIAL_JAVA"] = shutil.which("java") or "java"
    subprocess.run(["javac", "-encoding", "UTF-8", "-d", ".", str(Path(__file__).with_name("TrialClient.java")),
                    *map(str, sorted(Path(__file__).with_name("trial").glob("*.java")))], check=True)
root = Path("game/versions/packs")
data = io.BytesIO()
with zipfile.ZipFile(data, "w") as z:
    z.writestr("pack.mcmeta", '{"pack":{"pack_format":34,"description":"demo"}}')
payload = data.getvalue()
sha = hashlib.sha1(payload).hexdigest()
for filename in ["resourcepacks/demo.zip", "mods/old.jar.disabled", "saves/private/datapacks/private.zip",
                 "datapacks/rain.zip", "shaderpacks/light.zip", "config/private.ini"]:
    path = root / filename
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(payload)
(root / "packs.json").write_text(json.dumps(dict(id="packs", clientVersion="1.21.1", mainClass="test", libraries=[])))
(root / "PCL/Modpack").mkdir(parents=True)
(root / "PCL/Modpack/manifest.json").write_text(json.dumps(dict(
    Format="Modrinth", Name="demo", Version="1", Game="1.21.1", Loader="Fabric",
    Source=dict(Platform="Modrinth", Project="example", Release="first"),
    Files=[dict(Path="resourcepacks/demo.zip", Hash=sha, Owned=True), dict(Path="resourcepacks/gone.zip", Hash=sha)])))


def release(project, file, name, day=1):
    return dict(project_id=project, id=name, name=name, version_number=name, dependencies=[], loaders=["minecraft"],
                date_published=f"2026-01-0{day}T00:00:00Z", version_type="release", downloads=12, game_versions=["1.21.1", "1.21.1-rc1"],
                files=[dict(filename=file, primary=True, hashes=dict(sha1=sha), size=len(payload),
                            url="https://cdn.modrinth.com/data/demo/" + file)])


# 关系检查需要真正的 Mod 元数据，缺失依赖与停用影响可分别断言。
for mod, deps in [("support", {}), ("addon", {"support": "*", "missing": "*"}), ("child", {"addon": "*"})]:
    with zipfile.ZipFile(mod + ".jar", "w") as archive:
        archive.writestr("fabric.mod.json", json.dumps(dict(schemaVersion=1, id=mod, version="1.0.0", depends=deps)))


def resource_sample(kind, platform):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as archive:
        if kind == "mod":
            archive.writestr("fabric.mod.json", json.dumps(dict(schemaVersion=1, id="audit" + platform, version="1.0.0")))
        elif kind == "shader":
            archive.writestr("shaders/test.fsh", "sample")
        else:
            archive.writestr("pack.mcmeta", '{"pack":{"pack_format":34,"description":"demo"}}')
            folder = "data" if kind == "datapack" else "assets"
            archive.writestr(f"{folder}/audit/file.json", "{}")
    return buf.getvalue()


kinds = ["mod", "datapack", "resourcepack", "shader"]
categories = ["fabric", "datapack", "minecraft", "iris"]
classes = [6, 6945, 12, 6552]
sitepaths = ["mc-mods", "data-packs", "texture-packs", "shaders"]
samples = {}
for kind in kinds:
    for platform in ("cf", "mr"):
        filename = platform + "-" + kind + (".jar" if kind == "mod" else ".zip")
        samples[filename] = resource_sample(kind, platform)
        Path(filename).write_bytes(samples[filename])
        if platform == "mr" and kind != "mod":
            revised = io.BytesIO(samples[filename])
            with zipfile.ZipFile(revised, "a") as archive:
                archive.writestr("new.txt", "v2")
            samples[kind + "-v2.zip"] = revised.getvalue()
            Path(kind + "-v2.zip").write_bytes(revised.getvalue())

for dep in ("mods/sample.jar", "mods/1.12.2/sample.jar"):
    path = Path("legacy") / dep
    path.parent.mkdir(exist_ok=True, parents=True)
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr("mcmod.info", json.dumps([dict(modid="sample", name="Sample", version="1")]))


pack = io.BytesIO()
with zipfile.ZipFile(pack, "w") as archive:
    archive.writestr("modrinth.index.json", json.dumps(dict(formatVersion=1, game="minecraft", versionId="2",
        name="demo", files=[], dependencies={"minecraft": "1.21.1", "fabric-loader": "0.4.8.155"})))
    archive.writestr("overrides/config/pack-new.toml", "new = true")
samples["b.mrpack"] = pack.getvalue()
for name, target in (("local-update", "options.txt"), ("blocked-update", "mods/blocked.jar")):
    with zipfile.ZipFile(name + ".mrpack", "w") as archive:
        archive.writestr("modrinth.index.json", json.dumps(dict(formatVersion=1, game="minecraft", versionId="2",
            name="demo", files=[dict(path=target, hashes=dict(sha1=sha), fileSize=len(payload),
                                    downloads=["https://example.invalid/never-download"])],
            dependencies={"minecraft": "1.21.1", "fabric-loader": "0.4.8.155"})))
        archive.writestr("overrides/config/pack-new.toml", "new = true")


direct = io.BytesIO()
with zipfile.ZipFile(direct, "w") as archive:
    rows = []
    for kind in ("resourcepack", "shader"):
        filename = "mr-" + kind + ".zip"
        rows.append(dict(path=kind + "packs/" + filename if kind == "shader" else "resourcepacks/" + filename,
                         fileSize=len(samples[filename]), hashes=dict(sha1=hashlib.sha1(samples[filename]).hexdigest()),
                         downloads=["https://cdn.modrinth.com/data/audit/versions/version/" + filename],
                         env=dict(client="optional" if kind == "shader" else "required")))
    archive.writestr("modrinth.index.json", json.dumps(dict(formatVersion=1, game="minecraft", versionId="3",
        name="direct", files=rows, dependencies={"minecraft": "1.21.1", "fabric-loader": "0.16.10"})))
    archive.writestr("overrides/config/direct.toml", "pack = true")
samples["direct.mrpack"] = direct.getvalue()
direct_release = release("direct", "direct.mrpack", "direct1")
direct_release["files"][0].update(size=len(direct.getvalue()), hashes=dict(sha1=hashlib.sha1(direct.getvalue()).hexdigest()))
for variant in ("safe", "unsafe"):
    with zipfile.ZipFile(variant + ".zip", "w") as archive:
        archive.writestr("manifest.json", json.dumps(dict(manifestVersion=1, name="local", version="1", overrides="overrides",
            files=[], minecraft=dict(version="1.21.1", modLoaders=[dict(id="fabric-0.16.10", primary=True)]))))
        archive.writestr("overrides/config/local.txt", "local")
        if variant == "unsafe":
            archive.writestr("overrides/PCL/Setup.ini", "bad")


with zipfile.ZipFile("direct.zip", "w") as archive:
    archive.writestr("manifest.json", json.dumps(dict(manifestVersion=1, name="direct-cf", version="1", overrides="overrides",
        files=[dict(projectID=900, fileID=92000, required=True)],
        minecraft=dict(version="1.21.1", modLoaders=[dict(id="fabric-0.16.10", primary=True)]))))
samples["direct.zip"] = Path("direct.zip").read_bytes()


def cf_file(project, file_id, name, day=1):
    return dict(id=file_id, modId=project, gameId=432, displayName=name, releaseType=1,
                fileDate=f"2026-01-0{day}T00:00:00Z", downloadCount=45, fileName=name, fileLength=len(samples[name]),
                hashes=[dict(algo=1, value=hashlib.sha1(samples[name]).hexdigest())],
                gameVersions=["1.21.1", "Fabric"], downloadUrl="https://edge.forgecdn.net/files/93/100/" + name)


def mod_release(project, number, dependencies):
    name = f"{project}-{number}.jar"
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as jar:
        jar.writestr("fabric.mod.json", json.dumps(dict(schemaVersion=1, id=project, version=str(number), depends={"middle": ">=2"} if project == "needsnew" else {})))
    samples[name] = buf.getvalue()
    result = release(project, name, project + str(number), number)
    result["loaders"] = ["fabric"]
    result["files"][0].update(size=len(samples[name]), hashes=dict(sha1=hashlib.sha1(samples[name]).hexdigest()))
    result["dependencies"] = [dict(project_id=k, version_id=v, dependency_type="required") for k, v in dependencies]
    result["dependencies"].append(dict(project_id="optional", dependency_type="optional"))
    return result


mod_release("cfapi", 1, [])
projects = {
    "direct": [direct_release],
    "partner": [mod_release("partner", 1, [("middle", "middle1")])],
    "slow": [mod_release("slow", 1, [("middle", "middle1")])],
    "parent": [mod_release("parent", i, [("middle", None), ("P7dR8mSH", None)]) for i in (1, 2)],
    "middle": [mod_release("middle", 1, [("P7dR8mSH", None)]), mod_release("middle", 2, [])],
    "P7dR8mSH": [mod_release("P7dR8mSH", 1, [("middle", "middle1")])],
    "needsnew": [mod_release("needsnew", 1, [("middle", None)])],
    "broken": [mod_release("broken", 1, [("middle", "middle9")])],
}


class Local(BaseHTTPRequestHandler):
    def do_POST(self):
        raw = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path.startswith("/v2/version_files"):
            result = {v["files"][0]["hashes"]["sha1"]: v for versions in projects.values() for v in versions
                      if v["files"][0]["hashes"]["sha1"] in raw["hashes"]}
        elif self.path.startswith("/v1/mods/files") and raw["fileIds"] == [92000]:
            result = dict(data=[cf_file(900, 92000, "cf-mod.jar")])
        elif self.path.startswith("/v1/fingerprints/432"):
            result = dict(data=dict(exactMatches=[dict(file=dict(modId=306612, fileFingerprint=v)) for v in raw["fingerprints"]]))
        else:
            return self.send_error(404)
        data = json.dumps(result).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        path = self.path.split("?")[0]
        qs=parse_qs(urlsplit(self.path).query)
        if path == "/v2/project/direct/version":
            response = [direct_release, dict(direct_release, id="ambiguous", files=direct_release["files"] * 2)]
        elif path.startswith("/v2/project/") and path.split("/")[3] in projects:
            key = path.split("/")[3]
            response = projects[key] if path.endswith("/version") else dict(
                id=key, slug=key, title=key, description="fixture", downloads=10, updated="2026-01-02T00:00:00Z",
                categories=["fabric"], game_versions=["1.21.1"], project_type="modpack" if key == "direct" else "mod")
        elif path == "/v1/mods/search" and qs.get("searchFilter",[""])[0].lower().startswith("audit"):
            i=classes.index(int(qs["classId"][0]))
            kind=kinds[i]
            response = dict(data=[dict(id=900+i, slug="audit"+kind, name="Audit"+kind, summary="sample", downloadCount=27,
                                       dateReleased="2026-01-01T00:00:00Z", categories=[], classId=classes[i],
                                       links=dict(websiteUrl="https://www.curseforge.com/minecraft/"+sitepaths[i]+"/audit"+kind),
                                       latestFilesIndexes=[dict(fileId=92000+i, gameVersion="1.21.1")])],
                            pagination=dict(totalCount=1))
        elif path in ("/v1/mods/939", "/v1/mods/940"):
            key = int(path.split("/")[-1])
            category = "modpacks" if key == 940 else "mc-mods"
            response = dict(data=dict(id=key, slug="test" + str(key), name="Test", summary="sample", downloadCount=23,
                            dateReleased="2026-01-01T00:00:00Z", categories=[], classId=4471 if key == 940 else 6,
                            links=dict(websiteUrl="https://www.curseforge.com/minecraft/" + category + "/test" + str(key)),
                            latestFilesIndexes=[dict(fileId=key * 100, gameVersion="1.21.1")]))
        elif path == "/v1/mods/939/files":
            response = dict(data=[cf_file(939, 93900+i, f"middle-{i}.jar", i) for i in (1, 2)],
                            pagination=dict(totalCount=2, resultCount=2))
        elif path == "/v1/mods/940/files":
            response = dict(data=[cf_file(940, 94000, "direct.zip")], pagination=dict(totalCount=1, resultCount=1))
        elif path == "/v1/mods/306612":
            response = dict(data=dict(id=306612, slug="cf-api", name="CF API", summary="sample", downloadCount=23,
                                       dateReleased="2026-01-01T00:00:00Z", categories=[], classId=6,
                                       links=dict(websiteUrl="https://www.curseforge.com/minecraft/mc-mods/cf-api"),
                                       latestFilesIndexes=[dict(fileId=93100, gameVersion="1.21.1")]))
        elif path == "/v1/mods/306612/files":
            name = "cfapi-1.jar"
            response = dict(data=[dict(id=93100, modId=306612, gameId=432, displayName="CF API", releaseType=1,
                                      fileDate="2026-01-01T00:00:00Z", downloadCount=45, fileName=name,
                                      fileLength=len(samples[name]), hashes=[dict(algo=1, value=hashlib.sha1(samples[name]).hexdigest())],
                                      gameVersions=["1.21.1","Fabric"], downloadUrl="https://edge.forgecdn.net/files/93/100/"+name)],
                            pagination=dict(totalCount=1, resultCount=1))
        elif path.startswith("/v1/mods/90") and path.endswith("/files"):
            i=int(path.split("/")[-2])-900
            name="cf-"+kinds[i]+(".jar" if i==0 else ".zip")
            deps = [dict(modId=306612, relationType=3), dict(modId=123456, relationType=2)] if i == 0 else []
            response=dict(data=[dict(dependencies=deps,id=92000+i,modId=900+i,gameId=432,displayName="Audit"+kinds[i],releaseType=1,
                                       fileDate="2026-01-01T00:00:00Z", downloadCount=45, fileName=name,
                                       fileLength=len(samples[name]), hashes=[dict(algo=1, value=hashlib.sha1(samples[name]).hexdigest())], gameVersions=["1.21.1","Fabric"],
                                       downloadUrl="https://edge.forgecdn.net/files/92/000/"+name)],pagination=dict(totalCount=1,resultCount=1))
        elif path == "/v2/search" and qs.get("query",[""])[0].lower().startswith("audit"):
            kind=json.loads(qs["facets"][0])[0][0].split(":")[1]
            i=kinds.index(kind)
            response=dict(hits=[dict(project_id="audit"+kind,slug="audit"+kind,title="Audit"+kind,description="sample",downloads=12,
                                     date_modified="2026-01-01T00:00:00Z", categories=[categories[i]], versions=["1.21.1"],
                                     project_type="mod" if kind=="datapack" else kind)], total_hits=1)
        elif path.startswith("/v2/project/audit") and path.endswith("/version"):
            key=path.split("/")[-2]
            kind=key[5:]
            i=kinds.index(kind)
            item=release(key,"mr-"+kind+(".jar" if i==0 else ".zip"),"rel"+kind)
            item["loaders"] = [categories[i]]
            primary = item["files"][0]
            blob = samples[primary["filename"]]
            primary.update(size=len(blob), hashes=dict(sha1=hashlib.sha1(blob).hexdigest()))
            item["files"].insert(0, dict(primary, filename="sources.jar", primary=False))
            response = [item]
            if kind == "mod":
                response += [dict(item, id="quiltOnly", loaders=["quilt"]), dict(item, id="wrongProject", project_id="other"),
                             dict(item, id="ambiguous", files=[primary, primary])]
            if kind == "shader":
                response.append(release(key, "invalid.zip", "badShader"))
            if kind != "mod":
                revised = release(key, kind + "-v2.zip", "new" + kind, 2)
                revised["loaders"] = [categories[i]]
                blob = samples[kind + "-v2.zip"]
                revised["files"][0].update(size=len(blob), hashes=dict(sha1=hashlib.sha1(blob).hexdigest()))
                response.append(revised)
        elif path[1:] in samples:
            if path == "/slow-1.jar":
                time.sleep(1)
            response = samples[path[1:]]
        elif path == "/invalid.zip":
            response = payload
        elif path == "/v1/mods/search":
            response = dict(data=[dict(id=61, slug="demo", name="CF Demo", summary="sample", downloadCount=27,
                                       dateReleased="2026-01-01T00:00:00Z", categories=[], classId=12,
                                       links=dict(websiteUrl="https://www.curseforge.com/minecraft/texture-packs/demo"),
                                       latestFilesIndexes=[dict(fileId=11122, gameVersion="1.21.1")])],
                            pagination=dict(totalCount=1))
        elif path == "/v1/mods/61/files":
            response = dict(data=[dict(id=11122, modId=61, gameId=432, displayName="CF Demo", releaseType=1,
                                       fileDate="2026-01-01T00:00:00Z", downloadCount=45, fileName="cf.zip",
                                       fileLength=len(payload), hashes=[dict(algo=1, value=sha)], gameVersions=["1.21.1"],
                                       downloadUrl="https://edge.forgecdn.net/files/11/122/cf.zip")],
                            pagination=dict(totalCount=1, resultCount=1))
        elif path == "/v2/search":
            response = dict(hits=[dict(project_id="demo", slug="demo", title="Demo", description="sample", downloads=12,
                                       date_modified="2026-01-01T00:00:00Z", categories=["minecraft"],
                                       versions=["1.21.1"], project_type="resourcepack")], total_hits=1)
        elif path == "/v2/project/demo/version":
            response = [release("demo", "demo.zip", "demo1")]
        elif path == "/v2/project/example/version":
            response = [release("example", "a.mrpack", "first"), release("example", "b.mrpack", "next", 2)]
            response[1]["files"][0].update(size=len(pack.getvalue()), hashes=dict(sha1=hashlib.sha1(pack.getvalue()).hexdigest()))
        elif path == "/custom-pack-feed.json":
            response = dict(versions=[
                dict(version="1.0.0", name="Custom 1.0.0", downloadUrl="/b.mrpack", releaseDate="2026-01-01T00:00:00Z", releaseType="release"),
                dict(version="2.0.0", name="Custom 2.0.0", downloadUrl="/b.mrpack", releaseDate="2026-01-02T00:00:00Z", releaseType="release")
            ])
        elif path == "/demo.zip":
            time.sleep(0.5)
            response = payload
        else:
            return self.send_error(404)
        body = response if isinstance(response, bytes) else json.dumps(response).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


alias = Path("game/versions/link")
outside = Path("downloads-elsewhere").resolve()
outside.mkdir()
_winapi.CreateJunction(str(outside), str(alias.absolute()))
kube_external = Path("kube-external").resolve()
(kube_external / "server_scripts").mkdir(parents=True)
(kube_external / "server_scripts/demo.js").write_text("test", encoding="utf8")
(kube_external / "demo.js").write_text("test", encoding="utf8")
kube_links = [Path("kube-linked-root/kubejs"), Path("kube-linked-sub/kubejs/server_scripts")]
for link in kube_links:
    link.parent.mkdir(parents=True)
    _winapi.CreateJunction(str(kube_external), str(link.absolute()))

with ThreadingHTTPServer(("127.0.0.1", 0), Local) as server:
    threading.Thread(target=server.serve_forever, daemon=True).start()
    os.environ["BENCH_URL"] = f"http://127.0.0.1:{server.server_port}"
    os.environ["NO_PROXY"] = "127.0.0.1,localhost"
    try:
        # MRPACK 和普通 ZIP 各执行一轮 Java 窗口、超时、诊断与退出测试。
        limit = 340 if os.environ.get("PCL_PERF_MCP_JAVA") == "1" else 170
        subprocess.run(["src/Plain Craft Launcher 2/bin/Plain Craft Launcher 2.exe"], check=True, timeout=limit)
    finally:
        server.shutdown()
        assert alias.is_junction() and alias.resolve() == outside
        alias.rmdir()
        for link in kube_links:
            assert link.is_junction() and link.resolve() == kube_external
            link.rmdir()
    assert Path("download/demo.zip").read_bytes() == payload
    for product in ("PCL Aurora", "PCL Reborn"):
        assert not list(Path(product).rglob("*.key"))
