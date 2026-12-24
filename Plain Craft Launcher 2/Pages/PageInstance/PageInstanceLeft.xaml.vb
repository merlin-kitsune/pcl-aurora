Public Class PageInstanceLeft
    Implements IRefreshable

    ''' <summary>
    ''' 当前显示设置的 MC 版本。
    ''' </summary>
    Public Shared Instance As McInstance = Nothing

    '这些入口都在 Dispatcher 上发起。切页或连续点击时只采纳最后一个请求。
    Private Shared PendingOpen As CancellationTokenSource

    Friend Shared Sub CancelPendingOpen()
        PendingOpen?.Cancel()
        PendingOpen = Nothing
    End Sub

    Friend Shared Async Sub OpenInstance(Target As McInstance, Manage As Boolean)
        CancelPendingOpen()
        If Target Is Nothing Then Return
        Dim FromLaunch = FrmMain.PageCurrent.Page = FormMain.PageType.Launch
        If FromLaunch AndAlso McLaunchLoader.State = LoadState.Loading Then Return
        If McInstanceLock.IsLocked(Target) Then
            Hint(If(Manage, "该版本正在被修改，暂时无法进入版本设置！", "该版本正在被修改，请稍后再选择！"), HintType.Red)
            Return
        End If

        Dim Folder = McFolderSelected
        Dim ListWorker = McInstanceListLoader.LastRunningThread
        Using Request As New CancellationTokenSource
            PendingOpen = Request
            Try
                Dim Prepared = Await PrepareInstanceAsync(Target, Manage, Request.Token)
                If Request.IsCancellationRequested OrElse McFolderSelected <> Folder OrElse IsProgramEnding Then Return
                If FromLaunch Then
                    If McInstanceSelected IsNot Target OrElse McLaunchLoader.State = LoadState.Loading Then Return
                ElseIf ListWorker IsNot McInstanceListLoader.LastRunningThread Then
                    Return
                End If
                If McInstanceLock.IsLocked(Target) Then
                    Hint("该版本正在被修改，请稍后再试！", HintType.Red)
                    Return
                End If
                If Manage Then
                    Target.ApplyLoadedInfo(Prepared)
                    Instance = Target
                    FrmMain.PageChange(FormMain.PageType.InstanceSetup, If(File.Exists(Path.Combine(Target.PathVersion, ModpackStore.Pending)),
                            FormMain.PageSubType.InstanceModpack, FormMain.PageSubType.InstanceOverall))
                ElseIf Prepared IsNot Nothing Then
                    McInstanceSelected = Target
                    FrmMain.PageBack()
                Else
                    PageInstanceOverall.OpenInstanceFolder(Target)
                End If
            Catch ex As OperationCanceledException When Request.IsCancellationRequested
                Return
            Catch ex As Exception
                If Not Request.IsCancellationRequested Then Logger.Error(ex, "读取实例信息失败", LogBehavior.Toast)
            Finally
                If PendingOpen Is Request Then PendingOpen = Nothing
            End Try
        End Using
    End Sub

    Friend Shared Function PrepareInstanceAsync(Target As McInstance, Manage As Boolean, Token As CancellationToken) As Task(Of McInstance)
        Return Task.Run(
        Function()
            Using UiDiagnostics.Track(If(Manage, "加载实例管理信息", "检查所选实例"))
                '解析期间不修改启动页和实例列表正在使用的对象。
                Dim Candidate As McInstance
                If Manage Then
                    Candidate = Target.PrepareManagement(Token)
                Else
                    Candidate = New McInstance(Target.PathVersion)
                    If Not Candidate.Check() Then Return Nothing
                End If
                Token.ThrowIfCancellationRequested()
                Return Candidate
            End Using
        End Function, Token)
    End Function

    Private Sub PageInstanceLeft_Loaded(sender As Object, e As RoutedEventArgs) Handles Me.Loaded
        PageSetupUI.HiddenRefresh()
    End Sub

    Private Function RefreshModpackVisibility() As Boolean
        ItemModpack.Visibility = Visibility.Visible
        Return True
    End Function

    '关联完成时可能已经重载同一实例，或切到了别的标签。只在原来的管理页内更新导航。
    Friend Sub ModpackAssociated(Target As McInstance)
        If Instance Is Nothing OrElse Not PathUtils.IsSame(Instance.PathVersion, Target.PathVersion) Then Return
        If Not RefreshModpackVisibility() Then Return
        If ItemOverall.Checked OrElse ItemModpack.Checked Then Refresh(FormMain.PageSubType.InstanceModpack)
    End Sub

    Public Sub RefreshModDisabled() Handles Me.Loaded
        RefreshModpackVisibility()
        If Instance IsNot Nothing AndAlso Instance.Modable Then
            ItemMod.Visibility = Visibility.Visible
            ItemModDisabled.Visibility = Visibility.Collapsed
        Else
            ItemMod.Visibility = Visibility.Collapsed
            ItemModDisabled.Visibility = Visibility.Visible
        End If
    End Sub

#Region "页面切换"

    ''' <summary>
    ''' 当前页面的编号。从 0 开始计算。
    ''' </summary>
    Public PageID As FormMain.PageSubType = FormMain.PageSubType.Default

    ''' <summary>
    ''' 勾选事件改变页面。
    ''' </summary>
    Private Sub PageCheck(sender As FrameworkElement, e As RouteEventArgs) Handles ItemOverall.Check, ItemMod.Check, ItemModDisabled.Check, ItemSetup.Check, ItemModify.Check, ItemExport.Check, ItemResourcePack.Check, ItemShader.Check, ItemModpack.Check
        '尚未初始化控件属性时，sender.Tag 为 Nothing，会导致切换到页面 0
        '若使用 IsLoaded，则会导致模拟点击不被执行（模拟点击切换页面时，控件的 IsLoaded 为 False）
        If sender.Tag IsNot Nothing Then PageChange(Val(sender.Tag))
    End Sub

    Public Function PageGet(Optional ID As FormMain.PageSubType = -1)
        If ID = -1 Then ID = PageID
        Select Case ID
            Case FormMain.PageSubType.InstanceOverall
                If FrmInstanceOverall Is Nothing Then FrmInstanceOverall = New PageInstanceOverall
                Return FrmInstanceOverall
            Case FormMain.PageSubType.InstanceMod
                If FrmInstanceMod Is Nothing Then FrmInstanceMod = New PageInstanceResources(ResourceTypes.Mod)
                Return FrmInstanceMod
            Case FormMain.PageSubType.InstanceModDisabled
                If FrmInstanceModDisabled Is Nothing Then FrmInstanceModDisabled = New PageInstanceModDisabled
                Return FrmInstanceModDisabled
            Case FormMain.PageSubType.InstanceSetup
                If FrmInstanceSetup Is Nothing Then FrmInstanceSetup = New PageInstanceSetup
                Return FrmInstanceSetup
            Case FormMain.PageSubType.InstanceModpack
                If FrmInstanceModpack Is Nothing Then FrmInstanceModpack = New PageInstanceModpack
                Return FrmInstanceModpack
            Case FormMain.PageSubType.InstanceExport
                If FrmInstanceExport Is Nothing Then FrmInstanceExport = New PageInstanceExport
                Return FrmInstanceExport
            Case FormMain.PageSubType.InstanceResourcePack
                If FrmInstanceResourcePack Is Nothing Then FrmInstanceResourcePack = New PageInstanceResources(ResourceTypes.ResourcePack)
                Return FrmInstanceResourcePack
            Case FormMain.PageSubType.InstanceShader
                If FrmInstanceShader Is Nothing Then FrmInstanceShader = New PageInstanceResources(ResourceTypes.Shader)
                Return FrmInstanceShader
            Case FormMain.PageSubType.InstanceModify
                If FrmDownloadModify Is Nothing Then FrmDownloadModify = New PageDownloadModify
                Return FrmDownloadModify
            Case Else
                Throw New Exception("未知的版本设置子页面种类：" & ID)
        End Select
    End Function

    ''' <summary>
    ''' 切换现有页面。
    ''' </summary>
    Public Sub PageChange(ID As FormMain.PageSubType)
        If PageID = ID Then Return
        If Instance IsNot Nothing AndAlso ID <> FormMain.PageSubType.InstanceModpack AndAlso
           File.Exists(Path.Combine(Instance.PathVersion, ModpackStore.Pending)) Then
            Hint("请先恢复上次中断的整合包更新。", HintType.Red)
            ItemModpack.Checked = True
            Return
        End If
        If Instance IsNot Nothing AndAlso McInstanceLock.IsLocked(Instance) Then
            Hint("该版本正在被修改，请稍后再切换页面！", HintType.Red)
            Return
        End If
        AniControlEnabled += 1
        Try
            PageChangeRun(PageGet(ID))
            PageID = ID
        Catch ex As Exception
            Logger.Error(ex, $"切换分页面失败（ID {ID}）")
        Finally
            AniControlEnabled -= 1
        End Try
    End Sub
    Private Shared Sub PageChangeRun(Target As MyPageRight)
        AniStop("FrmMain PageChangeRight") '停止主页面的右页面切换动画，防止它与本动画一起触发多次 PageOnEnter
        If Target.Parent IsNot Nothing Then Target.SetValue(ContentPresenter.ContentProperty, Nothing)
        FrmMain.PageRight = Target
        CType(FrmMain.PanMainRight.Child, MyPageRight).PageOnExit()
        AniStart({
            AaCode(Sub()
                       CType(FrmMain.PanMainRight.Child, MyPageRight).PageOnForceExit()
                       FrmMain.PanMainRight.Child = FrmMain.PageRight
                       FrmMain.PageRight.Opacity = 0
                   End Sub, 130),
            AaCode(Sub()
                       '延迟触发页面通用动画，以使得在 Loaded 事件中加载的控件得以处理
                       FrmMain.PageRight.Opacity = 1
                       FrmMain.PageRight.PageOnEnter()
                   End Sub, 30, True)
        }, "PageLeft PageChange")
    End Sub

#End Region

    Public Sub Refresh_Click(sender As Object, e As EventArgs) '由边栏按钮匿名调用
        Refresh(Val(sender.Tag))
    End Sub
    Public Sub Refresh() Implements IRefreshable.Refresh
        Refresh(FrmMain.PageCurrentSub)
    End Sub
    Public Sub Refresh(SubType As FormMain.PageSubType)
        If Instance IsNot Nothing AndAlso McInstanceLock.IsLocked(Instance) Then
            Hint("该版本正在被修改，请稍后再刷新！", HintType.Red)
            Return
        End If
        Select Case SubType
            Case FormMain.PageSubType.InstanceMod
                PageInstanceResources.Refresh()
                ItemMod.Checked = True
            Case FormMain.PageSubType.InstanceModpack
                RefreshModpackVisibility()
                DirectCast(PageGet(SubType), PageInstanceModpack).Refresh()
                ItemModpack.Checked = True
            Case FormMain.PageSubType.InstanceExport
                FrmInstanceExport?.RefreshAll()
                ItemExport.Checked = True
                Hint("正在刷新……", Log:=False)
            Case FormMain.PageSubType.InstanceResourcePack, FormMain.PageSubType.InstanceShader
                Dim Item = If(SubType = FormMain.PageSubType.InstanceShader, ItemShader, ItemResourcePack)
                DirectCast(PageGet(SubType), PageInstanceResources).ForcePackRefresh()
                Item.Checked = True
            Case FormMain.PageSubType.InstanceModify
                FrmDownloadModify?.PageLoaderRestart()
                ItemModify.Checked = True
        End Select
    End Sub

    Public Sub Reset(sender As Object, e As EventArgs)
        If MyMsgBox("是否要初始化该版本的版本独立设置？该操作不可撤销。", "初始化确认",, "取消", IsWarn:=True) = 1 Then
            If IsNothing(FrmInstanceSetup) Then FrmInstanceSetup = New PageInstanceSetup
            FrmInstanceSetup.Reset()
            ItemSetup.Checked = True
        End If
    End Sub

    '加载当前版本将要选择的 Java
    Public Shared CurrentJavaWorker As New RedoableWorker(Of Java)(Function(c, p) SelectOrDownloadJava(PageInstanceLeft.Instance, False, c, p))
    Public Shared Sub ReloadCurrentJava() Handles Me.Loaded
        If AniControlEnabled <> 0 Then Return
        If PageInstanceLeft.Instance Is Nothing Then Return
        CurrentJavaWorker.Start()
    End Sub

End Class
