Imports System.Collections.ObjectModel

Public Class PageDownloadResourceDetail
    Private ResourceItem As MyResourceItem = Nothing

    ''' <summary>
    ''' 当前页面应展示的内容类别。
    ''' 若当前页面是在查看前置时进入，则为 Any；这也能用于指示当前是否在查看前置。
    ''' </summary>
    Private TargetResourceType As ResourceTypes
    Private Project As ResourceProject
    Private TargetVersion As String
    Private TargetLoaders As ModLoaders
    Public Sub LoadPageArguments() Handles Me.Loaded
        Project = FrmMain.PageCurrent.Additional(0)
        TargetVersion = FrmMain.PageCurrent.Additional(2)
        TargetLoaders = CType(FrmMain.PageCurrent.Additional(3), ModLoaders)
        If TargetLoaders <> ModLoaders.None AndAlso Not TargetLoaders.Flags.IsSingle Then TargetLoaders = TargetLoaders.Flags.First() '强制取第一个
        TargetResourceType = FrmMain.PageCurrent.Additional(4)
    End Sub

#Region "加载器"

    Private ReadOnly ResourceFileLoader As New LoaderTask(Of Integer, VersionGroups)(
        "Resource File",
        Sub(Task)
            Dim Source = Project, Kind = TargetResourceType, Target = TargetVersion, Loaders = TargetLoaders
            Dim Result = ResourceVersion.FromProject(Source)
            If Task.IsCanceled Then Return
            Using UiDiagnostics.Track("资源版本分组", Result.Count)
                Dim Groups = GroupVersions(Result, Source, Kind, Target, Loaders)
                Dim Worker = Thread.CurrentThread
                RunInUiWait(
                Sub()
                    If Task.IsCanceledWithThread(Worker) OrElse Project IsNot Source OrElse TargetResourceType <> Kind Then Return
                    Task.Output = Groups
                End Sub)
            End Using
        End Sub)

    '初始化加载器信息
    Private Sub PageDownloadResourceDetail_Inited(sender As Object, e As EventArgs) Handles Me.Initialized
        LoadPageArguments()
        PageLoaderInit(Load, PanLoad, PanMain, CardIntro, ResourceFileLoader, AddressOf Load_OnFinish)
    End Sub
    '自动重试
    Private Sub Load_State(sender As Object, state As MyLoading.MyLoadingState, oldState As MyLoading.MyLoadingState) Handles Load.StateChanged
        Select Case ResourceFileLoader.State
            Case LoadState.Failed
                Dim ErrorMessage As String = ""
                If ResourceFileLoader.Error IsNot Nothing Then ErrorMessage = ResourceFileLoader.Error.Message
                If ErrorMessage.Contains("不是有效的 json 文件") Then
                    Logger.Warn("下载的文件 json 列表损坏，已自动重试")
                    PageLoaderRestart()
                End If
        End Select
    End Sub
    '结果 UI 化
    Private Class CardSorter
        Implements IComparer(Of String)
        Public Topmost As String = ""
        Public Function Compare(x As String, y As String) As Integer Implements IComparer(Of String).Compare
            '相同
            If x = y Then Return 0
            '置顶
            If x = Topmost Then Return -1
            If y = Topmost Then Return 1
            '特殊版本
            Dim IsXSpecial As Boolean = Not x.Contains(".")
            Dim IsYSpecial As Boolean = Not y.Contains(".")
            If IsXSpecial AndAlso IsYSpecial Then Return x.CompareTo(y)
            If IsXSpecial Then Return 1
            If IsYSpecial Then Return -1
            '比较版本号
            Dim VersionCodeSort = -McUtils.CompareVersion(x.Replace(x.BeforeFirst(" ") & " ", ""), y.Replace(y.BeforeFirst(" ") & " ", ""))
            If VersionCodeSort <> 0 Then Return VersionCodeSort
            '比较全部
            Return -McUtils.CompareVersion(x, y)
        End Function
        Public Sub New(Optional Topmost As String = "")
            Me.Topmost = If(Topmost, "")
        End Sub
    End Class

    '同一份后台快照服务于初始展示和后续筛选。空字符串代表全部。
    Private Class VersionGroups
        Public Filters As List(Of String)
        Public DefaultFilter As String = ""
        Public TargetCard As String
        Public OrderedNames As List(Of String)
        Public ReadOnly Cards As New Dictionary(Of String, Dictionary(Of String, List(Of ResourceVersion)))

        Public Sub Add(FilterName As String, Name As String, File As ResourceVersion)
            Dim Group = Cards(FilterName)
            Dim Files As List(Of ResourceVersion) = Nothing
            If Not Group.TryGetValue(Name, Files) Then
                Files = New List(Of ResourceVersion)
                Group.Add(Name, Files)
            End If
            '先按发布日期遍历每个文件，同一文件的多个快照或远古版本会落在同一张卡片。
            If Files.Count = 0 OrElse Files(Files.Count - 1) IsNot File Then Files.Add(File)
        End Sub
    End Class

    Private Shared Function GroupVersions(Results As List(Of ResourceVersion), Source As ResourceProject,
                                          Kind As ResourceTypes, Target As String, Loaders As ModLoaders) As VersionGroups
        Results = Results.Where(Function(r) r.MatchesType(Kind)).ToList()
        Dim Groups As New VersionGroups
        Dim Names = Results.SelectMany(Function(v) v.GameVersions).Select(Function(v) If(v, "")).Distinct().ToList()
        Dim FilterMap As Dictionary(Of String, String) = Nothing
        For Mode = 0 To 3
            Dim ByDrop = (Mode And 1) <> 0, FoldOld = (Mode And 2) <> 0
            FilterMap = Names.ToDictionary(Function(v) v, Function(v) GetGroupedVersionName(v, ByDrop, FoldOld))
            Groups.Filters = FilterMap.Values.Distinct().ToList()
            If Groups.Filters.Count < 9 Then Exit For
        Next
        Groups.Filters.Sort(Function(x, y) McUtils.CompareVersion(y, x))
        Groups.Cards.Add("", New Dictionary(Of String, List(Of ResourceVersion)))
        For Each FilterName In Groups.Filters
            Groups.Cards.Add(FilterName, New Dictionary(Of String, List(Of ResourceVersion)))
        Next
        If Target <> "" AndAlso FilterMap.ContainsKey(Target) AndAlso Groups.Filters.Count >= 2 Then Groups.DefaultFilter = FilterMap(Target)
        Groups.TargetCard = If(Target <> "" OrElse Loaders <> ModLoaders.None,
            $"{If(Loaders <> ModLoaders.None, Loaders.ToString & " ", "")}{Target}（所选版本）", "")

        Dim CardNames = Names.ToDictionary(Function(v) v, Function(v) GetGroupedVersionName(v, False, False))
        Dim SplitLoaders = Source.ModLoaders.Flags.Count > 1
        For Each File In Results.Distinct().OrderByDescending(Function(r) r.ReleaseDate)
            Dim Prefixes = If(SplitLoaders AndAlso File.ResourceType = ResourceTypes.Mod,
                              File.ModLoaders.Flags.Select(Function(f) f.ToString & " ").ToArray(), Array.Empty(Of String)())
            For Each Version In File.GameVersions
                Dim Key = If(Version, "")
                Dim FilterName = FilterMap(Key), Name = CardNames(Key)
                If Prefixes.Length > 0 AndAlso McVersion.IsStandardFormat(Name) Then
                    For Each Prefix In Prefixes
                        Groups.Add("", Prefix & Name, File)
                        Groups.Add(FilterName, Prefix & Name, File)
                    Next
                Else
                    Groups.Add("", Name, File)
                    Groups.Add(FilterName, Name, File)
                End If
                If Groups.TargetCard <> "" AndAlso Version = Target AndAlso
                   (Loaders = ModLoaders.None OrElse Loaders.Flags.Intersect(File.ModLoaders.Flags).Any()) Then
                    Groups.Add("", Groups.TargetCard, File)
                    Groups.Add(FilterName, Groups.TargetCard, File)
                End If
            Next
        Next
        Groups.OrderedNames = Groups.Cards("").Keys.OrderBy(Function(k) k, New CardSorter(Groups.TargetCard)).ToList()
        Return Groups
    End Function

    Private Sub Load_OnFinish()
        Dim Groups = ResourceFileLoader.Output
        If Groups Is Nothing Then Return
        PanFilter.Children.Clear()
        CardFilter.Visibility = If(Groups.Filters.Count < 2, Visibility.Collapsed, Visibility.Visible)
        If Groups.Filters.Count >= 2 Then
            For Each FilterName In {""}.Concat(Groups.Filters)
                Dim NewButton As New MyRadioButton With {
                    .Text = If(FilterName = "", "全部", FilterName), .Margin = New Thickness(2, 0, 2, 0), .ColorType = MyRadioButton.ColorState.Highlight}
                NewButton.LabText.Margin = New Thickness(-2, 0, 10, 0)
                PanFilter.Children.Add(NewButton)
                If FilterName = Groups.DefaultFilter Then NewButton.Checked = True
                AddHandler NewButton.Check, Sub() UpdateFilterResult(Groups, FilterName)
            Next
        End If
        UpdateFilterResult(Groups, Groups.DefaultFilter)
    End Sub
    Private Sub UpdateFilterResult(Groups As VersionGroups, FilterName As String)
        If Groups IsNot ResourceFileLoader.Output Then Return
        Dim Dict = Groups.Cards(FilterName)
        Dim Phase = UiDiagnostics.Track("下载版本卡片", Dict.Count)
        Dim TargetCardName = Groups.TargetCard
        '转化为 UI
        Try
            PanResults.Children.Clear()
            For Each CardName In Groups.OrderedNames
                If Not Dict.ContainsKey(CardName) Then Continue For
                If CardName = TargetCardName.Replace("（所选版本）", "") Then Continue For
                '增加卡片
                Dim NewCard As New MyCard With {.Title = CardName, .Margin = New Thickness(0, 0, 0, 15)}
                Dim NewStack As New StackPanel With {.Margin = New Thickness(20, MyCard.SwapedHeight, 18, 0), .VerticalAlignment = VerticalAlignment.Top, .RenderTransform = New TranslateTransform(0, 0), .Tag = Dict(CardName)}
                NewCard.Children.Add(NewStack)
                NewCard.SwapControl = NewStack
                NewCard.SetContentBuilder(AddressOf InitializeStackResourceVersions)
                PanResults.Children.Add(NewCard)
                '确定卡片是否默认展开
                If CardName = TargetCardName OrElse
                   (FrmMain.PageCurrent.Additional IsNot Nothing AndAlso '#2761
                   CType(FrmMain.PageCurrent.Additional(1), List(Of String)).Contains(NewCard.Title)) Then
                    NewCard.BuildContent()
                Else
                    NewCard.IsSwapped = True
                End If
                '增加提示
                If CardName = "其他" Then
                    NewStack.Children.Add(New MyHint With {.Text = "由于版本信息更新缓慢，可能无法识别刚更新的 MC 版本。几天后即可正常识别。", .Theme = MyHint.Themes.Yellow, .Margin = New Thickness(5, 0, 0, 8)})
                End If
            Next
            '如果只有一张卡片，展开第一张卡片
            If PanResults.Children.Count = 1 Then
                CType(PanResults.Children(0), MyCard).IsSwapped = False
            End If
            '替代提示
            If Project.Types = ResourceTypes.ModOrDataPack AndAlso (TargetResourceType = ResourceTypes.Mod OrElse TargetResourceType = ResourceTypes.DataPack) Then
                HintAlternative.Visibility = Visibility.Visible
                HintAlternative.Text = If(TargetResourceType = ResourceTypes.Mod,
                    "以下是该项目的 Mod 版本。点击这里查看其数据包版本。", "以下是该项目的数据包版本。点击这里查看其 Mod 版本。")
            Else
                HintAlternative.Visibility = Visibility.Collapsed
            End If
        Catch ex As Exception
            Logger.Error(ex, "可视化工程下载列表出错")
        Finally
            Phase.Dispose()
        End Try
    End Sub
    ''' <summary>
    ''' 根据卡片中的 StackPanel.Tag 将资源版本列表数据实例化为 UI。
    ''' </summary>
    Private Sub InitializeStackResourceVersions(Stack As StackPanel)
        Dim Versions = CType(Stack.Tag, List(Of ResourceVersion))
        Dim HasDuplicates = Versions.DistinctBy(Function(a) a.Display).Count <> Versions.Count
        Dim Dependencies As New List(Of ResourceProject)
        If TargetResourceType <> ResourceTypes.ModPack Then '整合包的前置信息会显示其中包含的一大堆 Mod，不是真正意义的前置
            For Each Id In Versions.SelectMany(Function(f) f.Dependencies).Distinct.Ordered
                Dim Project = ResourceProject.Cache.GetOrDefault(Id)
                If Project Is Nothing Then
                    Logger.Warn($"未找到 ID {Id} 的前置信息")
                Else
                    Dependencies.Add(Project)
                End If
            Next
        End If
        If Dependencies.Any Then
            '添加开头间隔
            Stack.Children.Add(New TextBlock With {.Text = "前置资源", .FontSize = 14, .HorizontalAlignment = HorizontalAlignment.Left, .Margin = New Thickness(6, 2, 0, 5)})
            '添加前置列表
            For Each Dependency In Dependencies
                Stack.Children.Add(Dependency.ToResourceItem(False, False))
            Next
            '添加结尾间隔
            Stack.Children.Add(New TextBlock With {.Text = "版本列表", .FontSize = 14, .HorizontalAlignment = HorizontalAlignment.Left, .Margin = New Thickness(6, 12, 0, 5)})
        End If
        Dim Rows As New MyVirtualList
        Dim IsPack = Not RestrictMcDownload AndAlso TargetResourceType = ResourceTypes.ModPack
        Rows.SetRows(Versions.Count, 42,
        Function(Index, OldRow)
            Dim Row = Versions(Index).CreateListItem(IsBadDisplay:=HasDuplicates)
            AddHandler Row.Click, If(IsPack, CType(AddressOf Install_Click, MyListItem.ClickEventHandler), AddressOf Save_Click)
            If IsPack Then
                Dim BtnSave As New MyIconButton With {.Logo = Logo.IconButtonSave, .ToolTip = "另存为"}
                AddHandler BtnSave.Click, AddressOf Save_Click
                Row.Buttons = {BtnSave}
            End If
            Return Row
        End Function)
        Stack.Children.Add(Rows)
        Stack.Children.Add(New FrameworkElement With {.Height = 18})
        Stack.Tag = Nothing
    End Sub
    Private Shared Function GetGroupedVersionName(Name As String, GroupedByDrop As Boolean, FoldOld As Boolean) As String
        If String.IsNullOrEmpty(Name) Then Return "其他"
        Dim Drop = McVersion.VersionToDrop(Name)
        If Name.Contains("w") OrElse Drop = 209 Then
            Return "快照版"
        ElseIf Not McVersion.IsStandardFormat(Name) OrElse (FoldOld AndAlso Drop < 120) Then
            Return "远古版"
        ElseIf GroupedByDrop Then
            Return McVersion.DropToVersion(Drop)
        Else
            Return Name
        End If
    End Function

#End Region

    Private IsFirstInit As Boolean = True
    Public Sub Init() Handles Me.PageEnter
        AniControlEnabled += 1
        LoadPageArguments()
        PanBack.ScrollToHome()

        '重启加载器
        If IsFirstInit Then
            '在 Me.Initialized 已经初始化了加载器，不再重复初始化
            IsFirstInit = False
        Else
            PageLoaderRestart(IsForceRestart:=True)
        End If

        '放置当前工程
        If ResourceItem IsNot Nothing Then PanIntro.Children.Remove(ResourceItem)
        ResourceItem = Project.ToResourceItem(True, True).Init()
        ResourceItem.CanInteraction = False
        ResourceItem.Margin = New Thickness(-8.5, -8.5, 0, 6.5)
        ResourceItem.LabVersion.MaxWidth = ResourceItem.LabVersion.Width
        ResourceItem.LabVersion.Width = Double.NaN
        ResourceItem.LabVersion.Margin = New Thickness(4, 0, 30, 0)
        PanIntro.Children.Insert(0, ResourceItem)

        '决定按钮显示
        BtnIntroWeb.Text = $"转到 {Project.Platform}"
        BtnIntroWiki.Visibility = If(Project.WikiId = 0, Visibility.Collapsed, Visibility.Visible)

        RefreshPackProgress()
        AniControlEnabled -= 1
    End Sub

    Private Function ActivePack() As LoaderBase
        Return LoaderTaskbar.FirstOrDefault(Function(job) job.PackStatus?.Source IsNot Nothing AndAlso
            job.PackStatus.Source.Platform = Project.Platform.ToString() AndAlso job.PackStatus.Source.Project = Project.Id AndAlso
            (job.State = LoadState.Loading OrElse job.PackStatus.Pending))
    End Function

    Private Sub RefreshPackProgress()
        Dim job = ActivePack()
        BtnPackProgress.Visibility = If(job Is Nothing, Visibility.Collapsed, Visibility.Visible)
        If job IsNot Nothing Then BtnPackProgress.Text = job.PackStatus.Current.Stage & " · 查看进度"
    End Sub

    Private Sub OpenPackProgress() Handles BtnPackProgress.Click
        If ActivePack() Is Nothing Then
            RefreshPackProgress()
            Return
        End If
        FrmMain.PageChange(FormMain.PageType.TaskManager)
    End Sub

    '整合包安装
    Public Shared Async Sub InstallPack(Project As ResourceProject, File As ResourceVersion, LogoFileAddress As String, Optional Started As Action(Of LoaderBase) = Nothing)
        Try
            Dim Source = ModpackManager.SourceFor(Project, File)
            If Await Task.Run(Function() ModpackManager.OfferUpdate(Source.Platform, Source, Nothing, File)) Then Return
            Dim LoaderName As String = $"{Project.Platform} 整合包下载：{Project.TranslatedName} "
            Dim PackName As String = Project.TranslatedName.Replace(".zip", "").Replace(".rar", "").Replace(".mrpack", "").Replace("\", "＼").Replace("/", "／").Replace("|", "｜").Replace(":", "：").Replace("<", "＜").Replace(">", "＞").Replace("*", "＊").Replace("?", "？").Replace("""", "").Replace("： ", "：")
            Dim InstanceName As String = GetModpackInstanceName(PackName, AlwaysAsk:=True)
            Dim Loader = Await StartPackDownload(File, Source, InstanceName, LogoFileAddress, LoaderName)
            If Loader Is Nothing Then Return
            Started?.Invoke(Loader)
            FrmMain.BtnExtraDownload.ShowRefresh()
            FrmMain.PageChange(FormMain.PageType.TaskManager)
        Catch ex As OperationCanceledException
            Return
        Catch ex As Exception
            Logger.Error(ex, "下载资源整合包失败")
            Hint("下载整合包失败：" & ex.GetDisplay(False), HintType.Red)
        End Try
    End Sub

    Public Async Sub Install_Click(sender As MyListItem, e As EventArgs)
        Try

            '获取基本信息
            Dim File As ResourceVersion = sender.Tag
            Dim Source = ModpackManager.SourceFor(Project, File)
            Dim Current = Project
            '同项目允许选其他版本或实例，重复任务在确定目标后按实例拦截。
            If Await Task.Run(Function() ModpackManager.OfferUpdate(Source.Platform, Source, Nothing, File)) Then Return
            If Current IsNot Project Then Return
            Dim LoaderName As String = $"{Project.Platform} 整合包下载：{Project.TranslatedName} "

            '获取版本名
            Dim PackName As String = Project.TranslatedName.Replace(".zip", "").Replace(".rar", "").Replace(".mrpack", "").Replace("\", "＼").Replace("/", "／").Replace("|", "｜").Replace(":", "：").Replace("<", "＜").Replace(">", "＞").Replace("*", "＊").Replace("?", "？").Replace("""", "").Replace("： ", "：")
            Dim InstanceName As String = GetModpackInstanceName(PackName, AlwaysAsk:=True)

            Await StartPackDownload(File, Source, InstanceName, ResourceItem.PathLogo.FileSource, LoaderName)
            FrmMain.BtnExtraDownload.ShowRefresh()
            FrmMain.PageChange(FormMain.PageType.TaskManager)

        Catch ex As OperationCanceledException
            Return
        Catch ex As Exception
            Logger.Error(ex, "下载资源整合包失败")
        End Try
    End Sub

    Friend Shared Async Function StartPackDownload(File As ResourceVersion, Source As ModpackSource, InstanceName As String,
                                                   LogoFileAddress As String, LoaderName As String) As Task(Of LoaderCombo(Of String))
        Dim Loaders As New List(Of LoaderBase)
        '在线整合包先下载到独占缓存。取消下载时不能清理玩家可能已在使用的同名实例。
        Dim Folder = McFolderSelected
        Dim InstanceFolder = Path.Combine(Folder, "versions", InstanceName)
        Dim Staging = Await Task.Run(Function() RequestTaskTempFolder())
        Dim Target = Path.Combine(Staging, "原始整合包." & If(Source.Platform = "CurseForge", "zip", "mrpack"))
        Dim Archive = File.ToNetFile(Target, ResourceVersion.DownloadReason.Standalone, File.GameVersions.FirstOrDefault, File.ModLoaders)
        Dim progress As New ModpackProgress With {.Source = Source}
        Dim transfer As New LoaderDownload("下载整合包文件", {Archive}) With {.ProgressWeight = 10, .Block = True}
        progress.Report("等待原包下载")
        progress.Watch(transfer)
        Loaders.Add(transfer)
        Loaders.Add(New LoaderTask(Of Integer, Integer)("准备安装整合包",
        Sub(Worker)
            If Worker.IsCanceled Then Throw New OperationCanceledException()
            If Not PathUtils.IsSame(Folder, McFolderSelected) OrElse Directory.Exists(InstanceFolder) OrElse IO.File.Exists(InstanceFolder) Then
                Throw New IOException("游戏目录已切换或同名实例已存在，请重新选择安装目标。")
            End If
            Dim token = Worker.CreateCancellationToken()
            progress.Report("解析整合包")
            Dim installation = ModpackInstall(Target, InstanceName,
                If(Not String.IsNullOrEmpty(LogoFileAddress) AndAlso FileUtils.Exists(LogoFileAddress), LogoFileAddress, Nothing),
                Source, Progress:=progress)
            If installation Is Nothing Then Throw New OperationCanceledException()
            '内部安装器已启动，保留原有目录锁和收尾逻辑，不能再次调用 Start。
            Using registration = token.Register(Sub() installation.Cancel())
                While installation.State = LoadState.Loading OrElse progress.Pending
                    Try
                        If Not token.IsCancellationRequested Then Worker.Progress = Math.Min(0.999, installation.Progress)
                        Thread.Sleep(50)
                    Catch ex As ThreadInterruptedException
                        '取消会中断工作线程，但安装器仍需清理目录并释放锁。
                        installation.Cancel()
                    End Try
                End While
            End Using
            If installation.State = LoadState.Failed Then Throw New IOException("整合包安装失败。", installation.Error)
            If installation.State <> LoadState.Finished Then Throw New OperationCanceledException()
            Try
                FileUtils.Delete(Target)
            Catch ex As Exception
                Logger.Info("安装完成，原包缓存将在下次启动时清理。")
            End Try
        End Sub) With {.ProgressWeight = 90})

        '启动
        Dim Loader As New LoaderCombo(Of String)(LoaderName, Loaders) With {.OnStateChanged =
        Sub(MyLoader)
            Select Case MyLoader.State
                Case LoadState.Failed
                    Hint(MyLoader.Name & "失败：" & MyLoader.Error.GetDisplay(False), HintType.Red)
                Case LoadState.Canceled
                    Hint(MyLoader.Name & If(progress.Pending, "正在取消…", "已取消！"), HintType.Blue)
                Case LoadState.Loading
                    Return '不重新加载版本列表
            End Select
            '缓存仅供这个任务使用，异常退出时也会由启动器在下次启动清理。
        End Sub}
        Loader.Start(Staging)
        progress.Attach(Loader)
        LoaderTaskbarAdd(Loader)
        Return Loader
    End Function

    '资源下载；整合包另存为
    Public Shared ReadOnly CachedFolder As New ConcurrentDictionary(Of ResourceTypes, String) '仅在本次缓存的下载文件夹
    Friend Shared Sub OpenDownloadLocation(Kind As ResourceTypes, Location As String)
        Select Case Kind
            Case ResourceTypes.ModPack, ResourceTypes.Map, ResourceTypes.ResourcePack, ResourceTypes.Shader
                OpenExplorer(Location)
        End Select
    End Sub
    Public Sub Save_Click(sender As Object, e As EventArgs)
        Dim File As ResourceVersion = If(TypeOf sender Is MyListItem, sender, sender.Parent).Tag
        Dim Source = Project
        Dim DownloadTarget = FrmMain?.PageCurrent?.DownloadTarget
        Dim Reason = If(TargetResourceType = ResourceTypes.Any, ResourceVersion.DownloadReason.Dependency, ResourceVersion.DownloadReason.Standalone)
        RunInNewThread(
        Sub()
            Dim Preparation = UiDiagnostics.Track("下载保存目录查找")
            Try
                Dim Desc As String = Nothing
                Select Case File.ResourceType
                    Case ResourceTypes.ModPack : Desc = "整合包"
                    Case ResourceTypes.Mod : Desc = "Mod "
                    Case ResourceTypes.ResourcePack : Desc = "资源包"
                    Case ResourceTypes.Shader : Desc = "光影包"
                    Case ResourceTypes.Map : Desc = "地图"
                    Case ResourceTypes.DataPack : Desc = "数据包"
                End Select
                '确认默认保存位置
                Dim DefaultFolder As String = Nothing
                If File.ResourceType <> ResourceTypes.ModPack Then
                    Dim SubFolder = Resource.GetSubFolder(File.ResourceType)
                    Dim IsInstanceSuitable As Func(Of McInstance, Boolean) = Nothing
                    '获取资源所需的加载器
                    Dim AllowedLoaders As ModLoaders = ModLoaders.None
                    If File.ModLoaders <> ModLoaders.None Then
                        AllowedLoaders = File.ModLoaders
                    ElseIf Source.ModLoaders <> ModLoaders.None Then
                        AllowedLoaders = Source.ModLoaders
                    End If
                    Logger.Info($"{Desc}要求的加载器种类：{AllowedLoaders}")
                    '判断某个版本是否符合资源要求
                    IsInstanceSuitable =
                    Function(Instance As McInstance)
                        If Not Instance.IsLoaded Then Instance.Load()
                        '只对 Mod 和数据包进行版本检测
                        If File.ResourceType = ResourceTypes.Mod OrElse File.ResourceType = ResourceTypes.DataPack Then
                            If Not File.GameVersions.Any( '判断是否有任何一个版本匹配
                            Function(FileVersion)
                                Dim FileIsSnapshot As Boolean = FileVersion.Contains("预览版") OrElse Not FileVersion.Contains(".")
                                Dim InstanceIsSnapshot As Boolean = Instance.Version.VanillaName.Contains("snapshot") OrElse Not Instance.Version.VanillaName.Contains(".")
                                If FileIsSnapshot <> InstanceIsSnapshot Then
                                    '只有一种是预览版
                                    Return False
                                ElseIf Not FileIsSnapshot AndAlso Not InstanceIsSnapshot Then
                                    '都不是预览版
                                    Return FileVersion = Instance.Version.VanillaName
                                Else
                                    '都是预览版
                                    Dim FileIsNewFormat As Boolean = FileVersion.Contains(".") AndAlso Val(FileVersion.BeforeFirst(".")) > 1
                                    Dim InstanceIsNewFormat As Boolean = Instance.Version.Drop > 250
                                    If FileIsNewFormat <> InstanceIsNewFormat Then
                                        '只有一种是新格式快照
                                        Return False
                                    ElseIf FileIsNewFormat AndAlso InstanceIsNewFormat Then
                                        '都是新格式快照
                                        Return FileVersion.BeforeFirst(" ") = Instance.Version.VanillaName.BeforeFirst("-")
                                    Else
                                        '都是旧格式快照
                                        If FileVersion.Contains("w") AndAlso Instance.Version.VanillaName.Contains("w") Then
                                            '都是 w 快照
                                            Return FileVersion = Instance.Version.VanillaName
                                        Else
                                            '不全是 w 快照
                                            Return True '只能假定相同，无法判断
                                        End If
                                    End If
                                End If
                            End Function) Then Return False
                        End If
                        '加载器
                        Return AllowedLoaders = ModLoaders.None OrElse (AllowedLoaders And Instance.Version.ModLoaders) <> 0
                    End Function
                    '获取常规资源默认下载位置
                    DefaultFolder = DownloadTarget?.PackDestination(File.ResourceType)
                    If DefaultFolder IsNot Nothing Then
                        DirectoryUtils.Create(DefaultFolder)
                        Logger.Info($"使用管理中的实例作为默认下载位置：{DefaultFolder}")
                    ElseIf CachedFolder.TryGetValue(File.ResourceType, DefaultFolder) Then
                        Logger.Info($"使用上次下载时的文件夹作为默认下载位置：{DefaultFolder}")
                    ElseIf McInstanceSelected IsNot Nothing AndAlso IsInstanceSuitable(McInstanceSelected) Then
                        DefaultFolder = $"{McInstanceSelected.PathIndie}{SubFolder}"
                        DirectoryUtils.Create(DefaultFolder)
                        Logger.Info($"使用当前版本作为默认下载位置：{DefaultFolder}")
                    Else
                        '查找所有可能的版本
                        Dim NeedLoad As Boolean = McInstanceListLoader.State <> LoadState.Finished
                        If NeedLoad Then
                            Hint("正在查找适合的游戏版本……")
                            LoaderFolderRun(McInstanceListLoader, McFolderSelected, LoaderFolderRunType.ForceRun, MaxDepth:=1, ExtraPath:="versions\", WaitForExit:=True)
                        End If
                        Dim SuitableInstanceList = McInstanceList.Values.SelectMany(Function(l) l).Where(Function(v) IsInstanceSuitable(v)).
                            Select(Function(v) DirectoryUtils.GetInfo($"{v.PathIndie}{SubFolder}")).
                            Select(Function(d) (Folder:=d, Modified:=If(d.Exists, d.LastWriteTimeUtc, Date.MinValue))).ToList()
                        If SuitableInstanceList.Any() Then
                            '仅当最近修改时间相同，才有必要枚举目录中的全部文件。
                            Dim Latest = SuitableInstanceList.Max(Function(d) d.Modified)
                            Dim Candidates = SuitableInstanceList.Where(Function(d) d.Modified = Latest).Select(Function(d) d.Folder).ToList()
                            Dim SelectedInstance = If(Candidates.Count = 1, Candidates(0),
                                Candidates.OrderByDescending(Function(d) If(d.Exists, d.EnumerateFiles().Count(), -1)).First())
                            DefaultFolder = PathUtils.RemoveExtendedPrefix(SelectedInstance.FullName)
                            DirectoryUtils.Create(DefaultFolder)
                            Logger.Info($"使用适合的游戏版本作为默认下载位置：{DefaultFolder}")
                        Else
                            DefaultFolder = McFolderSelected
                            If NeedLoad Then
                                Hint($"当前 MC 文件夹中没有找到合适的版本！")
                            Else
                                Logger.Info("由于当前版本不兼容，使用当前的 MC 文件夹作为默认下载位置")
                            End If
                        End If
                    End If
                End If
                '获取基本信息
                Dim FileName = File.DownloadName(Source)
                RunInUi(
                Sub()
                    '弹窗要求选择保存位置
                    Dim Target As String
                    Dim Ext As String = If(File.ResourceType = ResourceTypes.Mod,
                        If(PathUtils.GetExtension(File.FileName) = "litemod", "litemod", "jar"),
                        If(PathUtils.GetExtension(File.FileName) = "mrpack", "mrpack", "zip"))
                    Using UiDiagnostics.Track("保存对话框（含用户选择时间）")
                        Target = Dialogs.SaveFile("选择保存位置", FileName, DefaultFolder, {(Ext, Desc & "文件")})
                    End Using
                    If Target Is Nothing Then Return
                    StartResourceDownload(File, Target, Desc, Reason, DefaultFolder)
                End Sub)
            Catch ex As Exception
                Logger.Error(ex, "保存资源文件失败")
            Finally
                Preparation.Dispose()
            End Try
        End Sub, "Download Resource Detail Save")
    End Sub

    Private Shared ReadOnly SavingFiles As New ConcurrentDictionary(Of String, Byte)(StringComparer.OrdinalIgnoreCase)

    '详情页面和 MCP 都由玩家在保存对话框中选定目标，共用整合包写入检查和任务登记。
    Friend Shared Function StartResourceDownload(File As ResourceVersion, Target As String, Desc As String,
                                                 Reason As ResourceVersion.DownloadReason, DefaultFolder As String,
                                                 Optional NewFileOnly As Boolean = False, Optional BeforeStart As Action = Nothing,
                                                 Optional CommitNewFile As Action(Of String, CancellationToken) = Nothing,
                                                 Optional Tracking As Mcp.McpTasks.Record = Nothing) As LoaderBase
        Dim Root = ModpackManager.DownloadRoot(Target)
        If Root IsNot Nothing AndAlso ModpackManager.BlocksWrite(Root) Then
            Hint("此实例正在更新整合包或等待恢复，请稍后下载。", HintType.Red)
            Return Nothing
        End If
        Using UiDiagnostics.Track("启动资源下载")
            '构造步骤加载器
            Dim LoaderName As String = Desc & "下载：" & PathUtils.GetFileNameWithoutExtension(Target) & " "
            If DefaultFolder IsNot Nothing AndAlso Not PathUtils.IsSame(PathUtils.RemoveLastPart(Target), DefaultFolder) Then CachedFolder(File.ResourceType) = PathUtils.RemoveLastPart(Target)
            Dim Loaders As New List(Of LoaderBase)
            Dim Destination = If(NewFileOnly, Path.Combine(Path.GetDirectoryName(Target), Guid.NewGuid().ToString("N") & ".pcltmp"), Target)
            Dim Download = File.ToNetFile(Destination, Reason)
            Loaders.Add(New LoaderDownload("下载文件", {Download}) With {.ProgressWeight = 6, .Block = True})
            If NewFileOnly Then
                '在同一目录完成校验再提交。即使玩家在下载途中放入了同名文件，也不会覆盖。
                Loaders.Add(New LoaderTask(Of Integer, Integer)("保存资源文件",
                    Sub(Worker)
                        If Worker.IsCanceled Then Throw New OperationCanceledException()
                        If Root IsNot Nothing AndAlso ModpackManager.BlocksWrite(Root) Then Throw New IOException("实例正在更新或等待恢复。")
                        If Tracking IsNot Nothing Then Tracking.Stage = "verify"
                        If CommitNewFile Is Nothing Then
                            IO.File.Move(Destination, Target)
                        Else
                            CommitNewFile(Destination, Worker.CreateCancellationToken())
                        End If
                        If Tracking IsNot Nothing Then Tracking.Committed = True
                    End Sub))
            End If
            '启动
            Dim Loader As New LoaderCombo(Of Integer)(LoaderName, Loaders) With {.OnStateChanged =
            Sub(MyLoader)
                LoaderStateChangedHintOnly(MyLoader)
                If MyLoader.State = LoadState.Finished AndAlso (File.ResourceType = ResourceTypes.ModPack OrElse File.ResourceType = ResourceTypes.Map) Then OpenExplorer(Target)
            End Sub}
            Dim Key = Path.Combine(ModpackManager.InstallationKey(Path.GetDirectoryName(Target)), Path.GetFileName(Target))
            If Not SavingFiles.TryAdd(Key, 0) Then
                Hint("已有下载任务正在保存此文件。", HintType.Red)
                Return Nothing
            End If
            AddHandler Loader.OnStateChangedUi, Sub(SenderLoader, State, Previous)
                If State = LoadState.Loading OrElse State = LoadState.Waiting Then Return
                SavingFiles.TryRemove(Key, Nothing)
                ModpackManager.ResourceDownloads.TryRemove(Loader, Nothing)
                If NewFileOnly AndAlso State <> LoadState.Finished Then
                    RunInNewThread(
                        Sub()
                            Try
                                Download.DiscardTemporaryOutput()
                            Catch ex As Exception
                                Logger.Warn(ex, "清理下载临时文件失败")
                            Finally
                                If Tracking IsNot Nothing Then Interlocked.Decrement(Tracking.Running)
                            End Try
                        End Sub, "清理资源下载临时文件")
                ElseIf Tracking IsNot Nothing Then
                    Interlocked.Decrement(Tracking.Running)
                End If
            End Sub
            If Not ModpackManager.RegisterResourceDownload(Loader, Key) Then
                SavingFiles.TryRemove(Key, Nothing)
                Hint("此实例尚未安装完成，请稍后下载。", HintType.Red)
                Return Nothing
            End If
            Try
                BeforeStart?.Invoke()
                Loader.Start(1)
            Catch
                SavingFiles.TryRemove(Key, Nothing)
                ModpackManager.ResourceDownloads.TryRemove(Loader, Nothing)
                Throw
            End Try
            LoaderTaskbarAdd(Loader)
            FrmMain.BtnExtraDownload.ShowRefresh()
            FrmMain.BtnExtraDownload.Ribble()
            Return Loader
        End Using
    End Function

    Private Sub BtnIntroWeb_Click(sender As Object, e As EventArgs) Handles BtnIntroWeb.Click
        OpenWebsite(Project.Website)
    End Sub
    Private Sub BtnIntroWiki_Click(sender As Object, e As EventArgs) Handles BtnIntroWiki.Click
        OpenWebsite("https://www.mcmod.cn/class/" & Project.WikiId & ".html")
    End Sub
    Private Sub BtnIntroCopy_Click(sender As Object, e As EventArgs) Handles BtnIntroCopy.Click
        ClipboardSet(ResourceItem.Title)
    End Sub

    'Mod / 数据包 互相跳转
    Private Sub HintAlternative_Click() Handles HintAlternative.Click
        TargetResourceType = If(TargetResourceType = ResourceTypes.Mod, ResourceTypes.DataPack, ResourceTypes.Mod)
        FrmMain.PageCurrent.Additional(4) = TargetResourceType '加载器会从这里重新拿数据
        PageLoaderRestart(IsForceRestart:=True)
    End Sub

End Class
