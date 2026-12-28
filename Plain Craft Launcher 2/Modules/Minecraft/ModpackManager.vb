'所有入口共用一个实例选择器和更新任务。在线选版只允许使用整合包自己的发行记录。
Friend Module ModpackManager
    Friend Function SourceFor(Project As ResourceProject, Release As ResourceVersion) As ModpackSource
        Return New ModpackSource With {.Platform = Project.Platform.ToString(), .Project = Project.Id, .Title = Project.RawName,
            .Release = Release.Id, .Version = If(Release.Version, Release.Display), .Website = Project.Website}
    End Function

    Friend Function IsTemporaryBackupFolder(Folder As String, Optional TempRoot As String = Nothing) As Boolean
        Dim cache = If(TempRoot, PathTemp)
        '缓存根本身也可能是目录联接。比较逻辑路径和物理路径，兼顾尚未建立的缓存子目录。
        Dim physical = InstallationKey(Folder)
        For Each cleanup In {Path.Combine(cache, "TaskTemp"), Path.Combine(cache, "Download"), Path.Combine(cache, "Help"),
                             Path.Combine(cache, "Cache\Skin"), Path.Combine(cache, "Cache\Uuid"), OsDrive & "ProgramData\PCL\TaskTemp"}
            If PathUtils.IsParentOf(cleanup, Folder) OrElse ContainsDownload(InstallationKey(cleanup), physical) Then Return True
        Next
        Return False
    End Function

    Friend Function HasRecord(Instance As McInstance) As Boolean
        Return Instance IsNot Nothing AndAlso (IO.File.Exists(Path.Combine(Instance.PathVersion, ModpackInfo.RecordPath)) OrElse
            IO.File.Exists(Path.Combine(Instance.PathVersion, ModpackStore.Pending)))
    End Function

    Friend Function ResolvePackFiles(Ids As Integer()) As JArray
        Dim Files = DirectCast(DlModRequest("https://api.curseforge.com/v1/mods/files", HttpMethod.Post,
            JsonConvert.SerializeObject(New With {.fileIds = Ids}), "application/json")("data"), JArray)
        Dim Missing = Files.Where(Function(f) ModpackArchive.CurseFolder(f) Is Nothing).ToLookup(Function(f) CInt(f("modId")))
        If Missing.Count > 0 Then
            Dim Projects = DlModRequest("https://api.curseforge.com/v1/mods", HttpMethod.Post,
                JsonConvert.SerializeObject(New With {.modIds = Missing.Select(Function(g) g.Key).ToArray()}), "application/json")("data")
            For Each Project In Projects
                For Each Item In Missing(CInt(Project("id")))
                    Item("classId") = Project("classId")
                Next
            Next
        End If
        Return Files
    End Function

    Friend Sub RecordInstalled(Archive As String, Root As String, Source As ModpackSource, Resolved As JArray, Token As CancellationToken)
        Try
            Dim Info = ModpackArchive.Read(Archive, Function(ids) Resolved, Source, Token)
            Info.Associate(Root, False, Token)
        Catch ex As OperationCanceledException
            Throw
        Catch ex As Exception
            '兼容旧安装器能处理但未能建立可信清单的历史格式。此时不得推断可删除文件。
            Logger.Warn(ex, "无法生成整合包管理记录，请在整合包页面重新关联原包。", LogBehavior.Toast)
        End Try
    End Sub

    '下载详情和实例选版共用相同的客户端筛选与完整性校验。
    Friend Function PackRelease(Entry As JObject, Project As String, IsMr As Boolean) As ResourceVersion
        Try
            Return ReadPackRelease(Entry, Project, IsMr)
        Catch ex As Exception When TypeOf ex Is ArgumentException OrElse TypeOf ex Is FormatException OrElse
            TypeOf ex Is InvalidCastException OrElse TypeOf ex Is JsonException OrElse TypeOf ex Is InvalidOperationException OrElse
            TypeOf ex Is OverflowException OrElse TypeOf ex Is NullReferenceException
            Logger.Warn("跳过格式异常的整合包版本（" & ex.GetType().Name & "）", LogBehavior.None)
            Return Nothing
        End Try
    End Function

    Private Function ReadPackRelease(Entry As JObject, Project As String, IsMr As Boolean) As ResourceVersion
        If Entry Is Nothing OrElse String.IsNullOrWhiteSpace(CStr(Entry("id"))) Then Return Nothing
        If Entry.ContainsKey("dependencies") AndAlso Not TypeOf Entry("dependencies") Is JArray Then Return Nothing
        Dim Ambiguous = False
        If IsMr Then
            If Entry.ContainsKey("gameId") OrElse CStr(Entry("project_id")) <> Project OrElse Not TypeOf Entry("files") Is JArray Then Return Nothing
            Dim Items = Entry("files").OfType(Of JObject)().Where(Function(f) If(CStr(f("filename")), "").EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)).ToList()
            Ambiguous = Items.Count > 1 AndAlso Items.Where(Function(f) f.Value(Of Boolean)("primary")).Count() <> 1
            Dim Main = If(Items.FirstOrDefault(Function(f) f.Value(Of Boolean)("primary")), Items.FirstOrDefault())
            If Main Is Nothing OrElse Not ModpackArchive.ValidUrl(CStr(Main("url"))) Then Return Nothing
            If Not TypeOf Main("hashes") Is JObject OrElse String.IsNullOrWhiteSpace(CStr(Main("hashes")("sha1"))) OrElse
               String.IsNullOrWhiteSpace(CStr(Entry("name"))) OrElse String.IsNullOrWhiteSpace(CStr(Entry("version_type"))) OrElse
               Not TypeOf Entry("loaders") Is JArray OrElse Not TypeOf Entry("game_versions") Is JArray Then Return Nothing
            Entry = DirectCast(Entry.DeepClone(), JObject)
            Entry("files") = New JArray(Main)
        ElseIf Not Entry.ContainsKey("gameId") OrElse Entry("gameId").Type <> JTokenType.Integer OrElse
               String.IsNullOrWhiteSpace(CStr(Entry("displayName"))) OrElse Not TypeOf Entry("gameVersions") Is JArray OrElse
               Entry("releaseType") Is Nothing OrElse Not TypeOf Entry("hashes") Is JArray OrElse
               Entry("hashes").Any(Function(h) Not TypeOf h Is JObject OrElse h("algo") Is Nothing OrElse h("value") Is Nothing) OrElse
               (Entry.ContainsKey("dependencies") AndAlso Entry("dependencies").Any(Function(d) Not TypeOf d Is JObject OrElse
                    d("relationType") Is Nothing OrElse d("modId") Is Nothing)) OrElse
               CStr(Entry("modId")) <> Project OrElse Entry.Value(Of Boolean)("isServerPack") OrElse
               (Entry("isAvailable") IsNot Nothing AndAlso Not CBool(Entry("isAvailable"))) OrElse
               Not If(CStr(Entry("fileName")), "").EndsWith(".zip", StringComparison.OrdinalIgnoreCase) Then
            Return Nothing
        End If
        Dim Item = ResourceVersion.FromPlatformJson(Entry, ResourceTypes.ModPack)
        Item.AmbiguousFile = Ambiguous
        If Not Item.DownloadAvailable OrElse Not Item.DownloadUrls.Any(Function(u) ModpackArchive.ValidUrl(u)) OrElse
           String.IsNullOrEmpty(Item.Hash) OrElse Not {32, 40, 128}.Contains(Item.Hash.Length) OrElse Not Item.Hash.All(AddressOf Uri.IsHexDigit) Then Return Nothing
        Return Item
    End Function

    Friend Function FetchPackVersions(Source As ModpackSource, Token As CancellationToken) As List(Of ResourceVersion)
        Dim Result As New List(Of ResourceVersion)
        If Source Is Nothing OrElse Not Source.Verified Then Return Result
        Dim IsMr = Source.Platform = "Modrinth"
        Dim Index = 0
        Do
            Token.ThrowIfCancellationRequested()
            Dim Data = DlModRequest(If(IsMr, $"https://api.modrinth.com/v2/project/{Source.Project}/version?include_changelog=false",
                $"https://api.curseforge.com/v1/mods/{Source.Project}/files?index={Index}&pageSize=50"))
            Dim Files = DirectCast(If(IsMr, Data, Data("data")), JArray)
            For Each Entry In Files.OfType(Of JObject)()
                Dim Item = PackRelease(Entry, Source.Project, IsMr)
                If Item IsNot Nothing Then Result.Add(Item)
            Next
            Index += Files.Count
            If IsMr OrElse Index >= CInt(Data("pagination")("totalCount")) Then Exit Do
            If Files.Count = 0 OrElse Index >= 10000 Then Throw New IOException("整合包版本列表不完整，请稍后刷新。")
        Loop
        Return Result.DistinctBy(Function(r) r.Id).OrderByDescending(Function(r) r.ReleaseDate).ToList()
    End Function

    '只在玩家明确要求关联平台时提交整包指纹，本地导入不会自动探测。
    Private Function Identify(Info As ModpackInfo, Token As CancellationToken) As ModpackSource
        Dim Record As JObject = Nothing
        Dim IsMr = Info.Format = "Modrinth"
        If IsMr Then
            Record = DirectCast(DlModRequest($"https://api.modrinth.com/v2/version_file/{Info.ArchiveHash}?algorithm=sha1"), JObject)
            If Not Record("files").Any(Function(f) CStr(f("hashes")("sha1")) = Info.ArchiveHash) Then Return Nothing
        Else
            Dim Fingerprint As New ResourceFingerprint(Info.Archive, Token, False)
            Dim Matches = DlModRequest("https://api.curseforge.com/v1/fingerprints/432", HttpMethod.Post,
                JsonConvert.SerializeObject(New With {.fingerprints = {Fingerprint.CurseForge}}), "application/json")("data")("exactMatches")
            For Each Match In Matches
                Dim Candidate = DirectCast(Match("file"), JObject)
                If Candidate("hashes").Any(Function(h) CInt(h("algo")) = 1 AndAlso CStr(h("value")).ToLowerInvariant() = Info.ArchiveHash) Then
                    Record = Candidate
                    Exit For
                End If
            Next
        End If
        If Record Is Nothing Then Return Nothing
        Dim Platform = If(IsMr, ResourcePlatforms.Modrinth, ResourcePlatforms.CurseForge)
        Dim Id = CStr(Record(If(IsMr, "project_id", "modId")))
        Dim Project = ResourceProject.FromProjectId(Id, Platform)
        If Project Is Nothing OrElse Project.Id <> Id OrElse Project.Platform <> Platform OrElse Project.Types <> ResourceTypes.ModPack Then Return Nothing
        Return SourceFor(Project, ResourceVersion.FromPlatformJson(Record, ResourceTypes.ModPack))
    End Function

    Friend Function SelectFile() As String
        Return Dialogs.SelectFile("选择整合包", False, filter:={({"zip", "mrpack"}, "CurseForge / Modrinth 整合包")}).FirstOrDefault()
    End Function

    Friend Async Sub Associate(Instance As McInstance)
        Dim Archive = SelectFile()
        If String.IsNullOrEmpty(Archive) Then Return
        Dim Choice = MyMsgBox($"请选择「{Instance.Name}」当前已安装的原始整合包，不能选择准备更新到的新版。{vbCrLf}关联会核对现有文件，不会安装或替换资源。在线识别会向对应平台提交原包指纹。",
            "关联已安装的整合包", "仅关联本地文件", "同时识别平台", "取消")
        If Choice <> 1 AndAlso Choice <> 2 Then Return
        Try
            Dim Info = Await Task.Run(Function() ModpackArchive.Read(Archive, AddressOf ResolvePackFiles, Nothing, CancellationToken.None))
            If Choice = 2 Then
                Try
                    Info.Source = Await Task.Run(Function() Identify(Info, CancellationToken.None))
                Catch ex As Exception
                    Logger.Warn(ex, "未能识别整合包平台", LogBehavior.None)
                End Try
            End If
            Dim Current = PageInstanceLeft.Instance
            If Current Is Nothing OrElse Not PathUtils.IsSame(Current.PathVersion, Instance.PathVersion) OrElse
               FrmMain.PageCurrent.Page <> FormMain.PageType.InstanceSetup OrElse McInstanceLock.IsLocked(Current) Then Return
            Instance = Current
            Dim Provider = If(Info.Source?.Platform, "本地文件，无法在线检查更新")
            If MyMsgBox($"{Info.Name} {Info.DisplayVersion}{vbCrLf}{Provider} · {Info.EnvironmentName}{vbCrLf}将以此包为基准管理当前实例「{Instance.Name}」。仅确认属于该包且没有修改的旧文件可在以后更新时自动移除。",
                        "确认关联整合包", "关联", "取消") <> 1 Then Return
            If Not PathUtils.IsSame(Instance.PathIndie, Instance.PathVersion) Then Throw New IOException("请先开启版本隔离，确认文件属于当前实例。")
            If McInstanceLock.IsLocked(Instance) OrElse IsManaging(Instance.PathVersion) OrElse ModpackStore.InUse(Instance.PathVersion) Then Throw New IOException("实例正在使用或需要恢复。")
            CheckIdle(Instance, PackDirectory.Resolve(Instance.PathVersion))
            Await Task.Run(Sub() Info.Associate(Instance.PathVersion, True, CancellationToken.None))
            RunInUi(Sub()
                        If FrmMain.PageCurrent.Page = FormMain.PageType.InstanceSetup Then
                            TryCast(FrmMain.PageLeft, PageInstanceLeft)?.ModpackAssociated(Instance)
                        End If
                    End Sub)
            Hint("已关联整合包 " & Info.Name, HintType.Green)
        Catch ex As Exception
            Logger.Error(ex, "关联整合包失败", LogBehavior.Alert)
        End Try
    End Sub

    '返回 True 表示已选择更新或取消，调用方不能继续新建实例。
    Friend Function OfferUpdate(Format As String, Source As ModpackSource, Archive As String, Release As ResourceVersion) As Boolean
        Dim Folder = McFolderSelected
        Dim VersionsPath = Path.Combine(Folder, "versions")
        If Not Directory.Exists(VersionsPath) Then Return False
        Dim Candidates As New List(Of (Root As String, Caption As String))
        For Each Root In Directory.EnumerateDirectories(VersionsPath)
            If Not File.Exists(Path.Combine(Root, ModpackInfo.RecordPath)) Then Continue For
            Try
                Dim Info = ModpackInfo.Load(Root)
                If Info Is Nothing OrElse (Info.Format <> "Custom" AndAlso Info.Format <> Format) Then Continue For
                If Source IsNot Nothing AndAlso Info.Source IsNot Nothing AndAlso Info.Source.Project <> Source.Project Then Continue For
                Dim Status = If(Info.Source IsNot Nothing, Info.Source.Platform,
                                If(Info.HasCustomUpdateUrl, "第三方更新源",
                                   If(Info.Format = "Custom", "自建整合包", "本地，需核对项目")))
                Candidates.Add((Root, $"{Path.GetFileName(Root)}  ·  {Info.Name} {Info.DisplayVersion}  ·  {Status}"))
            Catch ex As Exception
                Logger.Warn(ex, "跳过不可读的整合包记录 " & Root, LogBehavior.None)
            End Try
        Next
        If Candidates.Count = 0 Then Return False
        Return RunInUiWait(Function() As Boolean
            If Folder <> McFolderSelected Then Return True
            Dim Name = If(Source?.Title, Path.GetFileName(Archive))
            Dim Choice = MyMsgBox($"要将「{Name}」安装到哪里？{vbCrLf}更新已有实例会先列出差异，请确认新旧整合包属于同一项目。",
                                  "安装整合包", "更新已有实例", "新建实例", "取消")
            If Choice <> 1 Then Return Choice <> 2
            Dim Index = MyMsgBoxSelect(Candidates.Select(Function(c) CType(New MyRadioBox With {.Text = c.Caption}, IMyRadio)),
                                       "选择要更新的实例", "预览更新", "取消")
            If Index.HasValue AndAlso Folder = McFolderSelected Then Start(New McInstance(Candidates(Index.Value).Root), Archive, Source, Release)
            Return True
        End Function)
    End Function

    Private ReadOnly Jobs As New ConcurrentDictionary(Of LoaderBase, (Root As String, Settled As TaskCompletionSource(Of Boolean)))

    Friend Function ActiveProgress(path As String) As ModpackProgress
        If Jobs.IsEmpty Then Return Nothing
        Dim root = PackDirectory.Resolve(path)
        If root Is Nothing Then Return Nothing
        For Each job In Jobs
            If PathUtils.IsSame(job.Value.Root, root) Then Return job.Key.PackStatus
        Next
        Return Nothing
    End Function

    Friend Function IsManaging(Path As String) As Boolean
        If Jobs.IsEmpty Then Return False
        Dim Root = PackDirectory.Resolve(Path)
        Return Root Is Nothing OrElse Jobs.Values.Any(Function(job) PathUtils.IsSame(job.Root, Root))
    End Function
    Friend Function BlocksWrite(Root As String) As Boolean
        Return IsManaging(Root) OrElse ModpackStore.InUse(Root)
    End Function

    Friend Function DownloadRoot(FilePath As String) As String
        Dim Folder = New FileInfo(FilePath).Directory
        Do While Folder?.Parent IsNot Nothing
            If Folder.Parent.Name.Equals("versions", StringComparison.OrdinalIgnoreCase) Then Return Folder.FullName
            Folder = Folder.Parent
        Loop
        Return Nothing
    End Function

    '本体和整合包安装失败时会清理整个目录。安装独占目录，资源下载可与其他资源下载共存。
    Private ReadOnly InstallationGate As New Object()
    Private ReadOnly InstallingFolders As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    Friend ReadOnly ResourceDownloads As New ConcurrentDictionary(Of LoaderBase, String)

    '以物理路径互斥。实例尚未创建时从最近的现有父目录解析，覆盖游戏目录联接。
    Friend Function InstallationKey(Folder As String) As String
        Dim Current As New DirectoryInfo(Folder)
        Dim Suffix As New Stack(Of String)
        Do While Current IsNot Nothing
            Dim Resolved = PackDirectory.Resolve(Current.FullName)
            If Resolved IsNot Nothing Then
                If Suffix.Count > 0 AndAlso Resolved.Length = 2 AndAlso Resolved.EndsWith(":") Then Resolved &= "\\"
                For Each Part In Suffix
                    Resolved = Path.Combine(Resolved, Part)
                Next
                Return Resolved
            End If
            Suffix.Push(Current.Name)
            Current = Current.Parent
        Loop
        Return PathUtils.ForCompare(Folder)
    End Function

    Private Function ContainsDownload(Root As String, Destination As String) As Boolean
        Return Destination.Equals(Root, StringComparison.OrdinalIgnoreCase) OrElse
            Destination.StartsWith(Root & "\", StringComparison.OrdinalIgnoreCase)
    End Function

    Friend Function IsInstalling(Folder As String) As Boolean
        Dim Key = InstallationKey(Folder)
        SyncLock InstallationGate
            Return InstallingFolders.Contains(Key)
        End SyncLock
    End Function

    Friend Function ReserveInstallation(Folder As String) As Action
        Dim Key = InstallationKey(Folder)
        SyncLock InstallationGate
            If ResourceDownloads.Values.Any(Function(destination) ContainsDownload(Key, destination)) OrElse
                Not InstallingFolders.Add(Key) Then Return Nothing
        End SyncLock
        Return Sub()
                   SyncLock InstallationGate
                       InstallingFolders.Remove(Key)
                   End SyncLock
               End Sub
    End Function

    Friend Function RegisterResourceDownload(Loader As LoaderBase, Destination As String) As Boolean
        SyncLock InstallationGate
            Return Not InstallingFolders.Any(Function(folder) ContainsDownload(folder, Destination)) AndAlso
                ResourceDownloads.TryAdd(Loader, Destination)
        End SyncLock
    End Function
    Private Closing As Boolean

    Friend Function StopForExitAsync() As Task
        Closing = True
        Dim Active = Jobs.ToArray()
        For Each Pair In Active
            Pair.Key.Cancel()
        Next
        Return Task.WhenAll(Active.Select(Function(pair) pair.Value.Settled.Task))
    End Function

    Private Sub CheckIdle(Instance As McInstance, Root As String)
        If Closing Then Throw New OperationCanceledException()
        If Not PathUtils.IsSame(Root, PackDirectory.Resolve(Instance.PathVersion)) OrElse
           Not PathUtils.IsSame(Root, PackDirectory.Resolve(Instance.PathIndie)) Then
            Throw New IOException("请确认已启用版本隔离，且实例目录没有改变。")
        End If
        If ResourceDownloads.Values.Any(Function(destination) ContainsDownload(Root, destination)) OrElse
           PageInstanceExport.ActiveExports.ContainsKey(Root) OrElse PackInstaller.IsGameInUse(Root) OrElse PackInstaller.IsUpdatingGame(Root) OrElse
            PageInstanceResources.UpdatingInstanceModFolders.Keys.Any(Function(p) PathUtils.IsSame(p, Path.Combine(Root, "mods"))) Then
            Throw New IOException("请先关闭游戏并等待其他资源更新完成。")
        End If
    End Sub

    Friend Function ConvertInstance(Instance As McInstance, Name As String, Version As String,
                                    Author As String, Summary As String, UpdateUrl As String,
                                    Token As CancellationToken) As ModpackInfo
        If Instance Is Nothing Then Throw New ArgumentNullException(NameOf(Instance))
        If Not PathUtils.IsSame(Instance.PathIndie, Instance.PathVersion) Then
            Throw New IOException("请先开启版本隔离，再将当前版本转换为整合包。")
        End If
        If McInstanceLock.IsLocked(Instance) OrElse IsManaging(Instance.PathVersion) OrElse ModpackStore.InUse(Instance.PathVersion) Then
            Throw New IOException("实例正在使用或需要恢复。")
        End If
        CheckIdle(Instance, PackDirectory.Resolve(Instance.PathVersion))
        Dim Loaded = If(Instance.IsLoaded, Instance, New McInstance(Instance.PathVersion).PrepareManagement(Token))
        Dim Game = Loaded.Version.VanillaName
        If String.IsNullOrWhiteSpace(Game) OrElse Game = "Unknown" Then
            Throw New IOException("无法识别实例的 Minecraft 版本。")
        End If
        Dim LoaderName = ""
        Dim LoaderVer = ""
        For Each Pair In Loaded.Version.ModLoaderVersions
            Dim Key = Pair.Key.ToString()
            If Key = "NeoForge" OrElse Key = "Forge" OrElse Key = "Fabric" Then
                LoaderName = Key
                LoaderVer = Pair.Value
                Exit For
            End If
        Next
        Return ModpackInfo.CreateFromInstance(Instance.PathVersion, Name, Version, Game, LoaderName, LoaderVer, Author, Summary, UpdateUrl, Token)
    End Function

    Friend Sub SaveConfig(Instance As McInstance, Info As ModpackInfo, Name As String, Version As String,
                          Author As String, Summary As String, UpdateUrl As String)
        If Instance Is Nothing OrElse Info Is Nothing Then Throw New ArgumentNullException(NameOf(Instance))
        If McInstanceLock.IsLocked(Instance) OrElse IsManaging(Instance.PathVersion) OrElse ModpackStore.InUse(Instance.PathVersion) Then
            Throw New IOException("实例正在使用或需要恢复。")
        End If
        CheckIdle(Instance, PackDirectory.Resolve(Instance.PathVersion))
        Dim TrimmedName = If(Name, "").Trim()
        If TrimmedName.Length = 0 Then Throw New InvalidDataException("请输入整合包名称。")
        Dim TrimmedUrl = If(UpdateUrl, "").Trim()
        If TrimmedUrl.Length > 0 AndAlso Not ModpackArchive.ValidUrl(TrimmedUrl) Then
            Throw New InvalidDataException("请输入不含账号密码的 HTTP 或 HTTPS 更新地址。")
        End If
        Dim OldName = Info.Name, OldVersion = Info.Version, OldAuthor = Info.Author, OldSummary = Info.Summary, OldUrl = Info.CustomUpdateUrl
        Dim OldETag = Info.RemoteETag, OldLastModified = Info.RemoteLastModifiedUtc
        Dim NewUrl = If(TrimmedUrl.Length = 0, Nothing, TrimmedUrl)
        Info.Name = TrimmedName
        Info.Version = If(String.IsNullOrWhiteSpace(Version), "1.0.0", Version.Trim())
        Info.Author = If(Author, "").Trim()
        Info.Summary = If(Summary, "").Trim()
        Info.CustomUpdateUrl = NewUrl
        If Not String.Equals(OldUrl, NewUrl, StringComparison.OrdinalIgnoreCase) Then
            Info.RemoteETag = Nothing
            Info.RemoteLastModifiedUtc = Nothing
        End If
        Try
            Info.Save(Instance.PathVersion)
        Catch
            Info.Name = OldName
            Info.Version = OldVersion
            Info.Author = OldAuthor
            Info.Summary = OldSummary
            Info.CustomUpdateUrl = OldUrl
            Info.RemoteETag = OldETag
            Info.RemoteLastModifiedUtc = OldLastModified
            Throw
        End Try
    End Sub

    Friend Sub Unlink(Instance As McInstance)
        If Instance Is Nothing Then Throw New ArgumentNullException(NameOf(Instance))
        If McInstanceLock.IsLocked(Instance) OrElse IsManaging(Instance.PathVersion) OrElse ModpackStore.InUse(Instance.PathVersion) Then
            Throw New IOException("实例正在使用或需要恢复。")
        End If
        CheckIdle(Instance, PackDirectory.Resolve(Instance.PathVersion))
        ModpackInfo.Unlink(Instance.PathVersion)
    End Sub

    Friend Sub Start(Instance As McInstance, Archive As String, Optional Source As ModpackSource = Nothing,
                     Optional Release As ResourceVersion = Nothing, Optional Restore As Boolean = False,
                     Optional ExpectedArchiveHash As String = Nothing, Optional ExpectedVersion As String = Nothing,
                     Optional RemoteETag As String = Nothing, Optional RemoteLastModifiedUtc As Date? = Nothing)
        Try
            Submit(Instance, Archive, Source, Release, Restore, ExpectedArchiveHash:=ExpectedArchiveHash,
                   ExpectedVersion:=ExpectedVersion, RemoteETag:=RemoteETag, RemoteLastModifiedUtc:=RemoteLastModifiedUtc)
        Catch ex As Exception
            Logger.Error(ex, "无法启动整合包任务", LogBehavior.Alert)
        End Try
    End Sub

    'MCP 的变更与整合包更新共享实例锁、退出等待、占用检查和缓存刷新。
    Friend Function Submit(Instance As McInstance, Archive As String, Optional Source As ModpackSource = Nothing,
                    Optional Release As ResourceVersion = Nothing, Optional Restore As Boolean = False,
                    Optional InstanceWork As Action(Of Action, LoaderBase, CancellationToken) = Nothing,
                    Optional Caption As String = Nothing, Optional BeforeStart As Action = Nothing,
                    Optional Tracking As Mcp.McpTasks.Record = Nothing,
                    Optional ExpectedArchiveHash As String = Nothing, Optional ExpectedVersion As String = Nothing,
                    Optional RemoteETag As String = Nothing, Optional RemoteLastModifiedUtc As Date? = Nothing) As LoaderBase
        If Closing Then Throw New OperationCanceledException()
        Dim Root = PackDirectory.Resolve(Instance.PathVersion)
        Dim Folder = McFolderSelected
        If Root Is Nothing OrElse (InstanceWork Is Nothing AndAlso Not HasRecord(Instance)) Then Throw New IOException("请先关联已安装的整合包。")
        CheckIdle(Instance, Root)
        If IsManaging(Root) Then Throw New IOException("同一实例已有整合包任务。")
        If Not Restore AndAlso InstanceWork Is Nothing AndAlso RestrictMcDownload Then Throw New IOException("当前无法下载游戏组件。")
        Dim Name = If(Caption, If(Restore, "恢复整合包", "更新整合包"))
        Dim Gate As New Object()
        Dim Completed As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim Committed = False
        Dim Work As New LoaderTask(Of String, String)(Name & "文件",
        Sub(Stepper)
            SyncLock Gate
                If Stepper.IsCanceled Then Return
                Using Linked = CancellationTokenSource.CreateLinkedTokenSource(Stepper.CreateCancellationToken(),
                    If(Tracking Is Nothing, CancellationToken.None, Tracking.StopRequest.Token))
                    Dim Token = Linked.Token
                    Dim Check As Action = Sub()
                        Token.ThrowIfCancellationRequested()
                        RunInUiWait(Sub() CheckIdle(Instance, Root))
                        For Each Dll In DirectoryUtils.EnumerateFiles(GetNativesFolder(Instance, CreateIfMissing:=False), includeSubDirectories:=True, searchPattern:="*.dll")
                            If Not FileUtils.IsAvailable(Dll) Then Throw New IOException("游戏仍在运行，请关闭后重试。")
                        Next
                    End Sub
                    Check()
                    If InstanceWork IsNot Nothing Then
                        Instance.Config.Save()
                        InstanceWork(Check, Stepper, Token)
                    ElseIf Restore Then
                        Instance.Config.Save()
                        ModpackStore.Restore(Root)
                    Else
                        UpdatePack(Instance, Root, Archive, Source, Release, Check, Stepper, Token, Tracking,
                                   ExpectedArchiveHash, ExpectedVersion, RemoteETag, RemoteLastModifiedUtc)
                    End If
                    Committed = True
                    If Tracking IsNot Nothing Then Tracking.Committed = True
                End Using
            End SyncLock
        End Sub)
        Dim Loader As New LoaderCombo(Of String)(Name & "：" & Instance.Name, {DirectCast(Work, LoaderBase)})
        If Not Restore AndAlso InstanceWork Is Nothing Then
            Work.PackStatus = New ModpackProgress With {.Settled = Function() Completed.Task.IsCompleted, .Source = Source}
            Loader.PackStatus = Work.PackStatus
        End If
        Dim Worker As New RedoableWorker(Sub()
            Try
                Loader.WaitForExit(Instance.PathVersion)
            Catch ex As Exception
                If Not ex.IsCanceled Then
                    Loader.PackStatus?.LogFailure(ex)
                    Logger.Error(ex, Name & "失败", LogBehavior.Alert)
                End If
            Finally
                '加载器会先显示“已取消”，必须等待后台线程完成回滚再解锁实例。
                SyncLock Gate
                    If Committed Then
                        Instance.Config.DiscardCache()
                        WriteIni(Folder & "PCL.ini", "InstanceCache", "")
                        Dim Updated = New McInstance(Instance.PathVersion).Load()
                        RunInUiWait(Sub()
                            If PageInstanceLeft.Instance IsNot Nothing AndAlso PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, Instance.PathVersion) Then PageInstanceLeft.Instance = Updated
                            If McInstanceSelected IsNot Nothing AndAlso PathUtils.IsSame(McInstanceSelected.PathVersion, Instance.PathVersion) Then McInstanceSelected = Updated
                            Hint(Name & "成功！", HintType.Green)
                        End Sub)
                    End If
                End SyncLock
            End Try
        End Sub)
        BeforeStart?.Invoke()
        If Not McInstanceLock.TryAcquire(Worker, Instance.PathVersion) Then Throw New IOException("实例正被占用。")
        If Tracking IsNot Nothing Then
            Tracking.Cooperative = True
            Tracking.Settled = Function() Completed.Task.IsCompleted
        End If
        Jobs.TryAdd(Loader, (Root, Completed))
        AddHandler Worker.Stopped, Sub()
            Completed.TrySetResult(True)
            Jobs.TryRemove(Loader, Nothing)
            RunInUi(Sub()
                If Closing Then Return
                LoaderFolderRun(McInstanceListLoader, McFolderSelected, LoaderFolderRunType.ForceRun, MaxDepth:=1, ExtraPath:="versions\")
                If FrmInstanceModpack IsNot Nothing AndAlso FrmInstanceModpack.IsLoaded Then FrmInstanceModpack.Refresh()
            End Sub)
        End Sub
        Worker.Start()
        Loader.PackStatus?.Attach(Loader)
        LoaderTaskbarAdd(Loader)
        FrmMain.BtnExtraDownload.ShowRefresh()
        If Restore Then
            FrmMain?.ShowModificationProgress()
        ElseIf InstanceWork Is Nothing AndAlso Tracking Is Nothing AndAlso (Release IsNot Nothing OrElse ModpackArchive.ValidUrl(Archive)) Then
            Hint("正在下载整合包，可在任务管理页查看进度…")
            If FrmMain IsNot Nothing Then FrmMain.ShowModificationProgress()
        End If
        Return Loader
    End Function

    Friend Sub RunStep(Loader As LoaderBase, Token As CancellationToken, Optional Input As String = Nothing,
                       Optional Owner As LoaderBase = Nothing, Optional UntilProgress As Double = 0)
        Token.ThrowIfCancellationRequested()
        Try
            Owner?.PackStatus?.Watch(Loader)
            Loader.WaitForExit(Input, c:=Token, p:=If(Owner Is Nothing, Nothing, Owner.CreateSyncProgressProvider(Owner.Progress, UntilProgress)))
        Finally
            If Loader.State = LoadState.Loading Then Loader.Cancel()
        End Try
    End Sub

    Friend Function Volume(Bytes As Long) As String
        Return StringUtils.FormatByteSize(Bytes)
    End Function

    Friend Function Describe(Plan As ModpackPlan, InstanceName As String) As String
        Dim RelationLabel = ""
        Select Case Plan.VersionRelation
            Case ModpackVersionRelation.Upgrade
                RelationLabel = "（升级）"
            Case ModpackVersionRelation.Same
                RelationLabel = "（同版本重装/修复）"
            Case ModpackVersionRelation.Downgrade
                RelationLabel = "（降级 · 高风险）"
        End Select
        Dim Text = $"实例：{InstanceName}{vbCrLf}{Plan.Current.Name} {Plan.Current.DisplayVersion} → {Plan.Target.Name} {Plan.Target.DisplayVersion}{RelationLabel}{vbCrLf}" &
                   $"{Plan.Environment} → {Plan.Target.EnvironmentName}{vbCrLf}{Plan.Summary}{vbCrLf}{Plan.Breakdown}"
        Dim Size = If(Plan.Downloads.Any(Function(f) f.Size = 0), "大小未知", Volume(Plan.DownloadSize))
        Text &= $"{vbCrLf}下载资源 {Plan.Downloads.Count()} 项（{Size}），文件备份 {Volume(Plan.BackupSize)}"
        Dim Hosts = Plan.Downloads.SelectMany(Function(f) f.Urls).Select(Function(u) New Uri(u).Host).Distinct().Take(8).ToArray()
        If Hosts.Length > 0 Then Text &= vbCrLf & "下载来源：" & String.Join("、", Hosts)
        If Plan.Target.OriginHost IsNot Nothing Then Text &= vbCrLf & "整合包直链来源：" & Plan.Target.OriginHost
        If Plan.Target.Source Is Nothing Then Text &= vbCrLf & "本地文件无法确认所属项目，请核对包名。更新后仅保留本地记录，可重新关联平台。"
        Return Text
    End Function

    Private Sub UpdatePack(Instance As McInstance, Root As String, Archive As String, Source As ModpackSource,
                           Release As ResourceVersion, Check As Action, Work As LoaderBase, Token As CancellationToken,
                           Tracking As Mcp.McpTasks.Record, Optional ExpectedArchiveHash As String = Nothing,
                           Optional ExpectedVersion As String = Nothing, Optional RemoteETag As String = Nothing,
                           Optional RemoteLastModifiedUtc As Date? = Nothing)
        If ModpackStore.InUse(Root) Then Throw New IOException("实例正在使用或有未完成的更新，请先恢复。")
        Dim Temp = RequestTaskTempFolder()
        Dim status = Work.PackStatus
        status.Report("等待原包")
        Dim OriginalArchive = Archive
        Dim Host As String = Nothing
        If Release IsNot Nothing Then
            If Source Is Nothing Then Throw New InvalidDataException("整合包版本缺少平台来源。")
            Archive = Temp & If(Source.Platform = "Modrinth", "pack.mrpack", "pack.zip")
            RunStep(New LoaderDownload("下载整合包", {Release.ToNetFile(Archive, ResourceVersion.DownloadReason.Standalone,
                Release.GameVersions.FirstOrDefault(), Release.ModLoaders)}), Token, Owner:=Work, UntilProgress:=0.12)
        ElseIf ModpackArchive.ValidUrl(Archive) Then
            Dim NormalizedArchive = ModpackUpdateFeed.NormalizeUrl(Archive)
            Dim Ext = If(New Uri(NormalizedArchive).AbsolutePath.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase), ".mrpack", ".zip")
            Dim Dest = Temp & "pack" & Ext
            Dim DownloadUrls = ModpackUpdateFeed.BuildDownloadUrls(NormalizedArchive).ToList()
            Dim Checker = If(String.IsNullOrWhiteSpace(ExpectedArchiveHash), Nothing, New FileChecker With {.Hash = ExpectedArchiveHash})
            Dim DownloadFile As New NetFile(DownloadUrls, Dest, Checker:=Checker, SimulateBrowserHeaders:=True)
            Try
                RunStep(New LoaderDownload("下载整合包", {DownloadFile}), Token, Owner:=Work, UntilProgress:=0.12)
                Host = New Uri(NormalizedArchive).Host
            Catch ex As Exception When Not Token.IsCancellationRequested AndAlso ex.ToString().Contains("308")
                '兼容 .NET Framework 4.8 下 HttpClientHandler 不自动跟随 HTTP 308 Permanent Redirect 的问题
                FileUtils.Delete(Dest)
                Dim FallbackErr As Exception = Nothing
                For Each Candidate In DownloadUrls
                    Try
                        status.DirectTransfer(0, 0, False)
                        Host = ModpackArchive.Download(Candidate, Dest, Token,
                            Sub(p) Work.Progress = 0.02 + Math.Max(0.0, Math.Min(1.0, p)) * 0.1,
                            Sub(done, total) status.DirectTransfer(done, total, False))
                        Dim bytes = New FileInfo(Dest).Length
                        status.DirectTransfer(bytes, bytes, True)
                        FallbackErr = Nothing
                        Exit For
                    Catch inner As Exception When Not Token.IsCancellationRequested
                        FallbackErr = inner
                    End Try
                Next
                If FallbackErr IsNot Nothing Then Throw FallbackErr
            End Try
            Archive = Dest
            Try
                If Not ModpackArchive.IsZipFile(Archive) Then
                    Throw New InvalidDataException("下载的内容不是有效的 ZIP 或 MRPACK 整合包文件，请检查更新地址是否有效。")
                End If
                If Not String.IsNullOrWhiteSpace(ExpectedArchiveHash) AndAlso Not ModpackArchive.VerifyHash(Archive, ExpectedArchiveHash) Then
                    Throw New IOException("下载的整合包校验失败，哈希与更新清单不匹配。")
                End If
            Catch
                FileUtils.Delete(Archive)
                Throw
            End Try
        End If
        Work.Progress = 0.12
        status.Report("解析整合包")
        Dim Target = ModpackArchive.Read(Archive, AddressOf ResolvePackFiles, Source, Token)
        If Not String.IsNullOrWhiteSpace(RemoteETag) Then Target.RemoteETag = RemoteETag
        If RemoteLastModifiedUtc.HasValue Then Target.RemoteLastModifiedUtc = RemoteLastModifiedUtc
        If Tracking IsNot Nothing Then
            Tracking.Stage = "preview"
            For Each Item In Target.Files.Where(Function(f) f.Entry Is Nothing)
                Item.Urls = Item.Urls.Where(AddressOf Mcp.McpActions.AllowedUrl).ToArray()
            Next
        End If
        Target.OriginHost = Host
        Dim Version = New McInstance(Instance.PathVersion).PrepareManagement(Token).Version
        Dim Loaders = Version.ModLoaderVersions.Select(Function(p) $"{p.Key} {p.Value}").ToList()
        Dim EnvironmentName = Version.VanillaName & " · " & If(Loaders.Count = 0, "原版", String.Join("、", Loaders))
        Dim preview As Func(Of ModpackPlan, CancellationToken, ModpackPlan) = Function(previous, reviewToken)
            Dim proposed = ModpackPlan.Review(Root, Target, EnvironmentName, reviewToken, ExpectedVersion, previous)
            If Tracking IsNot Nothing AndAlso proposed.Downloads.Any(Function(item) item.Urls.Length = 0) Then
                Throw New McpToolException("需要下载的整合包资源缺少受支持的平台地址。", "UNSUPPORTED_SOURCE")
            End If
            Return proposed
        End Function
        Dim Plan = preview(Nothing, Token)
        If Plan.RuntimeChanged AndAlso Not PathUtils.IsSame(Instance.GetJsonPath(), Path.Combine(Root, Instance.Name & ".json")) Then
            Throw New IOException("此实例的版本文件名与目录不同，请先在概览中修正文件名。")
        End If
        Dim request As New MyMsgPack.Request With {.InstanceName = Instance.Name, .Recalculate = preview, .Token = Token}
        Dim Downloads As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
        Do
            Token.ThrowIfCancellationRequested()
            If Not Plan.IsNoOpSameVersion OrElse Plan.Choices.Count > 0 Then
                status.Report("等待确认")
                request.Plan = Plan
                If Tracking IsNot Nothing Then Tracking.Stage = "confirm"
                MyMsgPack.Choose(request)
                Token.ThrowIfCancellationRequested()
                Plan = request.Plan
            End If
            If Plan.IsNoOpSameVersion Then
                RunInUi(Sub() Hint($"当前已是 {Target.Name} {Target.DisplayVersion}，无需更新。", HintType.Green))
                Throw New OperationCanceledException()
            End If
            If Not request.Revised Then
                If Tracking IsNot Nothing OrElse (Release Is Nothing AndAlso Not ModpackArchive.ValidUrl(OriginalArchive)) Then
                    RunInUiWait(Sub() FrmMain.ShowModificationProgress())
                End If
                Instance.Config.Save()
            End If
            Plan.CheckSpace()
            Check()
            Work.Progress = 0.3
            If Tracking IsNot Nothing Then Tracking.Stage = "download"
            Dim Files As New List(Of NetFile)
            For Each Item In Plan.Downloads
                If Downloads.ContainsKey(Item.Path) Then Continue For
                Dim Dest = Temp & Guid.NewGuid().ToString("N") & ".part"
                Dim Urls = Item.Urls.SelectMany(Function(u) ResourceVersion.ParseCurseForgeDownloadUrls(u)).ToList()
                Urls.AddRange(Urls.Select(Function(u) DlSourceModGet(u)).ToList())
                Files.Add(New NetFile(Urls.Distinct().ToList(), Dest, New FileChecker With {.Hash = Item.Hash}, True))
                Downloads.Add(Item.Path, Dest)
            Next
            If Files.Count = 0 Then Exit Do
            status.Report("等待资源下载")
            RunStep(New LoaderDownload("下载变更资源", Files), Token, Owner:=Work, UntilProgress:=0.55)
            status.Report("核对 Mod 身份")
            If Not Plan.IdentifyDownloads(Downloads, Token, Target) Then Exit Do
            Dim before = Plan
            Plan = preview(before, Token)
            If Not Plan.RequiresConfirmationAfter(before) Then Exit Do
            request = New MyMsgPack.Request With {.InstanceName = Instance.Name, .Recalculate = preview, .Token = Token,
                .Revised = True, .BackupFolder = request.BackupFolder}
        Loop
        Work.Progress = 0.55
        Dim Runtime As String = Nothing
        If Plan.RuntimeChanged Then
            If Tracking IsNot Nothing Then Tracking.Stage = "install"
            Dim Components As New Dictionary(Of ModLoaders, String)
            If Target.Loader <> "" Then Components.Add(CType([Enum].Parse(GetType(ModLoaders), Target.Loader), ModLoaders), Target.LoaderVersion)
            Runtime = RequestTaskTempFolder() & Instance.Name & "\"
            Dim Build = McInstallLoadersGet(New McInstallRequest With {
                .NewInstanceName = Instance.Name, .InstanceFolder = Runtime, .IsIntermediateOutput = True,
                .Components = New McComponents(Target.Game, Components)})
            status.Report("准备游戏和加载器")
            RunStep(New LoaderCombo(Of String)("准备游戏和加载器", Build), Token, Runtime, Work, 0.8)
            CheckJavaPreference(Instance, New McInstance(Runtime).PrepareManagement(Token), Token)
        End If
        Work.Progress = 0.8
        If Tracking IsNot Nothing Then Tracking.Stage = "apply"
        status.Report("核验整合包")
        Dim Backup As String
        Do
            Try
                If request.BackupFolder <> "" AndAlso IsTemporaryBackupFolder(request.BackupFolder) Then
                    Throw New WorldBackupException(New IOException("备份位置属于启动器临时目录。"))
                End If
                Backup = ModpackStore.Apply(Plan, Downloads, Runtime, Check, Token, request.BackupFolder,
                    Sub(stage, done, total)
                        If stage = "提交更新记录" Then status.BeginCommit(Token)
                        status.Report(stage, done, total)
                        If total <= 0 Then Return
                        Dim start = If(stage = "暂存并校验资源", 0.8, If(stage = "备份存档", 0.85, If(stage = "准备回滚文件", 0.9, 0.95)))
                        Work.Progress = Math.Max(Work.Progress, Math.Min(0.999, start + 0.05 * done / total))
                    End Sub)
                Exit Do
            Catch ex As WorldBackupException
                Token.ThrowIfCancellationRequested()
                status.Report("等待备份选择")
                Logger.Info("存档备份失败：" & ex.InnerException.GetType().Name)
                request = New MyMsgPack.Request With {.Plan = Plan, .RetryBackup = True, .Token = Token,
                    .InstanceName = Instance.Name, .BackupFolder = request.BackupFolder}
                MyMsgPack.Choose(request)
            End Try
        Loop
        If Tracking IsNot Nothing Then
            Tracking.Committed = True
            Tracking.Stage = "complete"
            'Apply 返回已提交的 backup-<ID> 目录，无需再次打开更新日志。
            Tracking.Report = JObject.FromObject(New With {.source = If(Source Is Nothing, "local", "platform"),
                .platformLinked = Target.Source IsNot Nothing, .format = Target.Format, .runtimeChanged = Plan.RuntimeChanged,
                .highRisk = Plan.HighRisk, .items = Plan.Rows.Count, .backupId = Path.GetFileName(Backup).Substring("backup-".Length)})
        End If
        Logger.Info("已更新整合包，回滚编号 " & Path.GetFileName(Backup))
    End Sub

    Friend Sub CheckJavaPreference(Instance As McInstance, Built As McInstance, Token As CancellationToken)
        Dim Required = GetJavaRequirement(Built).Range
        Dim Compatible = True
        Select Case Settings.Get(Of Integer)("VersionArgumentJavaV2", Instance)
            Case 1
                Compatible = Not Required.Intersect(GetJavaRequirement(Instance).Range).IsEmpty
            Case 2
                Dim Chosen = JavaUtils.SearchFoldersAsync(True, {Instance.PathVersion}, Token, Nothing).Run().FirstOrDefault()
                Compatible = Chosen?.Version IsNot Nothing AndAlso Required.Contains(Chosen.Version)
            Case 3
                Dim Chosen = Instance.Config.Read(Of Java)("InstanceForcedJava", Nothing, False)
                Compatible = Chosen?.Version IsNot Nothing AndAlso Required.Contains(Chosen.Version)
        End Select
        If Not Compatible Then Throw New IOException($"当前实例指定的 Java 不满足新版要求 {Required}。请先在实例设置中调整 Java，再重新更新。")
    End Sub
End Module
