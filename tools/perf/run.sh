#!/usr/bin/env bash
# 从仓库根目录用 Git Bash 运行。只构建临时副本，不启动主窗体或访问玩家的游戏目录。
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
export PYTHONUTF8=1
if [[ ${PCL_PERF_MCP:-0} == 1 ]]; then export PCL_PERF_PACKS=1; fi
mkdir -p .tmp
stage=$(mktemp -d .tmp/pcl-perf-phase2.XXXXXXXX)
echo "测试目录 $stage"
python tools/perf/prepare.py "$stage"
cd "$stage"
if [[ ${PCL_PERF_MEMORY:-0} != 1 && ${PCL_PERF_PACKS:-0} != 1 ]]; then python ../../tools/perf/samples.py; fi
(cd src && dotnet restore PCLCS/PCLCS.csproj --verbosity quiet)
msbuild=${MSBUILD:-"/c/Program Files (x86)/Microsoft Visual Studio/2022/BuildTools/MSBuild/Current/Bin/amd64/MSBuild.exe"}
"$msbuild" 'src/Plain Craft Launcher 2/Plain Craft Launcher 2.vbproj' -p:Configuration=Release -m:2 -nr:false -nologo -v:minimal >build.log 2>&1 || {
    grep -i 'error ' build.log | head -15
    exit 1
}
mkdir tmp
export TEMP="$(cygpath -aw tmp)" TMP="$(cygpath -aw tmp)" PCL_PERF="$(cygpath -aw .)"
export PCL_MS_CLIENT_ID='' PCL_CURSEFORGE_API_KEY=''
probe=loopback
if [[ ${PCL_PERF_PACKS:-0} == 1 ]]; then probe=packs; fi
if [[ ${PCL_PERF_MEMORY:-0} == 1 ]]; then probe=memory; fi
if [[ ${PCL_PERF_MCP:-0} == 1 ]]; then probe=mcp; fi
python "../../tools/perf/$probe.py" >process.log 2>&1 || { tail -15 measure.tsv; head process.log; exit 1; }
cat measure.tsv
grep -qx DONE measure.tsv
