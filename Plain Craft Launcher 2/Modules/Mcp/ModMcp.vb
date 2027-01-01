'MCP 在后台线程执行。只向客户端投影明确允许的字段，不序列化整个实例、设置或任务。
Namespace Mcp
    Friend Module ModMcp
        Friend ReadOnly Server As New McpServer(VersionBaseName, AddressOf CallTool)
        Private ReadOnly Expensive As New SemaphoreSlim(1)
        Private AllowOperations As Boolean
        Friend Property Interactive As Boolean
            Get
                Return Volatile.Read(AllowOperations)
            End Get
            Set(Value As Boolean)
                Volatile.Write(AllowOperations, Value)
            End Set
        End Property

        Friend Sub Disable()
            Interactive = False
            Server.Disable()
            McpTasks.Reset()
            McpUpdates.ResetPlans()
        End Sub

        Private Function CallTool(Name As String, Args As JObject, Invocation As McpInvocation) As JObject
            Dim Token = Invocation.Token
            Token.ThrowIfCancellationRequested()
            If IsProgramEnding Then Throw New OperationCanceledException()
            Select Case Name
                Case "pcl_status"
                    Dim Selected = McInstanceSelected
                    Dim Current = If(ListReady() AndAlso Selected IsNot Nothing,
                        VisibleInstances().FirstOrDefault(Function(i) PathUtils.IsSame(i.PathVersion, Selected.PathVersion)), Nothing)
                    Return JObject.FromObject(New With {.version = VersionBaseName, .instancesReady = ListReady(),
                        .selectedId = If(Current Is Nothing, Nothing, McpServer.InstanceId(Current.PathVersion)),
                        .actionsEnabled = Interactive, .requiresConfirmation = True})
                Case "pcl_list_instances"
                    Dim Selected = McInstanceSelected
                    Dim Preview = McInstanceListLoader.State = LoadState.Waiting
                    Return McpPage(VisibleInstances().Select(Function(i) New With {
                        .instanceId = McpServer.InstanceId(i.PathVersion), .name = i.Name, .state = If(Preview, "not_loaded", i.State.ToString()),
                        .selected = Selected IsNot Nothing AndAlso PathUtils.IsSame(i.PathVersion, Selected.PathVersion)}), Args)
                Case "pcl_get_task"
                    Return McpTasks.GetReport(CInt(Args("taskId")))
                Case "pcl_list_tasks"
                    Return McpPage(LoaderTaskbar.ToList().Select(Function(t) New With {
                        .taskId = t.Uuid, .state = t.State.ToString(), .progress = Math.Round(t.Progress, 3)}), Args)
                Case "pcl_list_game_versions"
                    Dim Filter = CStr(Args("type"))
                    Return McpPage(GameVersions().Where(Function(v) Filter Is Nothing OrElse CStr(v("type")) = Filter).
                        Select(Function(v) New With {.id = CStr(v("id")), .type = CStr(v("type"))}), Args)
                Case "pcl_select_instance", "pcl_open_page", "pcl_request_download", "pcl_install_game",
                     "pcl_install_loader", "pcl_install_resource", "pcl_export_modpack",
                     "pcl_cancel_task", "pcl_retry_task", "pcl_install_modpack",
                     "pcl_apply_plan", "pcl_rollback", "pcl_update_modpack", "pcl_test_modpack"
                    Return McpActions.Request(Name, Args, Invocation)
            End Select

            '串行处理大整合包和网络查询，避免客户端并发请求反复解析同一批文件。
            If Not Expensive.Wait(0) Then Throw New McpToolException("已有资源查询或校验正在进行，请稍后重试。")
            Try
                Select Case Name
                    Case "pcl_check_resource_updates"
                        Return McpUpdates.CheckUpdates(Args, Token)
                    Case "pcl_plan_install", "pcl_plan_update", "pcl_plan_batch_install", "pcl_plan_batch_update"
                        Return McpUpdates.Preview(Args, Name.EndsWith("_update", StringComparison.Ordinal), Token)
                    Case "pcl_list_loader_versions"
                        Return McpPage(McpComponents.Catalog(Args, Token).Select(Function(v) New With {.loaderVersion = v.Version}), Args)
                    Case "pcl_search_resources"
                        Return Search(Args, Token)
                    Case "pcl_list_resource_versions"
                        Dim Game = CStr(Args("gameVersion"))
                        Dim Items = Versions(Args, Token).Where(Function(v) Game Is Nothing OrElse If(v.PlatformGameVersions, v.GameVersions).Contains(Game, StringComparer.OrdinalIgnoreCase))
                        Return McpPage(Items.Select(Function(v) New With {.versionId = v.Id, .file = v.FileName, .title = v.Display,
                            .releaseType = v.ReleaseType.ToString(), .gameVersions = If(v.PlatformGameVersions, v.GameVersions), .loaders = v.ModLoaders.ToString(), .platformLoaders = v.PlatformLoaders}), Args)
                    Case Else
                        Dim Instance = FindInstance(CStr(Args("instanceId")))
                        Dim Result = Inspect(Instance, Name, Args, Token)
                        EnsureCurrent(Instance)
                        Return Result
                End Select
            Finally
                Expensive.Release()
            End Try
        End Function

        Friend Function McpPage(Of T)(Items As IEnumerable(Of T), Args As JObject) As JObject
            Dim Offset = If(Args.Value(Of Integer?)("offset"), 0)
            Dim Limit = If(Args.Value(Of Integer?)("limit"), 50)
            Dim Rows = Items.Skip(Offset).Take(Limit + 1).ToList()
            Return JObject.FromObject(New With {.items = Rows.Take(Limit),
                .nextOffset = If(Rows.Count > Limit, CType(Offset + Limit, Integer?), Nothing)})
        End Function

        Private Function ListReady() As Boolean
            Return McFolderListLoader.State <> LoadState.Loading AndAlso
                (McInstanceListLoader.State = LoadState.Finished OrElse
                 (McInstanceListLoader.State = LoadState.Waiting AndAlso
                  Not String.IsNullOrEmpty(McFolderSelected) AndAlso
                  (McInstanceSelected IsNot Nothing OrElse Directory.Exists(Path.Combine(McFolderSelected, "versions")))))
        End Function

        '有上次选择时，启动器可以尚未加载列表。只读查询不可触发首次清理或替玩家重选实例。
        Private Function CanInspect(Folder As String) As Boolean
            If File.Exists(Path.Combine(Folder, ".pclignore")) OrElse ModpackManager.IsInstalling(Folder) Then Return False
            '读取失败和从未设置的含义不同。不能把锁定中的隐藏设置当作默认公开。
            Try
                Using Stream As New FileStream(Path.Combine(Folder, "PCL", "Setup.ini"), FileMode.Open, FileAccess.Read, FileShare.Read),
                      Reader As New StreamReader(Stream, Encoding.UTF8, True)
                    If Stream.Length > 1024 * 1024 Then Return False
                    Do Until Reader.EndOfStream
                        Dim Line = Reader.ReadLine()
                        If Line Is Nothing OrElse Not Line.StartsWith("DisplayType:", StringComparison.OrdinalIgnoreCase) Then Continue Do
                        Dim Category As McInstanceCardType
                        If Not [Enum].TryParse(Line.Substring("DisplayType:".Length).Trim(), True, Category) OrElse
                           Category = McInstanceCardType.Hidden Then Return False
                    Loop
                    Return True
                End Using
            Catch ex As Exception When TypeOf ex Is FileNotFoundException OrElse TypeOf ex Is DirectoryNotFoundException
                Return Directory.Exists(Folder)
            Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is UnauthorizedAccessException
                Return False
            End Try
        End Function

        Private Function PreviewInstances(Root As String) As List(Of McInstance)
            Dim VersionsFolder = Path.Combine(Root, "versions")
            Dim Result As New List(Of McInstance)
            If Not Directory.Exists(VersionsFolder) Then Return Result
            For Each Folder In New DirectoryInfo(VersionsFolder).EnumerateDirectories()
                If Not File.Exists(Path.Combine(Folder.FullName, Folder.Name & ".json")) OrElse Not CanInspect(Folder.FullName) Then Continue For
                Result.Add(New McInstance(Folder.FullName))
            Next
            Return Result.OrderBy(Function(i) i.Name, StringComparer.OrdinalIgnoreCase).ToList()
        End Function

        Private Function VisibleInstances() As List(Of McInstance)
            If Not ListReady() Then Throw New McpToolException("实例列表尚未就绪，请稍后重试。")
            Dim Root = McFolderSelected
            If McInstanceListLoader.State = LoadState.Waiting Then Return PreviewInstances(Root)
            Dim Snapshot = McInstanceList
            Return Snapshot.Where(Function(c) c.Key <> McInstanceCardType.Hidden).SelectMany(Function(c) c.Value).
                Where(Function(i) i.DisplayType <> McInstanceCardType.Hidden AndAlso
                    PathUtils.IsSame(Path.Combine(Root, "versions", i.Name), i.PathVersion) AndAlso CanInspect(i.PathVersion)).
                GroupBy(Function(i) i.PathVersion, StringComparer.OrdinalIgnoreCase).
                Select(Function(g) g.First()).OrderBy(Function(i) i.Name, StringComparer.OrdinalIgnoreCase).ToList()
        End Function

        Friend Function FindInstance(Id As String) As McInstance
            Dim Instance = VisibleInstances().FirstOrDefault(Function(i) McpServer.InstanceId(i.PathVersion) = Id)
            If Instance Is Nothing Then Throw New McpToolException("未找到可用实例，请重新获取实例列表。")
            EnsureCurrent(Instance)
            Return Instance
        End Function

        Friend Sub EnsureCurrent(Instance As McInstance)
            If Not ListReady() OrElse Not PathUtils.IsSame(Path.Combine(McFolderSelected, "versions", Instance.Name), Instance.PathVersion) OrElse
               (McInstanceListLoader.State <> LoadState.Waiting AndAlso Not McInstanceList.Values.Any(Function(group) group.Any(Function(i) i Is Instance))) OrElse
               Not Directory.Exists(Instance.PathVersion) OrElse Not CanInspect(Instance.PathVersion) OrElse
               McInstanceLock.IsLocked(Instance) OrElse ModpackManager.IsManaging(Instance.PathVersion) Then
                Throw New McpToolException("实例正在修改或列表已变化，请刷新后重试。")
            End If
        End Sub

        Friend Function GameVersions() As IEnumerable(Of JObject)
            Dim Manifest = If(DlClientListLoader.Output.Value, DlClientListMojangLoader.Output.Value)
            Dim Items = TryCast(Manifest?("versions"), JArray)
            If Items Is Nothing Then Throw New McpToolException("Minecraft 版本列表尚未加载，请在 PCL 中打开游戏下载页后重试。")
            Return Items.OfType(Of JObject)()
        End Function

        Private Function Inspect(Instance As McInstance, Name As String, Args As JObject, Token As CancellationToken) As JObject
            If Name = "pcl_get_instance" OrElse Name = "pcl_list_resources" Then
                Dim Loaded = Instance.PrepareManagement(Token)
                Token.ThrowIfCancellationRequested()
                Dim Valid = Loaded.State <> McInstance.McInstanceState.Error
                If Name = "pcl_get_instance" Then
                    Return JObject.FromObject(New With {.name = Instance.Name, .valid = Valid,
                        .minecraft = If(Valid, Loaded.Version.VanillaName, Nothing),
                        .loaders = If(Valid, Loaded.Version.ModLoaderVersions, Nothing),
                        .isolated = Valid AndAlso PathUtils.IsSame(Loaded.ResolveGameDirectory(False), Loaded.PathVersion),
                        .instanceBackupId = ModpackStore.BackupId(Instance.PathVersion, True),
                        .modpackBackupId = ModpackStore.BackupId(Instance.PathVersion, False),
                        .modpack = ModpackManager.HasRecord(Instance)})
                End If
                If Not Valid Then Throw New McpToolException("实例不可用，无法确定资源目录。")
                Dim Root = Loaded.ResolveGameDirectory(False)
                EnsureCurrent(Instance)
                Return McpPage(McpInventory.List(Root, CStr(Args("kind")), Token), Args)
            End If
            If Name = "pcl_check_mod_relations" OrElse Name = "pcl_get_mod_impact" Then
                Return McpInstanceTools.Relations(Instance, Name, Args, Token)
            End If
            Dim Pack = ModpackInfo.Load(Instance.PathVersion)
            If Pack Is Nothing Then Throw New McpToolException("未找到已关联的整合包。")
            Dim Source = Pack.Source
            Select Case Name
                Case "pcl_get_modpack"
                    Dim Counts = Pack.Files.Where(Function(f) {"模组", "数据包", "资源包", "光影包"}.Contains(f.Category)).
                        GroupBy(Function(f) f.Category).ToDictionary(Function(g) g.Key, Function(g) g.Count())
                    Dim UpdateHost = If(Pack.HasCustomUpdateUrl, New Uri(Pack.CustomUpdateUrl).Host, Nothing)
                    Return JObject.FromObject(New With {.name = Pack.Name, .version = Pack.DisplayVersion, .format = Pack.Format,
                        .platform = Source?.Platform, .projectId = Source?.Project, .versionId = Source?.Release,
                        .minecraft = Pack.Game, .loader = Pack.Loader, .loaderVersion = Pack.LoaderVersion,
                        .hasCustomUpdateUrl = Pack.HasCustomUpdateUrl, .customUpdateHost = UpdateHost,
                        .canCheckUpdates = Source IsNot Nothing OrElse Pack.HasCustomUpdateUrl, .manifestFileCounts = Counts})
                Case "pcl_verify_modpack"
                    Dim Items = ModpackPlan.Inventory(Instance.PathVersion, Pack, Token)
                    Dim Report = McpPage(Items.OrderBy(Function(r) r.Path, StringComparer.OrdinalIgnoreCase).
                        Select(Function(r) New With {.category = r.Category, .file = r.FileName, .status = r.Status}), Args)
                    Report("counts") = JObject.FromObject(Items.GroupBy(Function(r) r.Status).ToDictionary(Function(g) g.Key, Function(g) g.Count()))
                    Return Report
                Case "pcl_check_modpack_updates"
                    If Pack.HasCustomUpdateUrl Then
                        Dim Feed = ModpackUpdateFeed.Fetch(Pack.CustomUpdateUrl, Token)
                        Dim StableReleases = Feed.Releases.Where(Function(r) r.ReleaseType = "release" OrElse r.IsDirectArchive).ToList()
                        Dim Recommended = ModpackUpdateFeed.FindRecommendedUpdate(Pack, StableReleases)
                        Return JObject.FromObject(New With {.source = "custom", .feedKind = Feed.Kind.ToString(),
                            .currentVersion = Pack.DisplayVersion, .isDirectArchive = (Feed.Kind = ModpackFeedKind.DirectArchive),
                            .recommendedId = Recommended?.Id, .recommendedVersion = Recommended?.Version,
                            .recommendedTitle = Recommended?.Display})
                    End If
                    If Source Is Nothing Then Throw New McpToolException("缺少可信的发行记录或第三方更新地址，不能在线检查更新。")
                    Dim Releases = ModpackManager.FetchPackVersions(Source, Token)
                    Dim Current = Releases.FirstOrDefault(Function(v) v.Id = Source.Release)
                    Dim Latest = Releases.FirstOrDefault(Function(v) Current IsNot Nothing AndAlso
                        v.ReleaseType = ResourceVersion.ReleaseTypes.Release AndAlso v.ReleaseDate > Current.ReleaseDate)
                    Return JObject.FromObject(New With {.currentId = Source.Release, .currentListed = Current IsNot Nothing,
                        .recommendedId = Latest?.Id, .recommendedTitle = Latest?.Display})
                Case Else
                    Throw New McpToolException("此工具不可用。")
            End Select
        End Function

        Private Function Search(Args As JObject, Token As CancellationToken) As JObject
            Dim Kind = [Enum].Parse(GetType(ResourceTypes), CStr(Args("kind")), True)
            Dim GameVer = CStr(Args("gameVersion"))
            Dim Request As New ResourceSearcher.SearchRequest(CType(Kind, ResourceTypes), New ResourceSearcher.SearchResult, 20) With {
                .Sources = Platform(Args), .SearchText = CStr(Args("query")), .GameVersions = If(String.IsNullOrWhiteSpace(GameVer), {}, {GameVer})}
            If Args("loader") IsNot Nothing Then Request.ModLoaders = CType([Enum].Parse(GetType(ModLoaders), CStr(Args("loader"))), ModLoaders)
            Dim Worker = ResourceSearcher.GetLoader(Function() Request)
            Try
                Worker.WaitForExit(Request, c:=Token)
            Finally
                If Token.IsCancellationRequested Then Worker.Cancel()
            End Try
            Dim Projects = Request.Storage.Results.Where(Function(p) p.Platform = Request.Sources).
                Take(20).Select(Function(p) New With {.platform = p.Platform.ToString(), .projectId = p.Id,
                    .title = p.RawName, .kind = p.Types.ToString(), .loaders = p.ModLoaders.ToString()})
            Return JObject.FromObject(New With {.items = Projects})
        End Function

        Private Function Platform(Args As JObject) As ResourcePlatforms
            Return If(CStr(Args("platform")) = "Modrinth", ResourcePlatforms.Modrinth, ResourcePlatforms.CurseForge)
        End Function

        Friend Function Versions(Args As JObject, Token As CancellationToken) As IEnumerable(Of ResourceVersion)
            Dim Origin = Platform(Args), Id = CStr(Args("projectId"))
            If Not ModpackItem.ValidId(Origin, Id) Then Throw New McpToolException("项目 ID 无效。")
            Dim Project = ResourceProject.FromProjectId(Id, Origin)
            Token.ThrowIfCancellationRequested()
            If Project.Platform <> Origin OrElse Not String.Equals(Project.Id, Id, StringComparison.Ordinal) Then
                Throw New McpToolException("项目与所选平台不匹配。")
            End If
            Dim Releases = ResourceVersion.FromProject(Project, LoadDependencies:=False, UseCache:=False)
            Token.ThrowIfCancellationRequested()
            Return Releases.Where(Function(v) {ResourceTypes.Mod, ResourceTypes.ModPack, ResourceTypes.ResourcePack,
                ResourceTypes.Shader, ResourceTypes.DataPack}.Contains(v.ResourceType)).
                OrderByDescending(Function(v) v.ReleaseDate)
        End Function
    End Module
End Namespace
