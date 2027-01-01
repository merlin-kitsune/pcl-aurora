"""将工作树中构建所需的文件复制到空白目录，并隔离程序入口、下载和回收站。"""
import os
import shutil
import subprocess
import sys
from pathlib import Path

stage = Path(sys.argv[1]).resolve()
assert stage.parent == Path('.tmp').resolve() and not any(stage.iterdir())
main = 'Plain Craft Launcher 2'
root = stage / 'src'
files = subprocess.check_output(['git', 'ls-files', '-z', '--', main, 'PCLCS',
                                 'MeloongCore/Shared', 'MeloongCore/Wpf']).decode().split(chr(0))
# 包含尚未提交的代码及归属声明，也支持本地重命名后的源文件。
extra = subprocess.check_output(['git', 'ls-files', '-z', '--others', '--exclude-standard', '--',
    main, 'PCLCS', 'MeloongCore/Shared', 'MeloongCore/Wpf']).decode().split(chr(0))
for name in set(filter(None, files)) | {name for name in extra if name.endswith(('.vb', '.cs', '.xaml', '/NOTICE.txt', '/McpTrialAgent.jar'))}:
    if not Path(name).is_file():
        continue
    dest = root / name
    dest.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(name, dest)
memory = os.environ.get("PCL_PERF_MEMORY") == "1"
packs = os.environ.get("PCL_PERF_PACKS") == "1"
assert not (packs and memory)
probe = "MemoryProbe.vb" if memory else "PackProbe.vb" if packs else "PerfProbe.vb"
shutil.copyfile(Path("tools/perf") / probe, root / main / "PerfProbe.vb")
(stage / 'isolated').touch()


def edit(name, *edits):
    path = root / main / name
    text = path.read_text('utf-8-sig')
    for before, after in edits:
        if before not in text:
            raise ValueError((name, before))
        text = text.replace(before, after, 1)
    path.write_text(text, encoding='utf-8', newline='\n')


edit('Application.xaml', ('StartupUri="FormMain.xaml"', ''))
edit('Application.xaml.vb',
     ('Handles Me.Startup\n', 'Handles Me.Startup\n        PerfProbe.Execute()\n        Return\n'),
     ('Handles Me.DispatcherUnhandledException\n',
      'Handles Me.DispatcherUnhandledException\n        PerfProbe.Failed(e.Exception)\n        Return\n'))
edit('Plain Craft Launcher 2.vbproj',
     ('<Compile Include="GlobalSuppressions.vb"', '<Compile Include="PerfProbe.vb" />\n    <Compile Include="GlobalSuppressions.vb"'))
edit('Modules/Base/ModBase.vb', ('Public Identify As String = GetIdentify()', 'Public Identify As String = "0000-0000-0000-0000"'))
edit('Pages/PageSetup/Settings.vb',
     (r'GotValue = RegistryUtils.TryRead($"HKEY_CURRENT_USER\Software\{RegFolder}", Key, DefaultValue)', 'GotValue = DefaultValue'),
     ('Public Sub Save(Optional Instance As McInstance = Nothing)',
      'Public Sub Save(Optional Instance As McInstance = Nothing)\n            If Source = Sources.Registry Then Return'))
edit('Modules/Minecraft/ModMinecraft.vb', ('Private _McFolderSelected As String', 'Friend _McFolderSelected As String'))
if memory:
    # 只在隔离副本运行实际 Windows 工作集调用。禁用桌面窗口枚举，进程列表仅由测试进程自身组成。
    edit('../PCLCS/Launch/MemoryOptimizer.cs',
         ('var candidates = MinimizedProcesses();', """var candidates = new HashSet<int>();
            if (Environment.GetEnvironmentVariable("PCL_PROBE_OPT_ERROR") == "1")
                throw new InvalidOperationException("probe failure");"""))
    optimizer = root / 'PCLCS/Launch/MemoryOptimizer.cs'
    code = optimizer.read_text(encoding='utf-8')
    start = code.index('    [DllImport("user32.dll")]')
    end = code.index('    [DllImport("kernel32.dll")]', start)
    windows = Path('tools/perf/MemoryWindows.cs').read_text(encoding='utf-8')
    optimizer.write_text(code[:start] + windows + code[end:], encoding='utf-8')
    edit('Modules/Minecraft/GameMemoryPlan.vb',
         ('IO.File.GetAttributes(Dir.FullName)', r"""If Folder.EndsWith("\1.12.2\") AndAlso Environment.GetEnvironmentVariable("PCL_PROBE_DIR_ERROR") = "attributes" Then Throw New UnauthorizedAccessException()
                IO.File.GetAttributes(Dir.FullName)"""),
         ('For Each File In Dir.EnumerateFiles()', r"""If Folder.EndsWith("\1.12.2\") Then
                Select Case Environment.GetEnvironmentVariable("PCL_PROBE_DIR_ERROR")
                    Case "denied"
                        Throw New UnauthorizedAccessException()
                    Case "removed"
                        Throw New IO.DirectoryNotFoundException()
                End Select
            End If
            For Each File In Dir.EnumerateFiles()"""))
    edit('Application.xaml.vb',
         ('        PerfProbe.Execute()\n        Return\n',
          '        If Not e.Args.Contains("--memory") Then\n            PerfProbe.Execute()\n            Return\n        End If\n'))
    edit('Modules/Minecraft/ModLaunch.vb',
         ('Private Sub McLaunchMemoryOptimize(', 'Friend Sub McLaunchMemoryOptimize('))
    (stage / 'self-only').touch()
    sys.exit(0)

edit('Modules/Base/ModNet.vb', ('Folders.Add(Paths.AppData & ".minecraft\\")', 'Folders.Add(McFolderSelected)'))
if os.environ.get("PCL_PERF_MCP") == "1":
    import socket
    assert packs
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 26772 if os.environ.get("PCL_PERF_MCP_DEFAULT_PORT") == "1" else 0))
        port = sock.getsockname()[1]
    edit("../PCLCS/Mcp/McpServer.cs",
         ("127.0.0.1:26772", f"127.0.0.1:{port}"),
         ("Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)",
          'Environment.GetEnvironmentVariable("PCL_PERF")!'))
    shutil.copyfile(Path("tools/perf/McpProbe.vb"), root / main / "McpProbe.vb")
    edit("Plain Craft Launcher 2.vbproj",
         ('<Compile Include="PerfProbe.vb" />', '<Compile Include="PerfProbe.vb" /><Compile Include="McpProbe.vb" />'))
    edit("PerfProbe.vb", ("Await MainPage(Instance)", 'Await McpProbe.Run(Instance)\n            Mark("DONE")\n            Environment.Exit(0)'))
    edit("Pages/PageSetup/PageSetupSystem.xaml.vb",
         ("Private Sub McpCopy(", "Friend Sub McpCopy("),
         ("SetMcpClipboard(Data)", "McpProbe.Copy(Data, Sender Is BtnMcpKey OrElse Sender Is BtnMcpJson)"))
    confirm = 'MyMsgBox(Question, "MCP 操作请求", "允许本次", "拒绝", AllowEnter:=False, Cancellation:=Token)'
    edit("Modules/Mcp/McpActions.vb",
         ("FrmMain Is Nothing OrElse Not FrmMain.IsVisible", "FrmMain Is Nothing"),
         (confirm, f"If(McpProbe.RealDialog, {confirm}, McpProbe.Decide(Question))"),
         ('Dialogs.SaveFile("选择保存位置", Name, Nothing, {(Ext.Substring(1), "资源文件")})',
          'McpProbe.SaveTarget'))
    edit("Pages/PageDownload/ModDownloadLib.vb",
         ('Request.NewInstanceName & " 安装", McInstallLoadersGet(Request, CreatedSharedManagedFiles)', 'Request.NewInstanceName & " 安装", McpProbe.Install(Job:=Request)'),
         ('TaskId = Loader.Uuid', 'TaskId = Loader.Uuid\n            LoaderTaskbarAdd(Loader)\n            Return True'))
    edit("Modules/Mcp/McpInstanceTools.vb",
         ('Dialogs.SaveFile("选择整合包导出位置", PackName, Nothing, {(PackFormat, FormatName)})', 'McpProbe.ExportPath(PackFormat, FormatName)'),
         ("FrmMain.BtnExtraDownload.ShowRefresh()", ""),
         ("FrmMain.BtnExtraDownload.Ribble()", ""))
    edit("../PCLCS/Mcp/McpTrial.cs",
         ("while (!game.WaitForExit(250)) {",
          """if (command.Contains("timeout")) deadline = TimeSpan.FromMilliseconds(900);
            while (!game.WaitForExit(250)) {
                if (command.Contains("early")) {
                    File.WriteAllText(Path.Combine(root, "poll-started"), "");
                    if (!game.WaitForExit(5000)) throw new TimeoutException("trial process did not exit");
                }"""))
    edit("Modules/Mcp/McpPackTest.vb", ('Dim Outcome = Launch(Trial, Folder, Mode, Info, Status, Token)', 'Dim Outcome = McpProbe.TrialWindow(Folder, Mode, Info, Token)'))
    edit("Modules/Mcp/McpPackInstall.vb",
         ("Archive = ModpackManager.SelectFile()", "Archive = McpProbe.LocalPack"),
         ("Release.ToNetFile(Archive, ResourceVersion.DownloadReason.Standalone)", "McpProbe.Staged(Release, Archive)"),
         ("New NetFile(Urls, Dest,", 'New NetFile(New List(Of String) From {Environment.GetEnvironmentVariable("BENCH_URL") & "/" & Path.GetFileName(Item.Path)}, Dest,'),
         ("LoaderFolderRun(McInstanceListLoader, Root, LoaderFolderRunType.ForceRun, MaxDepth:=1, ExtraPath:=", "'"))
    edit("Modules/Mcp/McpUpdates.vb", ("Dim Archive = ModpackManager.SelectFile()", "Dim Archive = McpProbe.LocalPack"),
         ('Pair.Value.ToNetFile(Temp, ResourceVersion.DownloadReason.Dependency)',
          'McpProbe.Staged(Pair.Value, Temp)'))
    changes = root / main / "Modules/Mcp/McpUpdates.vb"
    changes.write_text(changes.read_text("utf-8").replace("DlModRequest(", "ModpackProbe.Api("), encoding="utf-8")
    edit("Modules/Mcp/McpComponents.vb",
         ("DlFabricListLoader.WaitForExit(c:=Token)", "McpProbe.Catalogs()"),
         ("DlLiteLoaderListLoader.WaitForExit(c:=Token)", "McpProbe.Catalogs()"),
         ("DlNeoForgeListLoader.WaitForExit(c:=Token)", "McpProbe.Catalogs()"),
         ("Worker.WaitForExit(Game, c:=Token)", 'Worker.Output = McpProbe.ForgeList()'))
    for module in ["ResourceSearcher", "ResourceProject"]:
        path = root / main / "Modules/Resource" / (module + ".vb")
        path.write_text(path.read_text("utf-8").replace("DlModRequest(", "ModpackProbe.Api("), encoding="utf-8")
    edit("PerfProbe.vb", ("If Not AwaitNetwork.Wait(10000)", "If False"),
         ("Private ResponseCase As String", 'Private ResponseCase As String = "mcp"'),
         ("Private DuringMerge As", "Friend DuringMerge As"))
    edit("Pages/PageDownload/Resource/PageDownloadCompDetail.xaml.vb",
         ("File.ToNetFile(Destination, Reason)", "McpProbe.Download(File, Destination, Reason)"),
         ("FrmMain.BtnExtraDownload.ShowRefresh()", ""),
         ("FrmMain.BtnExtraDownload.ShowRefresh()", ""),
         ("FrmMain.BtnExtraDownload.Ribble()", ""))

if packs:
    # 只把 MC、Fabric 和支持库网络端换成本地样本。保留真实安装、合并版本、写入组件清单和提交任务。
    edit('Pages/PageDownload/ModDownloadLib.vb',
         ('McDownloadClientLoader(Request.Components.MinecraftVersion, Request.MinecraftJson, VersionFolder)',
          'ModpackProbe.Client(Request.Components.MinecraftVersion, VersionFolder)'),
         ('McDownloadFabricLoader(FabricVersion, Request.Components.MinecraftVersion, TempMcFolder)',
          'ModpackProbe.Fabric(FabricVersion, Request.Components.MinecraftVersion, TempMcFolder)'),
         ('Task.Output = McLibNetFilesFromInstance(New McInstance(VersionFolder))', 'Task.Output = New List(Of NetFile)'))
    # 保留安装目录互斥和任务收尾，跳过测试主窗口的自动全局重扫。
    edit("Pages/PageDownload/ModDownloadLib.vb",
         ('McInstallFailedClearFolder(Loader, Release)', 'McInstallFailedClearFolder(Loader, Release)\n        Return'))
    manager = root / main / 'Modules/Minecraft/ModpackManager.vb'
    manager.write_text(manager.read_text("utf-8").replace("DlModRequest(", "ModpackProbe.Api(")
                       .replace("MyMsgBox(", "ModpackProbe.Prompt(")
                       .replace("MyMsgPack.Choose(", "ModpackProbe.Choose(")
                       .replace("LoaderFolderRun(McInstanceListLoader, McFolderSelected, LoaderFolderRunType.ForceRun, MaxDepth:=1, ExtraPath:=", "'"),
                       encoding="utf-8")
    edit("Modules/Minecraft/ModpackManager.vb",
         ("Dim Archive = SelectFile()", "Dim Archive = ModpackProbe.ArchivePath"))
    if os.environ.get("PCL_PERF_MCP") == "1":
        edit("Modules/Minecraft/ModpackManager.vb",
             ('Logger.Error(ex, Name & "失败", LogBehavior.Alert)', 'File.AppendAllText(Environment.GetEnvironmentVariable("PCL_PERF") & "/worker.txt", ex.ToString() & vbLf)'),
             ("FrmMain.BtnExtraDownload.ShowRefresh()", ""),
             ("Release.ToNetFile(Archive, ResourceVersion.DownloadReason.Standalone,\n                Release.GameVersions.FirstOrDefault(), Release.ModLoaders)",
              "McpProbe.Staged(Release, Archive)"),
             ("RunInUiWait(Sub() FrmMain.ShowModificationProgress())", ""))
    edit("Modules/Resource/ModpackCatalog.vb",
         ("DlModRequest(", "ModpackProbe.Api("), ("DlModRequest(", "ModpackProbe.Api("))
    edit("Pages/PageInstance/PageInstanceModpack.xaml.vb",
         ("Private Async Sub ShowDetails(", "Friend Async Sub ShowDetails("),
         ("MyMsgBox(Detail, Item.Title,", "ModpackProbe.ResourceDialog(Detail, Item.Title,"),
         ("OpenWebsite(Item.ProjectUrl)", "ModpackProbe.OpenResource(Item.ProjectUrl)"),
         ("OpenWebsite(Item.WikiUrl)", "ModpackProbe.OpenResource(Item.WikiUrl)"))
    shutil.copyfile(Path("tools/perf/ModpackProbe.vb"), root / main / "ModpackProbe.vb")
    edit('Plain Craft Launcher 2.vbproj',
         ('<Compile Include="PerfProbe.vb" />', '<Compile Include="PerfProbe.vb" /><Compile Include="ModpackProbe.vb" />'))
    edit("Modules/Base/ModNet.vb", ("'去重期间父任务可能已经取消", "PerfProbe.AfterDeduplication(Me)\n            '去重期间父任务可能已经取消"))
    edit('Modules/Base/ModNet.vb', ("'合并文件\n                    If IsNoSplit Then",
                                    "PerfProbe.Merging()\n                    If IsNoSplit Then"))
    edit('Modules/ModMain.vb', ('Private IsTaskTempCleared As Boolean = False', 'Private IsTaskTempCleared As Boolean = True'))
    # 隐藏的 WPF 测试窗口不可抢走桌面键盘焦点，测试通过 Text 属性主动触发搜索。
    edit('Controls/MySearchBox.xaml.vb', ('TextBox.Focus()', ''))
    # 实例化主窗口布局和导航栈，不运行启动流程、显示主窗口或执行动画。
    edit("FormMain.xaml.vb",
         ("Public Sub New()\n        ApplicationStartTick", "Public Sub New()\n        InitializeComponent()\n        Return\n        ApplicationStartTick"),
         ("Private Sub PageChangeAnim(TargetLeft As FrameworkElement, TargetRight As FrameworkElement)",
          "Private Sub PageChangeAnim(TargetLeft As FrameworkElement, TargetRight As FrameworkElement)\n        PageLeft = TargetLeft\n        PageRight = TargetRight\n        Return"))
    # 隐藏窗口测试没有主窗体上的下载悬浮按钮。
    loader = root / main / 'Modules/Base/ModLoader.vb'
    loader.write_text(loader.read_text('utf-8').replace('FrmMain.BtnExtraDownload.ShowRefresh()', ''), encoding='utf-8')
    edit('Controls/MyImage.vb',
         ('DlSourceModGet(Url)', 'If(Url.EndsWith("/broken.png"), Url.Replace("/broken.png", "/icon.png"), DlSourceModGet(Url))'))
    edit('Modules/Resource/ResourceVersion.vb',
         ('DlModRequest($"https://api.modrinth.com/v2/project/{ProjectId}/version?include_changelog=false")',
          'DlModRequest(PerfProbe.LocalApi($"https://api.modrinth.com/v2/project/{ProjectId}/version"))'),
         ('DlModRequest($"https://api.curseforge.com/v1/mods/{ProjectId}/files?pageSize=" &',
          'DlModRequest(PerfProbe.LocalApi($"https://api.curseforge.com/v1/mods/{ProjectId}/files") & "&pageSize=" &'))
    edit('Modules/Resource/LocalPackUpdates.vb', ('DlModRequest(Url,', 'DlModRequest(PerfProbe.LocalApi(Url),'),
         ('DlModRequest(Url)', 'DlModRequest(PerfProbe.LocalApi(Url))'),
         ('DlModRequest(Url)', 'DlModRequest(PerfProbe.LocalApi(Url))'),
         ('DlModRequest(ProjectUrl)', 'DlModRequest(PerfProbe.LocalApi(ProjectUrl))'))
    edit('Modules/Resource/PackInstaller.vb', ('FileUtils.Delete(Change.Backup, True)', 'IO.File.Delete(Change.Backup)'),
         ('FileUtils.Delete(Pack.File.FullName, True)', 'IO.File.Delete(Pack.File.FullName)'),
         ('IO.File.Replace(Change.Staged, Target, Change.Backup)',
          'IO.File.Replace(Change.Staged, Target, Change.Backup)\n                PerfProbe.AfterReplace(Worker.Parent)'))
    edit('Pages/PageInstance/PageInstanceResources.xaml.vb',
         ('MyMsgBox(Lines.Join(vbCrLf), Title, "百科搜索", "返回")', 'PerfProbe.LocalDetails(Lines.Join(vbCrLf), Title, "百科搜索", "返回")'),
         ('OpenWebsite("https://www.mcmod.cn/s?key="', 'PerfProbe.OpenWiki("https://www.mcmod.cn/s?key="'),
         ('Private Sub BtnSelectUpdate_Click()', 'Friend Sub BtnSelectUpdate_Click()'),
         ('Private Sub ChangeAllSelected(', 'Friend Sub ChangeAllSelected('))
    edit('Pages/PageInstance/MyLocalModItem.xaml.vb',
         ('Private Sub BtnUpdate_Click(', 'Friend Sub BtnUpdate_Click('),
         ('Select Case MyMsgBox(Message, If(Pack Is Nothing', 'Select Case PerfProbe.Confirm(Message, If(Pack Is Nothing'),
         ('Select Case MyMsgBox("要在哪个网站上查看更新日志？"', 'Select Case PerfProbe.ChooseLog("要在哪个网站上查看更新日志？"'),
         ('OpenWebsite(Entry.ChangelogUrls.First)', 'PerfProbe.OpenLog(Entry.ChangelogUrls.First)'),
         ('OpenWebsite(ModrinthUrl)', 'PerfProbe.OpenLog(ModrinthUrl)'),
         ('OpenWebsite(CurseForgeUrl)', 'PerfProbe.OpenLog(CurseForgeUrl)'))
    edit('Controls/MyToast.xaml.vb', ('Private DragStart As Double?', 'Friend DragStart As Double?'),
         ('Private Sub EndDrag()', 'Friend Sub EndDrag()'))
    edit('Pages/PageInstance/PageInstanceResources.Packs.vb',
         ('MyMsgBox($"是否要更新', 'PerfProbe.Confirm($"是否要更新'),
         ('FrmMain.BtnExtraDownload.ShowRefresh()', 'PerfProbe.Started += 1'),
         ('FrmMain.BtnExtraDownload.Ribble()', ''))
    edit('Modules/Base/ModBase.vb', ('If Not element.IsVisible Then Return False',
                                    'If FrmMain Is Nothing OrElse Not element.IsVisible Then Return False'))
    edit('Controls/MyScrollViewer.vb', ('        FrmMain.BtnExtraBack.ShowRefresh()',
                                       '        If FrmMain IsNot Nothing Then FrmMain.BtnExtraBack.ShowRefresh()'))
    sys.exit(0)

# 性能用例没有 FormMain，失败路径也只保留真实任务状态和通知，不刷新主窗体按钮。
edit('Modules/Base/ModLoader.vb',
     ('FrmMain.BtnExtraDownload.ShowRefresh()', 'FrmMain?.BtnExtraDownload.ShowRefresh()'))
edit('Modules/Resource/LocalResourceLoaders.vb',
     ('LocalResourceOnlineLoader.Start((ModList, Cache, Target), IsForceRestart:=True)', 'PerfProbe.Mark("scanned")'))
loader = root / main / 'Modules/Resource/LocalResourceLoaders.vb'
loader.write_text(loader.read_text('utf-8').replace('DlModRequest(', 'PerfProbe.Metadata('), encoding='utf-8')
edit('Modules/Base/ModBase.vb', ('SaveIni(FileName, Content)\n            IniCache(FileName) = Content',
     'PerfProbe.HashWrites += 1\n            SaveIni(FileName, Content)\n            IniCache(FileName) = Content'))
edit('Pages/PageInstance/PageInstanceResources.xaml.vb',
     ('Private Sub LoadUIFromLoaderOutput()', 'Friend Sub LoadUIFromLoaderOutput()'),
     ('Private ReadOnly SelectedMods', 'Friend ReadOnly SelectedMods'),
     ('Private Sub ChangeAllSelected(', 'Friend Sub ChangeAllSelected('),
     ('Private Sub EDMods(', 'Friend Sub EDMods('),
     ('FileUtils.Delete(Entry.File.FullName, True)',
      'PerfProbe.Mark("replace")\n                            IO.File.Move(Entry.File.FullName, Entry.File.FullName & "." & Guid.NewGuid().ToString() & ".saved")'),
     ('FrmMain.BtnExtraDownload.ShowRefresh()', 'PerfProbe.Mark("download-init")'),
     ('FrmMain.BtnExtraDownload.Ribble()', 'PerfProbe.Mark("reload-start")'))
# 隐藏的 HwndSource 没有 FormMain 祖先，勾选时直接设置视觉状态。
edit('Modules/Base/ModBase.vb', ('If Not element.IsVisible Then Return False', 'If FrmMain Is Nothing OrElse Not element.IsVisible Then Return False'))

edit('Pages/PageDownload/Resource/PageDownloadCompDetail.xaml.vb',
     ('Handles Me.Initialized\n        LoadPageArguments()', 'Handles Me.Initialized\n        Return'),
     ('Dim Result = ResourceVersion.FromProject(Source)', 'Dim Result = PerfProbe.Files'),
     ('(FrmMain.PageCurrent.Additional IsNot Nothing AndAlso', '(False AndAlso'),
     ('Dim Dict = Groups.Cards(FilterName)', 'PerfProbe.RenderingCount += 1\n        Dim Dict = Groups.Cards(FilterName)'),
     ('Private Sub Load_OnFinish()', '''Friend Sub Probe(Source As ResourceProject, Target As String, Loaders As ModLoaders)
        Project = Source
        TargetVersion = Target
        TargetLoaders = Loaders
        TargetResourceType = ResourceTypes.Mod
        PageLoaderInit(Load, PanLoad, PanMain, CardIntro, ResourceFileLoader, AddressOf Load_OnFinish)
    End Sub
    Friend Function ProbeFinished() As Boolean
        If ResourceFileLoader.State = LoadState.Failed Then Throw ResourceFileLoader.Error
        Return ResourceFileLoader.State = LoadState.Finished
    End Function
    Private Sub Load_OnFinish()'''))

edit('Controls/MyScrollViewer.vb',
     ('        FrmMain.BtnExtraBack.ShowRefresh()', '        If FrmMain IsNot Nothing Then FrmMain.BtnExtraBack.ShowRefresh()'))

edit('Controls/MyImage.vb',
     ('Private Shared ReadOnly Downloads As', 'Friend Shared ReadOnly Downloads As'),
     ('If Current IsNot Pending.Task Then Return Current',
      'If Current IsNot Pending.Task Then Return Current\n        Interlocked.Increment(PerfProbe.ImageLoaders)'))
