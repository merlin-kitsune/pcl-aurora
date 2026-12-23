Imports System.Text.RegularExpressions
Imports System.Windows.Threading
Imports Page = PCL.FormMain.PageType
Imports Tab = PCL.FormMain.PageSubType

Namespace Mcp
    Friend Module McpActions
        Private ReadOnly Pending As New SemaphoreSlim(1)
        Private ReadOnly Targets As New Dictionary(Of String, (Label As String, Destination As Page, Section As Tab)) From {
            {"game", ("游戏下载", Page.Download, Tab.DownloadInstall)},
            {"mod", ("Mod 下载", Page.Download, Tab.DownloadMod)},
            {"modpack", ("整合包下载", Page.Download, Tab.DownloadPack)},
            {"datapack", ("数据包下载", Page.Download, Tab.DownloadDataPack)},
            {"resourcepack", ("资源包下载", Page.Download, Tab.DownloadResourcePack)},
            {"shader", ("光影包下载", Page.Download, Tab.DownloadShader)},
            {"tasks", ("任务管理", Page.TaskManager, Tab.Default)},
            {"overview", ("概览", Page.InstanceSetup, Tab.InstanceOverall)},
            {"manage_mods", ("Mod 管理", Page.InstanceSetup, Tab.InstanceMod)},
            {"manage_resourcepacks", ("资源包管理", Page.InstanceSetup, Tab.InstanceResourcePack)},
            {"manage_shaders", ("光影包管理", Page.InstanceSetup, Tab.InstanceShader)},
            {"manage_modpack", ("整合包管理", Page.InstanceSetup, Tab.InstanceModpack)},
            {"export", ("导出", Page.InstanceSetup, Tab.InstanceExport)}
        }

        Friend Sub Guard(Token As CancellationToken)
            Token.ThrowIfCancellationRequested()
            If Not ModMcp.Interactive Then Throw New McpToolException("当前为只读模式。请玩家在 PCL 的 MCP 服务设置中允许本次运行期间请求操作。")
            If IsProgramEnding OrElse McLaunchLoader.State = LoadState.Loading Then Throw New McpToolException("启动器正忙，请稍后重试。")
        End Sub

        Friend Function Request(Name As String, Args As JObject, Invocation As McpInvocation) As JObject
            Dim Token = Invocation.Token
            Guard(Token)
            If Not Pending.Wait(0) Then Throw New McpToolException("另一个操作正在等待确认。")
            Try
                If Name = "pcl_cancel_task" Then Return McpTasks.Cancel(CInt(Args("taskId")), Invocation)
                Dim Previous = 0, Recipe As McpTasks.Record = Nothing
                If Name = "pcl_retry_task" Then
                    Previous = CInt(Args("taskId"))
                    Recipe = McpTasks.Retry(Previous)
                    Name = If(Recipe.Recipe, Recipe.Tool)
                    Args = DirectCast(Recipe.Inputs.DeepClone(), JObject)
                End If
                Dim Folder = McFolderSelected
                Dim Result = Dispatch(Name, Args, Invocation)
                McpTasks.Remember(Result, Name, Args, Folder, Previous, Recipe)
                Return Result
            Finally
                Pending.Release()
            End Try
        End Function

        '保存对话框和 PCL 确认框都会运行嵌套消息循环。执行前再次检查授权、取消状态与实例。
        Private Function Dispatch(Name As String, Args As JObject, Invocation As McpInvocation) As JObject
            Select Case Name
                Case "pcl_install_modpack"
                    Return McpPackInstall.Start(Args, Invocation)
                Case "pcl_plan_install", "pcl_plan_batch_install", "pcl_plan_update", "pcl_plan_batch_update"
                    Return McpUpdates.RepeatPlan(Args, Name.EndsWith("_update", StringComparison.Ordinal), Invocation)
                Case "pcl_request_download"
                    If Args("instanceId") IsNot Nothing Then
                        Args("kind") = "mod"
                        Return McpInstanceTools.InstallResource(Args, Invocation)
                    End If
                    Return Download(Args, Invocation)
                Case "pcl_install_game", "pcl_install_loader"
                    Return Install(Args, Invocation)
                Case "pcl_install_resource"
                    Return McpInstanceTools.InstallResource(Args, Invocation)
                Case "pcl_apply_plan"
                    Return McpUpdates.Apply(CStr(Args("planId")), Invocation)
                Case "pcl_rollback"
                    Return McpUpdates.Rollback(Args, Invocation)
                Case "pcl_update_modpack"
                    Return McpUpdates.UpdateModpack(Args, Invocation)
                Case "pcl_test_modpack"
                    Return McpPackTest.Start(Args, Invocation)
                Case "pcl_export_modpack"
                    Return McpInstanceTools.ExportPack(Args, Invocation)
                Case Else
                    Return Navigate(Args, Name = "pcl_select_instance", Invocation)
            End Select
        End Function

        Friend Function Confirm(Question As String, Invocation As McpInvocation, Apply As Func(Of JObject)) As JObject
            Dim Token = Invocation.Token
            Return Application.Current.Dispatcher.InvokeAsync(
                Function() As JObject
                    Guard(Token)
                    If FrmMain Is Nothing OrElse Not FrmMain.IsVisible OrElse FrmMain.WindowState = WindowState.Minimized Then Throw New McpToolException("请先显示启动器主窗口。")
                    If FrmMain.PanMsg.Children.Count > 0 OrElse Not WaitingMyMsgBox.IsEmpty Then Throw New McpToolException("请先处理已有的 PCL 弹窗。")
                    If MyMsgBox(Question, "MCP 操作请求", "允许本次", "拒绝", AllowEnter:=False, Cancellation:=Token) <> 1 Then Throw New McpToolException("玩家未授权本次操作。")
                    Guard(Token)
                    Invocation.CheckConnection()
                    Return Apply()
                End Function, DispatcherPriority.Normal, Token).Task.GetAwaiter().GetResult()
        End Function

        Private Function Navigate(Args As JObject, Selecting As Boolean, Invocation As McpInvocation) As JObject
            Dim Token = Invocation.Token
            Dim Target = Targets(If(Selecting, "overview", CStr(Args("page"))))
            Dim NeedsInstance = Target.Destination = Page.InstanceSetup
            If NeedsInstance <> (Args("instanceId") IsNot Nothing) Then Throw New McpToolException("仅实例页面需要指定 instanceId。")
            Dim Instance = If(NeedsInstance, FindInstance(CStr(Args("instanceId"))), Nothing)
            Dim Loaded = Instance?.PrepareManagement(Token)
            If Loaded IsNot Nothing AndAlso Loaded.State = McInstance.McInstanceState.Error Then Throw New McpToolException("实例不可用。")
            If Target.Section = Tab.InstanceMod AndAlso NeedsInstance AndAlso Not Loaded.Modable Then Throw New McpToolException("此实例未安装 Mod 加载器。")
            Dim Question = If(Selecting, $"允许 Agent 切换到实例「{Instance.Name}」吗？",
                              $"允许 Agent 打开{If(NeedsInstance, $"实例「{Instance.Name}」的", "")}「{Target.Label}」页面吗？")
            Return Confirm(Question, Invocation,
                Function()
                    If NeedsInstance Then
                        EnsureCurrent(Instance)
                        If Selecting Then
                            If ModpackManager.BlocksWrite(Instance.PathVersion) Then Throw New McpToolException("请先在整合包管理页恢复未完成的更新。")
                            Invocation.CheckConnection()
                            PageInstanceLeft.CancelPendingOpen()
                            Instance.ApplyLoadedInfo(Loaded)
                            McInstanceSelected = Instance
                            FrmLaunchLeft?.RefreshButtonsUI()
                            FrmLaunchLeft?.RefreshPage(False, False)
                            Return JObject.FromObject(New With {.selectedId = CStr(Args("instanceId"))})
                        End If
                        If FrmMain.PageCurrent.Page = Page.InstanceSetup OrElse FrmMain.PageStack.Any(Function(p) p.Page = Page.InstanceSetup) Then
                            Dim Opened = PageInstanceLeft.Instance
                            If Opened Is Nothing OrElse Not PathUtils.IsSame(Opened.PathVersion, Instance.PathVersion) Then
                                Throw New McpToolException("请先离开其他实例的管理页面。")
                            End If
                            Instance = Opened
                        End If
                        If Target.Section <> Tab.InstanceModpack AndAlso ModpackManager.BlocksWrite(Instance.PathVersion) Then
                            Throw New McpToolException("此实例正在更新或等待恢复，请先打开整合包管理页。")
                        End If
                        Invocation.CheckConnection()
                        PageInstanceLeft.CancelPendingOpen()
                        Instance.ApplyLoadedInfo(Loaded)
                        PageInstanceLeft.Instance = Instance
                    End If
                    FrmMain.PageChange(Target.Destination, Target.Section)
                    Return JObject.FromObject(New With {.page = CStr(Args("page")), .status = "navigation_requested"})
                End Function)
        End Function

        Private Function Install(Args As JObject, Invocation As McpInvocation) As JObject
            Dim Game = CStr(Args("gameVersion")), InstanceName = Game, Description = "原版 Minecraft " & Game
            Dim Selected As McpComponents.Choice = Nothing
            Dim Components As New Dictionary(Of ModLoaders, String)
            If RestrictMcDownload Then Throw New McpToolException("当前无法下载游戏组件。")
            Dim Entry = GameVersions().FirstOrDefault(Function(v) CStr(v("id")) = Game)
            If Entry Is Nothing OrElse Entry("url") Is Nothing Then Throw New McpToolException("请使用 PCL 版本列表中存在的游戏版本。")
            If Args("loader") IsNot Nothing Then
                Dim Kind = CStr(Args("loader")), Version = CStr(Args("loaderVersion"))
                Selected = McpComponents.Catalog(Args, Invocation.Token).FirstOrDefault(Function(v) v.Version = Version)
                If Selected Is Nothing Then Throw New McpToolException("未找到与游戏版本匹配的加载器，请重新获取版本列表。")
                Components.Add(CType([Enum].Parse(GetType(ModLoaders), Kind), ModLoaders), Selected.Version)
                If Args("instanceId") IsNot Nothing Then
                    Return McpUpdates.Modify(Args, Selected, CStr(Entry("url")), Invocation)
                End If
                InstanceName = $"{Game}-{Kind}_{Selected.Version}"
                Description = $"Minecraft {Game} 和 {Kind} {Selected.Version}"
            End If
            Dim Root = McFolderSelected, VersionsFolder = Path.Combine(Root, "versions")
            If Not Directory.Exists(Root) OrElse New ValidateFolderName(VersionsFolder).Validate(InstanceName) <> "" Then
                Throw New McpToolException("游戏目录不可用、版本名无效或实例已存在。")
            End If
            Dim Folder = Path.Combine(VersionsFolder, InstanceName)
            Dim Prompt = $"允许 Agent 下载并安装{Description} 吗？将创建实例「{InstanceName}」。"
            If Selected IsNot Nothing Then
                Prompt &= vbCrLf & "安装可能运行第三方安装器。请确认来源可信。"
                If {0, 2}.Contains(Settings.Get(Of Integer)("LaunchArgumentIndieV2")) Then
                    Prompt &= vbCrLf & "当前默认设置可能共用 Mod 目录，建议先开启版本隔离。"
                End If
            End If
            Return Confirm(Prompt, Invocation,
                Function()
                    If Not PathUtils.IsSame(Root, McFolderSelected) OrElse Not Directory.Exists(Root) OrElse
                       McInstanceListLoader.State = LoadState.Loading OrElse McFolderListLoader.State = LoadState.Loading OrElse
                       Directory.Exists(Folder) OrElse File.Exists(Folder) OrElse
                       (Directory.Exists(VersionsFolder) AndAlso (File.GetAttributes(VersionsFolder) And FileAttributes.ReparsePoint) <> 0) OrElse
                       LoaderTaskbar.ToList().Any(Function(t) t.Name = InstanceName & " 安装" AndAlso t.State = LoadState.Loading) Then
                        Throw New McpToolException("目录已变化、不可用或已有同名实例，安装已取消。")
                    End If
                    Dim Job As New McInstallRequest With {
                        .NewInstanceName = InstanceName, .InstanceFolder = Folder & "\", .MinecraftJson = CStr(Entry("url")),
                        .Components = New McComponents(Game, Components), .ForgeEntry = Selected?.Forge,
                        .NeoForgeEntry = Selected?.NeoForge, .LiteLoaderEntry = Selected?.LiteLoader}
                    Dim TaskId As Integer
                    Dim Done As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
                    If Not McInstallStart(Job, TaskId, AddressOf Invocation.CheckConnection, Sub() Done.TrySetResult(True)) Then Throw New McpToolException("无法开始安装。")
                    Dim Result = McpTasks.Submitted(LoaderTaskbar.ToList().First(Function(t) t.Uuid = TaskId),
                        New McpTasks.Record With {.Stage = "install", .Settled = Function() Done.Task.IsCompleted})
                    Result("instanceName") = InstanceName
                    Return Result
                End Function)
        End Function

        Friend Function AllowedUrl(Address As String) As Boolean
            Dim Location As Uri = Nothing
            If Not Uri.TryCreate(Address, UriKind.Absolute, Location) OrElse Location.Scheme <> "https" OrElse Not Location.IsDefaultPort OrElse
               Location.UserInfo <> "" Then Return False
            Return Location.Host = "cdn.modrinth.com" OrElse Location.Host = "mod.mcimirror.top" OrElse
                Location.Host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase)
        End Function

        Friend Function ResolveRelease(Args As JObject, Invocation As McpInvocation) As ResourceVersion
            Dim Token = Invocation.Token
            Dim Release = Versions(Args, Token).FirstOrDefault(Function(v) String.Equals(v.Id, CStr(Args("versionId")), StringComparison.Ordinal))
            ValidateRelease(Release)
            Return Release
        End Function

        Friend Sub ValidateRelease(Release As ResourceVersion)
            If Release Is Nothing OrElse Release.AmbiguousFile OrElse Not Release.DownloadUrls.Any() OrElse Not Release.DownloadUrls.All(AddressOf AllowedUrl) OrElse
               Not Regex.IsMatch(If(Release.Hash, ""), "\A(?:[a-fA-F0-9]{32}|[a-fA-F0-9]{40}|[a-fA-F0-9]{128})\z") Then
                Throw New McpToolException("发行文件不可用，或缺少可信的下载来源与完整性信息。")
            End If
            Dim Name = Release.FileName, Ext = Path.GetExtension(Name).ToLowerInvariant()
            If Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 OrElse Regex.IsMatch(Name, "[\p{Cc}\p{Cf}]") OrElse
               Not {".jar", ".litemod", ".mrpack", ".zip"}.Contains(Ext) Then Throw New McpToolException("文件名或文件类型不受支持。")
        End Sub

        Private Function Download(Args As JObject, Invocation As McpInvocation) As JObject
            Dim Release = ResolveRelease(Args, Invocation)
            Dim Name = Release.FileName, Ext = Path.GetExtension(Name).ToLowerInvariant()
            Dim Question = $"允许 Agent 下载 {CStr(Args("platform"))} 项目 {CStr(Args("projectId"))} 的发行文件吗？" &
                vbCrLf & Name & vbCrLf & "请在下一步选择保存位置。仅保存新文件，请自行核对来源与兼容性。"
            Return Confirm(Question, Invocation,
                Function()
                    Dim Target = Dialogs.SaveFile("选择保存位置", Name, Nothing, {(Ext.Substring(1), "资源文件")})
                    Guard(Invocation.Token)
                    If String.IsNullOrEmpty(Target) Then Throw New McpToolException("玩家取消了下载。")
                    If Not Path.GetExtension(Target).Equals(Ext, StringComparison.OrdinalIgnoreCase) OrElse File.Exists(Target) OrElse Directory.Exists(Target) Then
                        Throw New McpToolException("仅支持保存为同扩展名的新文件。")
                    End If
                    Dim Tracking As New McpTasks.Record With {.Stage = "download", .Running = 1}
                    Dim Loader = PageDownloadResourceDetail.StartResourceDownload(Release, Target, "资源", ResourceVersion.DownloadReason.Standalone, Nothing, NewFileOnly:=True, Tracking:=Tracking,
                        BeforeStart:=AddressOf Invocation.CheckConnection)
                    If Loader Is Nothing Then Throw New McpToolException("保存路径正在使用或实例等待恢复，未提交下载。")
                    Return McpTasks.Submitted(Loader, Tracking)
                End Function)
        End Function
    End Module
End Namespace
