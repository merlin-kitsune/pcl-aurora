Public Class PageInstanceModpack
    'F5 由左侧栏统一处理，避免同一次按键启动两轮扫描。
    Private RefreshOnEnter As String
    Private Instance As McInstance
    Private Info As ModpackInfo
    Private Pending As CancellationTokenSource
    Private Catalog As ModpackCatalog
    Private DetailRequest As CancellationTokenSource
    Private Inventory As List(Of ModpackItem)
    Private ReadOnly Matches As New Dictionary(Of String, List(Of ModpackItem))
    Private VisibleRows As New List(Of ModpackItem)
    Private ReadOnly Cached As New Dictionary(Of String, (Checked As DateTime, Files As List(Of ResourceVersion)))
    Private ReadOnly CachedFeed As New Dictionary(Of String, (Checked As DateTime, Feed As ModpackFeedResult))
    Private IsConverting As Boolean

    Public Sub New()
        InitializeComponent()
        For Each Button As MyRadioButton In PanFilter.Children
            Button.LabText.Margin = New Thickness(-2, 0, 8, 0)
            AddHandler Button.Check, AddressOf ChangeCategory
        Next
    End Sub

    Private Sub Unload() Handles Me.Unloaded
        Pending?.Cancel()
        DetailRequest?.Cancel()
    End Sub

    Private Sub OnPageLoaded() Handles Me.Loaded
        PanBack.ScrollToHome()
        Dim Force = RefreshOnEnter IsNot Nothing AndAlso PathUtils.IsSame(RefreshOnEnter, PageInstanceLeft.Instance?.PathVersion)
        RefreshOnEnter = Nothing
        LoadPack(Force)
    End Sub

    Public Sub Refresh()
        If IsLoaded Then
            LoadPack(True)
        Else
            '从其他标签点击侧栏刷新时，等页面挂载后再执行。
            RefreshOnEnter = PageInstanceLeft.Instance?.PathVersion
        End If
    End Sub

    Private Async Sub LoadPack(Force As Boolean)
        If Not IsLoaded OrElse PageInstanceLeft.Instance Is Nothing Then Return
        Pending?.Cancel()
        DetailRequest?.Cancel()
        Dim Target = PageInstanceLeft.Instance
        Dim Root = Target.PathVersion
        Dim SameInstance = Instance IsNot Nothing AndAlso PathUtils.IsSame(Root, Instance.PathVersion)
        If Not SameInstance Then
            Catalog = New ModpackCatalog()
        ElseIf Force OrElse Target IsNot Instance Then
            Catalog = New ModpackCatalog(Catalog)
        End If
        Dim CurrentCatalog = Catalog
        Dim Journal = File.Exists(Path.Combine(Root, ModpackStore.Pending))
        Inventory = Nothing
        Matches.Clear()
        VisibleRows = New List(Of ModpackItem)
        PanList.SetRows(0, 44, Nothing)
        PanList.Visibility = Visibility.Collapsed
        PanFilter.Visibility = Visibility.Collapsed
        LabStatus.Visibility = Visibility.Visible
        LabStatus.Text = "正在核对资源文件…"
        If Not SameInstance Then
            SearchBox.Text = ""
            PanFilter.Children.OfType(Of MyRadioButton)().First().Checked = True
        End If
        Instance = Target
        ImgPack.ClearIcon()
        ImgPack.Source = If(String.IsNullOrWhiteSpace(Target.DisplayLogo), PathImage & "Icons/NoIcon.png", Target.DisplayLogo)
        Info = Nothing
        CardOnline.Visibility = Visibility.Collapsed
        PanVersions.Visibility = Visibility.Collapsed
        ComboVersion.Items.Clear()
        LabTitle.Text = "正在读取整合包…"
        LabTitle.ToolTip = Nothing
        LabSource.Text = ""
        LabDetail.Visibility = Visibility.Collapsed
        LabSummary.Text = ""
        BtnFile.ColorType = MyButton.ColorState.Highlight
        BtnFile.IsEnabled = False
        BtnUrl.IsEnabled = False
        BtnConfig.IsEnabled = False
        BtnAssociate.IsEnabled = Not Journal
        BtnRestore.Visibility = If(Journal OrElse File.Exists(Path.Combine(Root, ModpackStore.Last)), Visibility.Visible, Visibility.Collapsed)
        BtnRestore.Text = If(Journal, "恢复中断的更新", "还原更新")
        BtnRestore.ToolTip = If(Journal, "恢复上次中断的更新", "还原上次整合包更新")
        BtnRestore.ColorType = If(Journal, MyButton.ColorState.Highlight, MyButton.ColorState.Normal)
        BtnFile.Visibility = If(Journal, Visibility.Collapsed, Visibility.Visible)
        BtnUrl.Visibility = BtnFile.Visibility
        BtnConfig.Visibility = BtnFile.Visibility
        BtnAssociate.Visibility = BtnFile.Visibility
        BtnBackups.Visibility = BtnRestore.Visibility
        BtnWorldBackups.Visibility = If(Directory.Exists(ModpackBackup.Recent(Instance.PathVersion)), Visibility.Visible, Visibility.Collapsed)
        PanUnconverted.Visibility = Visibility.Collapsed
        PanConfig.Visibility = Visibility.Collapsed
        SearchBox.Visibility = Visibility.Visible
        PanManage.Visibility = Visibility.Visible
        PanListBack.Visibility = Visibility.Visible
        BtnOnline.Text = "预览更新"
        BtnLog.Visibility = Visibility.Visible
        BtnFile.Text = "从文件更新"
        Dim active = ModpackManager.ActiveProgress(Root)
        If active IsNot Nothing Then
            LabTitle.Text = "正在更新整合包"
            LabSource.Text = active.Current.Stage
            LabStatus.Text = "请在任务管理查看下载和安装进度。"
            BtnFile.Text = "查看进度"
            BtnFile.IsEnabled = True
            BtnFile.Visibility = Visibility.Visible
            For Each other In {BtnUrl, BtnConfig, BtnAssociate, BtnRestore, BtnBackups, BtnWorldBackups}
                other.Visibility = Visibility.Collapsed
            Next
            Return
        End If
        If Journal Then
            LabTitle.Text = "上次整合包更新中断"
            LabSource.Text = "请先恢复到更新前的状态，再启动游戏或继续更新。"
            LabStatus.Text = "恢复后可重新查看资源。"
            Return
        End If
        Using Request As New CancellationTokenSource()
            Pending = Request
            Dim Token = Request.Token
            Try
                Dim Pack = Await Task.Run(Function() ModpackInfo.Load(Root), Token)
                If Token.IsCancellationRequested OrElse Target IsNot PageInstanceLeft.Instance Then Return
                If Pack Is Nothing Then
                    SearchBox.Visibility = Visibility.Collapsed
                    PanManage.Visibility = Visibility.Collapsed
                    PanListBack.Visibility = Visibility.Collapsed
                    PanUnconverted.Visibility = Visibility.Visible
                    Return
                End If
                Info = Pack
                LabTitle.Text = Pack.Name & "  " & Pack.DisplayVersion
                LabTitle.ToolTip = $"{LabTitle.Text}{vbCrLf}实例：{Target.Name}{vbCrLf}包内版本：{If(Pack.Version = "", "未知", Pack.Version)}{vbCrLf}记录时间：{Pack.InstalledUtc.ToLocalTime():g}"
                Dim SourceLabel As String
                If Pack.Source IsNot Nothing Then
                    SourceLabel = Pack.Source.Platform & "  " & Pack.Source.Project & " / " & Pack.Source.Release &
                        If(Pack.HasCustomUpdateUrl, "  ·  第三方更新源", "")
                ElseIf Pack.HasCustomUpdateUrl Then
                    Dim HostText = New Uri(Pack.CustomUpdateUrl).Host
                    SourceLabel = $"第三方更新源 ({HostText})（{Pack.FormatDisplay}）"
                ElseIf Pack.Format = "Custom" Then
                    SourceLabel = "自建整合包"
                Else
                    SourceLabel = If(Pack.OriginHost, "本地导入") & "（" & Pack.Format & "）"
                End If
                LabSource.Text = Pack.EnvironmentName & "  ·  " & SourceLabel
                LabDetail.Text = String.Join(vbCrLf, {If(Pack.Author = "", "", "作者  " & Pack.Author), Pack.Summary}.Where(Function(s) Not String.IsNullOrWhiteSpace(s)))
                LabDetail.Visibility = If(LabDetail.Text = "", Visibility.Collapsed, Visibility.Visible)
                BtnFile.IsEnabled = True
                BtnUrl.IsEnabled = True
                BtnConfig.IsEnabled = True
                Dim Online = CheckVersions(Pack, Force, Token)
                Dim Rows = Await Task.Run(Function() CurrentCatalog.Load(Target, Pack, Token), Token)
                If Token.IsCancellationRequested OrElse Target IsNot PageInstanceLeft.Instance Then Return
                SetInventory(Rows)
                If Rows.Any(Function(row) row.NeedsProject) Then
                    Dim Snapshot = Rows.ToList()
                    Dim Enriched = Await Task.Run(Function() CurrentCatalog.FillProjects(Snapshot, Token), Token)
                    If Token.IsCancellationRequested OrElse Target IsNot PageInstanceLeft.Instance Then Return
                    For i = 0 To Rows.Count - 1
                        If Rows(i) Is Snapshot(i) Then Rows(i) = Enriched(i)
                    Next
                    If Not Snapshot.SequenceEqual(Enriched) Then SearchInventory()
                End If
                Await Online
            Catch ex As Exception When Token.IsCancellationRequested
                Return
            Catch ex As Exception
                If Info Is Nothing Then LabTitle.Text = "无法读取整合包信息"
                LabStatus.Text = ex.GetDisplay(False)
                Logger.Warn(ex, "整合包清单读取失败", LogBehavior.None)
            Finally
                If Pending Is Request Then Pending = Nothing
            End Try
        End Using
    End Sub

    Private Sub SetInventory(Rows As List(Of ModpackItem))
        Dim Added = Rows.Where(Function(r) r.Resource.PlayerAdded).Count()
        Dim Absent = Rows.Where(Function(r) r.Resource.Status = "缺失" OrElse r.Resource.Status = "未选可选项").Count()
        Dim Count = Rows.Count - Added
        LabSummary.Text = $"清单 {Count} 项，实装 {Count - Absent} 项，玩家新增 {Added} 项"

        Dim Categories As New HashSet(Of String)(Rows.Select(Function(r) r.Resource.Category))
        Dim Buttons = PanFilter.Children.OfType(Of MyRadioButton)()
        For Each Button In Buttons
            Button.Visibility = If(Categories.Contains(CStr(Button.Tag)), Visibility.Visible, Visibility.Collapsed)
        Next
        Dim Available = Buttons.Where(Function(b) b.Visibility = Visibility.Visible)
        If Available.Any() AndAlso Not Available.Any(Function(b) b.Checked) Then Available.First().Checked = True
        PanFilter.Visibility = If(Rows.Count > 0, Visibility.Visible, Visibility.Collapsed)
        Inventory = Rows
        SearchInventory()
    End Sub

    Private Sub OnSearchChanged() Handles SearchBox.TextChanged
        DetailRequest?.Cancel()
        SearchInventory()
    End Sub

    '标签只代表实际存在的资源类型。搜索结果为空时保留所选标签和计数。
    Private Sub SearchInventory()
        If Inventory Is Nothing Then Return
        Dim Query = SearchBox.Text.Trim()
        Dim Results As IEnumerable(Of ModpackItem) = Inventory
        If Query.Length > 0 Then
            Results = Inventory.Where(
                Function(r) r.Title.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    r.SubTitle.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    r.RawTitle.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    r.Resource.Title.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    r.Resource.Path.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    CategoryTitle(r.Resource.Category).IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    r.Resource.Category.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    r.Resource.Status.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0 OrElse
                    r.Resource.Source.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0)
        End If
        Matches.Clear()
        For Each Group In Results.GroupBy(Function(r) r.Resource.Category)
            Matches.Add(Group.Key, Group.ToList())
        Next
        For Each Button As MyRadioButton In PanFilter.Children
            Dim Category = CStr(Button.Tag)
            Dim Items As List(Of ModpackItem) = Nothing
            Matches.TryGetValue(Category, Items)
            Button.Text = $"{CategoryTitle(Category)} ({If(Items?.Count, 0)})"
        Next
        ShowCategory()
    End Sub

    Private Shared Function CategoryTitle(Category As String) As String
        Return If(Category = "模组", "Mod", Category)
    End Function

    Private Sub ChangeCategory()
        DetailRequest?.Cancel()
        ShowCategory()
    End Sub

    Private Sub ShowCategory()
        If Inventory Is Nothing Then Return
        Dim Selected = PanFilter.Children.OfType(Of MyRadioButton)().FirstOrDefault(Function(b) b.Checked)
        If Selected Is Nothing OrElse Not Matches.TryGetValue(CStr(Selected.Tag), VisibleRows) Then VisibleRows = New List(Of ModpackItem)
        Dim Empty = VisibleRows.Count = 0
        LabStatus.Visibility = If(Empty, Visibility.Visible, Visibility.Collapsed)
        If Empty Then LabStatus.Text = If(Inventory.Count = 0, "整合包清单中没有可显示的资源", "没有匹配的资源，请尝试其他关键词或分类。")
        PanList.Visibility = If(Empty, Visibility.Collapsed, Visibility.Visible)
        PanList.SetRows(VisibleRows.Count, 44, AddressOf CreateRow)
    End Sub

    Private Function CreateRow(Index As Integer, Previous As FrameworkElement) As FrameworkElement
        Dim Entry = VisibleRows(Index)
        Dim Item = TryCast(Previous, MyListItem)
        If Item Is Nothing Then
            Item = New MyListItem With {.Height = 44, .IsScaleAnimationEnabled = False, .Type = MyListItem.CheckType.Clickable}
            AddHandler Item.Click, AddressOf ShowDetails
        End If
        Item.Tag = Entry
        Item.SetResourceIcon(Entry.LogoUrl, Entry.Icon)
        Dim File = Entry.Resource
        Dim FileNameFirst = File.Category = "模组" AndAlso Settings.Get(Of Integer)("ToolModLocalNameStyle") = 1
        If FileNameFirst Then
            Dim EnabledFileName = If(File.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase), File.FileName.Substring(0, File.FileName.Length - 9),
                If(File.FileName.EndsWith(".old", StringComparison.OrdinalIgnoreCase), File.FileName.Substring(0, File.FileName.Length - 4), File.FileName))
            Dim Stem = PathUtils.GetFileNameWithoutExtension(EnabledFileName)
            Item.Title = If(String.IsNullOrWhiteSpace(Stem), File.FileName, Stem)
            Item.SubTitle = ""
            Item.Info = (Entry.Title & Entry.SubTitle).Replace("  |  ", " / ") & "  ·  " & File.Status
        Else
            Item.Title = Entry.Title
            Item.SubTitle = Entry.SubTitle
            Item.Info = If(File.Path.StartsWith("saves/", StringComparison.OrdinalIgnoreCase), File.Path, File.FileName) & "  ·  " & File.Status
        End If
        Dim Header = If(Entry.SubTitle <> "" OrElse (FileNameFirst AndAlso Entry.Title <> Item.Title), Entry.Title & Entry.SubTitle & vbCrLf, "")
        Item.ToolTip = Header & File.Path & vbCrLf & File.Status & "  ·  " & File.Source
        Return Item
    End Function

    Private Async Sub ShowDetails(Sender As Object, e As MouseButtonEventArgs)
        Dim Item = DirectCast(DirectCast(Sender, MyListItem).Tag, ModpackItem)
        DetailRequest?.Cancel()
        Using Request As New CancellationTokenSource()
            DetailRequest = Request
            Dim Token = Request.Token
            Try
                If Item.Project Is Nothing AndAlso Item.Key IsNot Nothing AndAlso
                   (Item.Website Is Nothing OrElse Item.Resource.ProjectId IsNot Nothing) Then
                    Dim CurrentCatalog = Catalog
                    Dim Lookup = Task.Run(Function() CurrentCatalog.Resolve(Item, Token), Token)
                    If Await Task.WhenAny(Lookup, Task.Delay(300, Token)) IsNot Lookup AndAlso Not Token.IsCancellationRequested Then
                        Hint("正在识别资源来源…")
                    End If
                    '慢速或离线时仍能及时打开详情。失效的查询不得修改当前行或再次弹窗。
                    Dim Ready = Await Task.WhenAny(Lookup, Task.Delay(2700, Token))
                    If Token.IsCancellationRequested OrElse Instance IsNot PageInstanceLeft.Instance Then Return
                    Dim Resolved = Item
                    If Ready Is Lookup Then
                        Resolved = Await Lookup
                    Else
                        Request.Cancel()
                    End If
                    Dim Index = Inventory.FindIndex(Function(i) i.Resource Is Item.Resource)
                    If Index < 0 Then Return
                    If Resolved IsNot Item Then
                        Inventory(Index) = Resolved
                        SearchInventory()
                    End If
                    Item = Inventory(Index)
                End If
                Dim Detail = If(Item.RawTitle <> Item.Title, Item.Title & Item.SubTitle & vbCrLf, "") &
                    Item.Resource.Path & vbCrLf & Item.Resource.Status & "  ·  " & Item.Resource.Source
                If Item.Website Is Nothing Then Detail &= vbCrLf & "没有找到可确认的项目地址，可以按名称搜索。"
                Dim HasWiki = Item.WikiUrl IsNot Nothing
                Dim Choice = MyMsgBox(Detail, Item.Title, Item.ProjectButton, If(HasWiki, "MC 百科", "关闭"), If(HasWiki, "关闭", ""))
                If Choice = 1 Then OpenWebsite(Item.ProjectUrl)
                If Choice = 2 AndAlso HasWiki Then OpenWebsite(Item.WikiUrl)
            Catch ex As Exception When Token.IsCancellationRequested
                Return
            Catch ex As Exception
                Logger.Warn(ex, "查看整合包资源失败", LogBehavior.Toast)
            Finally
                If DetailRequest Is Request Then DetailRequest = Nothing
            End Try
        End Using
    End Sub

    Private Async Function CheckVersions(Pack As ModpackInfo, Force As Boolean, Token As CancellationToken) As Task
        If Pack.HasCustomUpdateUrl Then
            Await CheckCustomFeed(Pack, Force, Token)
            Return
        End If
        Dim Source = Pack.Source
        If Source Is Nothing OrElse Not Source.Verified Then Return
        CardOnline.Visibility = Visibility.Visible
        BtnFile.ColorType = MyButton.ColorState.Normal
        Dim Key = Source.Platform & "/" & Source.Project
        Dim Entry As (Checked As DateTime, Files As List(Of ResourceVersion)) = Nothing
        If Cached.TryGetValue(Key, Entry) Then ShowVersions(Source, Entry.Files)
        If Not Force AndAlso Entry.Checked > DateTime.Now.AddMinutes(-15) Then
            BtnCheck.IsEnabled = True
            Return
        End If
        BtnCheck.IsEnabled = False
        LabCheck.Text = "正在检查 " & Source.Platform & " 上的发行版本…"
        Try
            Dim Versions = Await Task.Run(Function() ModpackManager.FetchPackVersions(Source, Token), Token)
            If Token.IsCancellationRequested OrElse Pack IsNot Info OrElse Instance IsNot PageInstanceLeft.Instance Then Return
            Cached(Key) = (DateTime.Now, Versions)
            ShowVersions(Source, Versions)
        Catch ex As Exception When Token.IsCancellationRequested
            Return
        Catch ex As Exception
            Logger.Warn(ex, "检查整合包更新失败", LogBehavior.None)
            LabCheck.Text = "检查更新失败，请稍后重试。" & If(Entry.Files Is Nothing, "", $"上次成功于 {Entry.Checked:g}")
        Finally
            If Not Token.IsCancellationRequested AndAlso Pack Is Info Then BtnCheck.IsEnabled = True
        End Try
    End Function

    Private Async Function CheckCustomFeed(Pack As ModpackInfo, Force As Boolean, Token As CancellationToken) As Task
        Dim Url = Pack.CustomUpdateUrl
        CardOnline.Visibility = Visibility.Visible
        BtnFile.ColorType = MyButton.ColorState.Normal
        Dim Entry As (Checked As DateTime, Feed As ModpackFeedResult) = Nothing
        If CachedFeed.TryGetValue(Url, Entry) Then ShowCustomFeed(Pack, Entry.Feed)
        If Not Force AndAlso Entry.Checked > DateTime.Now.AddMinutes(-15) Then
            BtnCheck.IsEnabled = True
            Return
        End If
        BtnCheck.IsEnabled = False
        LabCheck.Text = "正在检查第三方更新源…"
        Try
            Dim Feed = Await Task.Run(Function() ModpackUpdateFeed.Fetch(Url, Token), Token)
            If Token.IsCancellationRequested OrElse Pack IsNot Info OrElse Instance IsNot PageInstanceLeft.Instance Then Return
            CachedFeed(Url) = (DateTime.Now, Feed)
            ShowCustomFeed(Pack, Feed)
        Catch ex As Exception When Token.IsCancellationRequested
            Return
        Catch ex As Exception
            Logger.Warn(ex, "检查第三方整合包更新失败", LogBehavior.None)
            Dim Reason = ex.Message.ReplaceLineEndings(" ").Trim()
            If Reason.Length > 80 Then Reason = Reason.Substring(0, 80) & "…"
            LabCheck.Text = If(String.IsNullOrEmpty(Reason), "检查更新失败，请稍后重试。", "检查更新失败：" & Reason)
            LabCheck.ToolTip = ex.Message & If(Entry.Feed Is Nothing, "", $"{vbCrLf}上次成功于 {Entry.Checked:g}")
        Finally
            If Not Token.IsCancellationRequested AndAlso Pack Is Info Then BtnCheck.IsEnabled = True
        End Try
    End Function

    Private Sub ShowCustomFeed(Pack As ModpackInfo, Feed As ModpackFeedResult)
        ComboVersion.Items.Clear()
        LabCheck.ToolTip = Nothing
        If Feed.Kind = ModpackFeedKind.DirectArchive Then
            Dim Direct = Feed.Releases.FirstOrDefault()
            If Direct IsNot Nothing Then
                Dim DatePart = If(Direct.ReleaseDate > DateTime.MinValue, $"  ·  {Direct.ReleaseDate:yyyy-MM-dd}", "")
                If Not String.IsNullOrWhiteSpace(Direct.Version) Then
                    Dim Rel = ModpackUpdateFeed.CompareVersion(Direct.Version, Pack.DisplayVersion, Pack.Game)
                    Dim Prefix = If(Rel = ModpackVersionRelation.Upgrade, "推荐",
                        If(Rel = ModpackVersionRelation.Same, "当前",
                           If(Rel = ModpackVersionRelation.Downgrade, "旧版", "直链")))
                    Dim Tip = Direct.DownloadUrl & If(Not String.IsNullOrWhiteSpace(Direct.EnvironmentName), vbCrLf & Direct.EnvironmentName, "")
                    ComboVersion.Items.Add(New MyComboBoxItem With {.Content = $"{Prefix}  ·  {Direct.Display}{DatePart}", .Tag = Direct, .ToolTip = Tip})
                    Select Case Rel
                        Case ModpackVersionRelation.Upgrade
                            LabCheck.Text = "发现新版本  " & Direct.Version
                        Case ModpackVersionRelation.Same
                            LabCheck.Text = $"已是最新版本（{Direct.Version}）"
                        Case ModpackVersionRelation.Downgrade
                            LabCheck.Text = $"远端版本较旧（{Direct.Version}）"
                        Case Else
                            Dim SameMeta = (Not String.IsNullOrEmpty(Feed.ETag) AndAlso String.Equals(Feed.ETag, Pack.RemoteETag, StringComparison.Ordinal)) OrElse
                                           (Feed.LastModifiedUtc.HasValue AndAlso Pack.RemoteLastModifiedUtc.HasValue AndAlso Feed.LastModifiedUtc.Value = Pack.RemoteLastModifiedUtc.Value)
                            LabCheck.Text = If(SameMeta, "直链未检测到变更", "直链更新源，可下载预览")
                    End Select
                    BtnOnline.Text = If(Rel = ModpackVersionRelation.Upgrade, "下载并更新", "下载并预览")
                Else
                    ComboVersion.Items.Add(New MyComboBoxItem With {.Content = $"直链  ·  {Direct.Display}{DatePart}", .Tag = Direct, .ToolTip = Direct.DownloadUrl})
                    Dim HasLocalMeta = Not String.IsNullOrEmpty(Pack.RemoteETag) OrElse Pack.RemoteLastModifiedUtc.HasValue
                    Dim SameEtag = Not String.IsNullOrEmpty(Feed.ETag) AndAlso String.Equals(Feed.ETag, Pack.RemoteETag, StringComparison.Ordinal)
                    Dim SameLm = Feed.LastModifiedUtc.HasValue AndAlso Pack.RemoteLastModifiedUtc.HasValue AndAlso Feed.LastModifiedUtc.Value = Pack.RemoteLastModifiedUtc.Value
                    If HasLocalMeta AndAlso (SameEtag OrElse SameLm) Then
                        LabCheck.Text = "直链未检测到变更（可下载验证）"
                    ElseIf HasLocalMeta AndAlso (Not String.IsNullOrEmpty(Feed.ETag) OrElse Feed.LastModifiedUtc.HasValue) Then
                        LabCheck.Text = "检测到远端直链已更新"
                    Else
                        LabCheck.Text = "直链更新源，可下载预览"
                    End If
                    BtnOnline.Text = "下载并预览"
                End If
                ComboVersion.SelectedIndex = 0
                PanVersions.Visibility = Visibility.Visible
                UpdateLogButton()
            Else
                PanVersions.Visibility = Visibility.Collapsed
                LabCheck.Text = "直链更新源，可下载预览"
            End If
            Return
        End If
        Dim Recommended = ModpackUpdateFeed.FindRecommendedUpdate(Pack, Feed.Releases)
        For Each Release In Feed.Releases
            Dim Rel = ModpackUpdateFeed.CompareVersion(Release.Version, Pack.DisplayVersion, Pack.Game)
            Dim Prefix = If(Release Is Recommended, "推荐",
                If(Rel = ModpackVersionRelation.Same, "当前",
                   If(Rel = ModpackVersionRelation.Downgrade, "旧版", Release.ReleaseTypeDisplay)))
            Dim DatePart = If(Release.ReleaseDate > DateTime.MinValue, $"  ·  {Release.ReleaseDate:yyyy-MM-dd}", "")
            Dim Caption = $"{Prefix}  ·  {Release.Display}{DatePart}"
            ComboVersion.Items.Add(New MyComboBoxItem With {.Content = Caption, .Tag = Release, .ToolTip = Caption & vbCrLf & Release.FileName})
        Next
        PanVersions.Visibility = If(Feed.Releases.Count = 0, Visibility.Collapsed, Visibility.Visible)
        BtnOnline.Text = "预览更新"
        LabCheck.Text = If(Feed.Releases.Count = 0, "暂无可用版本",
            If(Recommended Is Nothing, "已是最新版本", "发现新版本  " & Recommended.Display))
        If Feed.Releases.Count > 0 Then
            Dim Picked = If(Recommended, Feed.Releases.FirstOrDefault(Function(r) ModpackUpdateFeed.IsSameVersion(r.Version, Pack.DisplayVersion, Pack.Game)))
            ComboVersion.SelectedIndex = If(Picked Is Nothing, 0, Feed.Releases.IndexOf(Picked))
        End If
        UpdateLogButton()
    End Sub

    Private Sub UpdateLogButton() Handles ComboVersion.SelectionChanged
        Dim Selected = TryCast(ComboVersion.SelectedItem, MyComboBoxItem)
        If Selected Is Nothing Then Return
        Dim Custom = TryCast(Selected.Tag, ModpackRemoteRelease)
        If Custom IsNot Nothing Then
            BtnLog.Visibility = If(Not String.IsNullOrWhiteSpace(Custom.ChangelogUrl) OrElse Not String.IsNullOrWhiteSpace(Custom.Changelog),
                                   Visibility.Visible, Visibility.Collapsed)
        Else
            BtnLog.Visibility = Visibility.Visible
        End If
    End Sub

    Private Sub ShowVersions(Source As ModpackSource, Files As List(Of ResourceVersion))
        ComboVersion.Items.Clear()
        Dim Current = Files.FirstOrDefault(Function(f) f.Id = Source.Release)
        Dim CurrentVer = If(Current Is Nothing, Info?.DisplayVersion, If(Current.Version, Current.Display))
        Dim Latest = Files.FirstOrDefault(
            Function(f)
                If f.ReleaseType <> ResourceVersion.ReleaseTypes.Release OrElse f Is Current Then Return False
                Dim Rel = ModpackUpdateFeed.CompareVersion(If(f.Version, f.Display), CurrentVer, Info?.Game)
                If Rel = ModpackVersionRelation.Upgrade Then Return True
                If Rel = ModpackVersionRelation.Unknown AndAlso Current IsNot Nothing Then Return f.ReleaseDate > Current.ReleaseDate
                Return False
            End Function)
        For Each Release In Files
            Dim Rel = If(Current Is Nothing AndAlso String.IsNullOrEmpty(CurrentVer), ModpackVersionRelation.Unknown,
                         ModpackUpdateFeed.CompareVersion(If(Release.Version, Release.Display), CurrentVer, Info?.Game))
            Dim Prefix = If(Release Is Current, "当前",
                If(Release Is Latest, "推荐",
                   If(Rel = ModpackVersionRelation.Downgrade OrElse (Rel = ModpackVersionRelation.Unknown AndAlso Current IsNot Nothing AndAlso Release.ReleaseDate < Current.ReleaseDate),
                      "旧版", Release.ReleaseTypeDisplay)))
            Dim Caption = $"{Prefix}  ·  {Release.Display}  ·  {Release.ReleaseDate:yyyy-MM-dd}"
            ComboVersion.Items.Add(New MyComboBoxItem With {.Content = Caption, .Tag = Release, .ToolTip = Caption & vbCrLf & Release.FileName & " / " & Release.Id})
        Next
        PanVersions.Visibility = If(Files.Count = 0, Visibility.Collapsed, Visibility.Visible)
        LabCheck.Text = If(Files.Count = 0, "暂无可用版本", If(Current Is Nothing, "平台未列出当前版本，请手动核对目标版本。", If(Latest Is Nothing, "没有更新的正式版", "发现新版本  " & Latest.Display)))
        If Files.Count > 0 Then ComboVersion.SelectedIndex = Files.IndexOf(If(Latest, If(Current, Files.First())))
    End Sub

    Private Sub CheckClick() Handles BtnCheck.Click
        Refresh()
    End Sub

    Private Sub ChooseOnline(Sender As Object, E As EventArgs) Handles BtnOnline.Click, BtnLog.Click
        If Instance IsNot PageInstanceLeft.Instance OrElse ComboVersion.SelectedItem Is Nothing Then Return
        Dim Tag = DirectCast(ComboVersion.SelectedItem, MyComboBoxItem).Tag
        Dim Custom = TryCast(Tag, ModpackRemoteRelease)
        If Custom IsNot Nothing Then
            If Sender Is BtnLog Then
                If Not String.IsNullOrWhiteSpace(Custom.ChangelogUrl) Then
                    OpenWebsite(Custom.ChangelogUrl)
                ElseIf Not String.IsNullOrWhiteSpace(Custom.Changelog) Then
                    MyMsgBox(Custom.Changelog, Custom.Display & " 更新日志", "关闭")
                End If
                Return
            End If
            ModpackManager.Start(Instance, Custom.DownloadUrl,
                ExpectedArchiveHash:=Custom.Hash,
                ExpectedVersion:=If(String.IsNullOrWhiteSpace(Custom.Version), Nothing, Custom.Version),
                RemoteETag:=Custom.RemoteETag,
                RemoteLastModifiedUtc:=Custom.RemoteLastModifiedUtc)
            Return
        End If
        If Info?.Source Is Nothing Then Return
        Dim Release = DirectCast(Tag, ResourceVersion)
        Dim Source = Info.Source
        If Sender Is BtnLog Then
            Dim Url = If(Source.Platform = "Modrinth", $"https://modrinth.com/modpack/{Source.Project}/version/{Release.Id}",
                         $"https://www.curseforge.com/minecraft/modpacks/{Source.Project}/files/{Release.Id}")
            If Source.Platform = "CurseForge" AndAlso Source.Website.StartsWith("https://www.curseforge.com/minecraft/modpacks/", StringComparison.OrdinalIgnoreCase) Then Url = Source.Website.TrimEnd("/"c) & "/files/" & Release.Id
            OpenWebsite(Url)
            Return
        End If
        Dim NextSource As New ModpackSource With {.Platform = Source.Platform, .Project = Source.Project, .Title = Source.Title,
            .Website = Source.Website, .Release = Release.Id, .Version = If(Release.Version, Release.Display)}
        ModpackManager.Start(Instance, Nothing, NextSource, Release, ExpectedVersion:=If(Release.Version, Release.Display))
    End Sub

    Private Async Sub ChooseUrl() Handles BtnUrl.Click
        Dim Value = MyMsgBoxInput("从网址更新", "输入可信的整合包直链（.mrpack / .zip）、JSON 更新清单或 GitHub Releases 地址。", HintText:="https://", Button1:="解析并更新", LogResult:=False)
        If String.IsNullOrWhiteSpace(Value) Then Return
        Dim Trimmed = Value.Trim()
        If Not ModpackArchive.ValidUrl(Trimmed) Then
            Hint("请输入不含账号密码的 HTTP 或 HTTPS 地址。", HintType.Red)
            Return
        End If
        Dim Target = Instance
        If Target Is Nothing OrElse Target IsNot PageInstanceLeft.Instance Then Return
        BtnUrl.IsEnabled = False
        Hint("正在解析更新地址…")
        Try
            Dim Feed = Await Task.Run(Function() ModpackUpdateFeed.Fetch(Trimmed, CancellationToken.None))
            If Target IsNot PageInstanceLeft.Instance Then Return
            If Feed.Kind = ModpackFeedKind.DirectArchive Then
                Dim Direct = Feed.Releases.FirstOrDefault()
                If Direct Is Nothing Then
                    Hint("未找到可下载的整合包直链。", HintType.Red)
                    Return
                End If
                ModpackManager.Start(Target, Direct.DownloadUrl,
                    ExpectedVersion:=If(String.IsNullOrWhiteSpace(Direct.Version), Nothing, Direct.Version),
                    RemoteETag:=Feed.ETag,
                    RemoteLastModifiedUtc:=Feed.LastModifiedUtc)
            Else
                Dim Picked = If(If(Info Is Nothing, Nothing, ModpackUpdateFeed.FindRecommendedUpdate(Info, Feed.Releases)), Feed.Releases.FirstOrDefault())
                If Picked Is Nothing Then
                    Hint("更新源中未找到可用版本。", HintType.Red)
                    Return
                End If
                ModpackManager.Start(Target, Picked.DownloadUrl,
                    ExpectedArchiveHash:=Picked.Hash,
                    ExpectedVersion:=If(String.IsNullOrWhiteSpace(Picked.Version), Nothing, Picked.Version))
            End If
        Catch ex As Exception
            Logger.Warn(ex, "解析第三方整合包更新地址失败", LogBehavior.None)
            Hint("无法从该网址更新：" & ex.Message, HintType.Red)
        Finally
            BtnUrl.IsEnabled = True
        End Try
    End Sub

    Private Sub ChooseFile() Handles BtnFile.Click
        If ModpackManager.ActiveProgress(Instance.PathVersion) IsNot Nothing Then
            FrmMain.PageChange(FormMain.PageType.TaskManager)
            Return
        End If
        If BtnFile.Text = "查看进度" Then
            Refresh()
            Return
        End If
        Dim Archive = ModpackManager.SelectFile()
        If Not String.IsNullOrEmpty(Archive) AndAlso Instance Is PageInstanceLeft.Instance Then ModpackManager.Start(Instance, Archive)
    End Sub

    Private Sub Associate() Handles BtnAssociate.Click, BtnAssociateEmpty.Click
        If Instance Is PageInstanceLeft.Instance Then ModpackManager.Associate(Instance)
    End Sub

    Private Sub OpenConvert() Handles BtnConvert.Click
        If Instance IsNot PageInstanceLeft.Instance Then Return
        IsConverting = True
        LabConfigTitle.Text = "将当前版本转换为整合包"
        BtnConfigSave.Text = "确认转换"
        BtnConfigUnlink.Visibility = Visibility.Collapsed
        TextConfigName.Text = Instance.Name
        TextConfigVersion.Text = "1.0.0"
        TextConfigAuthor.Text = ""
        TextConfigSummary.Text = ""
        TextConfigUpdateUrl.Text = ""
        PanConfig.Visibility = Visibility.Visible
    End Sub

    Private Sub ToggleConfig() Handles BtnConfig.Click
        If Info Is Nothing OrElse Instance IsNot PageInstanceLeft.Instance Then Return
        If PanConfig.Visibility = Visibility.Visible AndAlso Not IsConverting Then
            PanConfig.Visibility = Visibility.Collapsed
            Return
        End If
        IsConverting = False
        LabConfigTitle.Text = "整合包配置"
        BtnConfigSave.Text = "保存配置"
        BtnConfigUnlink.Visibility = Visibility.Visible
        TextConfigName.Text = Info.Name
        TextConfigVersion.Text = Info.Version
        TextConfigAuthor.Text = Info.Author
        TextConfigSummary.Text = Info.Summary
        TextConfigUpdateUrl.Text = If(Info.CustomUpdateUrl, "")
        PanConfig.Visibility = Visibility.Visible
    End Sub

    Private Sub CancelConfig() Handles BtnConfigCancel.Click
        PanConfig.Visibility = Visibility.Collapsed
    End Sub

    Private Async Sub SaveConfigClick() Handles BtnConfigSave.Click
        If Instance IsNot PageInstanceLeft.Instance Then Return
        Dim Target = Instance
        Dim PackName = TextConfigName.Text.Trim()
        Dim PackVer = If(String.IsNullOrWhiteSpace(TextConfigVersion.Text), "1.0.0", TextConfigVersion.Text.Trim())
        Dim PackAuthor = TextConfigAuthor.Text.Trim()
        Dim PackSummary = TextConfigSummary.Text.Trim()
        Dim UpdateUrl = TextConfigUpdateUrl.Text.Trim()
        If PackName.Length = 0 Then
            Hint("请输入整合包名称。", HintType.Red)
            Return
        End If
        If UpdateUrl.Length > 0 AndAlso Not ModpackArchive.ValidUrl(UpdateUrl) Then
            Hint("请输入不含账号密码的 HTTP 或 HTTPS 更新地址。", HintType.Red)
            Return
        End If
        BtnConfigSave.IsEnabled = False
        Try
            If IsConverting Then
                Await Task.Run(Function() ModpackManager.ConvertInstance(Target, PackName, PackVer, PackAuthor, PackSummary, UpdateUrl, CancellationToken.None))
                If Target IsNot PageInstanceLeft.Instance Then Return
                Hint("已将当前版本转换为整合包！", HintType.Green)
                LoadPack(True)
            Else
                If Info Is Nothing Then Return
                Dim OldUrl = Info.CustomUpdateUrl
                ModpackManager.SaveConfig(Target, Info, PackName, PackVer, PackAuthor, PackSummary, UpdateUrl)
                If Not String.IsNullOrEmpty(OldUrl) Then CachedFeed.Remove(OldUrl)
                If UpdateUrl.Length > 0 Then CachedFeed.Remove(UpdateUrl)
                Hint("已保存整合包配置！", HintType.Green)
                LoadPack(True)
            End If
        Catch ex As Exception
            Logger.Error(ex, If(IsConverting, "转换为整合包失败", "保存整合包配置失败"), LogBehavior.Alert)
        Finally
            BtnConfigSave.IsEnabled = True
        End Try
    End Sub

    Private Sub UnlinkClick() Handles BtnConfigUnlink.Click
        If Instance IsNot PageInstanceLeft.Instance Then Return
        If MyMsgBox("解除整合包管理仅移除 PCL 整合包清单记录，不会删除任何模组、配置或存档。是否继续？",
                    "解除整合包管理", "解除", "取消", IsWarn:=True) <> 1 Then Return
        Try
            ModpackManager.Unlink(Instance)
            Hint("已解除整合包管理", HintType.Green)
            LoadPack(True)
        Catch ex As Exception
            Logger.Error(ex, "解除整合包管理失败", LogBehavior.Alert)
        End Try
    End Sub

    Private Sub Restore() Handles BtnRestore.Click
        If MyMsgBox("将还原受本次更新影响的文件、组件与整合包记录。存档不会被覆盖。更新后修改过的文件会阻止还原。", "恢复更新前的整合包", "还原", "取消", IsWarn:=True) <> 1 Then Return
        If Instance Is PageInstanceLeft.Instance Then ModpackManager.Start(Instance, Nothing, Restore:=True)
    End Sub

    Private Sub OpenWorldBackups() Handles BtnWorldBackups.Click
        If Instance Is Nothing Then Return
        Try
            Dim Folder = ModpackBackup.Recent(Instance.PathVersion)
            If Not Directory.Exists(Folder) Then
                Hint("此实例还没有可打开的存档备份目录。", HintType.Blue)
                Return
            End If
            '通用 OpenExplorer 和 StartProcess 会记录命令行，存档路径不写日志。
            Using Opened = Process.Start(New ProcessStartInfo(PathUtils.AddSlashSuffix(Folder)) With {.UseShellExecute = True})
            End Using
        Catch ex As Exception
            Logger.Info("打开存档备份目录失败：" & ex.GetType().Name)
            Hint("无法打开存档备份目录，请检查目录是否存在及访问权限。", HintType.Red)
        End Try
    End Sub

    Private Sub Backups() Handles BtnBackups.Click
        OpenExplorer(Path.Combine(Instance.PathVersion, ModpackStore.Folder))
    End Sub
End Class
