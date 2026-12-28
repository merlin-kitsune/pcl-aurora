Namespace Mcp
    Friend Module McpInstanceTools
        Friend Function Relations(Instance As McInstance, Name As String, Args As JObject, Token As CancellationToken) As JObject
            Dim Loaded = New McInstance(Instance.PathVersion).PrepareManagement(Token)
            If Loaded.State = McInstance.McInstanceState.Error Then Throw New McpToolException("实例无法加载。")
            Dim Folder = Loaded.ResolveGameDirectory(False)
            Dim Root = McpContent.Root(Folder)
            Dim Version = Loaded.Version
            Dim Report As New ModRelationReport(McpContent.Mods(Folder, Version, Token), Version.VanillaName, Version.ModLoaders, Token, checkDuplicates:=True)
            Token.ThrowIfCancellationRequested()
            If McpContent.Root(Folder) <> Root Then Throw New McpToolException("实例目录已变化。")
            Dim Result As JObject
            If Name = "pcl_get_mod_impact" Then
                Dim Match = Report.Rows.FirstOrDefault(Function(r) r.Group = ModRelationGroup.Impact AndAlso
                    String.Equals(Path.GetFileName(r.FilePath), CStr(Args("file")), StringComparison.OrdinalIgnoreCase))
                If Match Is Nothing Then Throw New McpToolException("请从 impact 分组选择已启用的 Mod 文件。")
                Dim Affected = Report.FindAffectedFiles({Match.FilePath}).Select(Function(f) Path.GetFileName(f)).
                    OrderBy(Function(f) f, StringComparer.OrdinalIgnoreCase).ToList()
                Result = ModMcp.McpPage(Affected, Args)
                Result("affectedCount") = Affected.Count
            Else
                Dim Group = CStr(Args("group"))
                Dim Rows = Report.Rows.Where(Function(r) Group Is Nothing OrElse r.Group.ToString().ToLowerInvariant() = Group)
                '内嵌文件损坏时，解析器的警告中可能含宿主的绝对路径。
                Result = ModMcp.McpPage(Rows.Select(Function(r) New With {
                    .group = r.Group.ToString().ToLowerInvariant(), .title = r.Title,
                    .detail = If(r.FilePath = "" AndAlso r.Group = ModRelationGroup.Warning, Path.GetFileName(r.Detail), r.Detail),
                    .file = Path.GetFileName(r.FilePath)}), Args)
                Result("counts") = JObject.FromObject(Report.Rows.GroupBy(Function(r) r.Group.ToString().ToLowerInvariant()).
                    ToDictionary(Function(g) g.Key, Function(g) g.Count()))
            End If
            Result("fileCount") = Report.FileCount
            Result("skippedCount") = Report.SkippedCount
            Return Result
        End Function

        '记录用户看见的实例、实际目录及版本文件，弹窗和系统保存对话框返回时均重新核对。
        Friend Class TargetInstance
            Friend ReadOnly Instance As McInstance
            Friend ReadOnly Loaded As McInstance
            Friend ReadOnly Root As String
            Private ReadOnly Json As String
            Private ReadOnly Modified As Date

            Friend Sub New(Args As JObject, Token As CancellationToken)
                Instance = FindInstance(CStr(Args("instanceId")))
                Root = McpContent.Root(Instance.PathVersion)
                Json = Instance.GetJsonPath()
                Modified = File.GetLastWriteTimeUtc(Json)
                '不沿用列表缓存中的简化版本号。Fabric 的 +build 后缀也要写入导出清单。
                Loaded = New McInstance(Instance.PathVersion).PrepareManagement(Token)
                If Loaded.State = McInstance.McInstanceState.Error Then Throw New McpToolException("实例无法加载。")
                Dim Coordinates = If(TryCast(Loaded.JsonObject("libraries"), JArray), New JArray).OfType(Of JObject)().
                    Select(Function(library) If(CStr(library("name")), "")).ToList()
                If Coordinates.Any(Function(c) c.StartsWith("org.quiltmc:quilt-loader:", StringComparison.OrdinalIgnoreCase)) Then
                    Throw New McpToolException("启动器不能精确匹配 Quilt 加载器，请手动操作。")
                End If
                Const Prefix = "net.fabricmc:fabric-loader:"
                Dim Fabric = Coordinates.Where(Function(c) c.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).
                    Select(Function(c) c.Substring(Prefix.Length).Split(":"c)(0)).Distinct().ToList()
                If Fabric.Count = 1 Then Loaded.Version.ModLoaderVersions(ModLoaders.Fabric) = Fabric(0)
                If Fabric.Count > 1 Then Throw New McpToolException("实例中有多个 Fabric 加载器版本，请先检查实例。")
                CheckFolder()
            End Sub

            Friend Sub CheckFolder()
                If Not PathUtils.IsSame(Loaded.ResolveGameDirectory(False), Instance.PathVersion) Then
                    Throw New McpToolException("该实例使用共享目录。请先开启版本隔离，以免影响其他实例。")
                End If
                If Root <> McpContent.Root(Instance.PathVersion) OrElse Not File.Exists(Json) OrElse
                   File.GetLastWriteTimeUtc(Json) <> Modified OrElse ModpackManager.BlocksWrite(Root) OrElse
                   PackInstaller.IsUpdatingGame(Root) OrElse McInstanceLock.IsLocked(Instance) OrElse
                   PageInstanceExport.ActiveExports.ContainsKey(Root) OrElse
                   PageInstanceResources.UpdatingInstanceModFolders.Keys.Any(Function(f) PathUtils.IsSame(f, Path.Combine(Root, "mods"))) Then
                    Throw New McpToolException("实例正在使用、等待恢复或已经变化，请稍后重试。")
                End If
            End Sub

            Friend Sub CheckOnUi()
                EnsureCurrent(Instance)
                CheckFolder()
                If PackInstaller.IsGameInUse(Root) Then Throw New McpToolException("请先关闭该实例的游戏进程。")
            End Sub
        End Class

        Friend Function InstallResource(Args As JObject, Invocation As McpInvocation) As JObject
            If CStr(Args("kind")) = "mod" Then Return McpUpdates.Install(Args, Invocation)
            Dim Target As New TargetInstance(Args, Invocation.Token)
            Dim Release = McpActions.ResolveRelease(Args, Invocation)
            Dim Game = Target.Loaded.Version, Kind = CStr(Args("kind"))
            If Release.AmbiguousFile OrElse Not String.Equals(Release.PlatformProjectId, CStr(Args("projectId")), StringComparison.Ordinal) Then
                Throw New McpToolException("无法确定发行文件所属项目或主文件，请手动检查。")
            End If
            If Release.ResourceType.ToString().ToLowerInvariant() <> Kind OrElse
               Not If(Release.PlatformGameVersions, Release.GameVersions).Contains(Game.VanillaName, StringComparer.OrdinalIgnoreCase) Then
                Throw New McpToolException("资源类别或 Minecraft 版本不匹配，请重新选择发行文件。")
            End If
            Dim Destination = McpContent.Destination(Target.Instance.PathVersion, Kind, Release.FileName)
            Dim Prompt = $"允许 Agent 向「{Target.Instance.Name}」安装 {CStr(Args("platform"))} 项目 {CStr(Args("projectId"))} 的文件吗？" &
                vbCrLf & Path.GetFileName(Path.GetDirectoryName(Destination)) & "/" & Release.FileName &
                vbCrLf & "仅新增此文件，不安装依赖。请确认来源可信、版本兼容。"
            If Kind = "datapack" Then Prompt &= vbCrLf & "仅放入实例的 datapacks 目录，不修改任何存档。"
            Return McpActions.Confirm(Prompt, Invocation,
                Function()
                    Target.CheckOnUi()
                    McpContent.Destination(Target.Instance.PathVersion, Kind, Release.FileName)
                    Dim Tracking As New McpTasks.Record With {.Stage = "download", .Running = 1}
                    Dim Job = PageDownloadResourceDetail.StartResourceDownload(Release, Destination, "资源", ResourceVersion.DownloadReason.Standalone, Nothing,
                        NewFileOnly:=True, Tracking:=Tracking, BeforeStart:=AddressOf Invocation.CheckConnection,
                        CommitNewFile:=Sub(Temp, Token)
                                           '大文件解析留在后台。与启动游戏的 UI 操作互斥，最终仅执行同目录重命名。
                                           Target.CheckFolder()
                                           McpContent.Destination(Target.Instance.PathVersion, Kind, Release.FileName)
                                           If (File.GetAttributes(Temp) And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("临时文件已变化。")
                                           CheckPackArchive(Temp, Release.ResourceType)
                                           Application.Current.Dispatcher.InvokeAsync(
                                               Sub()
                                                   Token.ThrowIfCancellationRequested()
                                                   Target.CheckFolder()
                                                   If IsProgramEnding OrElse PackInstaller.IsGameInUse(Target.Root) Then Throw New IOException("实例正在使用。")
                                                   McpContent.Destination(Target.Instance.PathVersion, Kind, Release.FileName)
                                                   File.Move(Temp, Destination)
                                               End Sub, System.Windows.Threading.DispatcherPriority.Normal, Token).Task.GetAwaiter().GetResult()
                                       End Sub)
                    If Job Is Nothing Then Throw New McpToolException("资源文件正在使用，未提交安装。")
                    Dim Result = McpTasks.Submitted(Job, Tracking)
                    Result("file") = Release.FileName
                    Return Result
                End Function)
        End Function

        Friend Function ExportPack(Args As JObject, Invocation As McpInvocation) As JObject
            '与手动导出不含启动器的整合包一致，两种扩展名共用 Modrinth 清单和 overrides。
            Dim PackFormat = If(CStr(Args("format")), "mrpack")
            Dim FormatName As String
            Select Case PackFormat
                Case "mrpack"
                    FormatName = "Modrinth 整合包文件"
                Case "zip"
                    FormatName = "普通 ZIP 压缩文件"
                Case Else
                    Throw New McpToolException("仅支持 mrpack 和 zip 两种导出格式。")
            End Select
            Dim Target As New TargetInstance(Args, Invocation.Token)
            Dim Game = Target.Loaded.Version
            If Game.ModLoaders.HasFlagF(ModLoaders.LiteLoader) OrElse Game.ModLoaderVersions.Values.Any(Function(v) String.IsNullOrWhiteSpace(v) OrElse v = "未知版本") Then
                Throw New McpToolException("无法完整记录加载器版本，请使用手动导出。")
            End If
            Dim Preset = If(CStr(Args("preset")), "configured")
            Dim Plan As New McpExport(Target.Instance.PathVersion, Game, Preset, Invocation.Token)
            If Plan.Count = 0 Then Throw New McpToolException("该预设没有可导出的资源文件。")
            Dim PackName = Target.Instance.Name
            Dim Index = PageInstanceExport.BuildIndex(Game, PackName, If(CStr(Args("packVersion")), "1.0.0"), "", New JArray)
            Dim Prompt = $"允许 Agent 将「{PackName}」导出为离线整合包吗？" & vbCrLf &
                $"导出格式：{FormatName}（.{PackFormat}），使用 Modrinth 清单。" & vbCrLf &
                $"{Plan.Summary}（共 {Plan.Count} 个文件，{Plan.Bytes / 1048576:F1} MB）" & vbCrLf &
                If(Plan.SkippedKubeJs > 0, $"因隐私或大小限制跳过了 {Plan.SkippedKubeJs} 项 KubeJS 内容，整合包功能可能不完整。" & vbCrLf, "") &
                If(Preset = "configured", "包含整合包重要数据和筛选后的 Mod 设置。脚本会在游戏中执行，文件可能含个人信息，请检查后再分享。", "不含配置。") &
                "不含存档、账号目录和启动器。分享前请检查分发许可。"
            Return McpActions.Confirm(Prompt, Invocation,
                Function()
                    Target.CheckOnUi()
                    Dim Output = Dialogs.SaveFile("选择整合包导出位置", PackName, Nothing, {(PackFormat, FormatName)})
                    McpActions.Guard(Invocation.Token)
                    If String.IsNullOrWhiteSpace(Output) Then Throw New McpToolException("玩家取消了导出。")
                    If Not Path.GetExtension(Output).Equals("." & PackFormat, StringComparison.OrdinalIgnoreCase) OrElse
                       File.Exists(Output) OrElse Directory.Exists(Output) Then Throw New McpToolException($"请选择新的 .{PackFormat} 文件。")
                    Target.CheckOnUi()
                    Dim Entry As New McpTasks.Record With {.Output = Output, .ArtifactId = Guid.NewGuid().ToString("N"), .Stage = "export", .Cooperative = True}
                    Dim Steps As New List(Of LoaderBase) From {
                        New LoaderTask(Of Integer, Integer)("写入整合包",
                            Sub(Worker)
                                Entry.Run(Worker, Sub(Token) Entry.Digest = Plan.Save(Output, Index, Token, Sub(value) Worker.Progress = value))
                                Entry.Report = JObject.FromObject(New With {.artifactId = Entry.ArtifactId, .format = PackFormat, .files = Plan.Count, .skippedKubeJs = Plan.SkippedKubeJs})
                            End Sub)}
                    Dim Job As New LoaderCombo(Of Integer)("导出整合包：" & PackName, Steps) With {.OnStateChanged = AddressOf LoaderStateChangedHintOnly}
                    Invocation.CheckConnection()
                    If ModpackManager.ResourceDownloads.Values.Any(Function(f) f.StartsWith(PathUtils.AddSlashSuffix(Target.Root), StringComparison.OrdinalIgnoreCase)) OrElse
                       Not PageInstanceExport.ActiveExports.TryAdd(Target.Root, 0) Then Throw New McpToolException("请等待当前下载或导出完成。")
                    AddHandler Job.OnStateChangedUi, Sub(Sender, State, Previous)
                        If State <> LoadState.Loading AndAlso State <> LoadState.Waiting Then PageInstanceExport.ActiveExports.TryRemove(Target.Root, Nothing)
                    End Sub
                    Try
                        Job.Start(1)
                    Catch
                        PageInstanceExport.ActiveExports.TryRemove(Target.Root, Nothing)
                        Throw
                    End Try
                    LoaderTaskbarAdd(Job)
                    FrmMain.BtnExtraDownload.ShowRefresh()
                    FrmMain.BtnExtraDownload.Ribble()
                    Dim Result = McpTasks.Submitted(Job, Entry)
                    Result("format") = PackFormat
                    Result("files") = Plan.Count
                    Result("skippedKubeJs") = Plan.SkippedKubeJs
                    Result("artifactId") = Entry.ArtifactId
                    Return Result
                End Function)
        End Function
    End Module
End Namespace
