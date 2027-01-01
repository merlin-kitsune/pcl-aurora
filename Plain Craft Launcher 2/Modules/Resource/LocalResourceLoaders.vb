Public Module LocalResourceLoaders

    '管理页与关系页使用相同的目录范围、禁用后缀和重复文件规则。
    Friend Function DiscoverLocalMods(Folder As String, Instance As McInstance, Canceled As Func(Of Boolean)) As List(Of LocalResourceFile)
        '获取 Mod 文件夹下的可用文件列表
        Dim ModFileList As New List(Of String)
        If DirectoryUtils.Exists(Folder) Then
            For Each File In DirectoryUtils.EnumerateFiles(Folder, True)
                If Canceled() Then Return Nothing
                If Not PathUtils.IsSame(PathUtils.RemoveLastPart(File), Folder) Then
                    '仅当 Forge 1.13- 且文件夹名与版本号相同时，才加载该子文件夹下的 Mod
                    If Not (Instance IsNot Nothing AndAlso Instance.Version.ModLoaders.HasFlagF(ModLoaders.Forge) AndAlso
                            Instance.Version.Vanilla.Major < 13 AndAlso
                            PathUtils.GetLastPart(PathUtils.RemoveLastPart(File)) = $"1.{Instance.Version.Vanilla.Major}.{Instance.Version.Vanilla.Build}") Then
                        Continue For
                    End If
                End If
                Static IsModFile As Func(Of String, Boolean) =
                Function(FullName As String)
                    If FullName Is Nothing Then Return False
                    If {"disabled", "old"}.Contains(PathUtils.GetExtension(FullName)) Then FullName = PathUtils.GetFileNameWithoutExtension(FullName)
                    Return {"jar", "zip", "litemod"}.Contains(PathUtils.GetExtension(FullName))
                End Function
                If IsModFile(File) Then ModFileList.Add(File)
            Next
        End If

        '加载 Mod 列表
        Dim ByName As New Dictionary(Of String, LocalResourceFile)(StringComparer.Ordinal)
        For Each ModFile In ModFileList
            If Canceled() Then Return Nothing
            Dim ModEntry As New LocalResourceFile(ModFile)
            Dim DumpMod As LocalResourceFile = Nothing '存在两个文件，名称相同，但一个启用一个禁用
            If ByName.TryGetValue(ModEntry.EnabledName, DumpMod) Then
                Dim DisabledMod As LocalResourceFile = If(DumpMod.IsEnabled, ModEntry, DumpMod)
                Logger.Warn($"重复的 Mod 文件：{DumpMod.File.Name} 与 {ModEntry.File.Name}，已忽略 {DisabledMod.File.Name}")
                If DisabledMod Is ModEntry Then Continue For
            End If
            ByName(ModEntry.EnabledName) = ModEntry
        Next
        Return ByName.Values.OrderBy(Function(m) m.File.Name).ToList()
    End Function

    '加载 Mod 列表
    Public LocalResourceLoader As New LoaderTask(Of String, List(Of LocalResourceFile))("LocalResourceLoader", Sub(l) LocalResourceFileLoad(l, Nothing))
    Public Sub LocalResourceFileLoad(Loader As LoaderTask(Of String, List(Of LocalResourceFile)), ExplicitTarget As McVersion)
        Dim Folder = Loader.Input
        Dim Instance As McInstance = Nothing
        Dim Worker = Thread.CurrentThread
        Dim Scan As IDisposable = Nothing
        Try
            If Loader Is LocalResourceLoader Then
                RunInUiWait(
                Sub()
                    If Loader.IsCanceledWithThread(Worker) Then Return
                    '清空上一次输出，避免本次扫描被丢弃后仍把旧列表当作新结果。
                    Loader.Output = Nothing
                    Instance = FrmInstanceMod?.RequestedInstance
                    If Instance Is Nothing Then Return
                    FrmInstanceMod.Load.ShowProgress = False
                    FrmInstanceMod.Load.Text = "正在加载 Mod 列表"
                End Sub)
                If Instance Is Nothing OrElse Loader.IsCanceled Then Return
            End If

            '等待 Mod 更新完成
            If PageInstanceResources.UpdatingInstanceModFolders.ContainsKey(Folder) Then
                Logger.Info($"等待 Mod 更新完成后才能继续加载 Mod 列表：{Folder}")
                Dim Waiting = UiDiagnostics.Track("等待 Mod 下载及替换")
                Try
                    If Loader Is LocalResourceLoader Then RunInUiWait(Sub() If Not Loader.IsCanceledWithThread(Worker) AndAlso FrmInstanceMod IsNot Nothing Then FrmInstanceMod.Load.Text = "正在更新 Mod")
                    Do Until Not PageInstanceResources.UpdatingInstanceModFolders.ContainsKey(Folder)
                        If Loader.IsCanceled Then Return
                        Thread.Sleep(100)
                    Loop
                Finally
                    Waiting.Dispose()
                    If Loader Is LocalResourceLoader Then RunInUiWait(Sub() If Not Loader.IsCanceledWithThread(Worker) AndAlso FrmInstanceMod IsNot Nothing Then FrmInstanceMod.Load.Text = "正在加载 Mod 列表")
                End Try
                If Loader.IsCanceled Then Return
                If Loader Is LocalResourceLoader Then LoaderFolderRun(Loader, Folder, LoaderFolderRunType.UpdateOnly)
            End If

            Scan = UiDiagnostics.Track("扫描本地 Mod 和读取缓存")
            Dim Target = If(ExplicitTarget, Instance.Version)
            Dim ModList As List(Of LocalResourceFile)
            If Instance IsNot Nothing Then
                ModList = DiscoverLocalMods(Folder, Instance, Function() Loader.IsCanceled)
            Else
                Dim ByName As New Dictionary(Of String, LocalResourceFile)
                If DirectoryUtils.Exists(Folder) Then
                    For Each File In DirectoryUtils.EnumerateFiles(Folder, True)
                        If Loader.IsCanceled Then Return
                        Dim ParentFolder = PathUtils.RemoveLastPart(File)
                        If Not PathUtils.IsSame(ParentFolder, Folder) Then
                            If Not (Target.ModLoaders.HasFlagF(ModLoaders.Forge) AndAlso Target.Vanilla.Major < 13 AndAlso
                                    PathUtils.GetLastPart(ParentFolder) = $"1.{Target.Vanilla.Major}.{Target.Vanilla.Build}") Then
                                Continue For
                            End If
                        End If
                        Dim Entry As New LocalResourceFile(File)
                        Dim Name = Entry.EnabledName
                        If Not {"jar", "zip", "litemod"}.Contains(PathUtils.GetExtension(Name)) Then Continue For
                        Dim Existing = ByName.GetOrDefault(Name)
                        If Existing IsNot Nothing Then
                            If Existing.IsEnabled Then Continue For
                        End If
                        ByName(Name) = Entry
                    Next
                End If
                ModList = ByName.Values.OrderBy(Function(m) m.File.Name).ToList
            End If
            If ModList Is Nothing Then Return

            Dim CachePath As String = PathTemp & "Cache\LocalMod.json"
            Dim Cache As JObject
            SyncLock CacheLock
                Cache = ReadModCache(CachePath)
            End SyncLock

            Logger.Info($"共发现 {ModList.Count} 个 Mod")

            '回设
            If Loader.IsCanceled Then Return
            If Loader Is LocalResourceLoader Then
                RunInUiWait(
                Sub()
                    If Loader.IsCanceledWithThread(Worker) OrElse Instance IsNot PageInstanceLeft.Instance Then Return
                    Loader.Output = ModList
                    LocalResourceOnlineLoader.Start((ModList, Cache, Target), IsForceRestart:=True)
                End Sub)
            Else
                Loader.Output = ModList
                Dim Online As New LoaderTask(Of (ModList As List(Of LocalResourceFile), Cache As JObject, Target As McVersion), Integer)("社区资源 Mod 识别", AddressOf LocalResourceOnlineLoad)
                Online.WaitForExit((ModList, Cache, Target))
            End If
        Catch ex As Exception
            If Loader.IsCanceled Then Return
            Logger.Warn(ex, "Mod 列表加载失败")
            Throw
        Finally
            Scan?.Dispose()
        End Try
    End Sub

    Private ReadOnly CacheLock As New Object
    Private Function ReadModCache(Path As String) As JObject
        Try
            Dim Content = FileUtils.TryReadAsString(Path)
            If Not String.IsNullOrWhiteSpace(Content) Then
                Dim Cache As JObject = Content.DeserializeJson()
                If Cache.Value(Of Integer)("version") = Versions.LocalModCacheVersion Then Return Cache
                Logger.Warn("本地 Mod 信息缓存版本已过期，将弃用这些缓存信息")
            End If
        Catch ex As Exception
            Logger.Warn(ex, "读取本地 Mod 信息缓存失败，已重置")
        End Try
        Return New JObject From {{"version", Versions.LocalModCacheVersion}}
    End Function

    Private Function GetModrinthVersions(Mods As List(Of LocalResourceFile)) As JObject
        Dim Hashes = Mods.Select(Function(m) m.ModrinthHash)
        Return DlModRequest("https://api.modrinth.com/v2/version_files", HttpMethod.Post,
            $"{{""hashes"": [""{Hashes.Join(""",""")}""], ""algorithm"": ""sha1""}}", "application/json")
    End Function
    Private Function MatchModrinthFile(Entry As LocalResourceFile, Data As JToken) As ResourceVersion
        If Data Is Nothing Then Return Nothing
        Dim File = ResourceVersion.FromPlatformJson(Data, ResourceTypes.Mod)
        If File.Hash <> Entry.ModrinthHash Then Return Nothing
        Entry.ModrinthId = Data("project_id").ToString
        Entry.RequiredVersions = File.Required.Where(Function(d) d.Value <> "").ToDictionary(Function(d) d.Key, Function(d) d.Value)
        Return File
    End Function
    Private Function GetCurseForgeMatches(Hashes As IEnumerable(Of UInteger)) As JContainer
        Return DlModRequest("https://api.curseforge.com/v1/fingerprints/432", HttpMethod.Post,
            $"{{""fingerprints"": [{Hashes.Join(",")}]}}", "application/json")("data")("exactMatches")
    End Function

    '同一批下载来自同一平台，只需向另一站查询项目 ID 和指定的前置版本
    Friend Sub LoadOtherPlatform(Mods As List(Of LocalResourceFile))
        If Not Mods.Any Then Return
        If Mods(0).Project.Platform = ResourcePlatforms.CurseForge Then
            Dim Versions = GetModrinthVersions(Mods)
            For Each Entry In Mods
                MatchModrinthFile(Entry, Versions(Entry.ModrinthHash))
            Next
        Else
            For Each Project In GetCurseForgeMatches(Mods.Select(Function(m) m.CurseForgeHash))
                Dim Hash As UInteger = Project("file")("fileFingerprint")
                For Each Entry In Mods
                    If Entry.CurseForgeHash = Hash Then Entry.CurseForgeId = Project("id")
                Next
            Next
        End If
    End Sub

    '联网加载 Mod 详情
    Public LocalResourceOnlineLoader As New LoaderTask(Of (ModList As List(Of LocalResourceFile), Cache As JObject, Target As McVersion), Integer)("LocalResourceOnlineLoader", AddressOf LocalResourceOnlineLoad)
    Private Sub LocalResourceOnlineLoad(Loader As LoaderTask(Of (ModList As List(Of LocalResourceFile), Cache As JObject, Target As McVersion), Integer))
        Dim Input = Loader.Input
        Dim CurrentTaskThread = Thread.CurrentThread
        Dim Mods As New List(Of LocalResourceFile)
        Dim Cache As JObject = Input.Cache
        Dim CachePath As String = PathTemp & "Cache\LocalMod.json"
        Dim ModLoaders = Input.Target.ModLoaders
        If Input.ModList.Count > 0 Then PCLCS.WikiEntry.PrepareLookup()
        If Loader.IsCanceled Then Return
        '读取缓存，获取需要更新的 Mod 列表
        Using UiDiagnostics.Track("Modrinth 本地指纹", Input.ModList.Count)
            Dim ShaChanges As New Dictionary(Of String, String)
            Try
                For Each ModEntry As LocalResourceFile In Input.ModList.ToArray()
                    If Loader.IsCanceled Then Return
                    If ModEntry.File.Length > Integer.MaxValue Then '#8976
                        Logger.Info($"文件过大，跳过联网获取 Mod 信息：{ModEntry.File.Name}")
                        Continue For
                    End If
                    Dim CacheKey = ModEntry.GetModrinthHash(ShaChanges) & Input.Target.VanillaName & ModLoaders
                    If Cache.ContainsKey(CacheKey) Then
                        Dim Cached = Cache(CacheKey)
                        ModEntry.FromJson(Cached)
                        '如果缓存中的信息在 6 小时以内更新过，且包含 RequiredVersions 字段，则无需重新获取
                        If ModEntry.OnlineDataLoaded AndAlso Cached("RequiredVersions") IsNot Nothing AndAlso Date.Now - Cached("Project")("CacheTime").ToObject(Of Date) < New TimeSpan(6, 0, 0) Then Continue For
                    End If
                    Mods.Add(ModEntry)
                Next
            Finally
                LocalResourceFile.FlushHashes(ShaChanges)
            End Try
        End Using
        Logger.Info($"有 {Mods.Where(Function(m) m.Project Is Nothing).Count} 个 Mod 需要联网获取信息，{Mods.Where(Function(m) m.Project IsNot Nothing).Count} 个 Mod 需要更新信息")
        If Not Mods.Any Then Return
        If Loader Is LocalResourceOnlineLoader AndAlso Mods.Count < Input.ModList.Count Then
            RunInUi(
            Sub()
                If Not Loader.IsCanceledWithThread(CurrentTaskThread) Then FrmInstanceMod?.MetadataChanged(Input.ModList, Completed:=False)
            End Sub)
        End If
        '获取作为检查目标的版本
        '此处不应向下扩展检查的 MC 小版本，例如 Mod 在更新 1.16.5 后，对早期的 1.16.2 版本发布了修补补丁，这会导致 PCL 将 1.16.5 版本的 Mod 降级到 1.16.2
        Dim TargetMcVersion As McVersion = Input.Target
        Dim VanillaVersion = TargetMcVersion.VanillaName
        '开始网络获取
        Logger.Info($"正在检查 Mod 信息的版本：{VanillaVersion}，加载器 {ModLoaders}")
        Dim ModrinthFailed As Boolean = False
        Dim CurseForgeFailed As Boolean = False
        '两个工作线程各自写入独立字典，待 Join 完成后统一归并，防止多线程竞态与先写后改导致的倒挂更新
        Dim MrProjects As New Dictionary(Of LocalResourceFile, ResourceProject)
        Dim MrVersions As New Dictionary(Of LocalResourceFile, ResourceVersion)
        Dim MrUpdates As New Dictionary(Of LocalResourceFile, (File As ResourceVersion, Changelog As String))
        Dim CfProjects As New Dictionary(Of LocalResourceFile, ResourceProject)
        Dim CfVersions As New Dictionary(Of LocalResourceFile, ResourceVersion)
        Dim CfUpdates As New Dictionary(Of LocalResourceFile, (File As ResourceVersion, Changelog As String))
        '从 Modrinth 获取信息
        Dim ModrinthWorker = RunInNewThread(
        Sub()
            Try
                '步骤 1：获取 Hash 与对应的工程 ID
                Dim ModrinthVersion = GetModrinthVersions(Mods)
                Logger.Info($"从 Modrinth 获取到 {ModrinthVersion.Count} 个本地 Mod 的对应信息")
                '步骤 2：尝试读取工程信息缓存，构建其他 Mod 的对应关系
                If ModrinthVersion.Count = 0 Then Return
                Dim ModrinthMapping As New Dictionary(Of String, List(Of LocalResourceFile))
                Dim ModrinthLoaders As New Dictionary(Of LocalResourceFile, List(Of String))
                For Each Entry In Mods
                    If Not ModrinthVersion.ContainsKey(Entry.ModrinthHash) Then Continue For
                    Dim VersionJson = ModrinthVersion(Entry.ModrinthHash)
                    Dim File = MatchModrinthFile(Entry, VersionJson)
                    If File Is Nothing Then Continue For
                    Dim ProjectId = Entry.ModrinthId
                    If ResourceProject.Cache.ContainsKey(ProjectId) Then MrProjects(Entry) = ResourceProject.Cache(ProjectId) '读取已加载的缓存，加快结果出现速度
                    If Not ModrinthMapping.ContainsKey(ProjectId) Then ModrinthMapping(ProjectId) = New List(Of LocalResourceFile)
                    ModrinthMapping(ProjectId).Add(Entry)
                    ModrinthLoaders(Entry) = VersionJson("loaders").
                        Select(Function(l) l.ToString.Lower).Distinct.OrderBy(Function(l) l).ToList
                    MrVersions(Entry) = File
                Next
                If Loader.IsCanceledWithThread(CurrentTaskThread) Then Return
                Logger.Info($"需要从 Modrinth 获取 {ModrinthMapping.Count} 个本地 Mod 的工程信息")
                '步骤 3：获取工程信息
                If Not ModrinthMapping.Any() Then Return
                Dim ModrinthProject As JArray = DlModRequest(
                    $"https://api.modrinth.com/v2/projects?ids=[""{ModrinthMapping.Keys.Join(""",""")}""]")
                For Each ProjectJson In ModrinthProject
                    Dim Project As New ResourceProject(ProjectJson)
                    For Each Entry In ModrinthMapping(Project.Id)
                        MrProjects(Entry) = Project
                    Next
                Next
                Logger.Info($"已从 Modrinth 获取本地 Mod 信息，继续获取更新信息")
                '步骤 4：获取更新信息
                Dim UpdateData As String = ModrinthMapping.Values.SelectMany(Function(files) files).
                    Select(Function(m) $"{{""hash"": ""{m.ModrinthHash}"", ""loaders"": [""{ModrinthLoaders(m).Join(""",""")}""], ""game_versions"": [""{VanillaVersion}""]}}").
                    Join(",")
                Dim ModrinthUpdate As JObject = DlModRequest("https://api.modrinth.com/v2/version_files/update_individual", HttpMethod.Post,
                    $"{{""algorithm"": ""sha1"", ""hashes"": [{UpdateData}]}}", "application/json")
                For Each Entry In Mods
                    Dim CurrentFile As ResourceVersion = Nothing
                    If Not ModrinthUpdate.ContainsKey(Entry.ModrinthHash) OrElse Not MrVersions.TryGetValue(Entry, CurrentFile) Then Continue For
                    Dim UpdateJson = ModrinthUpdate(Entry.ModrinthHash)
                    Dim UpdateFile = ResourceVersion.FromPlatformJson(UpdateJson, ResourceTypes.Mod)
                    If Not UpdateFile.DownloadAvailable Then Continue For
                    Dim UpdateLoaders = UpdateJson("loaders").Select(Function(l) l.ToString.Lower).Distinct.Ordered.ToList
                    If Not UpdateLoaders.SequenceEqual(ModrinthLoaders(Entry)) Then Continue For
                    Logger.Trace(Function() $"本地文件 {CurrentFile.FileName} 在 Modrinth 上的最新版为 {UpdateFile.FileName}")
                    If Not ResourceVersionComparer.IsNewerUpdate(
                        CurrentFile.Hash, CurrentFile.ReleaseDate, CurrentFile.Version, CurrentFile.FileName, CurrentFile.Display,
                        UpdateFile.Hash, UpdateFile.ReleaseDate, UpdateFile.Version, UpdateFile.FileName, UpdateFile.Display,
                        VanillaVersion, requireNewerDate:=True) Then Continue For
                    MrUpdates(Entry) = (UpdateFile, $"https://modrinth.com/mod/{ModrinthUpdate(Entry.ModrinthHash)("project_id")}/changelog?g={VanillaVersion}")
                Next
                Logger.Info($"从 Modrinth 获取本地 Mod 信息结束")
            Catch ex As Exception
                Logger.Warn(ex, "从 Modrinth 获取本地 Mod 信息失败")
                ModrinthFailed = True
            End Try
        End Sub, "Mod List Detail Loader Modrinth")
        '从 CurseForge 获取信息
        Dim CurseForgeWorker = RunInNewThread(
        Sub()
            Try
                '步骤 1：获取 Hash 与对应的工程 ID
                Dim Hashes As New List(Of UInteger)
                Using UiDiagnostics.Track("CurseForge 本地指纹", Input.ModList.Count)
                    Dim FingerprintChanges As New Dictionary(Of String, String)
                    Try
                        For Each Entry In Mods
                            Hashes.Add(Entry.GetCurseForgeHash(FingerprintChanges))
                            If Loader.IsCanceledWithThread(CurrentTaskThread) Then Return
                        Next
                    Finally
                        LocalResourceFile.FlushHashes(FingerprintChanges)
                    End Try
                End Using
                Dim CurseForgeRaw = GetCurseForgeMatches(Hashes)
                Logger.Info($"从 CurseForge 获取到 {CurseForgeRaw.Count} 个本地 Mod 的对应信息")
                If Not CurseForgeRaw.Any() Then Return

                '步骤 2：尝试读取工程信息缓存，构建其他 Mod 的对应关系
                Dim ProjectIdToLocalFiles As New Dictionary(Of Integer, List(Of LocalResourceFile))
                Dim CurseForgeLoaders As New Dictionary(Of LocalResourceFile, ModLoaders)
                For Each Project In CurseForgeRaw
                    Dim ProjectId = Project("id").ToString
                    Dim Hash As UInteger = Project("file")("fileFingerprint")
                    For Each Entry In Mods
                        If Entry.CurseForgeHash <> Hash Then Continue For
                        Entry.CurseForgeId = ProjectId
                        If ResourceProject.Cache.ContainsKey(ProjectId) Then CfProjects(Entry) = ResourceProject.Cache(ProjectId) '读取已加载的缓存，加快结果出现速度
                        ProjectIdToLocalFiles.AddIntoValueCollection(ProjectId, Entry)
                        '记录对应的 ProjectVersion
                        Dim File = ResourceVersion.FromPlatformJson(Project("file"), ResourceTypes.Mod)
                        CurseForgeLoaders(Entry) = File.ModLoaders
                        CfVersions(Entry) = File
                    Next
                Next
                If Loader.IsCanceledWithThread(CurrentTaskThread) Then Return
                Logger.Info($"需要从 CurseForge 获取 {ProjectIdToLocalFiles.Count} 个本地 Mod 的工程信息")
                If Not ProjectIdToLocalFiles.Any() Then Return

                '步骤 3：获取工程信息
                Dim CurseForgeProject = DlModRequest("https://api.curseforge.com/v1/mods", HttpMethod.Post,
                    $"{{""modIds"": [{ProjectIdToLocalFiles.Keys.Join(",")}]}}", "application/json")("data")
                Dim UpdateFileIds As New Dictionary(Of Integer, List(Of LocalResourceFile)) 'FileId -> 本地 Mod 文件列表
                Dim FileIdToProjectSlug As New Dictionary(Of Integer, String)
                For Each ProjectJson In CurseForgeProject
                    If ProjectJson("isAvailable") IsNot Nothing AndAlso Not ProjectJson("isAvailable").ToObject(Of Boolean) Then Continue For
                    '设置 Entry 中的工程信息
                    Dim Project As New ResourceProject(ProjectJson)
                    For Each LocalFile In ProjectIdToLocalFiles(Project.Id) '倒查防止 CurseForge 返回的内容有漏
                        CfProjects(LocalFile) = Project
                        '查找可能有版本更新的文件列表
                        Dim LatestFiles = ProjectJson("latestFilesIndexes").Where(
                        Function(Entry)
                            'Mod Loader 匹配
                            Dim EntryLoader As ModLoaders = If(Entry("modLoader") Is Nothing, ModLoaders.None,
                                Resource.FromCurseForgeModLoaderType(Entry("modLoader").ToObject(Of Integer)))
                            If CurseForgeLoaders(LocalFile) = ModLoaders.None Then
                                If EntryLoader <> ModLoaders.None Then Return False
                            ElseIf Not CurseForgeLoaders(LocalFile).HasFlagF(EntryLoader) Then
                                Return False
                            End If
                            'MC 版本匹配
                            Dim EntryVersion As String = Entry("gameVersion")
                            Return EntryVersion IsNot Nothing AndAlso EntryVersion = VanillaVersion
                        End Function)
                        For Each Entry In LatestFiles
                            Dim FileId = Entry("fileId").ToObject(Of Integer)
                            UpdateFileIds.AddIntoValueCollection(FileId, LocalFile)
                            FileIdToProjectSlug(FileId) = Project.Slug
                        Next
                    Next
                Next
                Logger.Info($"已从 CurseForge 获取本地 Mod 信息，需要获取 {UpdateFileIds.Count} 个用于检查更新的文件信息")
                If Not UpdateFileIds.Any() Then Return

                '步骤 4：获取更新文件信息
                Dim CurseForgeFiles = DlModRequest("https://api.curseforge.com/v1/mods/files", HttpMethod.Post,
                                    $"{{""fileIds"": [{UpdateFileIds.Keys.Join(",")}]}}", "application/json")("data")
                Dim UpdateFiles As New Dictionary(Of LocalResourceFile, ResourceVersion)
                For Each FileJson In CurseForgeFiles
                    Dim File = ResourceVersion.FromPlatformJson(FileJson, ResourceTypes.Mod)
                    If Not File.DownloadAvailable Then Continue For
                    For Each Entry As LocalResourceFile In UpdateFileIds(File.Id)
                        If File.ModLoaders <> CurseForgeLoaders(Entry) Then
                            Logger.Warn($"从 CurseForge 获取到的更新文件 {File.FileName} 加载器为 {File.ModLoaders}，与本地文件 {Entry.File.Name} 的加载器 {CurseForgeLoaders(Entry)} 不一致，已忽略", LogBehavior.None)
                            Continue For
                        End If
                        Dim CurrentFile As ResourceVersion = Nothing
                        If Not CfVersions.TryGetValue(Entry, CurrentFile) Then Continue For
                        If Not ResourceVersionComparer.IsNewerUpdate(
                            CurrentFile.Hash, CurrentFile.ReleaseDate, CurrentFile.Version, CurrentFile.FileName, CurrentFile.Display,
                            File.Hash, File.ReleaseDate, File.Version, File.FileName, File.Display,
                            VanillaVersion, requireNewerDate:=True) Then Continue For
                        Dim Existing As ResourceVersion = Nothing
                        If UpdateFiles.TryGetValue(Entry, Existing) AndAlso
                           ResourceVersionComparer.CompareCandidates(
                               Existing.ReleaseDate, Existing.Version, Existing.FileName, Existing.Display,
                               File.ReleaseDate, File.Version, File.FileName, File.Display,
                               VanillaVersion) >= 0 Then Continue For
                        UpdateFiles(Entry) = File
                    Next
                Next
                For Each Pair In UpdateFiles
                    Dim Entry As LocalResourceFile = Pair.Key
                    Dim UpdateFile As ResourceVersion = Pair.Value
                    Dim CurrentFile As ResourceVersion = Nothing
                    If Not CfVersions.TryGetValue(Entry, CurrentFile) Then Continue For
                    Logger.Trace(Function() $"本地文件 {CurrentFile.FileName} 在 CurseForge 上的最新版为 {UpdateFile.FileName}")
                    CfUpdates(Entry) = (UpdateFile, $"https://www.curseforge.com/minecraft/mc-mods/{FileIdToProjectSlug(UpdateFile.Id)}/files/{UpdateFile.Id}")
                Next

                Logger.Info($"从 CurseForge 获取 Mod 更新信息结束")
            Catch ex As Exception
                Logger.Warn(ex, "从 CurseForge 获取本地 Mod 信息失败")
                CurseForgeFailed = True
            End Try
        End Sub, "Mod List Detail Loader CurseForge")
        '等待线程结束
        Using UiDiagnostics.Track("等待双平台 Mod 信息", Mods.Count)
            ModrinthWorker.Join()
            CurseForgeWorker.Join()
        End Using
        If Loader.IsCanceled Then Return
        '统一归并双平台结果：优先 Modrinth 项目与版本信息，并使用语义版本号防降级/防乒乓
        Dim IsFailed As Boolean = ModrinthFailed OrElse CurseForgeFailed
        For Each Entry In Mods
            Dim MrProj As ResourceProject = Nothing, CfProj As ResourceProject = Nothing
            MrProjects.TryGetValue(Entry, MrProj)
            CfProjects.TryGetValue(Entry, CfProj)
            Dim MrVer As ResourceVersion = Nothing, CfVer As ResourceVersion = Nothing
            MrVersions.TryGetValue(Entry, MrVer)
            CfVersions.TryGetValue(Entry, CfVer)
            Dim MrUpd As (File As ResourceVersion, Changelog As String) = (Nothing, Nothing)
            Dim CfUpd As (File As ResourceVersion, Changelog As String) = (Nothing, Nothing)
            MrUpdates.TryGetValue(Entry, MrUpd)
            CfUpdates.TryGetValue(Entry, CfUpd)

            Dim ChosenVersion = If(MrVer, CfVer)
            Dim MaxLocalDate As Date = Date.MinValue
            If MrVer IsNot Nothing AndAlso MrVer.ReleaseDate > MaxLocalDate Then MaxLocalDate = MrVer.ReleaseDate
            If CfVer IsNot Nothing AndAlso CfVer.ReleaseDate > MaxLocalDate Then MaxLocalDate = CfVer.ReleaseDate

            Dim ValidMr = If(MrUpd.File IsNot Nothing AndAlso IsValidMergedUpdate(MrUpd.File, ChosenVersion, MaxLocalDate, MrVer, CfVer, VanillaVersion), MrUpd, (File:=CType(Nothing, ResourceVersion), Changelog:=CType(Nothing, String)))
            Dim ValidCf = If(CfUpd.File IsNot Nothing AndAlso IsValidMergedUpdate(CfUpd.File, ChosenVersion, MaxLocalDate, MrVer, CfVer, VanillaVersion), CfUpd, (File:=CType(Nothing, ResourceVersion), Changelog:=CType(Nothing, String)))

            Dim MergedUpdate As ResourceVersion = Nothing
            Dim MergedChangelogs As New List(Of String)
            If ValidMr.File IsNot Nothing AndAlso ValidCf.File IsNot Nothing Then
                If Not String.IsNullOrEmpty(ValidMr.File.Hash) AndAlso String.Equals(ValidMr.File.Hash, ValidCf.File.Hash, StringComparison.OrdinalIgnoreCase) Then
                    MergedUpdate = ValidMr.File
                    MergedUpdate.DownloadUrls = ValidMr.File.DownloadUrls.Union(ValidCf.File.DownloadUrls).ToList()
                    MergedChangelogs.Add(ValidMr.Changelog)
                    MergedChangelogs.Add(ValidCf.Changelog)
                ElseIf ResourceVersionComparer.CompareCandidates(
                    ValidCf.File.ReleaseDate, ValidCf.File.Version, ValidCf.File.FileName, ValidCf.File.Display,
                    ValidMr.File.ReleaseDate, ValidMr.File.Version, ValidMr.File.FileName, ValidMr.File.Display,
                    VanillaVersion) > 0 Then
                    MergedUpdate = ValidCf.File
                    MergedChangelogs.Add(ValidCf.Changelog)
                Else
                    MergedUpdate = ValidMr.File
                    MergedChangelogs.Add(ValidMr.Changelog)
                End If
            ElseIf ValidMr.File IsNot Nothing Then
                MergedUpdate = ValidMr.File
                MergedChangelogs.Add(ValidMr.Changelog)
            ElseIf ValidCf.File IsNot Nothing Then
                MergedUpdate = ValidCf.File
                MergedChangelogs.Add(ValidCf.Changelog)
            End If

            '先写入版本、更新与日志，再赋值 Project（UpdateFile 和 Project 各自触发 OnUpdate，由行控件异步合批刷新）
            If ChosenVersion IsNot Nothing Then
                Entry.ProjectVersion = ChosenVersion
                Entry.ChangelogUrls = MergedChangelogs
                Entry.UpdateFile = MergedUpdate
            End If
            If MrProj IsNot Nothing Then
                Entry.Project = MrProj
            ElseIf CfProj IsNot Nothing Then
                Entry.Project = CfProj
            End If
        Next
        '保存缓存
        Mods = Mods.Where(Function(m) m.Project IsNot Nothing).ToList()
        Logger.Info($"联网获取本地 Mod 信息完成，为 {Mods.Count} 个 Mod 更新缓存")
        If Not Mods.Any() OrElse Loader.IsCanceled Then Return
        '联网期间其他版本可能已完成扫描，只把本次识别的条目合并到最新缓存
        SyncLock CacheLock
            Cache = ReadModCache(CachePath)
            For Each Entry In Mods
                Entry.OnlineDataLoaded = Not IsFailed
                Cache(Entry.ModrinthHash & VanillaVersion & ModLoaders) = Entry.ToJson()
            Next
            FileUtils.WriteAtomic(CachePath, Cache.ToString(If(ModeDebug, Formatting.Indented, Formatting.None)))
        End SyncLock
    End Sub

    Friend Function IsValidMergedUpdate(Candidate As ResourceVersion, ChosenLocal As ResourceVersion, MaxLocalDate As Date,
                                        MrLocal As ResourceVersion, CfLocal As ResourceVersion, VanillaVersion As String) As Boolean
        If Candidate Is Nothing OrElse ChosenLocal Is Nothing Then Return False
        '若双平台任一本地匹配记录与候选哈希相同，绝不提示更新（防止同文件跨平台重传）
        If MrLocal IsNot Nothing AndAlso Not String.IsNullOrEmpty(MrLocal.Hash) AndAlso
           String.Equals(MrLocal.Hash, Candidate.Hash, StringComparison.OrdinalIgnoreCase) Then Return False
        If CfLocal IsNot Nothing AndAlso Not String.IsNullOrEmpty(CfLocal.Hash) AndAlso
           String.Equals(CfLocal.Hash, Candidate.Hash, StringComparison.OrdinalIgnoreCase) Then Return False
        Return ResourceVersionComparer.IsNewerUpdate(
            ChosenLocal.Hash, MaxLocalDate, ChosenLocal.Version, ChosenLocal.FileName, ChosenLocal.Display,
            Candidate.Hash, Candidate.ReleaseDate, Candidate.Version, Candidate.FileName, Candidate.Display,
            VanillaVersion, requireNewerDate:=False)
    End Function

End Module
