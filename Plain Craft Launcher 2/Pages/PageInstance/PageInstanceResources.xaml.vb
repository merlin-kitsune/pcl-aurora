Public Class PageInstanceResources
    Implements IRefreshable

#Region "初始化"

    Friend ReadOnly Kind As ResourceTypes
    Friend ReadOnly ResourceName As String
    Private ReadOnly SidebarAnimation As String

    Public Sub New()
        Me.New(ResourceTypes.Mod)
    End Sub

    Public Sub New(Category As ResourceTypes)
        Kind = Category
        SidebarAnimation = "Resource Sidebar " & Kind.ToString()
        ResourceName = If(Kind = ResourceTypes.Mod, "Mod", If(Kind = ResourceTypes.Shader, "光影包", "资源包"))
        InitializeComponent()
        '选择栏有自己的位移动画，不能让页面进出动画覆盖命名的 TransSelect。
        DisabledPageAnimControls.Add(CardSelect)
        If Kind = ResourceTypes.Mod Then Return
        PanLoad.Visibility = Visibility.Collapsed
        PanListBack.Opacity = 1
        BtnManageRelations.Visibility = Visibility.Collapsed
        BtnSelectEnable.Visibility = Visibility.Collapsed
        BtnSelectDisable.Visibility = Visibility.Collapsed
        BtnManageDownload.Text = "下载新资源"
        SearchBox.HintText = "搜索" & ResourceName & "名称 / 文件名 / 标签"
        LabEmptyTitle.Text = "尚未安装" & ResourceName
        LabEmptyDescription.Text = $"可以下载新的{ResourceName}，也可以从本地 ZIP 文件安装。"
        BtnHintDownload.Text = "下载新资源"
        BtnHintInstall.Text = "从文件安装"
        BtnHintOpen.Text = "打开文件夹"
    End Sub

    Private IsLoad As Boolean = False
    Public Sub PageOther_Loaded() Handles Me.Loaded

        If Kind = ResourceTypes.Mod AndAlso (FrmMain Is Nothing OrElse (FrmMain.PageLast.Page <> FormMain.PageType.ResourceDetail AndAlso FrmMain.PageLast.Page <> FormMain.PageType.ModRelations)) Then PanBack.ScrollToHome()
        AniControlEnabled += 1
        SelectedMods.Clear()
        If Kind = ResourceTypes.Mod Then
            ReloadModList()
        Else
            ReloadPacks()
        End If
        ChangeAllSelected(False)
        AniControlEnabled -= 1

        '非重复加载部分
        If IsLoad Then Return
        IsLoad = True

        If FrmMain IsNot Nothing Then AddHandler FrmMain.KeyDown, AddressOf FrmMain_KeyDown
        '调整按钮边距（这玩意儿没法从 XAML 改）
        For Each Btn As MyRadioButton In PanFilter.Children
            Btn.LabText.Margin = New Thickness(-2, 0, 8, 0)
        Next

    End Sub
    Friend RequestedInstance As McInstance
    Private MetadataDeferred As Boolean
    ''' <summary>
    ''' 刷新 Mod 列表。
    ''' </summary>
    Public Sub ReloadModList(Optional ForceReload As Boolean = False)
        If RequestedInstance IsNot PageInstanceLeft.Instance Then
            RequestedInstance = PageInstanceLeft.Instance
            PendingSelection = Nothing
            ForceReload = True
            SelectedMods.Clear()
            Filter = FilterType.All
            SearchBox.Text = ""
            PanBack.ScrollToHome()
        ElseIf LocalResourceLoader.State = LoadState.Finished AndAlso Not IsDisplaying(LocalResourceLoader.Output) Then
            '更新后目录时间戳可能已经写入，但扫描结果在切换实例期间被丢弃。
            ForceReload = True
        End If
        If Not LoaderRun(If(ForceReload, LoaderFolderRunType.ForceRun, LoaderFolderRunType.RunOnUpdated)) Then
            If LocalResourceLoader.State = LoadState.Finished Then
                SyncInteraction()
                If MetadataDeferred Then MetadataChanged(DisplayedMods, LocalResourceOnlineLoader.State <> LoadState.Loading)
            End If
            Return
        End If
        Logger.Info("已刷新 Mod 列表")
    End Sub
    '强制刷新
    Private Sub RefreshSelf() Implements IRefreshable.Refresh
        If Kind = ResourceTypes.Mod Then
            Refresh()
        Else
            ForcePackRefresh()
        End If
    End Sub
    Public Shared Sub Refresh()
        Try
            ResourceProject.Cache.Clear()
            ResourceVersion.ProjectFilesCache.Clear()
            Using UiDiagnostics.Track("清理 Mod 信息缓存")
                FileUtils.Delete(PathTemp & "Cache\LocalMod.json")
            End Using
            Logger.Info("由于点击刷新按钮，清理本地 Mod 信息缓存")
        Catch ex As Exception
            Logger.Warn(ex, "强制刷新时清理本地 Mod 信息缓存失败")
        End Try
        If FrmInstanceMod IsNot Nothing Then FrmInstanceMod.ReloadModList(True) '无需 Else，还没加载刷个鬼的新
        FrmInstanceLeft.ItemMod.Checked = True
        Hint("正在刷新……", Log:=False)
    End Sub

    Private Sub LoaderInit() Handles Me.Initialized
        If Kind <> ResourceTypes.Mod Then Return
        PageLoaderInit(Load, PanLoad, PanAllBack, Nothing, LocalResourceLoader, AddressOf LoadUIFromLoaderOutput, AutoRun:=False)
        AddHandler LocalResourceOnlineLoader.OnStateChangedUi,
        Sub(Loader, NewState, OldState)
            If NewState = LoadState.Loading OrElse Loader.State <> NewState Then Return
            MetadataChanged(LocalResourceOnlineLoader.Input.ModList, Completed:=True)
        End Sub
    End Sub
    '底栏在加载面板之外。保留选择，但未发布当前结果前不能对旧路径执行文件操作。
    Private Sub SyncInteraction() Handles Load.StateChanged
        If Kind <> ResourceTypes.Mod Then Return
        Dim Ready = LocalResourceLoader.State = LoadState.Finished AndAlso IsDisplaying(LocalResourceLoader.Output)
        PanAllBack.IsEnabled = Ready
        CardSelect.IsEnabled = Ready
    End Sub

    Private Sub Load_Click(sender As Object, e As MouseButtonEventArgs) Handles Load.Click
        If LocalResourceLoader.State = LoadState.Failed Then LoaderRun(LoaderFolderRunType.ForceRun)
    End Sub
    Public Function LoaderRun(Type As LoaderFolderRunType) As Boolean
        Return LoaderFolderRun(LocalResourceLoader, PageInstanceLeft.Instance.PathIndie & "mods\", Type)
    End Function

#End Region

#Region "UI 化"

    '操作以本次发布的数据为准，不能用屏幕内的控件数量代替筛选结果。
    Private DisplayedMods As New List(Of LocalResourceFile)
    Private ShowingMods As New List(Of LocalResourceFile)

    Friend Function IsDisplaying(Items As List(Of LocalResourceFile)) As Boolean
        Return DisplayedMods Is Items AndAlso RequestedInstance Is PageInstanceLeft.Instance
    End Function

    Private Sub LoadUIFromLoaderOutput()
        If LocalResourceLoader.Output Is Nothing Then Return
        If RequestedInstance IsNot Nothing AndAlso RequestedInstance IsNot PageInstanceLeft.Instance Then Return
        Try
            DisplayedMods = LocalResourceLoader.Output
            MetadataDeferred = False
            Dim Waiting = (Filter = FilterType.CanUpdate OrElse IsSearching) AndAlso LocalResourceOnlineLoader.State = LoadState.Loading
            '项目译名和可更新状态可能晚于文件列表到达。未确认的选择不参与底栏操作。
            If Waiting AndAlso PendingSelection Is Nothing Then
                PendingSelection = New HashSet(Of String)(SelectedMods)
                PendingOffset = If(PanBack.VerticalOffset > 0, CType(PanBack.VerticalOffset, Double?), Nothing)
            End If
            PendingSelection?.IntersectWith(DisplayedMods.Select(Function(m) m.EnabledName))
            Using UiDiagnostics.Track("Mod 列表呈现", DisplayedMods.Count)
                PanBack.Visibility = If(DisplayedMods.Any(), Visibility.Visible, Visibility.Collapsed)
                PanEmpty.Visibility = If(DisplayedMods.Any(), Visibility.Collapsed, Visibility.Visible)
                RebuildResults()
            End Using
            If Not Waiting Then PendingSelection = Nothing
        Catch ex As Exception
            Logger.Error(ex, "加载 Mod 列表 UI 失败")
        End Try
    End Sub

    Private PendingSelection As HashSet(Of String)
    Private PendingOffset As Double?
    Private Sub CancelScrollRestore(sender As Object, e As ScrollChangedEventArgs) Handles PanBack.ScrollChanged
        If e.VerticalChange <> 0 AndAlso e.ExtentHeightChange = 0 Then PendingOffset = Nothing
    End Sub
    Friend Sub MetadataChanged(Items As List(Of LocalResourceFile), Completed As Boolean)
        If LocalResourceLoader.Output IsNot Items OrElse DisplayedMods IsNot Items Then Return
        MetadataDeferred = RequestedInstance IsNot PageInstanceLeft.Instance
        If MetadataDeferred Then Return '回到同一实例时再合并筛选结果
        If IsSearching OrElse Filter = FilterType.CanUpdate Then
            RebuildResults(KeepToggled:=True)
        Else
            RefreshBars()
        End If
        If Completed Then PendingSelection = Nothing
    End Sub

    Private Function BindResourceRow(Index As Integer, OldRow As FrameworkElement) As FrameworkElement
        Dim Entry = ShowingMods(Index)
        Dim Item = TryCast(OldRow, MyLocalModItem)
        AniControlEnabled += 1
        Try
            If Item Is Nothing OrElse Item.Entry.File.FullName <> Entry.File.FullName OrElse
               (Kind <> ResourceTypes.Mod AndAlso Item.Entry IsNot Entry) Then
                Item = New MyLocalModItem With {.OwnerPage = Me, .SnapsToDevicePixels = True, .ButtonHandler = AddressOf BindRowActions}
                AddHandler Item.Changed, AddressOf CheckChanged
                AddHandler Item.Click, Sub(ss As MyLocalModItem, ee As EventArgs) ss.Checked = Not ss.Checked
            End If
            If Item.Entry IsNot Entry Then Item.Entry = Entry
            Item.Checked = SelectedMods.Contains(Entry.EnabledName)
            Return Item
        Finally
            AniControlEnabled -= 1
        End Try
    End Function

    Private Sub BindRowActions(sender As MyLocalModItem, e As EventArgs)
        '图标按钮
        Dim BtnOpen As New MyIconButton With {.LogoScale = 1.05, .Logo = Logo.IconButtonOpen, .Tag = sender}
        BtnOpen.ToolTip = "打开文件位置"
        AddHandler BtnOpen.Click, AddressOf Open_Click
        Dim BtnCont As New MyIconButton With {.LogoScale = 1, .Logo = Logo.IconButtonInfo, .Tag = sender}
        BtnCont.ToolTip = "详情"
        AddHandler BtnCont.Click, AddressOf Info_Click
        AddHandler sender.MouseRightButtonUp, AddressOf Info_Click
        Dim BtnDelete As New MyIconButton With {.LogoScale = 1, .Logo = Logo.IconButtonDelete, .Tag = sender}
        BtnDelete.ToolTip = "删除"
        AddHandler BtnDelete.Click, AddressOf Delete_Click
        If Kind <> ResourceTypes.Mod Then
            sender.Buttons = If(DirectCast(sender.Entry, LocalPack).Fingerprint Is Nothing, {BtnCont, BtnOpen}, {BtnCont, BtnOpen, BtnDelete})
            Return
        End If
        Dim BtnED As New MyIconButton With {.LogoScale = 1, .Logo = If(sender.Entry.IsEnabled, Logo.IconButtonStop, Logo.IconButtonCheck), .Tag = sender}
        BtnED.ToolTip = If(sender.Entry.IsEnabled, "禁用", "启用")
        AddHandler BtnED.Click, AddressOf ED_Click
        sender.Buttons = {BtnCont, BtnOpen, BtnED, BtnDelete}
    End Sub

    ''' <summary>
    ''' 刷新整个 UI。
    ''' </summary>
    Public Sub RefreshUI(Optional KeepToggled As Boolean = False)
        If PanList Is Nothing Then Return
        Dim Results = If(IsSearching, SearchResult, DisplayedMods)
        If KeepToggled AndAlso (Filter = FilterType.Enabled OrElse Filter = FilterType.Disabled) Then
            '仅补充在线信息时，已在本次筛选中手动启停的行继续保留（#4992）。
            Dim Previous As New HashSet(Of LocalResourceFile)(ShowingMods)
            ShowingMods = Results.Where(Function(m) CanPassFilter(m) OrElse Previous.Contains(m)).ToList()
        Else
            ShowingMods = Results.Where(AddressOf CanPassFilter).ToList()
        End If
        SelectedMods.IntersectWith(ShowingMods.Select(Function(m) m.EnabledName))
        RenderMods()
    End Sub

    Private Sub RenderMods()
        PanList.Visibility = If(ShowingMods.Any(), Visibility.Visible, Visibility.Collapsed)
        PanList.SetRows(ShowingMods.Count, 44, AddressOf BindResourceRow)
        RefreshBars()
    End Sub

    ''' <summary>
    ''' 刷新顶栏和底栏显示。
    ''' </summary>
    Public Sub RefreshBars()

        '-----------------
        ' 顶部栏
        '-----------------

        '计数
        Dim AnyCount As Integer = 0
        Dim EnabledCount As Integer = 0
        Dim UpdateCount As Integer = 0
        For Each ModItem In If(IsSearching, SearchResult, DisplayedMods)
            AnyCount += 1
            If ModItem.HasUpdate Then UpdateCount += 1
            If ModItem.IsEnabled Then EnabledCount += 1
        Next
        Dim DisabledCount As Integer = AnyCount - EnabledCount
        '显示
        BtnFilterAll.Text = If(IsSearching, "搜索结果", "全部") & $" ({AnyCount})"
        BtnFilterCanUpdate.Text = $"可更新 ({UpdateCount})"
        BtnFilterCanUpdate.Visibility = If(Filter = FilterType.CanUpdate OrElse UpdateCount > 0, Visibility.Visible, Visibility.Collapsed)
        BtnFilterEnabled.Text = $"启用 ({EnabledCount})"
        BtnFilterEnabled.Visibility = If(Filter = FilterType.Enabled OrElse (EnabledCount > 0 AndAlso EnabledCount < AnyCount), Visibility.Visible, Visibility.Collapsed)
        BtnFilterDisabled.Text = $"禁用 ({DisabledCount})"
        BtnFilterDisabled.Visibility = If(Filter = FilterType.Disabled OrElse DisabledCount > 0, Visibility.Visible, Visibility.Collapsed)

        '-----------------
        ' 底部栏
        '-----------------

        '计数
        Dim NewCount As Integer = SelectedMods.Count
        Dim Selected = NewCount > 0
        If Selected Then LabSelect.Text = $"已选择 {NewCount} 个文件" '取消所有选择时不更新数字
        '按钮可用性
        If Selected Then
            Dim HasUpdate As Boolean = False
            Dim HasEnabled As Boolean = False
            Dim HasDisabled As Boolean = False
            For Each ModEntity In DisplayedMods
                If Not SelectedMods.Contains(ModEntity.EnabledName) Then Continue For
                If ModEntity.HasUpdate Then HasUpdate = True
                If ModEntity.IsEnabled Then HasEnabled = True
                If Not ModEntity.IsEnabled Then HasDisabled = True
            Next
            If Kind <> ResourceTypes.Mod Then
                BtnSelectDelete.IsEnabled = DisplayedMods.OfType(Of LocalPack)().Any(Function(p) SelectedMods.Contains(p.EnabledName) AndAlso p.Fingerprint IsNot Nothing)
            End If
            BtnSelectDisable.IsEnabled = HasEnabled
            BtnSelectEnable.IsEnabled = HasDisabled
            BtnSelectUpdate.IsEnabled = HasUpdate
        End If
        '更新显示状态
        If AniControlEnabled = 0 Then
            PanListBack.Margin = New Thickness(0, 0, 0, If(Selected, 95, 15))
            If Selected Then
                '仅在数量增加时播放出现/跳跃动画
                If BottomBarShownCount >= NewCount Then
                    BottomBarShownCount = NewCount
                    Return
                Else
                    BottomBarShownCount = NewCount
                End If
                '出现/跳跃动画
                CardSelect.Visibility = Visibility.Visible
                AniStart({
                    AaOpacity(CardSelect, 1 - CardSelect.Opacity, 60),
                    AaTranslateY(CardSelect, -27 - TransSelect.Y, 120, Ease:=New AniEaseOutFluent(AniEasePower.Weak)),
                    AaTranslateY(CardSelect, 3, 150, 120, Ease:=New AniEaseInoutFluent(AniEasePower.Weak)),
                    AaTranslateY(CardSelect, -1, 90, 270, Ease:=New AniEaseInoutFluent(AniEasePower.Weak))
                }, SidebarAnimation)
            Else
                '不重复播放隐藏动画
                If BottomBarShownCount = 0 Then Return
                BottomBarShownCount = 0
                '隐藏动画
                AniStart({
                    AaOpacity(CardSelect, -CardSelect.Opacity, 90),
                    AaTranslateY(CardSelect, -10 - TransSelect.Y, 90, Ease:=New AniEaseInFluent(AniEasePower.Weak)),
                    AaCode(Sub() CardSelect.Visibility = Visibility.Collapsed, After:=True)
                }, SidebarAnimation)
            End If
        Else
            AniStop(SidebarAnimation)
            BottomBarShownCount = NewCount
            If Selected Then
                CardSelect.Visibility = Visibility.Visible
                CardSelect.Opacity = 1
                TransSelect.Y = -25
            Else
                CardSelect.Visibility = Visibility.Collapsed
                CardSelect.Opacity = 0
                TransSelect.Y = -10
            End If
        End If
    End Sub
    Private BottomBarShownCount As Integer = 0

#End Region

#Region "管理"

    ''' <summary>
    ''' 打开 Mods 文件夹。
    ''' </summary>
    Private Sub BtnManageOpen_Click(sender As Object, e As EventArgs) Handles BtnManageOpen.Click, BtnHintOpen.Click
        Try
            Dim Root = PageInstanceLeft.Instance.PathIndie
            Dim Folder = If(Kind = ResourceTypes.Mod, Path.Combine(Root, "mods"), VerifiedPackFolder(PageInstanceLeft.Instance, Kind, PackLocation))
            DirectoryUtils.Create(Folder)
            OpenExplorer(Folder & "\")
        Catch ex As Exception
            Logger.Error(ex, If(Kind = ResourceTypes.Mod, "打开 Mod 文件夹失败", "打开" & ResourceName & "文件夹失败"), If(Kind = ResourceTypes.Mod, LogBehavior.Alert, LogBehavior.Toast))
        End Try
    End Sub

    ''' <summary>
    ''' 全选。
    ''' </summary>
    Private Sub BtnManageSelectAll_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnManageSelectAll.Click
        ChangeAllSelected(SelectedMods.Count < ShowingMods.Count)
    End Sub

    ''' <summary>
    ''' 安装 Mod。
    ''' </summary>
    Private Sub BtnManageInstall_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnManageInstall.Click, BtnHintInstall.Click
        If Kind <> ResourceTypes.Mod Then
            InstallPacks()
            Return
        End If
        Dim FileList = Dialogs.SelectFile("选择要安装的 Mod", True, filter:={({"jar", "litemod", "disabled", "old"}, "Mod 文件")})
        If Not FileList.Any Then Return
        InstallMods(FileList)
    End Sub
    ''' <summary>
    ''' 尝试安装 Mod。
    ''' 返回输入的文件是否为一个 Mod 文件，仅用于判断拖拽行为。
    ''' </summary>
    Public Shared Function InstallMods(FilePathList As IEnumerable(Of String)) As Boolean
        Dim Extension As String = PathUtils.GetExtension(FilePathList.First)
        '检查文件扩展名
        If Not {"jar", "litemod", "disabled", "old"}.Any(Function(t) t = Extension) Then Return False
        Logger.Info("文件为 jar/litemod 格式，尝试作为 Mod 安装")
        '检查回收站：回收站中的文件有错误的文件名
        If FilePathList.First.Contains(":\$RECYCLE.BIN\") Then
            Hint("请先将文件从回收站还原，再尝试安装！", HintType.Red)
            Return True
        End If
        '获取并检查目标版本
        Dim Instance As McInstance = McInstanceSelected
        If FrmMain.PageCurrent = FormMain.PageType.InstanceSetup Then Instance = PageInstanceLeft.Instance
        If FrmMain.PageCurrent = FormMain.PageType.InstanceSelect OrElse Instance Is Nothing OrElse Not Instance.Modable Then
            '正在选择版本，或当前版本不能安装 Mod
            Hint("若要安装 Mod，请先选择一个可以安装 Mod 的版本！")
        ElseIf Not (FrmMain.PageCurrent = FormMain.PageType.InstanceSetup AndAlso FrmMain.PageCurrentSub = FormMain.PageSubType.InstanceMod) Then
            '未处于 Mod 管理页面
            If MyMsgBox($"是否要将这{If(FilePathList.IsSingle, "个", "些")}文件作为 Mod 安装到 {Instance.Name}？", "Mod 安装确认", "确定", "取消") = 1 Then GoTo Install
        Else
            '处于 Mod 管理页面
Install:
            If ModpackManager.BlocksWrite(Instance.PathIndie) Then
                Hint("请先完成或恢复整合包更新。", HintType.Red)
                Return True
            End If
            Try
                For Each ModFile In FilePathList
                    Dim NewFileName = (New LocalResourceFile(ModFile)).EnabledName
                    If Not NewFileName.Contains(".") Then NewFileName += ".jar" '#4227
                    NewFileName = Instance.PathIndie & "mods\" & NewFileName
                    If PathUtils.IsSame(ModFile, NewFileName) Then Continue For '防止安装相同文件导致文件被删除
                    FileUtils.Delete(NewFileName, True)
                    FileUtils.Copy(ModFile, NewFileName)
                Next
                If FilePathList.IsSingle Then
                    Hint($"已安装 {(New LocalResourceFile(FilePathList.First)).EnabledName}！", HintType.Green)
                Else
                    Hint($"已安装 {FilePathList.Count} 个 Mod！", HintType.Green)
                End If
                '刷新列表
                If FrmMain.PageCurrent = FormMain.PageType.InstanceSetup AndAlso FrmMain.PageCurrentSub = FormMain.PageSubType.InstanceMod Then
                    LoaderFolderRun(LocalResourceLoader, Instance.PathIndie & "mods\", LoaderFolderRunType.ForceRun)
                End If
            Catch ex As Exception
                Logger.Error(ex, "复制 Mod 文件失败", LogBehavior.Alert)
            End Try
        End If
        Return True
    End Function

    ''' <summary>
    ''' 下载 Mod。
    ''' </summary>
    Private Sub BtnManageDownload_Click(sender As Object, e As MouseButtonEventArgs) Handles BtnManageDownload.Click, BtnHintDownload.Click
        Dim Destination = If(Kind = ResourceTypes.Mod, FormMain.PageSubType.DownloadMod,
            If(Kind = ResourceTypes.Shader, FormMain.PageSubType.DownloadShader, FormMain.PageSubType.DownloadResourcePack))
        FrmMain.PageChange(New FormMain.PageStackData With {.Page = FormMain.PageType.Download,
            .DownloadTarget = New PageResource.InstanceDownload(PageInstanceLeft.Instance, Kind, SearchBox.Text, PackLocation)}, Destination)
    End Sub

    Private Sub ShowRelations() Handles BtnManageRelations.Click
        If Kind <> ResourceTypes.Mod OrElse RequestedInstance IsNot PageInstanceLeft.Instance OrElse Not PanAllBack.IsEnabled Then Return
        FrmMain.PageChange(FormMain.PageType.ModRelations)
    End Sub

#End Region

#Region "选择"

    '选择的 Mod 的路径（不含 .disabled 和 .old）
    Friend SwipeStart As Integer, SwipeEnd As Integer
    Friend IsSwiping As Boolean, SwipeToState As Boolean
    Private ReadOnly SelectedMods As New HashSet(Of String)(StringComparer.Ordinal)

    '单项切换选择状态
    Public Sub CheckChanged(sender As MyLocalModItem, e As RouteEventArgs)
        If AniControlEnabled <> 0 Then Return
        PendingSelection = Nothing
        '更新选择了的内容
        Dim SelectedKey As String = sender.Entry.EnabledName
        If sender.Checked Then
            If Not SelectedMods.Contains(SelectedKey) Then SelectedMods.Add(SelectedKey)
        Else
            SelectedMods.Remove(SelectedKey)
        End If
        RefreshBars()
    End Sub

    '切换所有项的选择状态
    Private Sub ChangeAllSelected(Value As Boolean)
        PendingSelection = Nothing
        SelectedMods.Clear()
        '刚启停的 Mod 仍保留在原位置（#4992），以正在显示的数据为准。
        If Value Then SelectedMods.UnionWith(ShowingMods.Select(Function(m) m.EnabledName))
        ApplySelection()
    End Sub

    Friend Function RowIndex(Entry As LocalResourceFile) As Integer
        Return ShowingMods.FindIndex(Function(m) m Is Entry)
    End Function

    Friend Sub SwipeSelect(First As Integer, Last As Integer, Value As Boolean)
        PendingSelection = Nothing
        For Index = Math.Max(First, 0) To Math.Min(Last, ShowingMods.Count - 1)
            If Value Then
                SelectedMods.Add(ShowingMods(Index).EnabledName)
            Else
                SelectedMods.Remove(ShowingMods(Index).EnabledName)
            End If
        Next
        ApplySelection()
    End Sub

    Private Sub ApplySelection()
        AniControlEnabled += 1
        Try
            For Each Item As MyLocalModItem In PanList.Children
                Item.Checked = SelectedMods.Contains(Item.Entry.EnabledName)
            Next
        Finally
            AniControlEnabled -= 1
        End Try
        RefreshBars()
    End Sub
    Private Sub UnselectedAllWithAnimation() Handles Me.PageExit
        CardSelect.IsHitTestVisible = True
        IsSwiping = False
        Dim CacheAniControlEnabled = AniControlEnabled
        AniControlEnabled = 0
        ChangeAllSelected(False)
        AniControlEnabled += CacheAniControlEnabled
    End Sub
    Private Sub FrmMain_KeyDown(sender As Object, e As KeyEventArgs) '监听自己的事件的话进入页面后不点击右侧控件就没办法监听到事件 (#4311)
        If FrmMain.PageRight IsNot Me OrElse Not PanAllBack.IsEnabled Then Return
        If My.Computer.Keyboard.CtrlKeyDown AndAlso e.Key = Key.A Then ChangeAllSelected(True)
    End Sub
    Private Sub SearchBox_PreviewKeyDown(sender As Object, e As KeyEventArgs) Handles SearchBox.PreviewKeyDown
        'Ctrl + A 会被搜索框捕获，导致无法全选，所以在按下 Ctrl + A 时转移焦点以便捕获
        If SearchBox.Text.Any Then Return
        If My.Computer.Keyboard.CtrlKeyDown AndAlso e.Key = Key.A Then PanBack.Focus()
    End Sub

#End Region

#Region "筛选"

    Private _Filter As FilterType = FilterType.All
    Public Property Filter As FilterType
        Get
            Return _Filter
        End Get
        Set(value As FilterType)
            If _Filter = value Then Return
            PendingSelection = Nothing
            _Filter = value
            Select Case value
                Case FilterType.All
                    BtnFilterAll.Checked = True
                Case FilterType.Enabled
                    BtnFilterEnabled.Checked = True
                Case FilterType.Disabled
                    BtnFilterDisabled.Checked = True
                Case Else
                    BtnFilterCanUpdate.Checked = True
            End Select
            RefreshUI()
        End Set
    End Property
    Public Enum FilterType As Integer
        All = 0
        Enabled = 1
        Disabled = 2
        CanUpdate = 3
    End Enum

    ''' <summary>
    ''' 检查该 Mod 项是否符合当前筛选的类别。
    ''' </summary>
    Private Function CanPassFilter(CheckingMod As LocalResourceFile) As Boolean
        Select Case Filter
            Case FilterType.All
                Return True
            Case FilterType.Enabled
                Return CheckingMod.IsEnabled
            Case FilterType.Disabled
                Return Not CheckingMod.IsEnabled
            Case FilterType.CanUpdate
                Return CheckingMod.HasUpdate
            Case Else
                Return False
        End Select
    End Function

    '点击筛选项触发的改变
    Private Sub ChangeFilter(sender As MyRadioButton, raiseByMouse As Boolean) Handles BtnFilterAll.Check, BtnFilterCanUpdate.Check, BtnFilterDisabled.Check, BtnFilterEnabled.Check
        Filter = sender.Tag
    End Sub

#End Region

#Region "下边栏"

    '启用 / 禁用
    Private Sub BtnSelectED_Click(sender As MyIconTextButton, e As RouteEventArgs) Handles BtnSelectEnable.Click, BtnSelectDisable.Click
        If Kind <> ResourceTypes.Mod Then Return
        EDMods(DisplayedMods.Where(Function(m) SelectedMods.Contains(m.EnabledName)),
               Not sender.Equals(BtnSelectDisable))
        ChangeAllSelected(False)
    End Sub
    Private Sub EDMods(ModList As IEnumerable(Of LocalResourceFile), IsEnable As Boolean)
        If ModpackManager.BlocksWrite(PageInstanceLeft.Instance.PathIndie) Then
            Hint("请先完成或恢复整合包更新。", HintType.Red)
            Return
        End If
        Dim IsSuccessful As Boolean = True
        For Each ModE In ModList.ToList
            Dim ModEntity = ModE '仅用于去除迭代变量无法修改的限制
            Dim NewPath As String = Nothing
            If ModEntity.IsEnabled AndAlso Not IsEnable Then
                '禁用
                NewPath = PathUtils.RemoveExtendedPrefix(ModEntity.File.FullName) & If(FileUtils.Exists(ModEntity.File.FullName & ".old"), ".old", ".disabled")
            ElseIf Not ModEntity.IsEnabled AndAlso IsEnable Then
                '启用
                NewPath = ModEntity.EnabledFullName
            Else
                Continue For
            End If
            '重命名
            Try
                If FileUtils.Exists(NewPath) Then
                    If FileUtils.Exists(ModEntity.File.FullName) Then
                        '同时存在两个名称的 Mod
                        If CryptographyUtils.ComputeFileHash(ModEntity.File.FullName) <> CryptographyUtils.ComputeFileHash(NewPath) Then
                            MyMsgBox($"目前同时存在启用和禁用的两个 Mod 文件：{vbCrLf} - {PathUtils.GetLastPart(NewPath)}{vbCrLf} - {ModEntity.File.Name}{vbCrLf}{vbCrLf}注意，这两个文件的内容并不相同。{vbCrLf}在手动删除或重命名其中一个文件后，才能继续操作。", "存在文件冲突")
                            Continue For
                        End If
                    Else
                        '已经重命名过了
                        Logger.Warn("Mod 的状态已被切换")
                        Continue For
                    End If
                End If
                FileUtils.Move(ModEntity.File.FullName, NewPath)
            Catch ex As FileNotFoundException
                Logger.Error(ex, $"未找到需要重命名的 Mod（{If(ModEntity.File.FullName, "null")}）")
                ReloadModList(True)
                Return
            Catch ex As Exception
                Logger.Warn(ex, $"重命名 Mod 失败（{If(ModEntity.File.FullName, "null")}）")
                IsSuccessful = False
            End Try
            '更改 Loader 中的列表
            Dim NewModEntity As New LocalResourceFile(NewPath)
            NewModEntity.FromJson(ModEntity.ToJson)
            If DisplayedMods.Contains(ModEntity) Then
                Dim IndexOfLoader As Integer = DisplayedMods.IndexOf(ModEntity)
                DisplayedMods.RemoveAt(IndexOfLoader)
                DisplayedMods.Insert(IndexOfLoader, NewModEntity)
            End If
            If SearchResult IsNot Nothing AndAlso SearchResult.Contains(ModEntity) Then '#4862
                Dim IndexOfResult As Integer = SearchResult.IndexOf(ModEntity)
                SearchResult.Remove(ModEntity)
                SearchResult.Insert(IndexOfResult, NewModEntity)
            End If
            Dim IndexOfUi = RowIndex(ModEntity)
            If IndexOfUi >= 0 Then ShowingMods(IndexOfUi) = NewModEntity
        Next
        If IsSuccessful Then
            RenderMods()
        Else
            Hint("由于文件被占用，Mod 的状态切换失败，请尝试关闭正在运行的游戏后再试！", HintType.Red)
            ReloadModList(True)
        End If
        LoaderRun(LoaderFolderRunType.UpdateOnly)
    End Sub

    '更新
    Private Sub BtnSelectUpdate_Click() Handles BtnSelectUpdate.Click
        Dim UpdateList As List(Of LocalResourceFile) = DisplayedMods.Where(Function(m) SelectedMods.Contains(m.EnabledName) AndAlso m.HasUpdate).ToList()
        If Not UpdateList.Any() Then Return
        UpdateMods(UpdateList)
        ChangeAllSelected(False)
    End Sub
    ''' <summary>
    ''' 记录正在进行 Mod 更新的 mods 文件夹路径。
    ''' </summary>
    Friend Shared ReadOnly UpdatingInstanceModFolders As New ConcurrentDictionary(Of String, Byte)(StringComparer.OrdinalIgnoreCase)
    Friend Shared Function BuildUpdatedModFileName(Entry As LocalResourceFile, TranslateStyle As Integer) As String
        '确认更新后的文件名
        Dim OrigStem As String = PathUtils.GetFileNameWithoutExtension(Entry.ProjectVersion.FileName)
        Dim CurrentReplaceName = OrigStem
        Dim NewestReplaceName = PathUtils.GetFileNameWithoutExtension(Entry.UpdateFile.FileName)
        Dim CurrentSegs = CurrentReplaceName.Split("-"c).ToList()
        Dim NewestSegs = NewestReplaceName.Split("-"c).ToList()
        Dim Shortened As Boolean = False
        Do While True '移除前导相同部分（不能移除所有相同项，这会导致例如 1.2-forge-2 和 1.3-forge-3 中间的 forge 被去掉，导致尝试替换 1.2-2）
            If Not CurrentSegs.Any() OrElse Not NewestSegs.Any() Then Exit Do
            If CurrentSegs.First <> NewestSegs.First Then Exit Do
            CurrentSegs.RemoveAt(0)
            NewestSegs.RemoveAt(0)
            Shortened = True
        Loop
        Do While True '移除后导相同部分
            If Not CurrentSegs.Any() OrElse Not NewestSegs.Any() Then Exit Do
            If CurrentSegs.Last <> NewestSegs.Last Then Exit Do
            CurrentSegs.RemoveAt(CurrentSegs.Count - 1)
            NewestSegs.RemoveAt(NewestSegs.Count - 1)
            Shortened = True
        Loop
        If Shortened AndAlso CurrentSegs.Any() AndAlso NewestSegs.Any() Then
            CurrentReplaceName = CurrentSegs.Join("-")
            NewestReplaceName = NewestSegs.Join("-")
        End If
        Dim LocalName As String = Entry.File.Name
        Dim DisabledSuffix As String = ""
        If LocalName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) Then
            DisabledSuffix = LocalName.Substring(LocalName.Length - 9)
        ElseIf LocalName.EndsWith(".old", StringComparison.OrdinalIgnoreCase) Then
            DisabledSuffix = LocalName.Substring(LocalName.Length - 4)
        End If
        Dim EnabledPart As String = If(DisabledSuffix.Length > 0, LocalName.Substring(0, LocalName.Length - DisabledSuffix.Length), LocalName)
        Dim ModExt As String = Path.GetExtension(EnabledPart)
        Dim Stem As String = If(ModExt.Length > 0, EnabledPart.Substring(0, EnabledPart.Length - ModExt.Length), EnabledPart)
        If TranslateStyle < 0 OrElse TranslateStyle > 3 Then
            Return Stem.Replace(CurrentReplaceName, NewestReplaceName) & ModExt & DisabledSuffix
        End If
        Dim ChineseName As String = Entry.Project?.GetSafeChineseFileName(ForMod:=True)
        If String.IsNullOrEmpty(ChineseName) Then
            Return Stem.Replace(CurrentReplaceName, NewestReplaceName) & ModExt & DisabledSuffix
        End If
        '先剥离同 Mod 旧的已知 PCL 中文名格式，再做版本段替换并统一套用目标档位与 ~ 清洗，
        '避免短差异串（如数字）误改中文名或叠出双前缀。
        Dim CleanStem As String = Stem
        Dim BracketPrefix As String = $"[{ChineseName}]"
        Dim CnBracketPrefix As String = $"【{ChineseName}】"
        Dim DashPrefix As String = $"{ChineseName}-"
        Dim LegacyExtSuffix As String = $"{ModExt}-{ChineseName}"
        Dim DashSuffix As String = $"-{ChineseName}"
        If CleanStem.StartsWith(CnBracketPrefix, StringComparison.Ordinal) Then
            CleanStem = CleanStem.Substring(CnBracketPrefix.Length).TrimStart(" "c)
        ElseIf CleanStem.StartsWith(BracketPrefix, StringComparison.Ordinal) Then
            CleanStem = CleanStem.Substring(BracketPrefix.Length).TrimStart(" "c)
        ElseIf CleanStem.StartsWith(DashPrefix, StringComparison.Ordinal) AndAlso Not OrigStem.StartsWith(DashPrefix, StringComparison.Ordinal) Then
            CleanStem = CleanStem.Substring(DashPrefix.Length)
        End If
        If ModExt.Length > 0 AndAlso CleanStem.EndsWith(LegacyExtSuffix, StringComparison.OrdinalIgnoreCase) Then
            CleanStem = CleanStem.Substring(0, CleanStem.Length - LegacyExtSuffix.Length)
        ElseIf CleanStem.EndsWith(DashSuffix, StringComparison.Ordinal) AndAlso Not OrigStem.EndsWith(DashSuffix, StringComparison.Ordinal) Then
            CleanStem = CleanStem.Substring(0, CleanStem.Length - DashSuffix.Length)
        End If
        If String.IsNullOrWhiteSpace(CleanStem) Then
            Return (Stem.Replace(CurrentReplaceName, NewestReplaceName) & ModExt & DisabledSuffix).Replace("~", "-")
        End If
        CleanStem = CleanStem.Replace(CurrentReplaceName, NewestReplaceName)
        Dim Formatted As String
        Select Case TranslateStyle
            Case 0
                Formatted = $"【{ChineseName}】{CleanStem}{ModExt}{DisabledSuffix}"
            Case 1
                Formatted = $"[{ChineseName}] {CleanStem}{ModExt}{DisabledSuffix}"
            Case 2
                Formatted = $"{ChineseName}-{CleanStem}{ModExt}{DisabledSuffix}"
            Case 3
                Formatted = $"{CleanStem}-{ChineseName}{ModExt}{DisabledSuffix}"
            Case Else
                Return Stem.Replace(CurrentReplaceName, NewestReplaceName) & ModExt & DisabledSuffix
        End Select
        Return Formatted.Replace("~", "-")
    End Function
    Public Sub UpdateMods(ModList As IEnumerable(Of LocalResourceFile), Optional Confirmed As Boolean = False)
        If Kind <> ResourceTypes.Mod Then
            StartPackUpdates(ModList.OfType(Of LocalPack)().Where(Function(p) p.HasUpdate).ToList(), Confirmed)
            Return
        End If
        Dim Target = PageInstanceLeft.Instance
        '更新前警告
        If Not Settings.Get(Of Boolean)("HintUpdateMod") OrElse ModList.Count >= 15 Then
            If MyMsgBox($"新版本 Mod 可能不兼容旧存档或者其他 Mod，这可能导致游戏崩溃，甚至永久损坏存档！{vbCrLf}如果你在游玩整合包，请千万不要自行更新 Mod！{vbCrLf}{vbCrLf}在更新前，请先备份存档，并检查 Mod 的更新日志。{vbCrLf}如果更新后出现问题，你也可以在回收站找回更新前的 Mod。", "Mod 更新警告", "我已了解风险，继续更新", "取消", IsWarn:=True) = 1 Then
                Settings.Set("HintUpdateMod", True)
            Else
                Return
            End If
        End If
        If Target IsNot PageInstanceLeft.Instance OrElse Not PanAllBack.IsEnabled Then Return
        Dim Preparation = UiDiagnostics.Track("准备 Mod 更新", ModList.Count())
        Try
            '构造下载信息
            ModList = ModList.Where(Function(m) m.UpdateFile IsNot Nothing AndAlso m.UpdateFile.DownloadAvailable).ToList() '防止刷新影响迭代器
            If Not ModList.Any() Then Return
            Dim FileList As New List(Of NetFile)
            Dim FileCopyList As New Dictionary(Of String, String)
            Dim TranslateStyle As Integer = Settings.Get(Of Integer)("ToolDownloadTranslateV2")
            For Each Entry As LocalResourceFile In ModList
                Dim File As ResourceVersion = Entry.UpdateFile
                '添加到下载列表
                Dim TargetName As String = BuildUpdatedModFileName(Entry, TranslateStyle)
                Dim TempAddress As String = PathTemp & "mods\" & TargetName '需要下载到 mods 文件夹，以便重复文件检查时识别
                Dim RealAddress As String = Path.Combine(PathUtils.RemoveLastPart(Entry.File.FullName), TargetName)
                FileList.Add(File.ToNetFile(TempAddress, ResourceVersion.DownloadReason.Update, PageInstanceLeft.Instance.Version.VanillaName, PageInstanceLeft.Instance.Version.ModLoaders))
                FileCopyList(TempAddress) = RealAddress
            Next
            '构造加载器
            Dim InstallLoaders As New List(Of LoaderBase)
            Dim FinishedFileNames As New List(Of String)
            InstallLoaders.Add(New LoaderDownload("下载新版 Mod 文件", FileList) With {.ProgressWeight = ModList.Count * 1.5}) '每个 Mod 需要 1.5s
            InstallLoaders.Add(New LoaderTask(Of Integer, Integer)("替换旧版 Mod 文件",
            Sub(ReplaceTask)
                Dim Token = ReplaceTask.CreateCancellationToken()
                Using UiDiagnostics.Track("检查旧 Mod 文件占用", ModList.Count)
                    PackDirectory.WaitForDeleteSharing(ModList.Select(Function(Entry) Entry.File.FullName), Token)
                End Using
                Token.ThrowIfCancellationRequested()
                Try
                    Using UiDiagnostics.Track("旧 Mod 移至回收站", ModList.Count())
                        For Each Entry As LocalResourceFile In ModList
                            If FileUtils.Exists(Entry.File.FullName) Then
                                FileUtils.Delete(Entry.File.FullName, True)
                            Else
                                Logger.Warn($"未找到更新前的 Mod 文件，跳过对它的删除：{Entry.File.FullName}")
                            End If
                        Next
                    End Using
                    Using UiDiagnostics.Track("写入新版 Mod", FileCopyList.Count)
                        For Each Entry As KeyValuePair(Of String, String) In FileCopyList
                            If DirectoryUtils.Exists(PathUtils.RemoveLastPart(Entry.Value)) Then
                                FileUtils.Move(Entry.Key, Entry.Value)
                                FinishedFileNames.Add(PathUtils.GetLastPart(Entry.Value))
                            Else
                                Logger.Warn($"更新后的目标文件夹已被删除：{Entry.Value}")
                            End If
                        Next
                    End Using
                Catch ex As OperationCanceledException
                    Logger.Warn(ex, "替换旧版 Mod 文件时被主动取消")
                End Try
            End Sub))
            '结束处理
            Dim Loader As New LoaderCombo(Of IEnumerable(Of LocalResourceFile))("Mod 更新：" & PageInstanceLeft.Instance.Name, InstallLoaders)
            Dim PathMods As String = PageInstanceLeft.Instance.PathIndie & "mods\"
            AddHandler Loader.OnStateChangedUi,
            Sub(Sender, NewState, OldState)
                If NewState = LoadState.Loading Then Return
                UpdatingInstanceModFolders.TryRemove(PathMods, Nothing)
                '结果提示
                Select Case NewState
                    Case LoadState.Finished
                        Select Case FinishedFileNames.Count
                            Case 0 '一般是由于 Mod 文件被占用，然后玩家主动取消
                                Logger.Info($"没有 Mod 被成功更新")
                            Case 1
                                Hint($"已成功更新 {FinishedFileNames.Single}！", HintType.Green)
                            Case Else
                                Hint($"已成功更新 {FinishedFileNames.Count} 个 Mod！", HintType.Green)
                        End Select
                    Case LoadState.Failed
                        Hint("Mod 更新失败：" & Loader.Error.GetDisplay(False), HintType.Red)
                    Case LoadState.Canceled
                        Hint("Mod 更新已中止！", HintType.Blue)
                    Case Else
                        Return
                End Select
                Logger.Info($"已从正在进行 Mod 更新的文件夹列表移除：{PathMods}")
                '清理缓存
                RunInNewThread(
                Sub()
                    Try
                        For Each TempFile In FileCopyList.Keys
                            FileUtils.Delete(TempFile)
                        Next
                    Catch ex As Exception
                        Logger.Warn(ex, "清理 Mod 更新缓存失败")
                    End Try
                End Sub, "Clean Mod Update Cache", ThreadPriority.BelowNormal)
            End Sub
            '启动加载器
            Logger.Info($"开始更新 {ModList.Count} 个 Mod：{ModList.Select(Function(m) m.File.Name).Join("，")}")
            If ModpackManager.BlocksWrite(Target.PathIndie) OrElse Not UpdatingInstanceModFolders.TryAdd(PathMods, 0) Then
                Hint("此实例的 Mod 正在更新中")
                Return
            End If
            Try
                Loader.Start()
            Catch
                UpdatingInstanceModFolders.TryRemove(PathMods, Nothing)
                Throw
            End Try
            LoaderTaskbarAdd(Loader)
            FrmMain.BtnExtraDownload.ShowRefresh()
            FrmMain.BtnExtraDownload.Ribble()
            ReloadModList(True)
        Catch ex As Exception
            Logger.Warn(ex, "初始化 Mod 更新失败")
        Finally
            Preparation.Dispose()
        End Try
    End Sub

    '删除
    Private Sub BtnSelectDelete_Click() Handles BtnSelectDelete.Click
        DeleteMods(DisplayedMods.Where(Function(m) SelectedMods.Contains(m.EnabledName)))
        ChangeAllSelected(False)
    End Sub
    Private Sub DeleteMods(ModsToDelete As IEnumerable(Of LocalResourceFile))
        If ModpackManager.BlocksWrite(PageInstanceLeft.Instance.PathIndie) Then
            Hint("请先完成或恢复整合包更新。", HintType.Red)
            Return
        End If
        If Kind <> ResourceTypes.Mod Then
            DeletePacks(ModsToDelete.OfType(Of LocalPack)().Where(Function(p) p.Fingerprint IsNot Nothing).ToList())
            Return
        End If
        Try
            Dim IsSuccessful As Boolean = True
            Dim IsShiftPressed As Boolean = My.Computer.Keyboard.ShiftKeyDown
            '确认需要删除的文件
            Dim ModList = ModsToDelete.SelectMany(
            Function(Target As LocalResourceFile)
                If Target.IsEnabled Then
                    Return {Target.File.FullName, Target.File.FullName & If(FileUtils.Exists(Target.File.FullName & ".old"), ".old", ".disabled")}
                Else
                    Return {Target.File.FullName, Target.EnabledFullName}
                End If
            End Function).Distinct.Where(Function(m) FileUtils.Exists(m)).Select(Function(m) New LocalResourceFile(m)).ToList()
            '实际删除文件
            For Each ModEntity In ModList
                '删除
                Try
                    FileUtils.Delete(ModEntity.File.FullName, Not IsShiftPressed)
                Catch ex As OperationCanceledException
                    Logger.Warn(ex, "删除 Mod 被主动取消")
                    ReloadModList(True)
                    Return
                Catch ex As Exception
                    Logger.Error(ex, $"删除 Mod 失败（{ModEntity.File.FullName}）", LogBehavior.Alert)
                    IsSuccessful = False
                End Try
                '取消选中
                SelectedMods.Remove(ModEntity.EnabledName)
                '更改 Loader 和 UI 中的列表
                DisplayedMods.Remove(ModEntity)
                SearchResult?.Remove(ModEntity)
                ShowingMods.Remove(ModEntity)
            Next
            RenderMods()
            If Not IsSuccessful Then
                Hint("由于文件被占用，Mod 删除失败，请尝试关闭正在运行的游戏后再试！", HintType.Red)
                ReloadModList(True)
            ElseIf ShowingMods.Count = 0 Then
                ReloadModList(True) '删除了全部文件
            End If
            '显示结果提示
            If Not IsSuccessful Then Return
            If ModList.IsSingle Then
                Hint($"已删除 {ModList.Single.File.Name}！", HintType.Green)
            Else
                Hint($"已删除 {ModList.Count} 个文件！", HintType.Green)
            End If
        Catch ex As OperationCanceledException
            Logger.Warn(ex, "删除 Mod 被主动取消")
            ReloadModList(True)
        Catch ex As Exception
            Logger.Error(ex, "删除 Mod 出现未知错误")
            ReloadModList(True)
        End Try
        LoaderRun(LoaderFolderRunType.UpdateOnly)
    End Sub

    '取消选择
    Private Sub BtnSelectCancel_Click() Handles BtnSelectCancel.Click
        ChangeAllSelected(False)
    End Sub

#End Region

#Region "单个 Mod 项"

    '详情
    Public Sub Info_Click(sender As Object, e As EventArgs)
        Try
            Dim Row = DirectCast(If(TypeOf sender Is MyIconButton, DirectCast(sender, MyIconButton).Tag, sender), MyLocalModItem)
            Dim Entry = Row.Entry
            Dim Pack = TryCast(Entry, LocalPack)
            Dim Project = Entry.Project
            If Pack IsNot Nothing Then
                Project = {Pack.Project, Pack.OtherProject}.FirstOrDefault(
                    Function(p) p IsNot Nothing AndAlso p.Types = Kind AndAlso Not String.IsNullOrWhiteSpace(p.Id) AndAlso
                        Not String.IsNullOrWhiteSpace(p.RawName))
            End If
            If Project Is Nothing Then
                ShowLocalDetails(Entry, Pack)
                Return
            End If

            Dim Target = PageInstanceLeft.Instance
            If Target Is Nothing OrElse RequestedInstance IsNot Target Then Return
            '资源包、光影包按游戏版本筛选，不能套用实例的 Mod 加载器。
            Dim Loaders = If(Pack Is Nothing, Target.Version.ModLoaders, ModLoaders.None)
            FrmMain.PageChange(New FormMain.PageStackData With {
                .Page = FormMain.PageType.ResourceDetail,
                .Additional = {Project, New List(Of String), Target.Version.VanillaName, Loaders, Kind},
                .DownloadTarget = If(Pack Is Nothing, Nothing, New PageResource.InstanceDownload(Target, Kind, Nothing, PackLocation))})
        Catch ex As Exception
            Logger.Error(ex, If(Kind = ResourceTypes.Mod, "获取 Mod 详情失败", $"获取{ResourceName}详情失败"))
        End Try
    End Sub

    Private Sub ShowLocalDetails(Entry As LocalResourceFile, Pack As LocalPack)
        Dim Title = If(Pack Is Nothing, Entry.Display, Pack.DisplayName(Kind))
        If String.IsNullOrWhiteSpace(Title) Then Title = Entry.File.Name
        Dim Lines As New List(Of String)
        If Not String.IsNullOrWhiteSpace(Entry.Description) Then Lines.Add(Entry.Description & vbCrLf)
        If Pack IsNot Nothing AndAlso Pack.IsFolder Then
            Lines.Add("文件夹：" & Entry.File.Name)
        Else
            Dim FileLine = "文件：" & Entry.File.Name
            If Entry.File.Exists Then FileLine &= "（" & StringUtils.FormatByteSize(Entry.File.Length) & "）"
            Lines.Add(FileLine)
        End If
        If Not String.IsNullOrWhiteSpace(Entry.Version) Then Lines.Add("版本：" & Entry.Version)
        If MyMsgBox(Lines.Join(vbCrLf), Title, "百科搜索", "返回") <> 1 Then Return
        '保留 Mod 的驼峰拆词规则，避免文件名中的 +、&、# 等改变查询参数。
        Dim Keywords = System.Text.RegularExpressions.Regex.Replace(Title, "(?<=[a-z0-9])(?=[A-Z])", " ").Replace("pti Fine", "ptiFine")
        OpenWebsite("https://www.mcmod.cn/s?key=" & Uri.EscapeDataString(Keywords).Replace("%20", "+") & "&site=all&filter=0")
    End Sub

    '打开文件所在的位置
    Public Sub Open_Click(sender As MyIconButton, e As EventArgs)
        Try
            Dim ListItem As MyLocalModItem = sender.Tag
            OpenExplorer(ListItem.Entry.File.FullName)
        Catch ex As Exception
            Logger.Error(ex, "打开 Mod 文件位置失败")
        End Try
    End Sub
    '删除
    Public Sub Delete_Click(sender As MyIconButton, e As EventArgs)
        Dim ListItem As MyLocalModItem = sender.Tag
        DeleteMods({ListItem.Entry})
    End Sub
    '启用 / 禁用
    Public Sub ED_Click(sender As MyIconButton, e As EventArgs)
        Dim ListItem As MyLocalModItem = sender.Tag
        EDMods({ListItem.Entry}, Not ListItem.Entry.IsEnabled)
    End Sub

#End Region

#Region "搜索"

    Public ReadOnly Property IsSearching As Boolean
        Get
            Return Not String.IsNullOrWhiteSpace(SearchBox.Text)
        End Get
    End Property
    Private SearchResult As New List(Of LocalResourceFile)
    Public Sub SearchRun() Handles SearchBox.TextChanged
        PendingSelection = Nothing
        RebuildResults()
    End Sub
    Private Sub RebuildResults(Optional KeepToggled As Boolean = False)
        If IsSearching Then
            Using UiDiagnostics.Track("搜索 Mod", DisplayedMods.Count)
                SearchResult = SearchMods()
            End Using
        Else
            SearchResult.Clear()
        End If
        '连续扫描时，最新缓存可能先于 UI 就绪。先合并上轮待确认的勾选，再按本轮结果取交集。
        If PendingSelection IsNot Nothing Then SelectedMods.UnionWith(PendingSelection)
        RefreshUI(KeepToggled)
        If PendingSelection IsNot Nothing AndAlso PendingOffset.HasValue AndAlso ShowingMods.Count > 0 Then
            PanBack.ScrollToVerticalOffset(PendingOffset.Value)
            PendingOffset = Nothing
        End If
    End Sub

    Private Function SearchMods() As List(Of LocalResourceFile)
        '构造请求
        Dim QueryList As New List(Of SearchEntry(Of LocalResourceFile))
        For Each Entry As LocalResourceFile In DisplayedMods
            Dim SearchSources As New List(Of SearchSource)
            SearchSources.Add(New SearchSource(Entry.Display, 1))
            SearchSources.Add(New SearchSource(Entry.File.Name, 1))
            If Entry.Version IsNot Nothing Then
                SearchSources.Add(New SearchSource(Entry.Version, 0.2))
            End If
            If Entry.Description IsNot Nothing AndAlso Entry.Description <> "" Then
                SearchSources.Add(New SearchSource(Entry.Description, 0.4))
            End If
            Dim Pack = TryCast(Entry, LocalPack)
            Dim PackName As String = Nothing
            If Pack IsNot Nothing Then
                '完整文件名已在上方加入搜索。资源包仍可按包内声明的别名查找。
                PackName = If(Kind = ResourceTypes.ResourcePack, Pack.EmbeddedName, Pack.DisplayName(Kind))
                If Not String.IsNullOrEmpty(PackName) AndAlso PackName <> Entry.Display Then SearchSources.Add(New SearchSource(PackName, 1))
                If Pack.OtherProject IsNot Nothing Then SearchSources.Add(New SearchSource(Pack.OtherProject.RawName, 1))
                Dim Labels = Pack.DisplayTags()
                If Labels.Count > 0 Then SearchSources.Add(New SearchSource(String.Join("", Labels), 0.2))
            End If
            If Entry.Project IsNot Nothing Then
                If Entry.Project.RawName <> Entry.Display AndAlso Entry.Project.RawName <> PackName Then SearchSources.Add(New SearchSource(Entry.Project.RawName, 1))
                If Entry.Project.TranslatedName <> Entry.Project.RawName Then SearchSources.Add(New SearchSource(Entry.Project.TranslatedName, 1))
                If Not String.IsNullOrEmpty(Entry.Project.Description) AndAlso Entry.Project.Description <> Entry.Description Then SearchSources.Add(New SearchSource(Entry.Project.Description, 0.4))
                If Pack Is Nothing Then SearchSources.Add(New SearchSource(String.Join("", Entry.Project.Tags), 0.2))
            End If
            QueryList.Add(New SearchEntry(Of LocalResourceFile) With {.Item = Entry, .SearchSource = SearchSources})
        Next
        '进行搜索
        Return Search(QueryList, SearchBox.Text, MaxBlurCount:=6, MinBlurSimilarity:=0.35).Select(Function(r) r.Item).ToList
    End Function

#End Region

End Class
