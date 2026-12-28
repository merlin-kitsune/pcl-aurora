Imports System.Windows.Markup

<ContentProperty("SearchTags")>
Public Class PageResource

#Region "属性"

    ''' <summary>
    ''' 用于 XAML 快速设置的 Tag 下拉框列表。
    ''' </summary>
    Public ReadOnly Property SearchTags As ItemCollection
        Get
            Return ComboSearchTag.Items
        End Get
    End Property

    ''' <summary>
    ''' 英文前后不含空格的可读资源类型名，例如 "Mod"、"整合包"。
    ''' </summary>
    Public Property TypeName As String
        Get
            Return _TypeName
        End Get
        Set(Value As String)
            If _TypeName = Value Then Return
            _TypeName = Value
            Loader.Name = $"第三方资源获取：{Value}"
        End Set
    End Property
    Private _TypeName As String = ""

    ''' <summary>
    ''' 英文前后含一个空格的可读资源类型名，例如 " Mod "、"整合包"。
    ''' </summary>
    Public Property TypeNameSpaced As String
        Get
            Return _TypeNameSpaced
        End Get
        Set(Value As String)
            If _TypeNameSpaced = Value Then Return
            _TypeNameSpaced = Value
            PanAlways.Title = $"搜索{Value}"
            Load.Text = $"正在获取{Value}列表"
        End Set
    End Property
    Private _TypeNameSpaced As String = ""

    ''' <summary>
    ''' 该页面对应的资源类型。
    ''' </summary>
    Public Property PageType As ResourceTypes
        Get
            Return _Type
        End Get
        Set(Value As ResourceTypes)
            If _Type = Value Then Return
            _Type = Value
            BtnSearchInstallModPack.Visibility = If(Value = ResourceTypes.ModPack, Visibility.Visible, Visibility.Collapsed)
        End Set
    End Property
    Private _Type As ResourceTypes = -1

    Public Property ShowSource As Boolean
        Get
            Return ComboSearchSource.Visibility = Visibility.Visible
        End Get
        Set(Value As Boolean)
            ComboSearchSource.Visibility = If(Value, Visibility.Visible, Visibility.Collapsed)
            LabSearchSource.Visibility = ComboSearchSource.Visibility
            Grid.SetColumnSpan(TextSearchName, If(Value, 2, 5))
        End Set
    End Property

#End Region

#Region "加载"

    Friend NotInheritable Class InstanceDownload
        Public ReadOnly Instance As McInstance
        Public ReadOnly Kind As ResourceTypes
        Public SearchName As String
        Private ReadOnly ManagedFolder As String

        Public Sub New(Target As McInstance, Category As ResourceTypes, Query As String, Folder As String)
            ManagedFolder = Folder
            Instance = Target
            Kind = Category
            SearchName = Query
        End Sub

        Public Function ForProject(Types As ResourceTypes) As InstanceDownload
            Return If(Types.HasFlagF(Kind), Me, Nothing)
        End Function

        '只在此次实例管理打开的下载列表中使用，不污染用户手选的保存目录。
        Public Function PackDestination(Category As ResourceTypes) As String
            If Category <> Kind OrElse (Kind <> ResourceTypes.ResourcePack AndAlso Kind <> ResourceTypes.Shader) Then Return Nothing
            Return VerifiedPackFolder(Instance, Kind, ManagedFolder) & "\"
        End Function
    End Class

    '在点击 MyResourceItem 时会获取 Loader 的输入，以使资源详情页面可以应用相同的筛选项
    Public Loader As LoaderTask(Of ResourceSearcher.SearchRequest, Integer) = ResourceSearcher.GetLoader(AddressOf LoaderInput)

    Private Sub PageResource_Loaded(sender As Object, e As EventArgs) Handles Me.Loaded
        Static IsFirstLoaded As Boolean = False
        '不知道从 Initialized 改成 Loaded 会不会有问题，但用 Initialized 会导致初始的筛选器修改被覆盖回默认值
        Dim Target = FrmMain?.PageCurrent?.DownloadTarget
        If Target IsNot Nothing AndAlso Target.Kind = PageType AndAlso Target.SearchName IsNot Nothing Then
            Dim TargetInstance = Target.Instance
            '设置目标
            ResetFilter() '重置筛选器
            TextSearchVersion.Text = TargetInstance.Version.VanillaName
            Dim GetTargetItemByName =
            Function(Name As String) As MyComboBoxItem
                For Each Item As MyComboBoxItem In ComboSearchLoader.Items
                    If Item.Content = Name Then Return Item
                Next
                Return ComboSearchLoader.Items(0)
            End Function
            If PageType = ResourceTypes.Mod Then
                If TargetInstance.Version.ModLoaders.HasFlagF(ModLoaders.Forge) Then
                    ComboSearchLoader.SelectedItem = GetTargetItemByName("Forge")
                ElseIf TargetInstance.Version.ModLoaders.HasFlagF(ModLoaders.Fabric) Then
                    ComboSearchLoader.SelectedItem = GetTargetItemByName("Fabric")
                ElseIf TargetInstance.Version.ModLoaders.HasFlagF(ModLoaders.NeoForge) Then
                    ComboSearchLoader.SelectedItem = GetTargetItemByName("NeoForge")
                End If
            End If
            TextSearchName.Text = Target.SearchName
            Target.SearchName = Nothing
            '如果已经完成请求，则重新开始
            If IsFirstLoaded Then StartNewSearch()
            ScrollToHome()
        End If
        '加载器初始化
        If IsFirstLoaded Then
            RefreshVisibleDescriptions()
            If Loader.State <> LoadState.Loading AndAlso Storage.Results.Any() Then
                Dim Index As Integer = Math.Min(Page * PAGE_SIZE, Storage.Results.Count - 1)
                ResourceSearcher.TranslateProjects(Storage.Results.GetRange(Index, Math.Min(Storage.Results.Count - Index, PAGE_SIZE)), LoadCacheSync:=False)
            ElseIf PanProjects.Children.Count > 0 Then
                Dim VisibleProjects As New List(Of ResourceProject)
                For Each Child In PanProjects.Children
                    Dim Item = TryCast(Child, MyResourceItem)
                    Dim Project = TryCast(Item?.Tag, ResourceProject)
                    If Project IsNot Nothing Then VisibleProjects.Add(Project)
                Next
                If VisibleProjects.Any() Then ResourceSearcher.TranslateProjects(VisibleProjects, LoadCacheSync:=False)
            End If
            Return
        End If
        IsFirstLoaded = True
        CType(Parent, MyPageRight).PageLoaderInit(Load, PanLoad, PanContent, PanAlways, Loader, AddressOf Load_OnFinish, AddressOf LoaderInput)
        'Mod 检索使用完整的正式版号，其他资源仍按 Drop 筛选。
        If PageType = ResourceTypes.Mod Then
            RefreshModVersion()
        ElseIf AllDrops IsNot Nothing AndAlso AllDrops.First > 250 Then
            Dim HighestVersion As String = McVersion.DropToVersion(AllDrops.First)
            If CType(TextSearchVersion.Items(1), MyComboBoxItem).Content.ToString <> HighestVersion Then '0 是全部
                TextSearchVersion.Items.Insert(1, New MyComboBoxItem With {.Content = HighestVersion})
            End If
        End If
    End Sub

    Private LatestModItem As MyComboBoxItem

    Friend Sub RefreshModVersion() Handles TextSearchVersion.DropDownOpened
        If PageType <> ResourceTypes.Mod Then Return
        '首次打开时清单可能还在后台加载。重开下拉框时只读取现有清单和缓存，不等待联网。
        Dim Latest As New System.Version(26, 4, 1)
        Dim Drops = AllDrops
        Dim DropName = If(Drops IsNot Nothing AndAlso Drops.First > 250, McVersion.DropToVersion(Drops.First), Nothing)
        Dim Manifest = TryCast(DlClientListLoader.Output.Value?("latest"), JObject)
        For Each Id In {DropName, Settings.Get(Of String)("ToolUpdateReleaseLast"), Manifest?("release")?.ToString()}
            Dim Parsed As System.Version = Nothing
            If System.Version.TryParse(Id, Parsed) AndAlso Parsed.Revision < 0 AndAlso Parsed.Major < 100 AndAlso
               Parsed.ToString() = Id AndAlso Parsed > Latest Then Latest = Parsed
        Next
        Dim Name = Latest.ToString()
        If LatestModItem Is Nothing Then
            LatestModItem = New MyComboBoxItem With {.Content = Name}
            TextSearchVersion.Items.Insert(1, LatestModItem)
        ElseIf CStr(LatestModItem.Content) <> Name Then
            '更新候选项时保留当前搜索条件，包括从实例管理带来的精确版本。
            Dim Current = TextSearchVersion.Text
            If TextSearchVersion.SelectedItem Is LatestModItem Then TextSearchVersion.SelectedIndex = -1
            LatestModItem.Content = Name
            If TextSearchVersion.Text <> Current Then TextSearchVersion.Text = Current
        End If
    End Sub

    Private Function LoaderInput() As ResourceSearcher.SearchRequest
        Dim Request As New ResourceSearcher.SearchRequest(PageType, Storage, (Page + 1) * PAGE_SIZE)
        Dim GameVersion As String = If(TextSearchVersion.Text = "全部 (也可自行输入)", Nothing,
            If(TextSearchVersion.Text.Contains(".") OrElse TextSearchVersion.Text.Contains("w"), TextSearchVersion.Text, Nothing))
        With Request
            .SearchText = TextSearchName.Text
            .GameVersion = GameVersion
            .Tag = ComboSearchTag.SelectedItem.Tag
            .ModLoaders = If(PageType = ResourceTypes.Mod, Val(ComboSearchLoader.SelectedItem.Tag), ModLoaders.None)
            .Sources = CType(Val(ComboSearchSource.SelectedItem.Tag), ResourcePlatforms)
        End With
        Return Request
    End Function

#End Region

    Public Storage As New ResourceSearcher.SearchResult
    ''' <summary>
    ''' 每页展示的结果数量。
    ''' </summary>
    Public Const PAGE_SIZE = 40
    Public Page As Integer = 0

    Private Sub RefreshVisibleDescriptions()
        For Each Child In PanProjects.Children
            Dim Item = TryCast(Child, MyResourceItem)
            If Item Is Nothing Then Continue For
            Dim Project = TryCast(Item.Tag, ResourceProject)
            If Project IsNot Nothing Then Item.UpdateInfo(Project, EventArgs.Empty)
        Next
    End Sub

    '结果 UI 化
    Private Sub Load_OnFinish()
        Try
            Logger.Info($"开始可视化{TypeNameSpaced}列表，已储藏 {Storage.Results.Count} 个结果，当前在第 {Page + 1} 页")
            '列表项
            PanProjects.Children.Clear()
            Dim Index As Integer = Math.Min(Page * PAGE_SIZE, Storage.Results.Count - 1)
            Dim VisibleResults = Storage.Results.GetRange(Index, Math.Min(Storage.Results.Count - Index, PAGE_SIZE))
            For Each Result In VisibleResults
                PanProjects.Children.Add(Result.ToResourceItem(
                    ShowMcVersionDesc:=Loader.Input.GameVersion Is Nothing,
                    ShowLoaderDesc:=Loader.Input.ModLoaders = ModLoaders.None AndAlso (PageType = ResourceTypes.Mod OrElse PageType = ResourceTypes.ModPack),
                    ProjectModLoaders:=Storage.ProjectModLoaders.GetOrDefault(Result.Id, Result.ModLoaders)))
            Next
            ResourceSearcher.TranslateProjects(VisibleResults, LoadCacheSync:=False)
            '页码
            CardPages.Visibility = If(Storage.Results.Count > 40 OrElse
                                      Storage.CurseForgeOffset < Storage.CurseForgeTotal OrElse Storage.ModrinthOffset < Storage.ModrinthTotal,
                                      Visibility.Visible, Visibility.Collapsed)
            LabPage.Text = Page + 1
            BtnPageFirst.IsEnabled = Page > 1
            BtnPageFirst.Opacity = If(Page > 1, 1, 0.2)
            BtnPageLeft.IsEnabled = Page > 0
            BtnPageLeft.Opacity = If(Page > 0, 1, 0.2)
            Dim IsRightEnabled As Boolean = '由于 WPF 的未知 bug，读取到的 IsEnabled 可能是错误的值（#3319）
                Storage.Results.Count > PAGE_SIZE * (Page + 1) OrElse
                Storage.CurseForgeOffset < Storage.CurseForgeTotal OrElse Storage.ModrinthOffset < Storage.ModrinthTotal
            BtnPageRight.IsEnabled = IsRightEnabled
            BtnPageRight.Opacity = If(IsRightEnabled, 1, 0.2)
            '错误信息
            If Storage.ErrorMessage Is Nothing Then
                HintError.Visibility = Visibility.Collapsed
            Else
                HintError.Visibility = Visibility.Visible
                HintError.Text = Storage.ErrorMessage
            End If
            '强制返回顶部
            ScrollToTop()
        Catch ex As Exception
            Logger.Error(ex, $"可视化{TypeNameSpaced}列表出错")
        End Try
    End Sub

    '自动重试
    Private Sub Load_State(sender As Object, state As MyLoading.MyLoadingState, oldState As MyLoading.MyLoadingState) Handles Load.StateChanged
        Select Case Loader.State
            Case LoadState.Failed
                Dim ErrorMessage As String = ""
                If Loader.Error IsNot Nothing Then ErrorMessage = Loader.Error.Message
                If ErrorMessage.Contains("不是有效的 json 文件") Then
                    Logger.Warn($"下载的{TypeNameSpaced}列表 json 文件损坏，已自动重试")
                    CType(Parent, MyPageRight).PageLoaderRestart()
                End If
        End Select
    End Sub

    '切换页码
    Private Sub BtnPageFirst_Click(sender As Object, e As RoutedEventArgs) Handles BtnPageFirst.Click
        ChangePage(0)
    End Sub
    Private Sub BtnPageLeft_Click(sender As Object, e As RoutedEventArgs) Handles BtnPageLeft.Click
        ChangePage(Page - 1)
    End Sub
    Private Sub BtnPageRight_Click(sender As Object, e As RoutedEventArgs) Handles BtnPageRight.Click
        ChangePage(Page + 1)
    End Sub
    Private Sub ChangePage(NewPage As Integer)
        CardPages.IsEnabled = False
        Page = NewPage
        FrmMain.BackToTop()
        Logger.Info($"{TypeName}：切换到第 {Page + 1} 页")
        RunInThread(
        Sub()
            Thread.Sleep(100) '等待向上滚的动画结束
            RunInUi(Sub() CardPages.IsEnabled = True)
            Loader.Start()
        End Sub)
    End Sub

#Region "搜索"

    '搜索按钮
    Private Sub StartNewSearch() Handles BtnSearchRun.Click
        Page = 0
        If Loader.ShouldStart(LoaderInput()) Then Storage = New ResourceSearcher.SearchResult '避免连续搜索两次导致 ProjectStorage 引用丢失（#1311）
        Loader.Start()
    End Sub
    Private Sub EnterTrigger(sender As Object, e As KeyEventArgs) Handles TextSearchName.KeyDown, TextSearchVersion.KeyDown
        If e.Key = Key.Enter Then StartNewSearch()
    End Sub

    '重置按钮
    Private Sub ResetFilter() Handles BtnSearchReset.Click
        TextSearchName.Text = ""
        TextSearchVersion.Text = "全部 (也可自行输入)"
        TextSearchVersion.SelectedIndex = 0
        ComboSearchSource.SelectedIndex = 0
        ComboSearchTag.SelectedIndex = 0
        ComboSearchLoader.SelectedIndex = 0
        Loader.LastFinishedTime = 0 '要求强制重新开始
    End Sub

    '版本选择
    '#3067：当下拉菜单展开时，程序会被 WPF 挂起，因而无法更新 Grid 布局，所以必须延迟到下拉菜单收起后才能更新
    Private Sub TextSearchVersion_TextChanged() Handles TextSearchVersion.TextChanged
        If Not TextSearchVersion.IsDropDownOpen Then UpdateSearchLoaderVisibility()
    End Sub
    Private Sub UpdateSearchLoaderVisibility() Handles TextSearchVersion.DropDownClosed
        If PageType = ResourceTypes.Mod AndAlso (TextSearchVersion.Text.Contains(".") OrElse TextSearchVersion.Text.Contains("w")) Then
            ComboSearchLoader.Visibility = Visibility.Visible
            Grid.SetColumnSpan(TextSearchVersion, 1)
        Else
            ComboSearchLoader.Visibility = Visibility.Collapsed
            Grid.SetColumnSpan(TextSearchVersion, 2)
            ComboSearchLoader.SelectedIndex = 0
        End If
    End Sub

#End Region

    '安装已有整合包按钮
    Private Sub BtnSearchInstallModPack_Click(sender As Object, e As EventArgs) Handles BtnSearchInstallModPack.Click
        ModpackInstall()
    End Sub

End Class
