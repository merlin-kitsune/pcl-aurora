Imports System.Text.RegularExpressions

'用于展示的项目资料独立于更新候选。文件名不作为项目 ID。
Friend Class ModpackItem
    Friend ReadOnly Resource As ModpackResource
    Friend ReadOnly Preferred As ResourcePlatforms
    Friend ReadOnly Project As ResourceProject
    Friend ReadOnly RawTitle As String
    Friend ReadOnly Title As String
    Friend ReadOnly SubTitle As String
    Friend ReadOnly Icon As Lazy(Of ImageSource)
    Friend ReadOnly LogoUrl As String
    Friend ReadOnly NeedsProject As Boolean
    Friend ReadOnly Platform As ResourcePlatforms
    Friend ReadOnly Website As String
    Friend ReadOnly WikiId As Integer
    Friend ReadOnly Key As String

    Friend Sub New(Entry As ModpackResource, Format As String, Online As Boolean,
                   Optional Matched As ResourceProject = Nothing, Optional Alternate As ResourceProject = Nothing,
                   Optional FallbackLogo As String = Nothing)
        Resource = Entry
        Preferred = If(If(Entry.Platform, Format) = "CurseForge", ResourcePlatforms.CurseForge, ResourcePlatforms.Modrinth)
        Project = Matched
        RawTitle = If(String.IsNullOrWhiteSpace(Project?.RawName), Entry.Title, Project.RawName)
        Dim Url = If(String.IsNullOrWhiteSpace(Project?.LogoUrl), Alternate?.LogoUrl, Project.LogoUrl)
        '本地关联不等于 Mod 图标只能从磁盘读取。已有的图片地址交给可见行按需加载。
        If String.IsNullOrWhiteSpace(Url) Then Url = FallbackLogo
        Dim LoadArtwork = Online OrElse Entry.Category = "模组"
        LogoUrl = If(LoadArtwork, Url, Nothing)
        NeedsProject = LoadArtwork AndAlso Project Is Nothing AndAlso ValidId(Preferred, Entry.ProjectId)
        Icon = New Lazy(Of ImageSource)(
            Function()
                If Not LoadArtwork Then
                    Dim Cached = MyImage.CachedIcon(Url)
                    If Cached IsNot Nothing Then Return Cached
                End If
                If Entry.LocalPath = "" OrElse Entry.Status = "缺失" OrElse Entry.Status = "未选可选项" Then Return Nothing
                Return ReadPackIcon(Entry.LocalPath, Entry.IsFolder, Entry.IconPath)
            End Function)

        If ValidId(Preferred, Entry.ProjectId) Then
            Key = Preferred.ToString() & "/" & Entry.ProjectId
        ElseIf Entry.Sha1 IsNot Nothing Then
            Key = Preferred.ToString() & "/" & Entry.Category & "/" & Entry.Sha1
        End If
        Platform = If(Project Is Nothing, Preferred, Project.Platform)
        Dim Slug = Project?.Slug
        Dim Page = Project?.Website
        '只接受已知平台的项目页，不直接打开模组提供的任意网址。
        If Page Is Nothing AndAlso Entry.ProjectId Is Nothing Then Page = Entry.Homepage
        Dim Link = Regex.Match(If(Page, ""), "\Ahttps?://(?:www\.)?(modrinth\.com|curseforge\.com)/(mod|datapack|resourcepack|shader|minecraft/(?:mc-mods|texture-packs|resourcepacks|data-packs|shaders))/([a-zA-Z0-9_-]{1,128})/?\z", RegexOptions.IgnoreCase)
        If Link.Success Then
            Dim IsMr = Link.Groups(1).Value.Equals("modrinth.com", StringComparison.OrdinalIgnoreCase)
            If IsMr <> Link.Groups(2).Value.StartsWith("minecraft/", StringComparison.OrdinalIgnoreCase) Then
                Platform = If(IsMr, ResourcePlatforms.Modrinth, ResourcePlatforms.CurseForge)
                Slug = Link.Groups(3).Value
                Website = If(IsMr, "https://modrinth.com/", "https://www.curseforge.com/") & Link.Groups(2).Value & "/" & Slug
            End If
        End If
        If Website Is Nothing Then
            Dim ProjectId = If(Project?.Id, Entry.ProjectId)
            If ValidId(Platform, ProjectId) Then
                Website = If(Platform = ResourcePlatforms.CurseForge, "https://www.curseforge.com/projects/" & ProjectId,
                             $"https://modrinth.com/{MrType()}/{ProjectId}")
            End If
        End If
        Dim Wiki As WikiEntry = Nothing
        If Not String.IsNullOrWhiteSpace(Slug) Then Wiki = WikiEntry.FindBySlug(Platform, Slug)
        If Wiki Is Nothing AndAlso Not String.IsNullOrWhiteSpace(Alternate?.Slug) Then
            Wiki = WikiEntry.FindBySlug(Alternate.Platform, Alternate.Slug)
        End If
        WikiId = If(Wiki?.Id, 0)
        If Entry.Category = "模组" OrElse (Entry.Category = "数据包" AndAlso (Project IsNot Nothing OrElse Wiki IsNot Nothing)) Then
            Dim Translated As String = RawTitle
            If Project IsNot Nothing AndAlso Project.TranslatedName <> Project.RawName Then
                Translated = Project.TranslatedName
            ElseIf Not String.IsNullOrWhiteSpace(Wiki?.ChineseName) Then
                Translated = Wiki.ChineseName
            End If
            If Translated <> RawTitle OrElse Project IsNot Nothing Then
                Dim Titles = ResourceProject.ParseControlTitle(RawTitle, Translated, False)
                Title = Titles.Title
                SubTitle = Titles.SubTitle
            Else
                Title = RawTitle
                SubTitle = ""
            End If
        Else
            Title = RawTitle
            SubTitle = ""
        End If
    End Sub

    Friend Shared Function ValidId(Origin As ResourcePlatforms, Id As String) As Boolean
        Return Id IsNot Nothing AndAlso Regex.IsMatch(Id, If(Origin = ResourcePlatforms.CurseForge, "\A[1-9][0-9]{0,9}\z", "\A[A-Za-z0-9]{1,32}\z"))
    End Function

    Private Function MrType() As String
        Select Case Resource.Category
            Case "资源包" : Return "resourcepack"
            Case "光影包" : Return "shader"
            Case "数据包" : Return "datapack"
            Case Else : Return "mod"
        End Select
    End Function

    Friend ReadOnly Property ProjectButton As String
        Get
            Return If(Website Is Nothing, "搜索 ", "") & Platform.ToString()
        End Get
    End Property

    Friend ReadOnly Property ProjectUrl As String
        Get
            If Website IsNot Nothing Then Return Website
            Dim Query = Uri.EscapeDataString(RawTitle)
            Return If(Platform = ResourcePlatforms.Modrinth, $"https://modrinth.com/{MrType()}s?q={Query}",
                      "https://www.curseforge.com/minecraft/search?search=" & Query)
        End Get
    End Property

    Friend ReadOnly Property WikiUrl As String
        Get
            Return If(WikiId > 0, $"https://www.mcmod.cn/class/{WikiId}.html", Nothing)
        End Get
    End Property
End Class

Friend Class ModpackCatalog
    Private ReadOnly Projects As New ConcurrentDictionary(Of String, ResourceProject)(StringComparer.Ordinal)
    Private ReadOnly Identified As ConcurrentDictionary(Of String, ResourceProject)

    Friend Sub New(Optional Previous As ModpackCatalog = Nothing)
        '同一实例刷新时，清单项目重新读取。用户主动识别的文件按内容复用，无需再次提交指纹。
        Identified = If(Previous?.Identified, New ConcurrentDictionary(Of String, ResourceProject)(StringComparer.Ordinal))
    End Sub

    Private Function CacheFor(Item As ModpackItem) As ConcurrentDictionary(Of String, ResourceProject)
        Return If(Item.Resource.ProjectId Is Nothing, Identified, Projects)
    End Function

    Private Shared Function Accepts(Entry As ModpackResource, Project As ResourceProject) As Boolean
        If Project Is Nothing OrElse Not ModpackItem.ValidId(Project.Platform, Project.Id) Then Return False
        Select Case Entry.Category
            Case "模组" : Return Project.Types.HasFlagF(ResourceTypes.Mod)
            Case "数据包" : Return Project.Types.HasFlagF(ResourceTypes.DataPack)
            Case "资源包" : Return Project.Types = ResourceTypes.ResourcePack
            Case "光影包" : Return Project.Types = ResourceTypes.Shader
            Case Else : Return False
        End Select
    End Function

    '只复用本地管理页已核实的资料，不启动更新任务。
    Private Shared Function ReadCache(Instance As McInstance, Category As String) As JObject
        Try
            Select Case Category
                Case "模组"
                    Dim Text = FileUtils.TryReadAsString(PathTemp & "Cache\LocalMod.json")
                    If String.IsNullOrWhiteSpace(Text) Then Return Nothing
                    Dim Data = JObject.Parse(Text)
                    If CInt(Data("version")) = Versions.LocalModCacheVersion Then Return Data
                Case "资源包", "光影包"
                    If Not Instance.IsLoaded Then Return Nothing
                    Dim Kind = If(Category = "资源包", ResourceTypes.ResourcePack, ResourceTypes.Shader)
                    Dim Location = PackFolder(PackDirectory.Resolve(Instance.PathVersion), Kind)
                    Return New LocalPackCache(LocalPackCache.ContextFor(Instance), Location, Kind).ReadRecords()
            End Select
        Catch ex As Exception
            Logger.Warn(ex, "读取整合包资源缓存失败", LogBehavior.None)
        End Try
        Return Nothing
    End Function

    Friend Function Load(Instance As McInstance, Pack As ModpackInfo, Token As CancellationToken) As List(Of ModpackItem)
        Dim Entries = ModpackPlan.Inventory(Instance.PathVersion, Pack, Token)
        Dim Items As New List(Of ModpackItem)
        For Each Group In Entries.GroupBy(Function(e) e.Category)
            Token.ThrowIfCancellationRequested()
            Dim Cache = ReadCache(Instance, Group.Key)
            Dim Suffix = If(Group.Key = "模组" AndAlso Instance.IsLoaded, Instance.Version.VanillaName & Instance.Version.ModLoaders, "")
            For Each Entry In Group
                Token.ThrowIfCancellationRequested()
                Dim Item As New ModpackItem(Entry, Pack.Format, Pack.Source IsNot Nothing)
                Dim Cached As ResourceProject = Nothing
                If Item.Key IsNot Nothing AndAlso CacheFor(Item).TryGetValue(Item.Key, Cached) AndAlso Accepts(Entry, Cached) Then
                    Item = New ModpackItem(Entry, Pack.Format, True, Cached)
                End If
                If Cache IsNot Nothing AndAlso Entry.Sha1 IsNot Nothing AndAlso String.IsNullOrWhiteSpace(Item.LogoUrl) Then
                    Try
                        Dim Record = TryCast(Cache(Entry.Sha1 & Suffix), JObject)
                        If Record IsNot Nothing AndAlso String.Equals(CStr(Record("Version")?("Hash")), Entry.Sha1, StringComparison.OrdinalIgnoreCase) Then
                            Dim Known = {Record("Project"), Record("other")}.OfType(Of JObject)().
                                Select(Function(p) New ResourceProject(p, RegisterInCache:=False)).
                                Where(Function(p) Accepts(Entry, p)).
                                OrderByDescending(Function(p) p.Platform = Item.Preferred).ToList()
                            Dim Matched = If(Item.Project, Known.FirstOrDefault(Function(p) Entry.ProjectId Is Nothing OrElse
                                (p.Platform = Item.Preferred AndAlso p.Id = Entry.ProjectId)))
                            '同一 JAR 可能在两站发布。只复用另一站的图标，不能替换清单指定的项目链接。
                            Dim Other = Known.FirstOrDefault(Function(p) p.Platform <> If(Matched?.Platform, Item.Preferred))
                            If Entry.ProjectId Is Nothing Then
                                If Matched IsNot Nothing Then Item = New ModpackItem(Entry, Pack.Format, Pack.Source IsNot Nothing, Matched, Other)
                            Else
                                Dim Fallback = If(Entry.Category = "模组", Other?.LogoUrl, Nothing)
                                Item = New ModpackItem(Entry, Pack.Format, Pack.Source IsNot Nothing, Matched, FallbackLogo:=Fallback)
                            End If
                        End If
                    Catch ex As Exception
                        Logger.Warn(ex, "读取已缓存的项目资料失败", LogBehavior.None)
                    End Try
                End If
                Items.Add(Item)
            Next
        Next
        Return Items
    End Function

    '只批量查询清单中已知的项目 ID。这里不上传文件指纹，也不查询整合包版本。
    Friend Function FillProjects(Items As List(Of ModpackItem), Token As CancellationToken) As List(Of ModpackItem)
        Dim Updated As New List(Of ModpackItem)(Items)
        Dim Missing = Enumerable.Range(0, Items.Count).Where(Function(i) Items(i).NeedsProject)
        For Each Group In Missing.GroupBy(Function(i) Items(i).Preferred)
            Dim ById = Group.ToLookup(Function(i) Items(i).Resource.ProjectId)
            Dim Ids = ById.Select(Function(g) g.Key).ToArray()
            For Offset = 0 To Ids.Length - 1 Step 50
                Token.ThrowIfCancellationRequested()
                Try
                    For Each Project In Lookup(Group.Key, Ids.Skip(Offset).Take(50).ToArray(), Token)
                        For Each Index In ById(Project.Id)
                            Dim Item = Items(Index)
                            If Not Accepts(Item.Resource, Project) Then Continue For
                            CacheFor(Item)(Item.Key) = Project
                            Updated(Index) = New ModpackItem(Item.Resource, Group.Key.ToString(), True, Project, FallbackLogo:=Item.LogoUrl)
                        Next
                    Next
                Catch ex As Exception When Not Token.IsCancellationRequested
                    Logger.Warn(ex, $"读取 {Group.Key} 项目资料失败", LogBehavior.None)
                End Try
            Next
        Next
        Return Updated
    End Function

    Private Shared Iterator Function Lookup(Origin As ResourcePlatforms, Ids As String(), Token As CancellationToken) As IEnumerable(Of ResourceProject)
        Token.ThrowIfCancellationRequested()
        Dim Results As JToken
        If Origin = ResourcePlatforms.Modrinth Then
            Results = DlModRequest("https://api.modrinth.com/v2/projects?ids=" & Uri.EscapeDataString(New JArray(Ids).ToString(Formatting.None)))
        Else
            Results = Post("https://api.curseforge.com/v1/mods", New With {.modIds = Ids.Select(Function(s) Long.Parse(s)).ToArray()})("data")
        End If
        For Each Raw As JObject In Results
            Token.ThrowIfCancellationRequested()
            Dim Project As ResourceProject
            Try
                If Not Ids.Contains(CStr(Raw("id"))) OrElse (Raw("gameId") IsNot Nothing AndAlso CInt(Raw("gameId")) <> 432) Then Continue For
                Project = New ResourceProject(Raw, RegisterInCache:=False)
                If Project.Platform <> Origin OrElse Project.Id <> CStr(Raw("id")) Then Continue For
            Catch ex As Exception
                Logger.Warn(ex, "解析整合包内的项目资料失败", LogBehavior.None)
                Continue For
            End Try
            Yield Project
        Next
    End Function

    Private Shared Function Post(Address As String, Payload As Object) As JToken
        Return DlModRequest(Address, HttpMethod.Post, JsonConvert.SerializeObject(Payload), "application/json")
    End Function

    '没有清单项目 ID 时，仅在玩家点开该条目后识别这一个文件。两个平台均要求 SHA-1 精确匹配。
    Private Shared Function Identify(Entry As ModpackResource, Origin As ResourcePlatforms, Token As CancellationToken) As String
        Dim Hash = Entry.Sha1
        If Hash Is Nothing Then Return Nothing
        If Origin = ResourcePlatforms.Modrinth Then
            Dim Match = Post("https://api.modrinth.com/v2/version_files", New With {.hashes = {Hash}, .algorithm = "sha1"})(Hash)
            If TypeOf Match?("files") Is JArray AndAlso Match("files").Any(
                Function(f) String.Equals(CStr(f("hashes")?("sha1")), Hash, StringComparison.OrdinalIgnoreCase)) Then Return CStr(Match("project_id"))
        Else
            Dim Print = New ResourceFingerprint(Entry.LocalPath, Token)
            If Print.Sha1 <> Hash Then Return Nothing
            Token.ThrowIfCancellationRequested()
            Dim Results = Post("https://api.curseforge.com/v1/fingerprints/432", New With {.fingerprints = {Print.CurseForge}})
            For Each Match In Results("data")("exactMatches")
                Dim Local = Match("file")
                If CInt(Local("gameId")) = 432 AndAlso CStr(Match("id")) = CStr(Local("modId")) AndAlso
                   CUInt(Local("fileFingerprint")) = Print.CurseForge AndAlso Local("hashes").Any(
                       Function(h) CInt(h("algo")) = 1 AndAlso String.Equals(CStr(h("value")), Hash, StringComparison.OrdinalIgnoreCase)) Then Return CStr(Match("id"))
            Next
        End If
        Return Nothing
    End Function

    Friend Function Resolve(Item As ModpackItem, Token As CancellationToken) As ModpackItem
        If Item.Project IsNot Nothing OrElse Item.Key Is Nothing Then Return Item
        Dim Entry = Item.Resource
        Dim Cached As ResourceProject = Nothing
        If CacheFor(Item).TryGetValue(Item.Key, Cached) AndAlso Accepts(Entry, Cached) Then Return New ModpackItem(Entry, Item.Preferred.ToString(), True, Cached, FallbackLogo:=Item.LogoUrl)
        Dim Other = If(Item.Preferred = ResourcePlatforms.Modrinth, ResourcePlatforms.CurseForge, ResourcePlatforms.Modrinth)
        Dim Origins = If(Entry.ProjectId Is Nothing, {Item.Preferred, Other}, {Item.Preferred})
        For Each Origin In Origins
            Token.ThrowIfCancellationRequested()
            Try
                Dim Id = If(Entry.ProjectId, Identify(Entry, Origin, Token))
                If Not ModpackItem.ValidId(Origin, Id) Then Continue For
                Dim Project = Lookup(Origin, {Id}, Token).FirstOrDefault(Function(p) Accepts(Entry, p))
                If Project Is Nothing Then Continue For
                CacheFor(Item)(Item.Key) = Project
                Return New ModpackItem(Entry, Item.Preferred.ToString(), True, Project, FallbackLogo:=Item.LogoUrl)
            Catch ex As Exception When Not Token.IsCancellationRequested
                Logger.Warn(ex, $"从 {Origin} 识别整合包资源失败", LogBehavior.None)
            End Try
        Next
        Return Item
    End Function
End Class
