'显示项目与选择兼容版本相互独立。两个平台各自识别文件，按发布时间合并更新。
Friend Class LocalPack
    Inherits LocalResourceFile

    Public Fingerprint As ResourceFingerprint
    Public Source As String
    Public Problem As String
    Public OtherProject As ResourceProject
    Public IsFolder As Boolean
    Public Stamp As (Length As Long, Modified As Long, Created As Long)
    Public CheckedUtc As Date
    Public Icon As Lazy(Of ImageSource)
    Public EmbeddedName As String

    Public Function DisplayName(Kind As ResourceTypes) As String
        '原版资源包按本地名称显示。列表首行只省略最后的 .zip，完整名称保留在第二行。
        If Kind = ResourceTypes.Shader Then
            If Not String.IsNullOrWhiteSpace(EmbeddedName) Then Return EmbeddedName
            If Not String.IsNullOrWhiteSpace(Project?.RawName) Then Return Project.RawName
        End If
        If IsFolder OrElse Not File.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) Then Return File.Name
        Dim Stem = Path.GetFileNameWithoutExtension(File.Name)
        Return If(String.IsNullOrWhiteSpace(Stem), File.Name, Stem)
    End Function

    Public Function Details() As String
        Dim Content = File.FullName & vbCrLf & Comparison
        If Not String.IsNullOrWhiteSpace(EmbeddedName) AndAlso EmbeddedName <> File.Name Then Content &= vbCrLf & "包内名称 · " & EmbeddedName
        If Project IsNot Nothing Then Content &= vbCrLf & Project.Platform.ToString() & " · " & Project.RawName
        If OtherProject IsNot Nothing Then Content &= vbCrLf & OtherProject.Platform.ToString() & " · " & OtherProject.RawName
        Return Content
    End Function

    Public Function DisplayTags() As List(Of String)
        Return If(Project?.Tags, New List(Of String)).Concat(If(OtherProject?.Tags, New List(Of String))).
            Where(Function(t) Not String.IsNullOrWhiteSpace(t) AndAlso t <> "其他").Distinct().ToList()
    End Function

    Public Function LocalCopy() As LocalPack
        Return New LocalPack(File.FullName) With {.Fingerprint = Fingerprint, .Stamp = Stamp, .Icon = Icon, .IsFolder = IsFolder, .EmbeddedName = EmbeddedName,
            .Problem = If(Fingerprint Is Nothing, Problem, Nothing)}
    End Function

    Public Sub New(Path As String)
        MyBase.New(New FileInfo(Path))
    End Sub

    '资源包与光影包的启用状态由游戏管理。不能像 Mod 一样截断文件名中的 .old。
    Public Overrides ReadOnly Property IsEnabled As Boolean
        Get
            Return True
        End Get
    End Property

    Public Overrides ReadOnly Property EnabledName As String
        Get
            Return File.Name
        End Get
    End Property

    Public Overrides ReadOnly Property HasUpdate As Boolean
        Get
            Return UpdateFile IsNot Nothing
        End Get
    End Property

    Public ReadOnly Property Comparison As String
        Get
            If Problem IsNot Nothing Then Return Problem
            If ProjectVersion Is Nothing Then Return "正在检查更新…"
            Dim OldName = If(ProjectVersion.Version, ProjectVersion.Display)
            If UpdateFile Is Nothing Then Return OldName & " · " & Source & " · 未发现兼容更新"
            Return $"{OldName} → {If(UpdateFile.Version, UpdateFile.Display)} · {UpdateFile.ReleaseTypeDisplay} · {Source}"
        End Get
    End Property
End Class

Friend Module LocalPackUpdates
    Private ReadOnly ShaderLoaders As String() = {"iris", "optifine", "canvas", "vanilla"}
    Private Const BatchSize As Integer = 50

    Friend Function PackFolder(Root As String, Kind As ResourceTypes) As String
        Select Case Kind
            Case ResourceTypes.ResourcePack
                Return Path.Combine(Root, "resourcepacks")
            Case ResourceTypes.Shader
                Return Path.Combine(Root, "shaderpacks")
            Case Else
                Throw New ArgumentOutOfRangeException(NameOf(Kind))
        End Select
    End Function

    '固定到扫描时的物理根目录，防止共用目录切换或实例联接改指后误写到其他实例。
    Friend Function VerifiedPackFolder(Instance As McInstance, Kind As ResourceTypes, Expected As String) As String
        If Not DirectoryUtils.Exists(Instance.PathVersion) Then Throw New DirectoryNotFoundException("目标实例已被移动或删除，请重新选择实例。")
        Dim Root = PackDirectory.Resolve(Instance.PathIndie)
        If Expected Is Nothing OrElse Root Is Nothing OrElse Not PathUtils.IsSame(Expected, PackFolder(Root, Kind)) Then
            Throw New IOException("实例的游戏目录已变更，请重新选择实例。")
        End If
        CheckPackFolder(Expected)
        Return Expected
    End Function

    Friend Sub CheckPackFolder(Folder As String)
        Dim Dir As New DirectoryInfo(Folder)
        If Dir.Exists AndAlso (Dir.Attributes And FileAttributes.ReparsePoint) <> 0 Then Throw New IOException("不能自动修改链接目录中的资源。")
    End Sub

    Friend Sub CheckPackArchive(FileName As String, Kind As ResourceTypes)
        Using Archive = ZipFile.OpenRead(FileName)
            If Kind = ResourceTypes.Mod Then
                If Not Archive.Entries.Any(Function(e) e.FullName.EndsWith(".class", StringComparison.OrdinalIgnoreCase) OrElse
                    {"fabric.mod.json", "META-INF/mods.toml", "META-INF/neoforge.mods.toml", "mcmod.info", "litemod.json"}.Contains(e.FullName)) Then
                    Throw New InvalidDataException("文件不包含可识别的 Mod 内容。")
                End If
                Return
            End If
            Dim Prefix = If(Kind = ResourceTypes.Shader, "shaders/", If(Kind = ResourceTypes.DataPack, "data/", "assets/"))
            If (Kind <> ResourceTypes.Shader AndAlso Archive.GetEntry("pack.mcmeta") Is Nothing) OrElse
               Not Archive.Entries.Any(Function(e) e.FullName.StartsWith(Prefix, StringComparison.Ordinal) AndAlso e.Name <> "") Then
                Throw New InvalidDataException("文件不符合该资源类型。")
            End If
        End Using
    End Sub

    '目录只读取根目录 pack.png。JAR 内的图标路径仅用于查询压缩条目，不解压到磁盘。
    Friend Function ReadPackIcon(FullName As String, Folder As Boolean, Optional ModIcon As String = Nothing) As ImageSource
        Try
            If (IO.File.GetAttributes(FullName) And FileAttributes.ReparsePoint) <> 0 Then Return Nothing
            If Folder Then
                Dim IconPath = Path.Combine(FullName, "pack.png")
                If Not IO.File.Exists(IconPath) OrElse (IO.File.GetAttributes(IconPath) And FileAttributes.ReparsePoint) <> 0 Then Return Nothing
                Using Stream As New FileStream(IconPath, FileMode.Open, FileAccess.Read, FileShare.Read Or FileShare.Delete)
                    Return DecodeIcon(Stream, Stream.Length)
                End Using
            End If
            Using Jar = ZipFile.OpenRead(FullName)
                If Not String.IsNullOrEmpty(ModIcon) AndAlso ModIcon <> "pack.png" Then
                    Dim Logo = Jar.GetEntry(ModIcon)
                    If Logo IsNot Nothing Then
                        Try
                            Using Stream = Logo.Open()
                                Dim Image = DecodeIcon(Stream, Logo.Length)
                                If Image IsNot Nothing Then Return Image
                            End Using
                        Catch ex As Exception
                            Logger.Warn(ex, $"读取 Mod 图标失败，尝试 pack.png：{FullName}", LogBehavior.None)
                        End Try
                    End If
                End If
                Dim Entry = Jar.GetEntry("pack.png")
                If Entry Is Nothing Then Return Nothing
                Using Stream = Entry.Open()
                    Return DecodeIcon(Stream, Entry.Length)
                End Using
            End Using
        Catch ex As InvalidDataException
            Return Nothing
        Catch ex As Exception
            Logger.Warn(ex, $"读取资源图标失败：{FullName}", LogBehavior.None)
            Return Nothing
        End Try
    End Function

    Private Function DecodeIcon(Input As Stream, Length As Long) As ImageSource
        If Length < 33 OrElse Length > 4 * 1024 * 1024 Then Return Nothing
        Dim Data(CInt(Length) - 1) As Byte
        Dim Count As Integer = 0
        While Count < Data.Length
            Dim Size = Input.Read(Data, Count, Data.Length - Count)
            If Size = 0 Then Return Nothing
            Count += Size
        End While
        If Not Data.Take(8).SequenceEqual(New Byte() {137, 80, 78, 71, 13, 10, 26, 10}) Then Return Nothing
        Dim Width = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(Data, 16))
        Dim Height = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(Data, 20))
        If Width < 1 OrElse Height < 1 OrElse Width > 4096 OrElse Height > 4096 Then Return Nothing
        Using Buffer As New MemoryStream(Data, False)
            Dim Image As New System.Windows.Media.Imaging.BitmapImage()
            Image.BeginInit()
            Image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad
            Image.StreamSource = Buffer
            If Width >= Height Then
                Image.DecodePixelWidth = Math.Min(Width, 96)
            Else
                Image.DecodePixelHeight = Math.Min(Height, 96)
            End If
            Image.EndInit()
            Image.Freeze()
            Return Image
        End Using
    End Function

    Friend Function ScanPacks(Folder As String, Token As CancellationToken,
                              Optional Previous As IEnumerable(Of LocalPack) = Nothing) As List(Of LocalPack)
        Return FingerprintPacks(ListPacks(Folder, Token, Previous), Token)
    End Function

    '只枚举目录。首次显示无需等大文件的两轮哈希读取。
    Friend Function ListPacks(Folder As String, Token As CancellationToken, Previous As IEnumerable(Of LocalPack)) As List(Of LocalPack)
        Dim Packs As New List(Of LocalPack)
        Dim Existing = If(Previous, Enumerable.Empty(Of LocalPack)()).ToDictionary(Function(p) p.File.FullName, StringComparer.Ordinal)
        CheckPackFolder(Folder)
        If Not Directory.Exists(Folder) Then Return Packs
        '文件快照固定到物理目录，更新前会再次验证实例仍指向这里。
        Dim PhysicalFolder = PackDirectory.Resolve(Folder)
        If PhysicalFolder Is Nothing Then Throw New IOException("无法确认资源目录的位置。")
        Using UiDiagnostics.Track("枚举本地资源")
            For Each Entry In New DirectoryInfo(PhysicalFolder).EnumerateFileSystemInfos()
                Token.ThrowIfCancellationRequested()
                Dim IsFolder = TypeOf Entry Is DirectoryInfo
                If Not IsFolder AndAlso Not Entry.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) Then Continue For
                Dim FileName = Entry.FullName
                Dim Pack As New LocalPack(FileName) With {.IsFolder = IsFolder}
                Try
                    If (Entry.Attributes And FileAttributes.ReparsePoint) <> 0 Then
                        Pack.Problem = "链接文件或目录，已跳过"
                    Else
                        If IsFolder Then
                            Dim Image As New FileInfo(Path.Combine(FileName, "pack.png"))
                            If Image.Exists Then Pack.Stamp = (Image.Length, Image.LastWriteTimeUtc.Ticks, Image.CreationTimeUtc.Ticks)
                            Pack.Problem = "已解压的文件夹，请手动更新"
                        Else
                            Pack.Stamp = (DirectCast(Entry, FileInfo).Length, Entry.LastWriteTimeUtc.Ticks, Entry.CreationTimeUtc.Ticks)
                        End If
                        Dim Known As LocalPack = Nothing
                        If Existing.TryGetValue(FileName, Known) AndAlso Known.IsFolder = IsFolder AndAlso Known.Stamp.Equals(Pack.Stamp) AndAlso
                           (Known.Fingerprint IsNot Nothing OrElse (IsFolder AndAlso Known.Icon IsNot Nothing)) Then
                            Packs.Add(Known)
                            Continue For
                        End If
                        Pack.Icon = New Lazy(Of ImageSource)(Function() ReadPackIcon(FileName, IsFolder))
                    End If
                Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is UnauthorizedAccessException
                    Pack.Problem = "文件被占用或无法读取"
                    Logger.Warn(ex, $"无法读取 {Entry.Name} 的指纹", LogBehavior.None)
                End Try
                Packs.Add(Pack)
            Next
        End Using
        Return Packs.OrderBy(Function(p) p.File.Name).ToList()
    End Function

    Friend Function FingerprintPacks(Entries As List(Of LocalPack), Token As CancellationToken) As List(Of LocalPack)
        Dim Files As New List(Of LocalPack)(Entries)
        Using UiDiagnostics.Track("读取本地资源指纹")
            For i = 0 To Files.Count - 1
                Token.ThrowIfCancellationRequested()
                Dim Entry = Files(i)
                If Entry.Fingerprint IsNot Nothing OrElse (Not Entry.IsFolder AndAlso Entry.Problem IsNot Nothing) Then Continue For
                'ZIP 随指纹读取一次。目录内修改元数据不会改变 pack.png 的时间戳，需要单独检查。
                Dim EmbeddedName = PackMetadata.ReadName(Entry.File.FullName, Entry.IsFolder)
                If Entry.IsFolder AndAlso String.Equals(Entry.EmbeddedName, EmbeddedName, StringComparison.Ordinal) Then Continue For
                '首屏可能已经绑定枚举结果，读取完成后统一替换。
                Dim Pack = Entry.LocalCopy()
                Pack.EmbeddedName = EmbeddedName
                Files(i) = Pack
                If Pack.IsFolder Then Continue For
                Try
                    Pack.Fingerprint = New ResourceFingerprint(Pack.File.FullName, Token)
                Catch ex As Exception When TypeOf ex Is IOException OrElse TypeOf ex Is UnauthorizedAccessException
                    Pack.Problem = "文件被占用或无法读取"
                    Logger.Warn(ex, $"无法读取 {Pack.File.Name} 的指纹", LogBehavior.None)
                End Try
            Next
        End Using
        Return Files
    End Function

    Private Class Match
        Public Current As ResourceVersion
        Public Latest As ResourceVersion
        Public Platform As ResourcePlatforms
        Public Project As ResourceProject
        Public Local As JObject
        Public Candidates As IEnumerable(Of JObject)
        Public VersionUrl As String
        Public ReadOnly Property Changelog As String
            Get
                Return VersionUrl & Latest.Id
            End Get
        End Property
    End Class

    Friend Async Function CheckPackUpdates(Packs As List(Of LocalPack), Kind As ResourceTypes, Game As String, Token As CancellationToken,
                                           Optional HasOptiFine As Boolean = False) As Task(Of List(Of String))
        Dim Files = Packs.Where(Function(p) p.Fingerprint IsNot Nothing).DistinctBy(Function(p) p.Fingerprint.Sha1).ToList()
        Dim Failures As New List(Of String)
        If Files.Count = 0 Then Return Failures
        If String.IsNullOrWhiteSpace(Game) OrElse Game = "Unknown" Then Throw New InvalidOperationException("无法识别实例的 Minecraft 版本。")
        Dim Workers = {ResourcePlatforms.Modrinth, ResourcePlatforms.CurseForge}.Select(
            Function(Platform) Task.Run(
            Function()
                Dim Results As New Dictionary(Of String, Match)
                '每个来源只记录尚未完整处理的哈希。某个项目缺资料或某批失败不影响其他文件。
                Dim Failed As New HashSet(Of String)
                For Offset = 0 To Files.Count - 1 Step BatchSize
                    Token.ThrowIfCancellationRequested()
                    Dim Batch = Files.Skip(Offset).Take(BatchSize).ToList()
                    Failed.UnionWith(Batch.Select(Function(p) p.Fingerprint.Sha1))
                    Try
                        If Platform = ResourcePlatforms.Modrinth Then
                            CheckModrinth(Batch, Kind, Game, Results, Token, Failed)
                        Else
                            CheckCurseForge(Batch, Kind, Game, Results, Token, Failed)
                        End If
                    Catch ex As Exception When Not Token.IsCancellationRequested
                        Logger.Warn(ex, $"从 {Platform} 检查 {Kind} 更新失败", LogBehavior.None)
                    End Try
                Next
                Return (Platform, Results, Failed)
            End Function, Token)).ToArray()
        Dim Sources = Await Task.WhenAll(Workers).ConfigureAwait(False)
        Token.ThrowIfCancellationRequested()
        Dim Incomplete As New HashSet(Of String)
        For Each Provider In Sources
            Incomplete.UnionWith(Provider.Failed)
            If Provider.Failed.Any() Then Failures.Add(Provider.Platform.ToString())
        Next
        '同一 ZIP 可能只在一个平台标注了光影加载器。先合并本地文件的约束，再分别选择两个项目的最新兼容版本。
        For Each Group In Sources.SelectMany(Function(s) s.Results.Values).GroupBy(Function(m) m.Current.Hash)
            Dim Required As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            If Kind = ResourceTypes.Shader Then
                For Each Entry In Group
                    Dim Tags = Entry.Local(If(Entry.Platform = ResourcePlatforms.Modrinth, "loaders", "gameVersions"))
                    Required.UnionWith(Tags.Values(Of String)().Intersect(ShaderLoaders, StringComparer.OrdinalIgnoreCase))
                Next
            End If
            For Each Entry In Group
                If Entry.Candidates Is Nothing Then Continue For
                Try
                    SelectLatest(Entry, Required, Kind, Game, HasOptiFine, Token)
                Catch ex As Exception When Not Token.IsCancellationRequested
                    Incomplete.Add(Group.Key)
                    If Not Failures.Contains(Entry.Platform.ToString()) Then Failures.Add(Entry.Platform.ToString())
                    Logger.Warn(ex, $"从 {Entry.Platform} 检查 {Entry.Current.FileName} 的更新失败", LogBehavior.None)
                End Try
            Next
        Next
        For Each Pack In Packs
            If Pack.Fingerprint Is Nothing Then Continue For
            Pack.OnlineDataLoaded = Not Incomplete.Contains(Pack.Fingerprint.Sha1)
            If Pack.OnlineDataLoaded Then Pack.CheckedUtc = Date.UtcNow
            Dim Matches = Sources.Where(Function(s) s.Results.ContainsKey(Pack.Fingerprint.Sha1)).
                Select(Function(s) s.Results(Pack.Fingerprint.Sha1)).ToList()
            If Matches.Count = 0 Then
                Pack.Problem = If(Pack.OnlineDataLoaded, "平台未识别此文件", "未能确认版本，请重新检查")
                Continue For
            End If
            Dim Projects = Matches.Where(Function(m) m.Project IsNot Nothing).
                OrderByDescending(Function(m) m.Platform = ResourcePlatforms.Modrinth).Select(Function(m) m.Project).ToArray()
            Pack.Project = Projects.FirstOrDefault()
            Pack.OtherProject = Projects.Skip(1).FirstOrDefault()
            Matches.Sort(Function(a, b)
                             If a.Latest Is Nothing AndAlso b.Latest Is Nothing Then Return 0
                             If a.Latest Is Nothing Then Return 1
                             If b.Latest Is Nothing Then Return -1
                             Return ResourceVersionComparer.CompareCandidates(
                                 b.Latest.ReleaseDate, b.Latest.Version, b.Latest.FileName, b.Latest.Display,
                                 a.Latest.ReleaseDate, a.Latest.Version, a.Latest.FileName, a.Latest.Display, Game)
                         End Function)
            Dim Best = Matches.First()
            '双平台可能在不同日期上传同一个版本，结合版本号与发布时间避免旧发布覆盖较新的本地文件。
            Dim NewestLocal = Matches.Max(Function(m) m.Current.ReleaseDate)
            Dim LocalBase = Matches.OrderByDescending(Function(m) m.Platform = ResourcePlatforms.Modrinth).First().Current
            If Best.Latest IsNot Nothing AndAlso Not ResourceVersionComparer.IsNewerUpdate(
                LocalBase.Hash, NewestLocal, LocalBase.Version, LocalBase.FileName, LocalBase.Display,
                Best.Latest.Hash, Best.Latest.ReleaseDate, Best.Latest.Version, Best.Latest.FileName, Best.Latest.Display, Game,
                requireNewerDate:=False) Then
                Pack.ProjectVersion = Matches.First(Function(m) m.Current.ReleaseDate = NewestLocal).Current
                Pack.Source = If(Matches.Count = 2, "Modrinth / CurseForge", Best.Platform.ToString())
                Continue For
            End If
            Pack.ProjectVersion = Best.Current
            Pack.UpdateFile = Best.Latest
            Pack.Source = Best.Platform.ToString()
            If Best.Latest IsNot Nothing Then Pack.ChangelogUrls.Add(Best.Changelog)
            If Matches.Count = 2 AndAlso Best.Latest IsNot Nothing AndAlso
               String.Equals(Best.Latest.Hash, Matches.Last().Latest?.Hash, StringComparison.OrdinalIgnoreCase) Then
                Best.Latest.DownloadUrls = Best.Latest.DownloadUrls.Union(Matches.Last().Latest.DownloadUrls).ToList()
                Pack.Source = "Modrinth / CurseForge"
                Pack.ChangelogUrls.Add(Matches.Last().Changelog)
            End If
        Next
        Return Failures
    End Function

    Private Function Post(Url As String, Payload As Object, Token As CancellationToken) As JToken
        Token.ThrowIfCancellationRequested()
        Return DlModRequest(Url, HttpMethod.Post, JsonConvert.SerializeObject(Payload), "application/json")
    End Function

    Private Function ModrinthPack(Data As JObject, Kind As ResourceTypes) As ResourceVersion
        Dim Loaders = Data("loaders").Values(Of String)().ToArray()
        Select Case Kind
            Case ResourceTypes.ResourcePack
                If Not Loaders.Contains("minecraft") Then Return Nothing
            Case ResourceTypes.Shader
                If Not Loaders.Intersect(ShaderLoaders).Any() Then Return Nothing
        End Select
        Dim Version = ResourceVersion.FromPlatformJson(Data, Kind)
        Return If(Version.DownloadAvailable, Version, Nothing)
    End Function

    Private Function ReadPackProject(Data As JObject, Kind As ResourceTypes, Platform As ResourcePlatforms) As ResourceProject
        Try
            Dim Project As New ResourceProject(Data, RegisterInCache:=False)
            If Project.Types = Kind AndAlso Project.Platform = Platform AndAlso Project.Id = CStr(Data("id")) AndAlso
                Not String.IsNullOrWhiteSpace(Project.RawName) Then Return Project
        Catch ex As Exception
            Logger.Warn(ex, $"无法解析 {Platform} 的项目资料", LogBehavior.None)
        End Try
        Return Nothing
    End Function

    Private Sub CheckModrinth(Packs As List(Of LocalPack), Kind As ResourceTypes, Game As String,
                              Results As Dictionary(Of String, Match), Token As CancellationToken, Incomplete As HashSet(Of String))
        Const Url = "https://api.modrinth.com/v2/version_files"
        Dim Hashes = Packs.Select(Function(p) p.Fingerprint.Sha1).ToArray()
        Dim Versions = Post(Url, New With {.hashes = Hashes, .algorithm = "sha1"}, Token)
        Dim Queries As New JArray
        For Each Hash In Hashes
            Dim Data = TryCast(Versions(Hash), JObject)
            If Data Is Nothing Then Continue For
            Dim Current = ModrinthPack(Data, Kind)
            If Current Is Nothing OrElse Current.Hash <> Hash Then Continue For
            Results(Hash) = New Match With {.Current = Current, .Local = Data, .Platform = ResourcePlatforms.Modrinth}
            Dim Loaders = Data("loaders")
            Queries.Add(New JObject From {{"hash", Hash}, {"loaders", Loaders}, {"game_versions", New JArray(Game)}})
        Next
        Incomplete.ExceptWith(Hashes.Where(Function(h) Not Results.ContainsKey(h)))
        If Queries.Count = 0 Then Return
        '单独补查工程。项目服务异常不能吞掉已识别的版本与更新。
        Dim ByProject = Hashes.Where(Function(h) Results.ContainsKey(h)).Select(Function(h) Results(h)).
            ToLookup(Function(m) CStr(m.Local("project_id")), StringComparer.Ordinal)
        Try
            Dim Ids = New JArray(ByProject.Select(Function(g) g.Key))
            Dim ProjectUrl = "https://api.modrinth.com/v2/projects?ids=" & Uri.EscapeDataString(Ids.ToString(Formatting.None))
            Token.ThrowIfCancellationRequested()
            For Each Data As JObject In DlModRequest(ProjectUrl)
                Dim Id = CStr(Data("id"))
                If Not ByProject.Contains(Id) Then Continue For
                Dim Project = ReadPackProject(Data, Kind, ResourcePlatforms.Modrinth)
                For Each Entry In ByProject(Id)
                    Entry.Project = Project
                Next
            Next
        Catch ex As Exception When Not Token.IsCancellationRequested
            Logger.Warn(ex, "获取 Modrinth 项目信息失败", LogBehavior.None)
        End Try
        Dim Updates = Post(Url & "/update_individual", New With {.hashes = Queries, .algorithm = "sha1"}, Token)
        For Each Hash In Hashes
            If Not Results.ContainsKey(Hash) Then Continue For
            Dim Result = Results(Hash)
            If Result.Project IsNot Nothing Then Incomplete.Remove(Hash)
            Dim Data = TryCast(Updates(Hash), JObject)
            If Data Is Nothing Then Continue For
            Result.Candidates = {Data}
            Dim Category = If(Kind = ResourceTypes.Shader, "shader", "resourcepack")
            Result.VersionUrl = $"https://modrinth.com/{Category}/{Versions(Hash)("project_id")}/version/"
        Next
    End Sub

    '批量接口只给出最新文件。若该文件不支持原来的光影加载器或不是可安装的 ZIP，再查同一项目的兼容发布。
    Private Sub SelectLatest(Result As Match, Required As HashSet(Of String),
                             Kind As ResourceTypes, Game As String, HasOptiFine As Boolean, Token As CancellationToken)
        Dim IsMr = Result.Platform = ResourcePlatforms.Modrinth
        Dim ProjectKey = If(IsMr, "project_id", "modId")
        Dim ProjectId = Result.Local(ProjectKey).ToString()
        Dim Candidates = Result.Candidates
        Dim Tags = If(IsMr, "loaders", "gameVersions")
        For Pass = 0 To 1
            Dim Rejected As Date = Date.MinValue
            For Each Candidate In Candidates
                Token.ThrowIfCancellationRequested()
                If CStr(Candidate(ProjectKey)) <> ProjectId Then Continue For
                If Not IsMr AndAlso CInt(Candidate("gameId")) <> 432 Then Continue For
                If Not Candidate(If(IsMr, "game_versions", "gameVersions")).Values(Of String)().Contains(Game) Then Continue For
                Dim Published = Candidate(If(IsMr, "date_published", "fileDate")).ToObject(Of Date)()
                Dim Latest As ResourceVersion = Nothing
                If IsMr Then
                    Latest = ModrinthPack(Candidate, Kind)
                ElseIf CBool(Candidate("isAvailable")) Then
                    Latest = ResourceVersion.FromPlatformJson(Candidate, Kind)
                End If
                Dim CandidateName = If(Latest?.FileName, If(IsMr, CStr(Candidate("files")?(0)?("filename")), CStr(Candidate("fileName"))))
                Dim CandidateVersion = If(Latest?.Version, If(IsMr, CStr(Candidate("version_number")), Nothing))
                Dim CandidateDisplay = If(Latest?.Display, If(IsMr, CStr(Candidate("name")), CStr(Candidate("displayName"))))
                If Latest IsNot Nothing AndAlso (Latest.Hash = Result.Current.Hash OrElse Latest.Id = Result.Current.Id) Then Continue For
                If Not ResourceVersionComparer.IsNewerUpdate(
                    Result.Current.Hash, Result.Current.ReleaseDate, Result.Current.Version, Result.Current.FileName, Result.Current.Display,
                    Latest?.Hash, Published, CandidateVersion, CandidateName, CandidateDisplay, Game, requireNewerDate:=True) Then Continue For
                If Result.Latest IsNot Nothing AndAlso ResourceVersionComparer.CompareCandidates(
                    Published, CandidateVersion, CandidateName, CandidateDisplay,
                    Result.Latest.ReleaseDate, Result.Latest.Version, Result.Latest.FileName, Result.Latest.Display, Game) <= 0 Then Continue For
                If Latest Is Nothing OrElse Not Latest.DownloadAvailable OrElse Not Latest.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) OrElse
                   Latest.Hash Is Nothing OrElse Not Latest.Hash.RegexCheck("^[0-9a-f]{40}$") OrElse
                   (Kind = ResourceTypes.Shader AndAlso Not CompatibleShaders(Required, Candidate(Tags), HasOptiFine)) Then
                    If Published > Rejected Then Rejected = Published
                    Continue For
                End If
                Result.Latest = Latest
            Next
            If Pass = 1 OrElse Rejected <= If(Result.Latest, Result.Current).ReleaseDate Then Exit For
            Candidates = ProjectVersions(IsMr, ProjectId, Game, Token)
        Next
    End Sub

    Private Iterator Function ProjectVersions(IsMr As Boolean, ProjectId As String, Game As String, Token As CancellationToken) As IEnumerable(Of JObject)
        Token.ThrowIfCancellationRequested()
        If IsMr Then
            Dim Versions = Uri.EscapeDataString(New JArray(Game).ToString(Formatting.None))
            Dim Url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(ProjectId)}/version?game_versions={Versions}&include_changelog=false"
            For Each Candidate As JObject In DlModRequest(Url)
                Yield Candidate
            Next
        Else
            Dim Offset = 0
            Do
                Token.ThrowIfCancellationRequested()
                Dim Url = $"https://api.curseforge.com/v1/mods/{CInt(ProjectId)}/files?gameVersion={Uri.EscapeDataString(Game)}&pageSize=50&index={Offset}"
                Dim Page = DlModRequest(Url)
                For Each Candidate As JObject In Page("data")
                    Yield Candidate
                Next
                Dim Count = Page("data").Count()
                If Count = 0 OrElse Page("pagination") Is Nothing OrElse CInt(Page("pagination")("index")) <> Offset Then Exit Do
                Offset += Count
                If Offset >= CInt(Page("pagination")("totalCount")) Then Exit Do
            Loop
        End If
    End Function

    Private Function CompatibleShaders(Required As HashSet(Of String), NewTags As JToken, HasOptiFine As Boolean) As Boolean
        Dim Supported = NewTags.Values(Of String)().Select(Function(s) s.ToLowerInvariant()).Intersect(ShaderLoaders).ToArray()
        If HasOptiFine AndAlso Supported.Length > 0 AndAlso Not Supported.Contains("optifine") Then Return False
        Return Required.IsSubsetOf(Supported)
    End Function

    Private Sub CheckCurseForge(Packs As List(Of LocalPack), Kind As ResourceTypes, Game As String,
                                Results As Dictionary(Of String, Match), Token As CancellationToken, Incomplete As HashSet(Of String))
        Const Api = "https://api.curseforge.com/v1/"
        Dim Fingerprints = Packs.Select(Function(p) p.Fingerprint.CurseForge).Distinct().ToArray()
        Dim Matches = Post(Api & "fingerprints/432", New With {.fingerprints = Fingerprints}, Token)("data")("exactMatches")
        Dim Locals As New Dictionary(Of String, JObject)
        For Each Item In Matches
            Dim Local = DirectCast(Item("file"), JObject)
            Dim Hash = Local("hashes").FirstOrDefault(Function(h) CInt(h("algo")) = 1)?("value")?.ToString().ToLowerInvariant()
            'MurmurHash2 只有 32 位，必须同时核对原始文件的 SHA-1。
            If Hash Is Nothing OrElse Not Packs.Any(Function(p) p.Fingerprint.Sha1 = Hash AndAlso p.Fingerprint.CurseForge = CUInt(Local("fileFingerprint"))) Then Continue For
            If CInt(Local("gameId")) = 432 AndAlso CInt(Item("id")) = CInt(Local("modId")) Then Locals(Hash) = Local
        Next
        Incomplete.ExceptWith(Packs.Select(Function(p) p.Fingerprint.Sha1).Where(Function(h) Not Locals.ContainsKey(h)))
        If Locals.Count = 0 Then Return
        Dim Ids = Locals.Values.Select(Function(f) CInt(f("modId"))).Distinct().ToArray()
        Dim Projects = Post(Api & "mods", New With {.modIds = Ids}, Token)("data")
        Dim ExpectedClass = If(Kind = ResourceTypes.Shader, 6552, 12)
        Dim FileIds As New HashSet(Of Integer)
        Dim Websites As New Dictionary(Of Integer, String)
        For Each Project In Projects
            Dim ProjectId = CInt(Project("id"))
            Dim Related = Locals.Where(Function(k) CInt(k.Value("modId")) = ProjectId).ToArray()
            If Not Related.Any() Then Continue For
            If Not CBool(Project("isAvailable")) OrElse CInt(Project("classId")) <> ExpectedClass Then
                Incomplete.ExceptWith(Related.Select(Function(pair) pair.Key))
                Continue For
            End If
            Websites(ProjectId) = CStr(Project("links")("websiteUrl")).TrimEnd("/"c)
            Dim Info = ReadPackProject(DirectCast(Project, JObject), Kind, ResourcePlatforms.CurseForge)
            For Each Pair In Related
                Results(Pair.Key) = New Match With {.Current = ResourceVersion.FromPlatformJson(Pair.Value, Kind), .Local = Pair.Value, .Platform = ResourcePlatforms.CurseForge, .Project = Info}
            Next
            For Each Index In If(Project("latestFilesIndexes"), New JArray)
                If CStr(Index("gameVersion")) = Game Then FileIds.Add(CInt(Index("fileId")))
            Next
            For Each Candidate In If(Project("latestFiles"), New JArray)
                If Candidate("gameVersions").Values(Of String)().Contains(Game) Then FileIds.Add(CInt(Candidate("id")))
            Next
        Next
        Dim Updates = If(FileIds.Count = 0, New JArray(), Post(Api & "mods/files", New With {.fileIds = FileIds}, Token)("data"))
        Dim ByProject = Updates.OfType(Of JObject)().Where(Function(f) FileIds.Contains(CInt(f("id")))).ToLookup(Function(f) CInt(f("modId")))
        For Each Pair In Locals
            Dim ProjectId = CInt(Pair.Value("modId"))
            If Not Websites.ContainsKey(ProjectId) Then Continue For
            Dim Entry = Results(Pair.Key)
            If Entry.Project IsNot Nothing Then Incomplete.Remove(Pair.Key)
            Entry.Candidates = ByProject(ProjectId)
            Entry.VersionUrl = $"{Websites(ProjectId)}/files/"
        Next
    End Sub
End Module
