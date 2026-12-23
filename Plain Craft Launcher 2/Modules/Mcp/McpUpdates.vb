Imports TargetInstance = PCL.Mcp.McpInstanceTools.TargetInstance

Namespace Mcp
    Friend Module McpUpdates
        Private Class Plan
            Friend Target As TargetInstance
            Friend Changes As ModpackPlan
            Friend Files As New Dictionary(Of String, ResourceVersion)(StringComparer.OrdinalIgnoreCase)
            Friend Expires As Date = Date.UtcNow.AddMinutes(5)
            Friend Source As String
            Friend Inputs As JObject
            Friend Recipe As String
            Friend Info As ModpackInfo
            Friend Observed As New List(Of McpChanges.Local)
        End Class

        Private Class Goal
            Friend Kind As String
            Friend Old As McpChanges.Local
            Friend Pin As String
        End Class
        Private ReadOnly Plans As New ConcurrentDictionary(Of String, Plan)

        Friend Sub ResetPlans()
            Plans.Clear()
        End Sub

        Private Function Compatible(Item As ResourceVersion, Game As McVersion, Kind As String) As Boolean
            If Item.ResourceType.ToString().ToLowerInvariant() <> Kind OrElse Item.AmbiguousFile OrElse
               Not If(Item.PlatformGameVersions, Item.GameVersions).Contains(Game.VanillaName, StringComparer.OrdinalIgnoreCase) Then Return False
            Return Kind <> "mod" OrElse (Game.ModLoaders <> ModLoaders.None AndAlso
                ((Game.ModLoaders And Item.ModLoaders) <> ModLoaders.None OrElse Item.PlatformLoaders.Length = 0))
        End Function

        Private Function Identify(Index As McpChanges, Files As IEnumerable(Of McpChanges.Local), Platform As String,
                                  Token As CancellationToken) As Dictionary(Of String, String)
            Dim Result As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
            Token.ThrowIfCancellationRequested()
            If Platform = "Modrinth" Then
                Dim Hashes = Files.Select(Function(f) f.Sha1).Distinct().ToArray()
                Dim Body = JsonConvert.SerializeObject(New With {.hashes = Hashes, .algorithm = "sha1"})
                Dim Matches = DlModRequest("https://api.modrinth.com/v2/version_files", HttpMethod.Post, Body, "application/json")
                For Each Hash In Hashes
                    Result(Hash) = CStr(Matches(Hash)?("project_id"))
                Next
            Else
                Dim Prints = Files.Select(Function(f) (Local:=f, Value:=New ResourceFingerprint(Path.Combine(Index.Root, f.Relative), Token, False).CurseForge)).ToList()
                Dim Body = JsonConvert.SerializeObject(New With {.fingerprints = Prints.Select(Function(fp) fp.Value).Distinct().ToArray()})
                Dim Matches = DlModRequest("https://api.curseforge.com/v1/fingerprints/432", HttpMethod.Post, Body, "application/json")("data")("exactMatches")
                For Each Item In Matches
                    Dim Fingerprint = CUInt(Item("file")("fileFingerprint"))
                    For Each Pair In Prints.Where(Function(fp) fp.Value = Fingerprint)
                        Result(Pair.Local.Sha1) = CStr(Item("file")("modId"))
                    Next
                Next
            End If
            Return Result
        End Function

        Private Function Discover(Index As McpChanges, Local As McpChanges.Local, Platform As String, Token As CancellationToken) As String
            Dim Project As String = Nothing
            Identify(Index, {Local}, Platform, Token).TryGetValue(Local.Sha1, Project)
            Return Project
        End Function

        Private Function Newer(Candidates As List(Of ResourceVersion), Previous As ResourceVersion,
                               Old As McpChanges.Local, Expected As String, GameVersion As String) As List(Of ResourceVersion)
            Candidates = Candidates.Where(Function(v) Not McpChanges.Matches(Old, v.Hash) AndAlso
                ResourceVersionComparer.IsNewerUpdate(
                    Previous.Hash, Previous.ReleaseDate, Previous.Version, Previous.FileName, Previous.Display,
                    v.Hash, v.ReleaseDate, v.Version, v.FileName, v.Display, GameVersion, requireNewerDate:=True)).ToList()
            If Expected = "shader" Then
                Dim Tags = Previous.PlatformLoaders.Intersect({"iris", "canvas", "optifine", "vanilla"}, StringComparer.OrdinalIgnoreCase).ToArray()
                If Tags.Length > 0 Then Candidates = Candidates.Where(Function(v) v.PlatformLoaders.Intersect(Tags, StringComparer.OrdinalIgnoreCase).Any()).ToList()
            End If
            Candidates.Sort(Function(a, b) ResourceVersionComparer.CompareCandidates(
                b.ReleaseDate, b.Version, b.FileName, b.Display,
                a.ReleaseDate, a.Version, a.FileName, a.Display, GameVersion))
            Return Candidates
        End Function

        Friend Function CheckUpdates(Args As JObject, Token As CancellationToken) As JObject
            Dim Target As New TargetInstance(Args, Token)
            Dim Catalog As New McpChanges(Target.Root)
            Dim Platform = CStr(Args("platform"))
            Dim Page = McpPage(McpInventory.List(Target.Root, CStr(Args("kind")), Token), Args)
            Dim Ready As New List(Of (Row As JObject, Local As McpChanges.Local))
            For Each Row In Page("items").OfType(Of JObject)()
                Token.ThrowIfCancellationRequested()
                Row("platform") = Platform
                Row("status") = "unsupported"
                If CBool(Row("directory")) Then Continue For
                Try
                    Ready.Add((Row, Catalog.Read(CStr(Row("kind")), CStr(Row("file")))))
                Catch ex As Exception When Not ex.IsCanceled
                    Row("status") = "error"
                    Row("code") = "UNREADABLE_FILE"
                End Try
            Next
            If Ready.Count = 0 Then Return Page
            Dim Projects = Identify(Catalog, Ready.Select(Function(pair) pair.Local), Platform, Token)
            Dim Cache As New Dictionary(Of String, List(Of ResourceVersion))(StringComparer.Ordinal)
            For Each Pair In Ready
                Token.ThrowIfCancellationRequested()
                Dim Row = Pair.Row, Kind = CStr(Row("kind")), Project As String = Nothing
                Row("status") = "unrecognized"
                If Not Projects.TryGetValue(Pair.Local.Sha1, Project) OrElse Not ModpackItem.ValidId(
                    If(Platform = "Modrinth", ResourcePlatforms.Modrinth, ResourcePlatforms.CurseForge), Project) Then Continue For
                Try
                    If Not Cache.ContainsKey(Project) Then Cache(Project) = Versions(New JObject From {{"platform", Platform}, {"projectId", Project}}, Token).
                        Where(Function(v) v.PlatformProjectId = Project).ToList()
                    Dim Releases = Cache(Project)
                    Dim Previous = Releases.FirstOrDefault(Function(v) v.ResourceType.ToString().ToLowerInvariant() = Kind AndAlso McpChanges.Matches(Pair.Local, v.Hash))
                    If Previous Is Nothing Then Continue For
                    Row("projectId") = Project
                    Row("currentVersionId") = Previous.Id
                    Dim Choices = Releases.Where(Function(v) Compatible(v, Target.Loaded.Version, Kind)).ToList()
                    Dim Latest = Newer(Choices, Previous, Pair.Local, Kind, Target.Loaded.Version.VanillaName).FirstOrDefault(Function(v) v.ReleaseType = ResourceVersion.ReleaseTypes.Release)
                    Row("status") = If(Latest Is Nothing, "current", "available")
                    If Latest Is Nothing Then Continue For
                    McpActions.ValidateRelease(Latest)
                    Row("versionId") = Latest.Id
                    Row("planItem") = JObject.FromObject(New With {.platform = Platform, .kind = Kind, .file = CStr(Row("file")), .projectId = Project, .versionId = Latest.Id})
                Catch ex As Exception When Not ex.IsCanceled
                    Row("status") = "error"
                    Row("code") = "RELEASE_UNAVAILABLE"
                End Try
            Next
            EnsureCurrent(Target.Instance)
            Return Page
        End Function

        Private Function Resolve(Args As JObject, Updating As Boolean, Token As CancellationToken) As Plan
            Dim Target As New TargetInstance(Args, Token)
            Dim Game = Target.Loaded.Version
            Dim Catalog As New McpChanges(Target.Root)
            Dim Rows = TryCast(Args("items"), JArray)
            Dim Items = If(Rows Is Nothing, {Args}, Rows.OfType(Of JObject)().ToArray())
            Dim Info As New ModpackInfo With {.Game = Game.VanillaName, .Loader = Game.ModLoaders.ToString()}
            Dim Batch As New Plan With {.Target = Target, .Inputs = DirectCast(Args.DeepClone(), JObject),
                .Recipe = "pcl_plan_" & If(Rows Is Nothing, "", "batch_") & If(Updating, "update", "install")}
            Dim Sources As New List(Of String)
            Dim Replaced As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For Each Group In Items.GroupBy(Function(row) CStr(row("platform")))
                Dim Platform = Group.Key
                Sources.Add(Platform)
                Dim Goals As New Dictionary(Of String, Goal)(StringComparer.Ordinal)
                For Each Row In Group
                    Token.ThrowIfCancellationRequested()
                    Dim Kind = CStr(Row("kind")), Project = CStr(Row("projectId"))
                    Dim Old = If(Updating, Catalog.Read(Kind, CStr(Row("file"))), Nothing)
                    If Updating AndAlso Not Replaced.Add(Old.Relative) Then Throw New McpToolException("同一文件不能更新两次。", "DUPLICATE_TARGET")
                    If String.IsNullOrEmpty(Project) AndAlso Updating Then Project = Discover(Catalog, Old, Platform, Token)
                    If String.IsNullOrEmpty(Project) Then Throw New McpToolException("平台无法识别此文件，请检查来源或改用另一平台。", "UNKNOWN_PROJECT")
                    If Goals.ContainsKey(Project) Then Throw New McpToolException("同一平台项目只能选择一个发行版。", "DUPLICATE_TARGET")
                    Goals.Add(Project, New Goal With {.Kind = Kind, .Old = Old, .Pin = CStr(Row("versionId"))})
                Next
                Dim Part = ResolveGroup(Game, Catalog, Goals, Platform, Token)
                Batch.Observed.AddRange(Part.Observed)
                For Each Item In Part.Info.Files
                    If Batch.Files.ContainsKey(Item.Path) Then
                        If String.Equals(Batch.Files(Item.Path).Hash, Item.Hash, StringComparison.OrdinalIgnoreCase) AndAlso
                            Item.DeclaredPath Is Nothing AndAlso Not Replaced.Contains(Item.Path) Then Continue For
                        Throw New McpToolException("多个待安装项目的目标文件重名。", "DUPLICATE_TARGET")
                    End If
                    Batch.Files.Add(Item.Path, Part.Files(Item.Path))
                    Info.Files.Add(Item)
                Next
            Next
            '跨平台可能以不同 ID 引用同一前置。不得在另一平台把已复用的版本替换掉。
            If Batch.Observed.Any(Function(f) Replaced.Contains(f.Relative)) Then
                Throw New McpToolException("批量更新会替换另一平台项目需要保留的前置，请分开核对版本。", "DEPENDENCY_CONFLICT")
            End If
            Batch.Source = String.Join("、", Sources)
            Batch.Changes = ModpackPlan.ForInstance(Target.Root, Info, False, Token)
            For Each Local In Batch.Observed
                Batch.Changes.RequireFile(Local.Relative, Local.Sha1)
            Next
            EnsureCurrent(Target.Instance)
            Return Batch
        End Function

        Private Function ResolveGroup(Game As McVersion, Catalog As McpChanges, Goals As Dictionary(Of String, Goal),
                                      Platform As String, Token As CancellationToken) As Plan
            Dim Cache As New Dictionary(Of String, List(Of ResourceVersion))(StringComparer.Ordinal)
            Dim Pins As New Dictionary(Of String, String)(StringComparer.Ordinal)
            Dim Indexed = False
            '较深的依赖可能限定先前项目的发行版。重新从根构建，丢弃旧版独有的依赖，复用平台清单。
            For Pass = 1 To 130
                Dim Info As New ModpackInfo With {.Game = Game.VanillaName, .Loader = Game.ModLoaders.ToString()}
                Dim Batch As New Plan With {.Info = Info}
                Dim Queue As New Queue(Of (Id As String, Pin As String, Main As Boolean))
                Dim Visited As New HashSet(Of String)(StringComparer.Ordinal)
                Dim Required As New Dictionary(Of String, String)(StringComparer.Ordinal)
                Dim Failure As McpToolException = Nothing
                For Each Pair In Goals
                    Queue.Enqueue((Pair.Key, Pair.Value.Pin, True))
                Next
                Do While Queue.Count > 0
                    Token.ThrowIfCancellationRequested()
                    Dim Request = Queue.Dequeue()
                    Dim Key = Request.Id
                    If Not ModpackItem.ValidId(If(Platform = "Modrinth", ResourcePlatforms.Modrinth, ResourcePlatforms.CurseForge), Key) Then
                        Throw New McpToolException("平台没有提供有效的必需前置项目 ID，已停止安装。")
                    End If
                    If Not String.IsNullOrEmpty(Request.Pin) Then
                        If Required.ContainsKey(Key) AndAlso Required(Key) <> Request.Pin Then
                            Failure = New McpToolException($"项目 {Key} 存在互斥的前置版本要求，已停止安装。", "DEPENDENCY_CONFLICT")
                        Else
                            Required(Key) = Request.Pin
                        End If
                    End If
                    If Not Request.Main AndAlso Goals.ContainsKey(Key) AndAlso
                        (Goals(Key).Kind <> "mod" OrElse Not String.IsNullOrEmpty(Goals(Key).Old?.Suffix)) Then
                        Failure = New McpToolException("必需前置不能由已禁用的项目提供。", "DEPENDENCY_CONFLICT")
                    End If
                    If Not Visited.Add(Key) Then Continue Do
                    If String.IsNullOrEmpty(Request.Pin) Then Pins.TryGetValue(Key, Request.Pin)
                    Dim Expected = If(Request.Main, Goals(Key).Kind, "mod")
                    Dim Old = If(Request.Main, Goals(Key).Old, Nothing)
                    If Not Cache.ContainsKey(Key) Then
                        If Cache.Count >= 128 Then Throw New McpToolException("依赖项目超过 128 个，请检查项目。")
                        Cache.Add(Key, Versions(New JObject From {{"platform", Platform}, {"projectId", Key}}, Token).
                            Where(Function(v) v.PlatformProjectId = Key AndAlso v.ResourceType.ToString().ToLowerInvariant() = Expected).ToList())
                    End If
                    Dim Releases = Cache(Key)
                    Dim Candidates = Releases.Where(Function(v) Compatible(v, Game, Expected)).ToList()
                    Dim Previous As ResourceVersion = Nothing
                    Dim Existing As McpChanges.Local = Nothing
                    If Old IsNot Nothing Then
                        Previous = Releases.FirstOrDefault(Function(v) McpChanges.Matches(Old, v.Hash))
                        If Previous Is Nothing Then Throw New McpToolException("本地文件已变更或与平台项目不匹配，不会替换。")
                        Candidates = Newer(Candidates, Previous, Old, Expected, Game.VanillaName)
                    ElseIf Not Request.Main Then
                        If Not Indexed Then Catalog.IndexMods(Game, Token) : Indexed = True
                        Dim Installed = Releases.Where(Function(v) Catalog.Match(v.Hash) IsNot Nothing).ToList()
                        If Installed.Count > 0 Then
                            Previous = Installed.First()
                            Existing = Catalog.Match(Previous.Hash)
                            If Installed.Count > 1 OrElse Existing.Suffix <> "" OrElse Not Candidates.Contains(Previous) OrElse
                               (Not String.IsNullOrEmpty(Request.Pin) AndAlso Request.Pin <> Previous.Id) Then
                                Failure = New McpToolException($"必需前置 {Key} 已存在但未启用或版本冲突，请先核对。", "DEPENDENCY_CONFLICT")
                                Continue Do
                            End If
                            Batch.Observed.Add(Existing)
                        End If
                    End If
                    Dim Chosen = If(Existing IsNot Nothing, Previous, If(Not String.IsNullOrEmpty(Request.Pin),
                        Candidates.FirstOrDefault(Function(v) v.Id = Request.Pin),
                        Candidates.FirstOrDefault(Function(v) v.ReleaseType = ResourceVersion.ReleaseTypes.Release)))
                    If Chosen Is Nothing Then
                        Failure = New McpToolException($"项目 {Key} 未找到符合版本要求的发行文件。", "NO_COMPATIBLE_VERSION")
                        Continue Do
                    End If
                    If Existing Is Nothing Then
                        McpActions.ValidateRelease(Chosen)
                        Dim Original = If(Request.Main, Old, Nothing)
                        Dim Relative = McpChanges.Relative(Expected, Chosen.FileName, Original) & If(Original?.Suffix, "")
                        '保留 options.txt、光影设置和世界配置对 ZIP 文件名的引用。
                        If Original IsNot Nothing AndAlso Expected <> "mod" Then Relative = Original.Relative
                        If Batch.Files.ContainsKey(Relative) Then Throw New McpToolException("多个待安装项目的目标文件重名。")
                        Info.Files.Add(New ModpackFile With {.Path = Relative, .DeclaredPath = Original?.Relative, .ExpectedBefore = Original?.Sha1,
                            .Hash = Chosen.Hash, .Project = Key, .Release = Chosen.Id, .Size = Math.Max(0L, Chosen.Size), .Origin = Platform})
                        Batch.Files.Add(Relative, Chosen)
                    End If
                    If Expected <> "mod" Then Continue Do
                    For Each Dep In Chosen.RequiredProjects
                        Dim DepId = Dep.Project
                        If String.IsNullOrEmpty(DepId) AndAlso Platform = "Modrinth" AndAlso ModpackItem.ValidId(ResourcePlatforms.Modrinth, Dep.Release) Then
                            Dim Data = DlModRequest("https://api.modrinth.com/v2/version/" & Dep.Release)
                            If CStr(Data("id")) = Dep.Release Then DepId = CStr(Data("project_id"))
                        End If
                        Queue.Enqueue((DepId, Dep.Release, False))
                    Next
                Loop
                If Required.Count <> Pins.Count OrElse Required.Any(Function(k) Not Pins.ContainsKey(k.Key) OrElse Pins(k.Key) <> k.Value) Then
                    Pins = Required
                    Continue For
                End If
                If Failure IsNot Nothing Then Throw Failure
                Return Batch
            Next
            Throw New McpToolException("前置版本要求循环冲突，无法确定可用组合。")
        End Function

        Friend Function Preview(Args As JObject, Updating As Boolean, Token As CancellationToken) As JObject
            Dim Batch = Resolve(Args, Updating, Token)
            Dim Key = Guid.NewGuid().ToString("N")
            For Each Old In Plans.Where(Function(k) k.Value.Expires <= Date.UtcNow).ToArray()
                Plans.TryRemove(Old.Key, Nothing)
            Next
            If Plans.Count >= 32 Then Throw New McpToolException("预览过多，请等待旧预览过期。")
            Plans(Key) = Batch
            Return JObject.FromObject(New With {.planId = Key, .expiresUtc = Batch.Expires, .platform = Batch.Source,
                .files = Batch.Changes.Target.Files.Select(Function(f) New With {.file = Path.GetFileName(f.Path),
                    .platform = f.Origin, .sourceFile = Batch.Files(f.Path).FileName, .replaces = Path.GetFileName(f.DeclaredPath), .projectId = f.Project, .versionId = f.Release}),
                .risks = Batch.Changes.Risks, .backupBytes = Batch.Changes.WorldSize + Batch.Changes.BackupSize,
                .downloadBytes = Batch.Changes.DownloadSize})
        End Function

        Friend Function Apply(Key As String, Invocation As McpInvocation) As JObject
            Dim Batch As Plan = Nothing
            If Not Plans.TryRemove(Key, Batch) OrElse Batch.Expires < Date.UtcNow Then Throw New McpToolException("计划已失效，请重新预览。")
            Return Execute(Batch, Invocation)
        End Function

        Friend Function RepeatPlan(Args As JObject, Updating As Boolean, Invocation As McpInvocation) As JObject
            Return Execute(Resolve(Args, Updating, Invocation.Token), Invocation)
        End Function

        Friend Function Install(Args As JObject, Invocation As McpInvocation) As JObject
            Return Execute(Resolve(Args, False, Invocation.Token), Invocation)
        End Function

        Private Function Execute(Batch As Plan, Invocation As McpInvocation) As JObject
            Dim Target = Batch.Target
            Dim Changes = Batch.Changes
            Dim Items = Changes.Target.Files.Select(Function(f) If(f.DeclaredPath Is Nothing, "新增 ", "更新 " & f.DeclaredPath & " → ") &
                f.Path & $"（{f.Origin} {f.Project} / {f.Release}）").ToList()
            Dim Prompt = $"允许 Agent 在「{Target.Instance.Name}」安装或更新 {Items.Count} 个文件吗？来源为 {Batch.Source}。" &
                vbCrLf & String.Join(vbCrLf, Items) & vbCrLf & "包含所需前置。Mod 会运行第三方代码，请确认来源可信。"
            If Changes.HighRisk Then Prompt &= vbCrLf & "更新可能影响存档兼容性。将先备份存档与变更文件。"
            Return McpActions.Confirm(Prompt, Invocation,
                Function()
                    Target.CheckOnUi()
                    If Batch.Expires <= Date.UtcNow Then Throw New McpToolException("计划已过期，请重新预览。")
                    Dim Tracking As New McpTasks.Record With {.Stage = "prepare", .Inputs = Batch.Inputs, .Recipe = Batch.Recipe}
                    Dim Work As Action(Of Action, LoaderBase, CancellationToken) =
                        Sub(Check, Worker, Token)
                            Changes.CheckSpace()
                            Dim Folder = RequestTaskTempFolder()
                            Dim Paths As New Dictionary(Of String, String)
                            Dim Downloads As New List(Of NetFile)
                            For Each Pair In Batch.Files
                                Dim Temp = Folder & Guid.NewGuid().ToString("N") & ".part"
                                Downloads.Add(Pair.Value.ToNetFile(Temp, ResourceVersion.DownloadReason.Dependency))
                                Paths.Add(Pair.Key, Temp)
                            Next
                            Tracking.Stage = "download"
                            ModpackManager.RunStep(New LoaderDownload("下载资源和前置", Downloads), Token)
                            Worker.Progress = 0.7
                            Tracking.Stage = "verify"
                            For Each Pair In Paths
                                Token.ThrowIfCancellationRequested()
                                CheckPackArchive(Pair.Value, Batch.Files(Pair.Key).ResourceType)
                            Next
                            Tracking.Stage = "dependency_check"
                            McpChanges.CheckRelations(Target.Root, Target.Loaded.Version, Changes.Target, Paths, Token)
                            Tracking.Stage = "apply"
                            ModpackStore.Apply(Changes, Paths, Nothing, Check, Token)
                        End Sub
                    Return McpTasks.Submitted(ModpackManager.Submit(Target.Instance, Nothing, InstanceWork:=Work,
                        Caption:="安装或更新实例资源", BeforeStart:=AddressOf Invocation.CheckConnection, Tracking:=Tracking), Tracking)
                End Function)
        End Function

        Friend Function Modify(Args As JObject, Selected As McpComponents.Choice, Url As String, Invocation As McpInvocation) As JObject
            Dim Target As New TargetInstance(Args, Invocation.Token)
            Dim Instance = Target.Instance, Game = Target.Loaded.Version
            Dim Kind = CStr(Args("loader"))
            Dim Key = CType([Enum].Parse(GetType(ModLoaders), Kind), ModLoaders)
            If Game.VanillaName <> CStr(Args("gameVersion")) OrElse Not PathUtils.IsSame(Instance.GetJsonPath(), Instance.PathVersion & Instance.Name & ".json") Then
                Throw New McpToolException("加载器修改要求游戏版本一致且实例 JSON 与目录同名。")
            End If
            If Game.ModLoaders = Key AndAlso Game.ModLoaderVersions(Key) = Selected.Version Then Throw New McpToolException("实例已安装该版本。")
            Dim Info As New ModpackInfo With {.Game = Game.VanillaName, .Loader = Kind, .LoaderVersion = Selected.Version}
            Dim Changes = ModpackPlan.ForInstance(Target.Root, Info, True, Invocation.Token)
            Dim Previous = If(Game.ModLoaders = ModLoaders.None, "原版", String.Join("、", Game.ModLoaderVersions.Select(Function(v) v.Key.ToString() & " " & v.Value)))
            Dim Prompt = $"允许 Agent 修改已有实例「{Instance.Name}」吗？" & vbCrLf & Previous & " → " & Info.EnvironmentName &
                vbCrLf & "将重建游戏组件并替换原加载器，不迁移附加组件或改动现有 Mod。安装器会运行第三方代码。" &
                vbCrLf & "加载器变化可能导致原 Mod 不兼容、存档损坏。将先备份存档和变更文件。"
            Return McpActions.Confirm(Prompt, Invocation,
                Function()
                    Target.CheckOnUi()
                    Dim Tracking As New McpTasks.Record With {.Stage = "install"}
                    Dim Work As Action(Of Action, LoaderBase, CancellationToken) =
                        Sub(Check, Worker, Token)
                            Changes.CheckSpace()
                            Dim Temp = RequestTaskTempFolder() & Instance.Name & "\"
                            Dim Build As New McInstallRequest With {.NewInstanceName = Instance.Name, .InstanceFolder = Temp,
                                .IsIntermediateOutput = True, .MinecraftJson = Url, .ForgeEntry = Selected.Forge,
                                .LiteLoaderEntry = Selected.LiteLoader, .NeoForgeEntry = Selected.NeoForge,
                                .Components = New McComponents(Info.Game, New Dictionary(Of ModLoaders, String) From {{Key, Selected.Version}})}
                            ModpackManager.RunStep(New LoaderCombo(Of String)("准备游戏和加载器", McInstallLoadersGet(Build)), Token, Temp)
                            Worker.Progress = 0.8
                            ModpackManager.CheckJavaPreference(Target.Loaded, New McInstance(Temp).PrepareManagement(Token), Token)
                            ModpackStore.Apply(Changes, New Dictionary(Of String, String), Temp, Check, Token)
                        End Sub
                    Return McpTasks.Submitted(ModpackManager.Submit(Instance, Nothing, InstanceWork:=Work, Caption:="修改实例加载器",
                        BeforeStart:=AddressOf Invocation.CheckConnection, Tracking:=Tracking), Tracking)
                End Function)
        End Function

        Friend Function UpdateModpack(Args As JObject, Invocation As McpInvocation) As JObject
            Dim Target As New TargetInstance(Args, Invocation.Token)
            Dim CurrentPack = ModpackInfo.Load(Target.Root)
            If CurrentPack Is Nothing Then Throw New McpToolException("请先关联已安装的整合包。", "PACK_NOT_LINKED")
            If CStr(Args("source")) = "local" Then
                Dim Prompt = $"允许 Agent 请求更新已有实例「{Target.Instance.Name}」吗？" & vbCrLf &
                    $"请在下一步选择本地 {CurrentPack.Format} 整合包。核对差异后再确认更新。" & vbCrLf &
                    "可能下载资源和运行第三方安装器。更新后将清除未核实的平台关联，仍可使用本地记录或还原备份。"
                Return McpActions.Confirm(Prompt, Invocation,
                    Function()
                        Target.CheckOnUi()
                        Dim Archive = ModpackManager.SelectFile()
                        McpActions.Guard(Invocation.Token)
                        Invocation.CheckConnection()
                        If String.IsNullOrEmpty(Archive) Then Throw New McpToolException("玩家已取消选包。", "USER_CANCELED")
                        If Not File.Exists(Archive) OrElse Not {".zip", ".mrpack"}.Contains(Path.GetExtension(Archive).ToLowerInvariant()) Then
                            Throw New McpToolException("请选择可读取的 ZIP 或 mrpack 文件。", "INVALID_CONTENT")
                        End If
                        Target.CheckOnUi()
                        Dim Tracking As New McpTasks.Record With {.Stage = "manifest"}
                        Return McpTasks.Submitted(ModpackManager.Submit(Target.Instance, Archive,
                            BeforeStart:=AddressOf Invocation.CheckConnection, Tracking:=Tracking), Tracking)
                    End Function)
            End If
            Dim Source = CurrentPack.Source
            If Source Is Nothing Then Throw New McpToolException("没有已验证的整合包来源。")
            Dim Releases = ModpackManager.FetchPackVersions(Source, Invocation.Token)
            Dim Current = Releases.FirstOrDefault(Function(v) v.Id = Source.Release)
            Dim Item = Releases.FirstOrDefault(Function(v) v.Id = CStr(Args("versionId")))
            If Item Is Nothing OrElse Current Is Nothing OrElse Item.ReleaseDate <= Current.ReleaseDate Then Throw New McpToolException("未找到该项目更新的发行版。")
            McpActions.ValidateRelease(Item)
            Dim NextSource As New ModpackSource With {.Platform = Source.Platform, .Project = Source.Project, .Title = Source.Title,
                .Website = Source.Website, .Release = Item.Id, .Version = If(Item.Version, Item.Display)}
            Return McpActions.Confirm($"允许 Agent 下载 {Source.Platform} 整合包 {Source.Project} 的 {Item.Id}，并预览实例「{Target.Instance.Name}」的更新吗？", Invocation,
                Function()
                    Target.CheckOnUi()
                    Dim Tracking As New McpTasks.Record With {.Stage = "update"}
                    Return McpTasks.Submitted(ModpackManager.Submit(Target.Instance, Nothing, NextSource, Item,
                        BeforeStart:=AddressOf Invocation.CheckConnection, Tracking:=Tracking), Tracking)
                End Function)
        End Function

        Friend Function Rollback(Args As JObject, Invocation As McpInvocation) As JObject
            Dim Instance = FindInstance(CStr(Args("instanceId")))
            Dim Root = McpContent.Root(Instance.PathVersion)
            Dim Local = CStr(Args("scope")) = "instance", Backup = CStr(Args("backupId"))
            If ModpackStore.BackupId(Root, Local) <> Backup Then Throw New McpToolException("备份编号无效，请刷新实例详情。")
            Return McpActions.Confirm($"允许恢复「{Instance.Name}」上次{If(Local, "组件或资源", "整合包")}变更前的文件吗？不会还原存档。", Invocation,
                Function()
                    EnsureCurrent(Instance)
                    If McpContent.Root(Instance.PathVersion) <> Root Then Throw New McpToolException("实例已变化。")
                    Dim Tracking As New McpTasks.Record With {.Stage = "restore"}
                    Return McpTasks.Submitted(ModpackManager.Submit(Instance, Nothing,
                        InstanceWork:=Sub(Check, Worker, Token)
                                          Check()
                                          ModpackStore.Restore(Root, Local, Backup)
                                      End Sub, Caption:="恢复实例备份", BeforeStart:=AddressOf Invocation.CheckConnection, Tracking:=Tracking), Tracking)
                End Function)
        End Function
    End Module
End Namespace
