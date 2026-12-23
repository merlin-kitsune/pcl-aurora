'包管理复用 Mod 页的筛选、行控件与选择栏。每个标签单独管理目录和异步请求。
Partial Public Class PageInstanceResources
    Private PackRequest As CancellationTokenSource
    Private PackScanId As Integer
    Private PackLocation As String
    Private PackGame As String
    Private PackContext As String
    Private ForceOnEnter As Boolean
    Private ForceInProgress As Boolean
    '目录快照和联网查询分别管理。重新进入页面时先重读目录，只复用仍与文件完全匹配的查询。
    Private QueryRequest As CancellationTokenSource
    Private QueryItems As List(Of LocalPack)
    Private QueryTask As Task(Of List(Of String))

    Private Sub ClearQuery()
        If QueryRequest Is Nothing Then Return
        QueryRequest.Cancel()
        QueryRequest.Dispose()
        QueryRequest = Nothing
        QueryItems = Nothing
        QueryTask = Nothing
    End Sub

    Private Function SameQuery(Items As List(Of LocalPack)) As Boolean
        If QueryItems Is Nothing OrElse QueryItems.Count <> Items.Count Then Return False
        For i = 0 To Items.Count - 1
            Dim Old = QueryItems(i), Current = Items(i)
            If Old.File.FullName <> Current.File.FullName OrElse Not Old.Stamp.Equals(Current.Stamp) OrElse
                Old.Fingerprint.Sha1 <> Current.Fingerprint.Sha1 Then Return False
        Next
        Return True
    End Function

    Friend ReadOnly Property CheckingPacks As Boolean
        Get
            Return PackRequest IsNot Nothing
        End Get
    End Property

    Friend Sub ForcePackRefresh()
        ResourceVersion.ProjectFilesCache.TryRemove(Kind, Nothing)
        ForceOnEnter = True
        If IsLoaded Then ReloadPacks()
    End Sub

    Private Async Sub ReloadPacks()
        If Kind = ResourceTypes.Mod OrElse Not IsLoaded OrElse PageInstanceLeft.Instance Is Nothing Then Return
        Dim Target = PageInstanceLeft.Instance
        Dim Root = Target.PathIndie
        Dim Game = Target.Version.VanillaName
        Dim OptiFine = Target.Version.HasOptiFine
        Dim Context = LocalPackCache.ContextFor(Target)
        Dim Changed = RequestedInstance IsNot Target OrElse PackContext <> Context
        '强刷重新计算指纹时切页，同一实例仍需完成这次查询。
        Dim Force = ForceOnEnter OrElse (ForceInProgress AndAlso Not Changed AndAlso Not PackRequest.IsCancellationRequested)
        If ForceOnEnter OrElse Changed Then ClearQuery()
        If ForceOnEnter Then Hint($"正在刷新{ResourceName}…")
        ForceInProgress = Force
        ForceOnEnter = False
        Dim Rehash = Force AndAlso QueryTask Is Nothing
        PackScanId += 1
        PackRequest?.Cancel()
        RequestedInstance = Target
        PackGame = Game
        PackContext = Context
        If Changed Then
            ClearPackList()
            SearchBox.Text = ""
            Filter = FilterType.All
            PanBack.ScrollToHome()
        End If
        Using Pending As New CancellationTokenSource()
            PackRequest = Pending
            Dim Token = Pending.Token
            Dim Obsolete = Function() Token.IsCancellationRequested OrElse Target IsNot PageInstanceLeft.Instance OrElse IsProgramEnding
            Try
                Dim PhysicalRoot = Await Task.Run(Function() PackDirectory.Resolve(Root), Token)
                If Obsolete() Then Return
                If PhysicalRoot Is Nothing Then Throw New IOException("无法确认实例的游戏目录。")
                Dim Location = PackFolder(PhysicalRoot, Kind)
                If PackLocation IsNot Nothing AndAlso Not PathUtils.IsSame(PackLocation, Location) Then ClearPackList()
                PackLocation = Location
                BtnManageOpen.IsEnabled = True
                BtnManageDownload.IsEnabled = True
                '共用目录或目录联接可能在另一个实例中更新。
                Dim Operation = PackInstaller.PendingOperation(Location)
                While Operation IsNot Nothing
                    BtnManageInstall.IsEnabled = False
                    Await Operation
                    If Obsolete() Then Return
                    Operation = PackInstaller.PendingOperation(Location)
                End While
                BtnManageInstall.IsEnabled = True
                Dim Previous = DisplayedMods.OfType(Of LocalPack)().ToList()
                Dim Cache As New LocalPackCache(Context, Location, Kind)
                Dim Entries = Await Task.Run(Function() ListPacks(Location, Token, If(Rehash, Nothing, Previous)), Token)
                If Obsolete() Then Return
                If Previous.Count = 0 Then ShowPacks(Entries, False)
                Dim Files = Await Task.Run(
                    Function()
                        Dim Scanned = FingerprintPacks(Entries, Token)
                        If Not Force Then Cache.Restore(Scanned)
                        Return Scanned
                    End Function, Token)
                If Obsolete() Then Return
                Dim Queries = Files.Where(Function(p) p.Fingerprint IsNot Nothing AndAlso (Force OrElse Not LocalPackCache.Fresh(p.CheckedUtc))).
                    Select(Function(p) p.LocalCopy()).ToList()
                '先发布本地快照。仅修改后台副本，慢网时仍可搜索、安装和删除。
                ShowPacks(Files, Queries.Count = 0)
                Dim Failed As New List(Of String)
                If Queries.Count > 0 Then
                    Try
                        If Not SameQuery(Queries) Then
                            ClearQuery()
                            QueryItems = Queries
                            QueryRequest = New CancellationTokenSource()
                            Dim QueryToken = QueryRequest.Token
                            Dim Work = QueryItems
                            QueryTask = Task.Run(Function() CheckPackUpdates(Work, Kind, Game, QueryToken, OptiFine), QueryToken)
                        End If
                        Failed = Await QueryTask
                        If Obsolete() Then Return
                        Queries = QueryItems
                    Catch ex As Exception When Not Token.IsCancellationRequested
                        Logger.Warn(ex, $"检查{ResourceName}更新失败", LogBehavior.None)
                        Failed.Add("平台")
                        Queries = Queries.Select(Function(p) p.LocalCopy()).ToList()
                        For Each Pack In Queries
                            Pack.Problem = "无法确认更新，请稍后重试"
                        Next
                    End Try
                    If Obsolete() Then Return
                    Dim Results = Queries.ToDictionary(Function(p) p.File.FullName, StringComparer.Ordinal)
                    For i = 0 To Files.Count - 1
                        Dim Pack As LocalPack = Nothing
                        If Not Results.TryGetValue(Files(i).File.FullName, Pack) Then Continue For
                        If Not Pack.OnlineDataLoaded AndAlso Pack.Project Is Nothing Then
                            Pack.Project = Files(i).Project
                            Pack.OtherProject = Files(i).OtherProject
                        End If
                        Files(i) = Pack
                    Next
                    ShowPacks(Files, True)
                    Await Task.Run(Sub() Cache.Save(Files, Token), Token)
                    If Obsolete() Then Return
                End If
                If Failed.Count > 0 Then Logger.Info($"{ResourceName}检查不完整：{Failed.Join("、")}")
                If Force AndAlso IsLoaded Then
                    If Failed.Count > 0 Then
                        Hint($"{Failed.Join("、")} 查询失败，{ResourceName}更新结果可能不完整。", HintType.Warning)
                    Else
                        Hint($"{ResourceName}已刷新，{Files.Where(Function(p) p.HasUpdate).Count()} 个可更新。", HintType.Green)
                    End If
                End If
            Catch ex As Exception When Obsolete()
                Return
            Catch ex As Exception
                ClearPackList()
                Logger.Warn(ex, $"读取{ResourceName}失败", LogBehavior.None)
                If IsLoaded Then Hint($"读取{ResourceName}失败：" & ex.GetDisplay(False), HintType.Red)
            Finally
                If PackRequest Is Pending Then
                    ForceInProgress = False
                    PackRequest = Nothing
                    ClearQuery()
                End If
            End Try
        End Using
    End Sub

    Private Sub ClearPackList()
        PackLocation = Nothing
        BtnManageOpen.IsEnabled = False
        BtnManageDownload.IsEnabled = False
        BtnManageInstall.IsEnabled = False
        BtnManageSelectAll.IsEnabled = False
        SelectedMods.Clear()
        DisplayedMods = New List(Of LocalResourceFile)
        RebuildResults()
        PanBack.Visibility = Visibility.Visible
        PanEmpty.Visibility = Visibility.Collapsed
        PanListBack.Visibility = Visibility.Collapsed
    End Sub

    Private Sub ShowPacks(Files As List(Of LocalPack), Complete As Boolean)
        Dim AnyFiles = Files.Count > 0
        BtnManageSelectAll.IsEnabled = AnyFiles
        PanBack.Visibility = If(AnyFiles, Visibility.Visible, Visibility.Collapsed)
        PanEmpty.Visibility = If(AnyFiles, Visibility.Collapsed, Visibility.Visible)
        PanEmpty.Opacity = 1
        PanListBack.Visibility = PanBack.Visibility
        PanListBack.Opacity = 1
        If Complete AndAlso Filter = FilterType.CanUpdate AndAlso Not Files.Any(Function(p) p.HasUpdate) Then Filter = FilterType.All
        If Files.Count = DisplayedMods.Count AndAlso Files.Zip(DisplayedMods, Function(a, b) a Is b).All(Function(same) same) Then Return
        DisplayedMods = Files.Cast(Of LocalResourceFile)().ToList()
        RebuildResults()
    End Sub

    Friend Function SharedFolderWarning() As String
        If RequestedInstance Is Nothing OrElse PathUtils.IsSame(RequestedInstance.PathIndie, RequestedInstance.PathVersion) Then Return ""
        Return vbCrLf & vbCrLf & "共用此目录的其他实例也会受到影响。"
    End Function

    Private Function CanEditPacks(Target As McInstance, Location As String) As Boolean
        If Not IsLoaded OrElse Target Is Nothing OrElse Target IsNot PageInstanceLeft.Instance OrElse
           Target IsNot RequestedInstance OrElse PackGame <> Target.Version.VanillaName Then Return False
        VerifiedPackFolder(Target, Kind, Location)
        If McInstanceLock.IsLocked(Target) OrElse PackInstaller.IsUpdating(Location) Then
            Hint("实例正在修改资源，请稍后再试。", HintType.Red)
            Return False
        End If
        If PackInstaller.IsGameInUse(Target.PathIndie) Then
            Hint("请先退出使用此目录的游戏再修改资源。", HintType.Red)
            Return False
        End If
        Return True
    End Function

    Private Sub StartPackUpdates(Items As List(Of LocalPack), Confirmed As Boolean)
        If Items.Count = 0 Then Return
        Dim Target = RequestedInstance
        Dim Location = PackLocation
        Dim Warning = SharedFolderWarning()
        If Not Confirmed AndAlso Warning <> "" AndAlso
            MyMsgBox($"是否要更新 {Items.Count} 个{ResourceName}？" & Warning, ResourceName & "更新确认", "更新", "取消") <> 1 Then Return
        '确认期间可能发生重新扫描，旧行不可用于替换文件。
        Dim Visible = ShowingMods.ToDictionary(Function(m) m.File.FullName, StringComparer.Ordinal)
        For Each Pack In Items
            Dim Current As LocalResourceFile = Nothing
            If Not Visible.TryGetValue(Pack.File.FullName, Current) OrElse Current IsNot Pack Then Return
        Next
        Try
            If Not CanEditPacks(Target, Location) Then Return
            Dim Job As New PackInstaller($"{ResourceName}更新：{Target.Name}", Location, Kind, Target, Items)
            Dim Loader = Job.Start(
                Sub(State, Failure)
                    Select Case State
                        Case LoadState.Finished
                            Hint($"已更新 {Target.Name} 的 {Items.Count} 个{ResourceName}！", HintType.Green)
                        Case LoadState.Failed
                            Hint($"{ResourceName}更新失败：" & Failure.GetDisplay(False), HintType.Red)
                        Case LoadState.Canceled
                            Hint($"{ResourceName}更新已取消。", HintType.Blue)
                    End Select
                End Sub)
            If Loader Is Nothing Then Return
            LoaderTaskbarAdd(Loader)
            FrmMain.BtnExtraDownload.ShowRefresh()
            FrmMain.BtnExtraDownload.Ribble()
            PackRequest?.Cancel()
            ReloadPacks()
        Catch ex As Exception
            Logger.Warn(ex, $"开始更新{ResourceName}失败", LogBehavior.None)
            Hint($"开始更新{ResourceName}失败：" & ex.GetDisplay(False), HintType.Red)
        End Try
    End Sub

    Private Sub InstallPacks()
        Dim Title = $"选择要安装的{ResourceName}"
        If SharedFolderWarning() <> "" Then Title &= "（共用此目录的其他实例也会受到影响）"
        Dim Files = Dialogs.SelectFile(Title, True, filter:={({"zip"}, ResourceName & " ZIP 文件")})
        If Files.Any() Then EditPacks(Files.ToArray(), Nothing)
    End Sub

    Private Sub DeletePacks(Items As List(Of LocalPack))
        If Items.Count = 0 Then Return
        Dim Names = Items.Take(12).Select(Function(p) p.File.Name).Join(vbCrLf)
        If Items.Count > 12 Then Names &= vbCrLf & $"另有 {Items.Count - 12} 个文件"
        '网络检查可以在确认框打开期间完成。只有新一轮本地扫描会使原指纹失效。
        Dim ScanId = PackScanId
        If MyMsgBox(PackLocation & vbCrLf & Names & SharedFolderWarning(), $"删除这 {Items.Count} 个{ResourceName}？",
                    "删除", "取消", IsWarn:=True) <> 1 OrElse ScanId <> PackScanId Then Return
        EditPacks(Nothing, Items)
    End Sub

    Private Async Sub EditPacks(Sources As String(), Removing As List(Of LocalPack))
        Dim Target = RequestedInstance
        Dim Location = PackLocation
        Try
            If Not CanEditPacks(Target, Location) Then Return
            DirectoryUtils.Create(Location)
            PackRequest?.Cancel()
            Dim Operation = PackInstaller.EditLocalAsync(Target, Location, Kind, Sources, Removing)
            ReloadPacks()
            Await Operation
            Hint(If(Removing Is Nothing, $"已安装{ResourceName}！", $"已删除{ResourceName}！"), HintType.Green)
        Catch ex As Exception
            Logger.Warn(ex, $"修改{ResourceName}失败", LogBehavior.None)
            Hint($"修改{ResourceName}失败：" & ex.GetDisplay(False), HintType.Red)
        End Try
    End Sub
End Class
