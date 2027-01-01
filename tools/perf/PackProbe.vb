Imports System.Windows.Threading

Friend Module PerfProbe
    Private ReadOnly Home As String = Environment.GetEnvironmentVariable("PCL_PERF") & "\"
    Private ReadOnly Output As String = Home & "measure.tsv"
    Private ReadOnly Url As String = Environment.GetEnvironmentVariable("BENCH_URL")
    Public Started As Integer
    Private Const TranslationTitle As String = "Minecraft-Mod-Language-Modpack-Converted-1.21.1"
    Private Const TranslationFile As String = TranslationTitle & ".zip"
    Private Requests As Integer
    Private Confirms As Integer
    Private Answer As Integer = 1
    Private ReadOnly AliasRoot As String = Home & "game\versions\alias\"
    Private ReadOnly AwaitNetwork As New ManualResetEventSlim(False)
    Private ReadOnly QueryStarted As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
    Private FailFirstBatch As Integer
    Private Offline As String
    Private ResponseCase As String
    Private ReadOnly DetailPending As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
    Private ReadOnly ReleaseDetail As New ManualResetEventSlim(False)
    Private CancelOnReplace As Boolean
    Private Replaced As TaskCompletionSource(Of Boolean)
    Private DuringMerge As TaskCompletionSource(Of Boolean)

    Public Sub AfterDeduplication(Child As LoaderDownload)
        If Child.Name <> "cancel-dedup" Then Return
        Child.Parent.Cancel()
        Require(Child.State = LoadState.Canceled, "child cancel")
        Child.Files.Single().DiscardTemporaryOutput()
    End Sub

    Public Sub Merging()
        If DuringMerge Is Nothing Then Return
        DuringMerge.TrySetResult(True)
        Thread.Sleep(180)
    End Sub

    Public Sub AfterReplace(Parent As LoaderBase)
        If CancelOnReplace Then Parent.Cancel()
        If Replaced Is Nothing Then Return
        Replaced.TrySetResult(True)
        Try
            Thread.Sleep(600)
        Catch ex As ThreadInterruptedException
            Thread.Sleep(350)
        End Try
    End Sub

    Public Function LocalApi(Address As String) As String
        Interlocked.Increment(Requests)
        QueryStarted.TrySetResult(True)
        If Address.EndsWith("/v2/version_files") AndAlso Interlocked.Exchange(FailFirstBatch, 0) = 1 Then Throw New IOException("failed batch")
        If Not AwaitNetwork.Wait(10000) Then Throw New TimeoutException("waiting for local list")
        If Offline IsNot Nothing AndAlso Address.Contains(Offline) Then Throw New IOException("offline")
        If Address.EndsWith("/v1/mods/50001/files") Then
            DetailPending.TrySetResult(True)
            If Not ReleaseDetail.Wait(15000) Then Throw New TimeoutException("pending project detail")
            Return Url & New Uri(Address).AbsolutePath & "?detail"
        End If
        Return Url & New Uri(Address).AbsolutePath & If(ResponseCase Is Nothing, "", "?" & ResponseCase)
    End Function

    Private LogSite As String
    Public Function ChooseLog(Caption As String, Title As String, ParamArray Buttons As String()) As Integer
        Require(Title = "查看更新日志" AndAlso Buttons.SequenceEqual({"Modrinth", "CurseForge", "取消"}), "platform choice")
        Return 1
    End Function
    Public Sub OpenLog(Address As String)
        LogSite = New Uri(Address).Host
    End Sub

    Public Function Confirm(Caption As String, Title As String, ParamArray Buttons As String()) As Integer
        Confirms += 1
        If Buttons.Length = 3 Then
            Require(Caption.StartsWith("是否要更新 renamed？") AndAlso Caption.Contains("当前版本") AndAlso Caption.Contains("最新版本") AndAlso
                    Buttons.SequenceEqual({"更新", "查看更新日志", "取消"}), "update preview " & Caption)
        Else
            Require(Caption.Contains("共用"), "missing shared warning")
        End If
        Return Answer
    End Function

    Public Sub Failed(Ex As Exception)
        IO.File.AppendAllText(Output, "ERROR " & Ex.ToString() & vbLf)
        Environment.Exit(10)
    End Sub

    Private Sub Require(Condition As Boolean, Message As String)
        If Not Condition Then Throw New Exception(Message)
    End Sub

    Private Sub Mark(Message As String)
        IO.File.AppendAllText(Output, Message & vbLf)
    End Sub

    Public Sub Execute()
        Try
            If Not IO.File.Exists(Home & "isolated") OrElse Not Url.StartsWith("http://127.0.0.1:") Then Environment.Exit(11)
            IO.File.WriteAllText(Output, "")
            MeloongCore.Main.Init("PclBench")
            MeloongCore.Wpf.Main.Init()
            Logger.Instance = New TestLog
            _McFolderSelected = Home & "game\"
            IO.Directory.CreateDirectory(PathTemp & "Cache\")
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Normal, New Action(AddressOf MainRun))
        Catch ex As Exception
            Failed(ex)
        End Try
    End Sub

    Private Class TestLog
        Inherits BaseLogger
        Public Overrides Sub HandleBehavior(rawMessage As String, formattedMessage As String, behavior As LogBehavior, ex As Exception)
            If ex IsNot Nothing Then
                SyncLock Me
                    IO.File.AppendAllText(Home & "logs.txt", rawMessage & vbLf & ex.ToString() & vbLf)
                End SyncLock
            End If
        End Sub
    End Class

    Private Async Function UntilReady(Page As PageInstanceResources) As Task
        For i = 1 To 900
            Page.UpdateLayout()
            If Page.IsLoaded AndAlso Not Page.CheckingPacks AndAlso Page.BtnManageSelectAll.IsEnabled Then Return
            Await Task.Delay(20)
        Next
        Throw New Exception("timeout: " & Page.BtnFilterCanUpdate.Text)
    End Function

    Private Sub Capture(Visual As FrameworkElement, Name As String)
        Dim Bitmap As New System.Windows.Media.Imaging.RenderTargetBitmap(660, 400, 96, 96, PixelFormats.Pbgra32)
        Bitmap.Render(Visual)
        Dim Encoder As New System.Windows.Media.Imaging.PngBitmapEncoder()
        Encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(Bitmap))
        Using Sink = IO.File.Create(Home & Name & ".png")
            Encoder.Save(Sink)
        End Using
    End Sub

    Private Async Function CheckRowsAndCache(Page As PageInstanceResources, Instance As McInstance) As Task
        Dim Samples = ScanPacks(Home & "titles", CancellationToken.None).ToDictionary(Function(p) p.File.Name)
        For Each Expected In {("renamed.v2.ZIP", "暮色之森"), ("partial.zip", "冬雪"), ("too-large.zip", "too-large"),
                              ("long-name.zip", "long-name"), ("bad-unicode.zip", "bad-unicode"),
                              ("broken.zip", "broken"), ("folder.v2", "folder.v2"), ("shader.v1", "月光"),
                              ("simple.zip", "simple"), ("novalue.zip", "novalue"), ("literal.zip", "Test\u5149")}
            Dim Sample = Samples(Expected.Item1)
            Dim Snapshot = Sample.LocalCopy()
            Dim ResourceTitle = If(Sample.IsFolder, Expected.Item1, Path.GetFileNameWithoutExtension(Expected.Item1))
            Require(Sample.DisplayName(ResourceTypes.ResourcePack) = ResourceTitle AndAlso Snapshot.DisplayName(ResourceTypes.ResourcePack) = ResourceTitle,
                    "local resource title " & Expected.Item1)
            Require(Sample.DisplayName(ResourceTypes.Shader) = Expected.Item2 AndAlso Sample.DisplayTags().Count = 0 AndAlso
                    Snapshot.DisplayName(ResourceTypes.Shader) = Expected.Item2, "shader title " & Expected.Item1)
        Next
        Require(Samples("folder.zip").DisplayName(Page.Kind) = "folder.zip" AndAlso
                Samples("pack.zip.ZIP").DisplayName(Page.Kind) = "pack.zip" AndAlso Samples("pack.zip.ZIP").EmbeddedName = "包内别名", "strip only the last zip extension on files")
        Mark("local resource pack titles, shader names, formatted components and invalid/oversize metadata OK")
        Dim Rows = Page.PanList.Children.OfType(Of MyLocalModItem)().ToDictionary(Function(r) r.Entry.File.Name)
        Dim Local = Rows("local")
        Dim Unknown = Rows(TranslationFile)
        Answer = 1
        Page.Info_Click(New MyIconButton With {.Tag = Unknown}, EventArgs.Empty)
        Require(LocalTitle = TranslationTitle AndAlso LocalContent.StartsWith("文件：" & TranslationFile & "（") AndAlso
                WikiLink.StartsWith("https://www.mcmod.cn/s?key="), "local zip details")
        Answer = 2
        WikiLink = Nothing
        Page.Info_Click(Local, EventArgs.Empty)
        Require(LocalTitle = "local" AndAlso LocalContent = "文件夹：local" AndAlso WikiLink Is Nothing, "local folder and cancel")
        Answer = 1
        Dim Resource = Rows("renamed.zip")
        Require(Local.Title = "local" AndAlso Local.Description = "local" AndAlso Local.PanTags.Visibility = Visibility.Collapsed, "folder")
        Require(Unknown.Title = TranslationTitle AndAlso Unknown.Description = TranslationFile AndAlso
                DirectCast(Unknown.Entry, LocalPack).EmbeddedName Is Nothing AndAlso Unknown.PanTags.Visibility = Visibility.Collapsed AndAlso
                Unknown.PathLogo.ActualSource.EndsWith("NoIcon.png"), "gray fallback")
        For i = 1 To 200
            If Local.PathLogo.ActualSource = "pack.png" AndAlso Resource.PathLogo.ActualSource = Resource.PathLogo.FileSource Then Exit For
            Await Task.Delay(20)
        Next
        Require(Local.PathLogo.ActualSource = "pack.png" AndAlso Resource.PathLogo.Source = Url & "/icon.png" AndAlso
                Resource.PathLogo.ActualSource = Resource.PathLogo.FileSource, "local/remote icon " & Resource.PathLogo.ActualSource)
        Dim Pack = DirectCast(Resource.Entry, LocalPack)
        Require(Pack.OtherProject.RawName = "CF resource" AndAlso Pack.DisplayTags().Contains("32x") AndAlso
                (Await Task.Run(Function() Pack.Icon.Value)) IsNot Nothing, "project tags and zip icon")
        For Each Term In {"CF resource", "MR resource", "32x"}
            Page.SearchBox.Text = Term
            Require(Page.PanList.ItemCount >= 2, "search " & Term)
        Next
        Dim First = Requests
        Page.PageOther_Loaded()
        Await UntilReady(Page)
        Require(First = 6 AndAlso Requests = First AndAlso Page.SearchBox.Text = "32x", "warm cache " & First & " -> " & Requests)
        Page.SearchBox.Text = ""
        Dim Folder = PackFolder(Instance.PathIndie, Page.Kind)
        IO.File.WriteAllText(Folder & "\local\pack.mcmeta", "{""pack"":{""name"":""暮色花园""}}")
        Page.PageOther_Loaded()
        Await UntilReady(Page)
        Local = Page.PanList.Children.OfType(Of MyLocalModItem)().Single(Function(r) r.Entry.File.Name = "local")
        Require(Local.Title = "local" AndAlso Local.Description = "local" AndAlso Local.ToolTip.ToString().Contains("暮色花园") AndAlso Local.PanTags.Children.Count = 0 AndAlso Requests = First, "metadata-only change")
        Page.SearchBox.Text = "暮色花园"
        Require(Page.PanList.ItemCount = 1, "search embedded title")
        Page.SearchBox.Text = ""
        Dim Fresh = ScanPacks(Folder, CancellationToken.None)
        Dim Context = $"{Instance.PathVersion}|{Instance.PathIndie}|1.21.1|{CInt(Instance.Version.ModLoaders)}|{Instance.Version.HasOptiFine}"
        Dim Cache As New LocalPackCache(Context, Folder, Page.Kind)
        Cache.Restore(Fresh)
        Dim Cached = Fresh.Single(Function(p) p.File.Name = "renamed.zip")
        Require(Cached.HasUpdate AndAlso Cached.OtherProject.RawName = "CF resource" AndAlso Cached.ChangelogUrls.Count = 2 AndAlso
                Cached.EmbeddedName Is Nothing AndAlso Cached.Project.RawName = "MR resource" AndAlso Cached.DisplayName(Page.Kind) = "renamed", "disk cache")
        IO.File.AppendAllText(IO.Path.Combine(Folder, TranslationFile), "changed")
        AwaitNetwork.Reset()
        Page.PageOther_Loaded()
        For i = 1 To 150
            If Requests = First + 2 Then Exit For
            Await Task.Delay(10)
        Next
        Require(Page.CheckingPacks AndAlso Requests = First + 2, "pending changed file")
        Dim Copy = Folder & "\same-content.zip"
        IO.File.Copy(Folder & "\renamed.zip", Copy)
        Page.PageOther_Loaded()
        For i = 1 To 150
            Page.UpdateLayout()
            If Page.PanList.Children.OfType(Of MyLocalModItem)().Any(Function(r) r.Entry.File.Name = "same-content.zip" AndAlso
                r.Title = "same-content" AndAlso r.Entry.HasUpdate) Then Exit For
            Await Task.Delay(10)
        Next
        Require(Page.PanList.Children.OfType(Of MyLocalModItem)().Any(Function(r) r.Entry.File.Name = "same-content.zip" AndAlso
                r.Title = "same-content" AndAlso r.Entry.Project.RawName = "MR resource" AndAlso r.Entry.HasUpdate), "known hash during slow query")
        AwaitNetwork.Set()
        Await UntilReady(Page)
        IO.File.Delete(Copy)
        Page.PageOther_Loaded()
        Await UntilReady(Page)
        Require(Requests = First + 2, "changed only " & Requests)
        Page.UpdateLayout()
        DirectCast(Page.PanList.Children.OfType(Of MyLocalModItem)().Single(Function(r) r.Entry.File.Name = TranslationFile).Entry, LocalPack).CheckedUtc = Date.UtcNow.AddHours(-7)
        Page.PageOther_Loaded()
        Await UntilReady(Page)
        Require(Requests = First + 4, "expired only " & Requests)
        DirectCast(Page, IRefreshable).Refresh()
        Page.PageOther_Loaded()
        Await UntilReady(Page)
        Require(Requests = First * 2 + 4, "manual refresh " & Requests)
        Mark("pack names, tags, remote/zip/folder/default icons, cache hits +0, changed +2, expired +2, force +6 OK")
        Dim OldRow = Page.PanList.Children.OfType(Of MyLocalModItem)().Single(Function(r) r.Entry.File.Name = "renamed.zip")
        Dim Key = (OldRow.Entry.Project.Platform, OldRow.Entry.Project.Id)
        Await CheckDetailPage(Page, OldRow, Instance, BeforeUpdate:=True)
        Dim OldCache = ResourceVersion.ProjectFilesCache(Page.Kind)
        Require(OldCache.ContainsKey(Key), "warm detail cache")
        Dim ModCache = ResourceVersion.ProjectFilesCache.GetOrAdd(ResourceTypes.Mod,
            Function(k) New ConcurrentDictionary(Of (ResourcePlatforms, String), List(Of ResourceVersion)))
        '保留 MR 的热缓存，同时让同一资源包的 CF 查询跨过手动刷新。
        Dim OtherProject = DirectCast(OldRow.Entry, LocalPack).OtherProject
        Dim LateRequest = Task.Run(Function() ResourceVersion.FromProject(OtherProject))
        Try
            Require(Await Task.WhenAny(DetailPending.Task, Task.Delay(5000)) Is DetailPending.Task, "pending detail did not start")
            Offline = "/v2/projects"
            Page.ForcePackRefresh()
            Await UntilReady(Page)
        Finally
            ReleaseDetail.Set()
        End Try
        Dim Late = Await LateRequest
        Require(Late.Single().FileName = "resource2.zip" AndAlso Not ResourceVersion.ProjectFilesCache.ContainsKey(Page.Kind) AndAlso
                ResourceVersion.ProjectFilesCache(ResourceTypes.Mod) Is ModCache, "stale response or unrelated cache cleared")
        Mark("manual refresh isolates late project versions and retains Mod cache OK")
        Dim PartialRow = Page.PanList.Children.OfType(Of MyLocalModItem)().Single(Function(r) r.Entry.File.Name = "renamed.zip")
        Require(PartialRow.Title = "renamed" AndAlso PartialRow.Entry.Project.RawName = "CF resource" AndAlso PartialRow.Entry.HasUpdate AndAlso PartialRow.Entry.ChangelogUrls.Count = 2, "missing project")
        Dim Complete = Page.PanList.Children.OfType(Of MyLocalModItem)().Single(Function(r) r.Entry.File.Name = TranslationFile).Entry
        Require(Complete.OnlineDataLoaded AndAlso Not PartialRow.Entry.OnlineDataLoaded, "per-file completeness")
        Dim BeforeRetry = Requests
        Offline = Nothing
        ResponseCase = "retry"
        Page.PageOther_Loaded()
        Await UntilReady(Page)
        ResponseCase = Nothing
        Require(Requests = BeforeRetry + 6 AndAlso Complete Is Page.PanList.Children.OfType(Of MyLocalModItem)().
                Single(Function(r) r.Entry.File.Name = TranslationFile).Entry, "retry incomplete")
        Dim OldImage As New MyImage()
        OldImage.BeginInit()
        OldImage.EndInit()
        Dim Gate As New ManualResetEventSlim(False)
        OldImage.SetPackIcon(Nothing, New Lazy(Of ImageSource)(Function()
                                                                    Gate.Wait(1500)
                                                                    Return Pack.Icon.Value
                                                                End Function))
        OldImage.ClearIcon()
        OldImage.Source = OldImage.LoadingSource
        Gate.Set()
        Await Task.Delay(80)
        Require(OldImage.ActualSource = OldImage.LoadingSource, "recycled row")
        OldImage.SetPackIcon(Url & "/broken.png", Pack.Icon)
        For i = 1 To 160
            If OldImage.ActualSource = OldImage.FileSource Then Exit For
            Await Task.Delay(30)
        Next
        Require(OldImage.ActualSource = OldImage.FileSource, "invalid HTTP 200 image did not try mirror")
        Dim Batches = IO.Directory.CreateDirectory(Home & "batch").FullName
        For i = 0 To 50
            IO.File.WriteAllText(Path.Combine(Batches, i & ".zip"), i.ToString())
        Next
        Dim Series = ScanPacks(Batches, CancellationToken.None)
        FailFirstBatch = 1
        Dim Failed = Await CheckPackUpdates(Series, Page.Kind, "1.21.1", CancellationToken.None)
        Require(Failed.SequenceEqual({"Modrinth"}) AndAlso Series.Last().OnlineDataLoaded AndAlso
                Series.Where(Function(p) p.OnlineDataLoaded).Count() = 1, "independent batches")
        Mark("metadata outage, version retained, per-file retry, independent batches and recycled icon OK")
    End Function

    Private LocalTitle, LocalContent, WikiLink As String
    Public Function LocalDetails(Content As String, Title As String, Search As String, Back As String) As Integer
        Require(Search = "百科搜索" AndAlso Back = "返回", "local buttons")
        LocalTitle = Title
        LocalContent = Content
        Return Answer
    End Function
    Public Sub OpenWiki(Address As String)
        WikiLink = Address
    End Sub

    Private Async Function CheckDetailPage(Page As PageInstanceResources, Row As MyLocalModItem, Instance As McInstance,
                                           Optional BeforeUpdate As Boolean = False) As Task
        Dim Before = FrmMain, BeforeLeft = FrmInstanceLeft, BeforeDetail = FrmDownloadResourceDetail
        Dim Project = Row.Entry.Project
        Dim Key = (Project.Platform, Project.Id)
        Try
            FrmMain = New FormMain()
            FrmMain.PageCurrent = FormMain.PageType.InstanceSetup
            FrmMain.PageStack.Add(FormMain.PageType.Launch)
            FrmInstanceLeft = New PageInstanceLeft() With {.PageID = If(Page.Kind = ResourceTypes.Shader,
                FormMain.PageSubType.InstanceShader, FormMain.PageSubType.InstanceResourcePack)}
            FrmDownloadResourceDetail = Nothing
            Require(Not ResourceVersion.ProjectFilesCache.ContainsKey(Page.Kind), "cold detail cache")
            ResponseCase = If(BeforeUpdate, "detail-old", "detail")
            LocalTitle = Nothing
            If Page.Kind = ResourceTypes.ResourcePack Then
                Page.Info_Click(New MyIconButton With {.Tag = Row}, EventArgs.Empty)
            Else
                Page.Info_Click(Row, EventArgs.Empty)
            End If
            Dim Current = FrmMain.PageCurrent
            Require(Current.Page = FormMain.PageType.ResourceDetail AndAlso TypeOf FrmMain.PageRight Is PageDownloadResourceDetail AndAlso
                    LocalTitle Is Nothing AndAlso Current.Additional(0) Is Project AndAlso CStr(Current.Additional(2)) = Instance.Version.VanillaName AndAlso
                    CType(Current.Additional(3), ModLoaders) = ModLoaders.None AndAlso CType(Current.Additional(4), ResourceTypes) = Page.Kind, "detail routing " & Page.Kind)
            Require(Current.DownloadTarget.Instance Is Instance AndAlso
                    PathUtils.IsSame(Current.DownloadTarget.PackDestination(Page.Kind), PackFolder(Instance.PathIndie, Page.Kind)), "detail save folder")
            For i = 1 To 200
                If FrmDownloadResourceDetail.PanResults.Children.Count > 0 Then Exit For
                Await Task.Delay(10)
            Next
            Require(FrmDownloadResourceDetail.PanResults.Children.Count > 0, "detail versions " & Page.Kind)
            Dim Expected = If(BeforeUpdate, Row.Entry.ProjectVersion, Row.Entry.UpdateFile)
            Dim Download = ResourceVersion.ProjectFilesCache(Page.Kind)(Key).Single()
            Require(Download.FileName = Expected.FileName AndAlso Download.Hash = Expected.Hash AndAlso
                    Download.DownloadUrls.Contains(Url & "/" & If(Page.Kind = ResourceTypes.ResourcePack, "resource", "shader")), "detail primary file")
            FrmMain.PageBack()
            Require(FrmMain.PageCurrent.Page = FormMain.PageType.InstanceSetup AndAlso FrmMain.PageRight Is Page, "detail return " & Page.Kind)
            Mark(Page.Kind.ToString() & " project, " & Download.FileName & ", target folder and return OK")
        Finally
            ResponseCase = Nothing
            If Not BeforeUpdate Then ResourceVersion.ProjectFilesCache.TryRemove(Page.Kind, Nothing)
            FrmMain = Before
            FrmInstanceLeft = BeforeLeft
            FrmDownloadResourceDetail = BeforeDetail
        End Try
    End Function

    Private Async Function MainPage(Instance As McInstance) As Task
        Dim Param As New System.Windows.Interop.HwndSourceParameters("Pack fixture") With {.WindowStyle = &H80000000, .Width = 660, .Height = 400}
        Using Host As New System.Windows.Interop.HwndSource(Param)
            Dim Left As New PageInstanceLeft()
            Dim Download As New PageDownloadLeft()
            Dim Page = DirectCast(Left.PageGet(FormMain.PageSubType.InstanceResourcePack), PageInstanceResources)
            Dim Shader = DirectCast(Left.PageGet(FormMain.PageSubType.InstanceShader), PageInstanceResources)
            Dim ModPage = DirectCast(Left.PageGet(FormMain.PageSubType.InstanceMod), PageInstanceResources)
            Dim Origin As New PageResource.InstanceDownload(Instance, ResourceTypes.ResourcePack, "", PackFolder(Instance.PathIndie, ResourceTypes.ResourcePack))
            Require(PathUtils.IsSame(Origin.PackDestination(ResourceTypes.ResourcePack), Instance.PathIndie & "resourcepacks") AndAlso
                    Origin.PackDestination(ResourceTypes.Shader) Is Nothing AndAlso PageDownloadResourceDetail.CachedFolder.IsEmpty, "download origin")
            Dim Dependency = Origin.ForProject(ResourceTypes.ResourcePack)?.ForProject(ResourceTypes.ResourcePack)
            Require(Dependency Is Origin AndAlso Dependency.ForProject(ResourceTypes.Shader) Is Nothing, "dependency portal")
            Dim Removed As New PageResource.InstanceDownload(New McInstance(Home & "game\versions\missing"), ResourceTypes.Shader, "", Nothing)
            Try
                Removed.PackDestination(ResourceTypes.Shader)
                Throw New Exception("created directory for removed instance")
            Catch ex As DirectoryNotFoundException
                Require(Not IO.Directory.Exists(Removed.Instance.PathVersion), "removed origin")
            End Try
            Require(Page IsNot Shader AndAlso Page.Kind = ResourceTypes.ResourcePack AndAlso Shader.Kind = ResourceTypes.Shader, "page identity")
            Require(Left.ItemResourcePack.Logo = Download.ItemResourcePack.Logo AndAlso Left.ItemShader.Logo = Download.ItemShader.Logo AndAlso
                    Left.ItemShader.LogoScale = Download.ItemShader.LogoScale AndAlso Left.ItemResourcePack.LogoScale = Download.ItemResourcePack.LogoScale, "icons")
            Require(Left.ItemExport.Logo = CStr(Application.Current.FindResource("ExportArchiveLogo")) AndAlso
                    Left.ItemExport.Logo <> CStr(Application.Current.FindResource("NavigationModPackLogo")), "export icon")
            Require(Left.ItemExport.ButtonStack Is Nothing AndAlso Left.ItemExport.Buttons Is Nothing AndAlso
                    Left.ItemModpack.Buttons.Single().Tag.ToString() = Left.ItemModpack.Tag.ToString() AndAlso
                    Left.ItemModpack.Buttons.Single().Logo = Left.ItemMod.Buttons.Single().Logo AndAlso
                    Left.ItemMod.Buttons.Single().Tag.ToString() = Left.ItemMod.Tag.ToString() AndAlso
                    Left.ItemResourcePack.Buttons.Single().Tag.ToString() = Left.ItemResourcePack.Tag.ToString() AndAlso
                    Left.ItemShader.Buttons.Single().Tag.ToString() = Left.ItemShader.Tag.ToString(), "sidebar refresh buttons")
            Require(Left.PanItem.Children.IndexOf(Left.ItemModpack) = Left.PanItem.Children.IndexOf(Left.ItemModify) + 1 AndAlso
                    Left.PanItem.Children.IndexOf(Left.ItemMod) = Left.PanItem.Children.IndexOf(Left.ItemModpack) + 1 AndAlso
                    Left.PanItem.Children.IndexOf(Left.ItemResourcePack) = Left.PanItem.Children.IndexOf(Left.ItemModDisabled) + 1 AndAlso
                    Left.PanItem.Children.IndexOf(Left.ItemShader) = Left.PanItem.Children.IndexOf(Left.ItemResourcePack) + 1, "order")
            Require(ModPage.BtnManageRelations.Visibility = Visibility.Visible AndAlso Page.BtnManageRelations.Visibility = Visibility.Collapsed AndAlso
                    Shader.BtnSelectDisable.Visibility = Visibility.Collapsed, "buttons")
            Require(Left.ItemMod.Title = "Mod" AndAlso Left.ItemModDisabled.Title = "Mod" AndAlso ModPage.BtnManageDownload.Text = "下载新 Mod" AndAlso
                    ModPage.BtnHintDownload.Text = "下载新 Mod" AndAlso ModPage.SearchBox.HintText.StartsWith("搜索 Mod ") AndAlso ModPage.LabEmptyTitle.Text = "尚未安装 Mod" AndAlso
                    Shader.BtnManageDownload.Text = "下载新资源" AndAlso Page.BtnManageDownload.Text = "下载新资源", "labels")
            Host.RootVisual = Page
            Page.Measure(New Size(660, 400))
            Page.Arrange(New Rect(0, 0, 660, 400))
            Require(Await Task.WhenAny(QueryStarted.Task, Task.Delay(5000)) Is QueryStarted.Task, "network did not start")
            Page.UpdateLayout()
            Dim NewFolder = IO.Directory.CreateDirectory(Instance.PathIndie & "resourcepacks\new-local")
            Page.PageOther_Loaded()
            For i = 1 To 100
                If Page.PanList.ItemCount = 5 Then Exit For
                Await Task.Delay(10)
            Next
            Require(Page.PanList.ItemCount = 5 AndAlso Page.CheckingPacks, "directory hidden by pending lookup")
            NewFolder.Delete()
            Page.PageOther_Loaded()
            For i = 1 To 100
                If Page.PanList.ItemCount = 4 Then Exit For
                Await Task.Delay(10)
            Next
            Require(Page.PanList.ItemCount = 4 AndAlso Page.CheckingPacks, "removed folder during lookup")
            Page.ChangeAllSelected(True)
            Require(Page.BtnManageSelectAll.IsEnabled AndAlso Page.BtnSelectDelete.IsEnabled AndAlso Not Page.BtnSelectUpdate.IsEnabled AndAlso
                    Page.CheckingPacks, "local management blocked during network checks")
            AwaitNetwork.Set()
            Await UntilReady(Page)
            Require(Page.BtnSelectUpdate.IsEnabled AndAlso Page.LabSelect.Text.Contains("4"), "selection after network checks")
            Page.ChangeAllSelected(False)
            Require(Page.PanList.ItemCount = 4 AndAlso Page.BtnFilterCanUpdate.Text.Contains("(2)"), "resource packs " & Page.BtnFilterCanUpdate.Text)
            Await Task.Delay(140)
            Capture(Page, "resource")
            Await CheckRowsAndCache(Page, Instance)
            Page.PageOnEnter()
            Require(Page.CardSelect.RenderTransform Is Page.TransSelect, "resource selection animation")
            Page.SearchBox.Text = "renamed.zip"
            Page.UpdateLayout()
            Require(Page.PanList.ItemCount > 0, "search")
            Page.SearchBox.Text = ""
            Page.Filter = PageInstanceResources.FilterType.CanUpdate
            Page.UpdateLayout()
            Await Task.Delay(60)
            Require(Page.PanList.ItemCount = 2, "filter")
            Dim Row = Page.PanList.Children.OfType(Of MyLocalModItem)().Single(Function(r) r.Entry.File.Name = "renamed.zip")
            Require(Row.Title = "renamed" AndAlso Row.ToolTip.ToString().Contains("MR resource") AndAlso Row.ToolTip.ToString().Contains("CF resource") AndAlso
                    Row.Description = "renamed.zip" AndAlso Row.PanTags.Children.Count >= 2 AndAlso
                    Row.BtnUpdate.ToolTip.ToString().Contains("最新版本") AndAlso Row.Entry.ChangelogUrls.Count = 2, "merge " & Row.Title & " " & Row.Description)
            Await CheckDetailPage(Page, Row, Instance)
            Row.Checked = True
            Require(Page.BtnSelectUpdate.IsEnabled AndAlso Page.LabSelect.Text.Contains("1"), "select " & Page.LabSelect.Text & " ani=" & AniControlEnabled)
            Answer = 2
            Row.BtnUpdate_Click(Nothing, EventArgs.Empty)
            Require(LogSite = "modrinth.com" AndAlso Started = 0, "merged changelog")
            Answer = 3
            Row.BtnUpdate_Click(Nothing, EventArgs.Empty)
            Require(Started = 0 AndAlso Confirms = 2, "cancel")
            Answer = 1
            Row.BtnUpdate_Click(Nothing, EventArgs.Empty)
            Require(Confirms = 3, "single confirmation")
            Await UntilReady(Page)
            Require(Started = 1 AndAlso Page.BtnFilterCanUpdate.Text.Contains("(1)"), "single completion " & Page.BtnFilterCanUpdate.Text)
            Require(IO.File.ReadAllBytes(Instance.PathIndie & "resourcepacks\second.zip").SequenceEqual(IO.File.ReadAllBytes(Home & "resource.old")), "unselected")
            Page.Filter = PageInstanceResources.FilterType.All
            Page.UpdateLayout()
            Await Task.Delay(80)
            Dim Installed = Page.PanList.Children.OfType(Of MyLocalModItem)().Single(Function(r) r.Entry.File.Name = "renamed.zip")
            Require(Installed.Title = "renamed" AndAlso Installed.Description = "renamed.zip" AndAlso
                    DirectCast(Installed.Entry, LocalPack).EmbeddedName Is Nothing AndAlso
                    Installed.PanTags.Visibility = Visibility.Collapsed, "updated metadata " & Installed.Title)
            Mark("sidebar, shared resource UI, selection, filter, primary zip and merged sources OK")
            Host.RootVisual = Shader
            Await UntilReady(Shader)
            Require(Shader.BtnFilterCanUpdate.Text.Contains("(1)") AndAlso Shader.Filter = PageInstanceResources.FilterType.All, "shader " & Shader.BtnFilterCanUpdate.Text)
            Dim ShaderRow = Shader.PanList.Children.OfType(Of MyLocalModItem)().Single()
            Require(ShaderRow.Title = "CF shader" AndAlso ShaderRow.Description = "renamed.zip" AndAlso
                    ShaderRow.PathLogo.Source = Url & "/icon.png" AndAlso ShaderRow.PanTags.Children.Count = 1, "CF row " & ShaderRow.Title)
            Await CheckDetailPage(Shader, ShaderRow, Instance)
            Dim NoProject As New LocalPack(ShaderRow.Entry.File.FullName) With {.EmbeddedName = "LightPack & C++ #1"}
            Shader.Info_Click(New MyLocalModItem With {.Entry = NoProject}, EventArgs.Empty)
            Require(LocalTitle = NoProject.EmbeddedName AndAlso WikiLink = "https://www.mcmod.cn/s?key=Light+Pack+%26+C%2B%2B+%231&site=all&filter=0", "shader wiki " & WikiLink)
            ModPage.Info_Click(New MyLocalModItem With {.Entry = New LocalResourceFile(ShaderRow.Entry.File) With {.Display = "OptiFine"}}, EventArgs.Empty)
            Require(LocalTitle = "OptiFine" AndAlso WikiLink.Contains("key=OptiFine&"), "Mod local details")
            Mark("ZIP, folder and shader dialogs, Mod fallback and escaped wiki search OK")
            MyLocalModItem.ShowUpdateLog(ShaderRow.Entry)
            Require(LogSite = "www.curseforge.com", "direct changelog")
            Shader.PageOnEnter()
            Require(Shader.CardSelect.RenderTransform Is Shader.TransSelect, "shader selection animation")
            Shader.ChangeAllSelected(True)
            Shader.BtnSelectUpdate_Click()
            Await UntilReady(Shader)
            Require(Started = 2 AndAlso Shader.BtnFilterCanUpdate.Text.Contains("(0)"), "shader completion " & Shader.BtnFilterCanUpdate.Text)
            ShaderRow = Shader.PanList.Children.OfType(Of MyLocalModItem)().Single()
            Require(ShaderRow.Title = "星澜光影" AndAlso ShaderRow.Description = "renamed.zip" AndAlso
                    ShaderRow.PanTags.Visibility = Visibility.Collapsed, "shader metadata " & ShaderRow.Title)
            Mark("shader CurseForge and embedded title OK")
            Dim Other As New McInstance(Home & "game\versions\shared") With {.Version = New McVersion("1.21.1")}
            IO.Directory.CreateDirectory(Other.PathVersion & "PCL")
            IO.File.WriteAllText(Other.PathVersion & "PCL\Setup.ini", "VersionArgumentIndieV2:False" & vbCrLf)
            Require(PathUtils.IsSame(Other.PathIndie, Home & "game"), "shared fixture")
            Dim SharedTarget As New PageResource.InstanceDownload(Other, ResourceTypes.ResourcePack, "", PackFolder(Other.PathIndie, ResourceTypes.ResourcePack))
            Dim SavedFolder = _McFolderSelected
            Try
                _McFolderSelected = Home & "elsewhere\"
                SharedTarget.PackDestination(ResourceTypes.ResourcePack)
                Throw New Exception("changed root accepted as download target")
            Catch ex As IOException
                Require(Not IO.Directory.Exists(_McFolderSelected), "unexpected directory created")
            Finally
                _McFolderSelected = SavedFolder
            End Try
            IO.Directory.CreateDirectory(Other.PathIndie & "resourcepacks")
            IO.File.Copy(Home & "resource.old", Other.PathIndie & "resourcepacks\renamed.zip")
            PageInstanceLeft.Instance = Other
            Host.RootVisual = Page
            Await UntilReady(Page)
            Require(Page.SharedFolderWarning().Contains("共用") AndAlso Page.Filter = PageInstanceResources.FilterType.All, "shared location")
            Dim Watching = DirectCast(System.Runtime.Serialization.FormatterServices.GetUninitializedObject(GetType(Watcher)), Watcher)
            Using GameProcess As New Process()
                GameProcess.StartInfo.WorkingDirectory = Other.PathIndie
                Watching.GameProcess = GameProcess
                McWatcherList.Add(Watching)
                Require(Not PackInstaller.IsGameInUse(Instance.PathIndie), "unrelated instance blocked")
                Page.ChangeAllSelected(True)
                Page.BtnSelectUpdate_Click()
                Require(Started = 2, "running game allowed update")
                GameProcess.StartInfo.WorkingDirectory = AliasRoot
                Require(PackInstaller.IsGameInUse(Instance.PathIndie), "alias game bypass")
                GameProcess.StartInfo.WorkingDirectory = Instance.PathIndie
                Require(PackInstaller.IsGameInUse(AliasRoot), "alias update bypass")
                McWatcherList.Remove(Watching)
            End Using
            Page.ChangeAllSelected(True)
            Page.BtnSelectUpdate_Click()
            Require(PackInstaller.IsUpdatingGame(Other.PathIndie) AndAlso Not PackInstaller.IsUpdatingGame(Instance.PathIndie), "launch guard")
            Await UntilReady(Page)
            Require(Started = 3 AndAlso Page.BtnFilterCanUpdate.Text.Contains("(0)"), "shared update")
            Other.Version = New McVersion("Unknown")
            DirectCast(Page, IRefreshable).Refresh()
            Await UntilReady(Page)
            Page.ChangeAllSelected(True)
            Require(Page.BtnSelectDelete.IsEnabled AndAlso Not Page.BtnSelectUpdate.IsEnabled, "unknown version local actions " & Page.BtnFilterCanUpdate.Text)
            Require(Page.PanList.Children.OfType(Of MyLocalModItem)().Single().ToolTip.ToString().Contains("无法确认更新"), "unknown version row status")
            PageInstanceLeft.Instance = Instance
            Mark("instance switch, shared directory and unknown version local actions OK")

            Dim Relations As New PageModRelations()
            Host.RootVisual = Relations
            Await Task.Delay(75)
            For i = 1 To 300
                If Relations.BtnRefresh.IsEnabled Then Exit For
                Await Task.Delay(20)
            Next
            Relations.Measure(New Size(660, 400))
            Relations.Arrange(New Rect(0, 0, 660, 400))
            Relations.UpdateLayout()
            Require(Relations.TabWarning.Text.Contains("(5)") AndAlso Relations.TabConflict.Text.Contains("(2)"), "relation tabs " & Relations.LabSummary.Text & Relations.TabWarning.Text & Relations.TabConflict.Text)
            Capture(Relations, "relations")
            Relations.TabDependency.Checked = True
            Relations.SearchBox.Text = "lib_alias"
            Require(Relations.PanList.ItemCount = 1, "lookup by dependency")
            Relations.TabImpact.Checked = True
            Require(Relations.PanList.ItemCount = 1, "lookup by provided alias")
            Relations.SearchBox.Text = ""
            Relations.TabBundled.Checked = True
            Require(Relations.PanList.ItemCount = 2, "nested")
            Dim Files = DiscoverLocalMods(Instance.PathIndie & "mods\", Instance, Function() False)
            Dim Report = New ModRelationReport(Files.Select(Function(m) m.File.FullName), "1.21.1", ModLoaders.Fabric, CancellationToken.None)
            Dim Warnings = Report.Rows.Where(Function(r) r.Group = ModRelationGroup.Warning).ToArray()
            Require(Warnings.Any(Function(r) r.Detail.Contains("已禁用")) AndAlso Warnings.Any(Function(r) r.Detail.Contains("检测到 1.2.1")) AndAlso
                    Warnings.Any(Function(r) r.Title.Contains("absent")) AndAlso Report.SkippedCount = 1, "warnings")
            Require(Not Report.Rows.Any(Function(r) r.Title.Contains("wrong") OrElse r.Title.Contains("server_only")), "inactive dependency")
            Require(Report.Rows.Any(Function(r) r.Title.Contains("sibling") AndAlso r.Detail.Contains("内嵌提供")), "multi mod")
            Dim Impact = Report.FindAffectedFiles({Instance.PathIndie & "mods\lib.jar"})
            Require(Impact.Length = 2, "transitive " & String.Join(",", Impact))
            Dim Fallback = Home & "fallback\"
            Dim Index = Function(Names As String()) New ModRelationReport(Names.Select(Function(n) Fallback & n & ".jar"), "1.21.1", ModLoaders.Fabric, CancellationToken.None)
            Dim Inline = New ModRelationReport({Fallback & "inline.jar"}, "1.21.1", ModLoaders.NeoForge, CancellationToken.None)
            Require(Inline.FileCount = 1 AndAlso Inline.SkippedCount = 0 AndAlso
                    Inline.Rows.Any(Function(r) r.Group = ModRelationGroup.Dependency AndAlso r.Title.Contains("inline_sibling [1,2)")) AndAlso
                    Not Inline.Rows.Any(Function(r) r.Group = ModRelationGroup.Warning), "inline NeoForge manifest")
            Dim Locator = New ModRelationReport({Fallback & "locator.jar"}, "1.20.1", ModLoaders.Forge, CancellationToken.None)
            Require(Locator.FileCount = 1 AndAlso Locator.SkippedCount = 0, "Forge transformation service")
            Mark("inline mod arrays and Forge transformation service")
            Dim PartialScan = Index({"empty", "no_id", "wrapper"})
            Require(PartialScan.SkippedCount = 2 AndAlso PartialScan.FileCount = 1 AndAlso
                    PartialScan.Rows.Any(Function(r) r.Group = ModRelationGroup.Bundled), "unrecognized metadata and wrapper")
            Dim Alternate = Index({"high", "low", "consumer"})
            Require(Alternate.FindAffectedFiles({Fallback & "high.jar"}).Length = 0, "nested version fallback")
            Require(Alternate.FindAffectedFiles({Fallback & "high.jar", Fallback & "low.jar"}).Single().EndsWith("consumer.jar"), "no remaining provider")
            Dim Tree = Index({"branch1", "branch2", "consumer"})
            Require(Not Tree.Rows.Any(Function(r) r.Group = ModRelationGroup.Warning) AndAlso
                    Tree.Rows.Any(Function(r) r.Group = ModRelationGroup.Bundled AndAlso r.Title.Contains("shared_lib 1.0.0") AndAlso
                                             r.Detail.Contains("当前实例使用")), "discarded parent shadowed active child")
            Require(Tree.FindAffectedFiles({Fallback & "branch2.jar"}).Length = 0, "nested branch fallback")
            Dim Client = Index({"dedicated", "clientonly"})
            Require(Client.FileCount = 1 AndAlso Client.Rows.Any(Function(r) r.Detail.Contains("仅限服务端")) AndAlso
                    Client.Rows.All(Function(r) r.Group = ModRelationGroup.Impact OrElse r.Group = ModRelationGroup.Bundled), "server-only ignored")
            Dim Standalone = Index({"low", "standalone", "consumer", "guard"})
            Require(Not Standalone.Rows.Any(Function(r) r.Group = ModRelationGroup.Conflict OrElse r.Group = ModRelationGroup.Warning) AndAlso
                    Standalone.FindAffectedFiles({Fallback & "standalone.jar"}).Single().EndsWith("guard.jar"), "standalone before nested")
            Dim JarJar = Index({"forge_one", "forge_two"})
            Require(JarJar.Rows.Any(Function(r) r.Group = ModRelationGroup.Conflict AndAlso r.Title.Contains("fixture:jar_lib") AndAlso
                    r.Detail.Contains("forge_one.jar") AndAlso r.Detail.Contains("forge_two.jar")), "JarJar incompatible version ranges")
            Require(Not Index({"forge_one"}).Rows.Any(Function(r) r.Group = ModRelationGroup.Conflict), "JarJar valid version")
            Dim Mixed = Index({"high", "low", "consumer", "strict"})
            Require(Mixed.FindAffectedFiles({Fallback & "high.jar"}).Single().EndsWith("strict.jar"), "mixed constraints after fallback")
            Dim Low = Index({"low", "consumer", "strict"})
            Require(Low.FindAffectedFiles({Fallback & "low.jar"}).Single().EndsWith("consumer.jar") AndAlso
                    Low.Rows.Single(Function(r) r.Group = ModRelationGroup.Warning).Detail.Contains("版本不符"), "missing before removal")
            Require(Index({"high", "low", "strict", "legacy"}).Rows.Any(Function(r) r.Group = ModRelationGroup.Conflict), "no common version")
            Mark("Mod relations, constraints, disabled or missing, conflict, bundle, search and impact OK")
        End Using
    End Function

    Private Async Function CheckIncompatible(Instance As McInstance) As Task
        For Each Kind As ResourceTypes In {ResourceTypes.ResourcePack, ResourceTypes.Shader}
            Dim Folder = PackFolder(Instance.PathIndie, Kind)
            If Kind = ResourceTypes.Shader Then IO.File.Copy(Home & "shader.old", Folder & "\legacy.zip")
            Dim Cases = If(Kind = ResourceTypes.Shader,
                {"wrong-game", "wrong-project", "collision", "shader-loader", "wrong-class", "optifine"},
                {"wrong-game", "wrong-project", "wrong-loader", "downgrade", "equal-hash"})
            For Each Test As String In Cases
                ResponseCase = Test
                Dim Items = ScanPacks(Folder, CancellationToken.None)
                Dim Failures = Await CheckPackUpdates(Items, Kind, "1.21.1", CancellationToken.None, Test = "optifine")
                Require(Failures.Count = 0 AndAlso Items.All(Function(p) p.UpdateFile Is Nothing), Test & " " & Kind.ToString())
            Next
            If Kind = ResourceTypes.Shader Then
                For Each Test As String In {"cross", "unavailable"}
                    ResponseCase = Test
                    Dim Series = ScanPacks(Folder, CancellationToken.None)
                    Dim Errors = Await CheckPackUpdates(Series, Kind, "1.21.1", CancellationToken.None)
                    Dim Match = Series.Single(Function(p) p.UpdateFile IsNot Nothing)
                    Require(Errors.Count = 0 AndAlso Match.UpdateFile.Id = "9999998" AndAlso
                            Match.ChangelogUrls.Any(Function(u) u.Contains("curseforge.com") AndAlso u.EndsWith("/9999998")), Test)
                Next
            End If
            ResponseCase = "reverse"
            Dim Reversed = ScanPacks(Folder, CancellationToken.None)
            Await CheckPackUpdates(Reversed, Kind, "1.21.1", CancellationToken.None)
            Dim Expected = If(Kind = ResourceTypes.ResourcePack, "CurseForge", "Modrinth")
            Require(Reversed.Any(Function(p) p.UpdateFile IsNot Nothing AndAlso p.Source = Expected), "reverse " & Expected)
            ResponseCase = "fallback"
            Dim Older = ScanPacks(Folder, CancellationToken.None)
            Dim FailedSources = Await CheckPackUpdates(Older, Kind, "1.21.1", CancellationToken.None)
            Require(FailedSources.Count = 0 AndAlso Older.Any(Function(p) p.UpdateFile IsNot Nothing), "compatible fallback " & Kind.ToString())
        Next
        ResponseCase = Nothing
        Mark("project, game, loader, fingerprint collision, class, date and hash guards OK")
    End Function

    Private Async Function ExerciseFailures(Instance As McInstance) As Task
        Dim Kind = ResourceTypes.ResourcePack
        Dim Folder = PackFolder(Instance.PathIndie, Kind)
        Dim Old = IO.File.ReadAllBytes(Home & "resource.old")
        Dim First = Folder & "\a.zip"
        Dim Second = Folder & "\b.zip"
        IO.File.WriteAllBytes(First, Old)
        IO.File.WriteAllBytes(Second, Old)
        Dim Items = ScanPacks(Folder, CancellationToken.None).Where(Function(p) p.File.FullName = First OrElse p.File.FullName = Second).ToList()
        Offline = "curseforge"
        Dim Failures = Await CheckPackUpdates(Items, Kind, "1.21.1", CancellationToken.None)
        Require(Failures.SequenceEqual({"CurseForge"}) AndAlso Items.All(Function(p) p.UpdateFile IsNot Nothing), "one platform offline")
        Offline = Nothing
        Dim NewPath = Home & "local.old.pack.zip"
        IO.File.Copy(Home & "resource.old", NewPath)
        Await PackInstaller.EditLocalAsync(Instance, Folder, Kind, {NewPath}, Nothing)
        Dim Local = ScanPacks(Folder, CancellationToken.None).Single(Function(p) p.File.Name = "local.old.pack.zip")
        Require(Local.EnabledName = Local.File.Name, "local name")
        Await PackInstaller.EditLocalAsync(Instance, Folder, Kind, Nothing, New List(Of LocalPack) From {Local})
        Require(Not IO.File.Exists(Local.File.FullName), "local deletion")
        Mark("file install and delete OK")
        Dim Missing As New PackInstaller("missing folder", Folder, Kind, Instance, Items)
        Dim StateWhenMissing As New TaskCompletionSource(Of LoadState)()
        Require(PathUtils.IsSame(Folder, Path.Combine(Home, "game", "versions", "packs", "resourcepacks")), "isolation")
        Dim HiddenFolder = Folder & "-moved"
        Require(PathUtils.IsParentOf(Home, HiddenFolder), "isolation")
        IO.Directory.Move(Folder, HiddenFolder)
        Try
            LoaderTaskbarAdd(Missing.Start(Sub(State, Failure) StateWhenMissing.SetResult(State)))
            Require(Await StateWhenMissing.Task = LoadState.Failed AndAlso Not Directory.Exists(Folder), "missing folder")
        Finally
            IO.Directory.Move(HiddenFolder, Folder)
        End Try
        Mark("pack folder disappeared OK")
        For Each Scenario As String In {"changed", "cancel", "cancel-merge", "cancel-replace", "invalid", "missing", "locked", "success"}
            Dim Done As New TaskCompletionSource(Of LoadState)()
            CancelOnReplace = Scenario = "cancel-replace"
            If Scenario = "cancel-merge" Then DuringMerge = New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
            Items(0).UpdateFile.DownloadUrls = New List(Of String) From {Url & If(Scenario = "missing", "/missing", "/resource")}
            Dim Job As New PackInstaller("test", Folder, Kind, Instance, Items)
            Dim Lock As FileStream = Nothing
            If Scenario = "changed" Then IO.File.WriteAllText(Second, "changed")
            If Scenario = "locked" Then Lock = IO.File.Open(Second, FileMode.Open, FileAccess.Read, FileShare.None)
            If Scenario = "invalid" Then Items(0).UpdateFile.Hash = New String("0"c, 40)
            Dim Worker = Job.Start(Sub(State, Failure) Done.SetResult(State))
            Require(New PackInstaller("again", Folder, Kind, Instance, Items).Start(Nothing) Is Nothing, "duplicate")
            LoaderTaskbarAdd(Worker)
            If DuringMerge IsNot Nothing Then Await DuringMerge.Task
            If Scenario = "cancel" OrElse Scenario = "cancel-merge" Then Worker.Cancel()
            Dim Result = Await Done.Task
            DuringMerge = Nothing
            Lock?.Dispose()
            If Scenario = "success" Then
                Require(Result = LoadState.Finished AndAlso IO.File.ReadAllBytes(First).SequenceEqual(IO.File.ReadAllBytes(Home & "resource.new")), "batch")
            Else
                Require(Result = If(Scenario.StartsWith("cancel"), LoadState.Canceled, LoadState.Failed), Scenario & " state " & Result.ToString())
                Require(IO.File.ReadAllBytes(First).SequenceEqual(Old), Scenario & " rollback")
                If Scenario = "changed" Then Require(IO.File.ReadAllText(Second) = "changed", "external change")
                IO.File.WriteAllBytes(Second, Old)
                Items(0).UpdateFile.Hash = CryptographyUtils.ComputeFileHash(Home & "resource.new", CryptographyUtils.HashMethod.Sha1)
            End If
            Require(Not PackInstaller.IsUpdatingInstance(Instance.PathVersion), Scenario & " instance lock")
            '组合任务先通知取消，子下载线程可能仍在退出合并锁并注销文件。
            If Result = LoadState.Canceled Then
                For Attempt = 1 To 100
                    If Volatile.Read(NetManager.FileRemain) <= 0 Then Exit For
                    Await Task.Delay(20)
                Next
            End If
            Require(Volatile.Read(NetManager.FileRemain) = 0, Scenario & " registration " & NetManager.FileRemain)
            Mark(Scenario & " OK")
        Next
    End Function

    Private Async Function ExitDuringInstall(Instance As McInstance) As Task
        Dim Kind = ResourceTypes.ResourcePack
        Dim Folder = PackFolder(Instance.PathIndie, Kind)
        Dim Items = ScanPacks(Folder, CancellationToken.None).Where(Function(p) p.File.Name = "second.zip").ToList()
        Await CheckPackUpdates(Items, Kind, "1.21.1", CancellationToken.None)
        Replaced = New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim Linked As New McInstance(AliasRoot.TrimEnd("\"c)) With {.Version = New McVersion("1.21.1")}
        Dim LinkedFolder = PackFolder(Linked.PathIndie, Kind)
        Dim Actual = PackFolder(PackDirectory.Resolve(AliasRoot), Kind)
        Require(PathUtils.IsSame(VerifiedPackFolder(Linked, Kind, Actual), Folder), "resolve link to physical pack folder")
        Try
            Dim Stale As New PageResource.InstanceDownload(Linked, Kind, "", PackFolder(Home & "game", Kind))
            Stale.PackDestination(Kind)
            Throw New Exception("stale physical root accepted")
        Catch ex As IOException
            Require(Not IO.File.Exists(LinkedFolder & "unexpected.zip"), "wrote under stale instance")
        End Try
        Dim LinkedFiles = ScanPacks(LinkedFolder, CancellationToken.None)
        Require(LinkedFiles.Any(Function(p) PathUtils.IsSame(p.File.FullName, Items.Single().File.FullName)), "physical snapshot")
        Dim Job As New PackInstaller("exit", LinkedFolder, Kind, Linked, Items)
        Dim Worker = Job.Start(Sub(State, Failure) Failed(New Exception("unexpected callback on exit")))
        LoaderTaskbarAdd(Worker)
        Require(PackInstaller.IsUpdatingGame(Instance.PathIndie) AndAlso PackInstaller.IsUpdatingGame(AliasRoot) AndAlso
                PackInstaller.IsUpdating(Folder) AndAlso PackInstaller.IsUpdating(LinkedFolder), "alias launch guard")
        Require(New PackInstaller("other", Folder, Kind, Instance, Items).Start(Nothing) Is Nothing, "alias duplicate")
        Mark("junction, game and duplicate update guards OK")
        Await Replaced.Task
        Require(PackInstaller.IsUpdatingInstance(Instance.PathVersion) AndAlso McInstanceLock.IsAnyLocked, "instance lock")
        Try
            Instance.Rename("unexpected")
            Throw New Exception("rename without lock")
        Catch ex As IOException When ex.Message.Contains("更新资源")
        End Try
        Worker.Cancel()
        LoaderTaskbar.Remove(Worker)
        Dim Exiting = PackInstaller.StopForExitAsync()
        Require(Not Exiting.IsCompleted, "exit did not await rollback")
        Await Exiting
        Require(Not PackInstaller.HasActive AndAlso Not McInstanceLock.IsAnyLocked, "exit locks")
        Require(IO.File.ReadAllBytes(Folder & "\second.zip").SequenceEqual(IO.File.ReadAllBytes(Home & "resource.old")), "exit rollback")
        Mark("exit during replacement, rename guard and pending rollback OK")
    End Function

    Private Async Function CheckToasts(Main As FormMain) As Task
        FrmMain = Main
        Settings.Entries("SystemDebugAnim").Set(9, Nothing)
        Dim Stack = Main.PanHint
        Main.PanForm.Children.Remove(Stack)
        Dim Surface As New Grid With {.Width = 660, .Height = 400, .Background = Brushes.AliceBlue,
                                      .HorizontalAlignment = HorizontalAlignment.Left, .VerticalAlignment = VerticalAlignment.Top}
        Surface.Children.Add(Stack)
        Dim Param As New System.Windows.Interop.HwndSourceParameters("Toast fixture") With {.WindowStyle = &H80000000, .Width = 1320, .Height = 800}
        Using Host As New System.Windows.Interop.HwndSource(Param)
            Host.RootVisual = Surface
            For i = 1 To 80
                HintTick()
            Next
            While Stack.Children.Count > 0
                DirectCast(Stack.Children(0), MyToast).Dismiss(True)
            End While
            For Each Kind In {HintType.Blue, HintType.Green, HintType.Warning, HintType.Red, HintType.Red}
                Hint("操作提示", Kind, False)
                HintTick()
            Next
            Require(Stack.Children.Count = 4, "duplicate types")
            Hint("第一条较长的提示用于确认右对齐和空白区域的点击行为", HintType.Green)
            HintTick()
            Hint("完成")
            HintTick()
            Await Task.Delay(300)
            Surface.UpdateLayout()
            Capture(Surface, "toast")
            Require(Stack.Children.Count = 5 AndAlso Stack.HorizontalAlignment = HorizontalAlignment.Right AndAlso
                    Stack.VerticalAlignment = VerticalAlignment.Bottom AndAlso Stack.Margin.Right = 16 AndAlso Stack.Margin.Bottom >= 20, "toast stack")
            Dim Toast = DirectCast(Stack.Children(0), MyToast)
            Require(Toast.ToastType = HintType.Green AndAlso Toast.Remaining.ScaleX > 0 AndAlso Toast.Remaining.ScaleX < 1, "countdown")
            Dim Point = Toast.TranslatePoint(New Point(0, 10), Surface)
            Require(Surface.InputHitTest(New Point(Point.X - 8, Point.Y)) Is Surface, "blocked empty area")
            Require(Surface.InputHitTest(New Point(Point.X + 10, Point.Y)) IsNot Surface, "not clickable")
            Dim BeforeClose = Toast.Remaining.ScaleX
            Toast.BtnClose.RaiseEvent(New MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) With {.RoutedEvent = UIElement.MouseLeftButtonDownEvent})
            Toast.BtnClose.RaiseEvent(New MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) With {.RoutedEvent = UIElement.MouseLeftButtonUpEvent})
            Require(Toast.Remaining.ScaleX <= BeforeClose AndAlso Toast.Remaining.ScaleX < 1, "close keeps progress " & Toast.Remaining.ScaleX)
            Await Task.Delay(350)
            Require(Stack.Children.Count = 4 AndAlso Toast.Parent Is Nothing, "close")
            Dim Dragged = DirectCast(Stack.Children(0), MyToast)
            Dragged.Slide.BeginAnimation(TranslateTransform.XProperty, Nothing)
            Dragged.DragStart = 0
            Dragged.Slide.X = Dragged.ActualWidth / 2
            Dragged.EndDrag()
            Await Task.Delay(300)
            Require(Dragged.Parent Is Nothing, "drag to close")
            For Each Item In Stack.Children.OfType(Of MyToast).ToArray()
                If Item.Context <> "完成" Then Item.Dismiss(True)
            Next
            Dim Expiring = Stack.Children.OfType(Of MyToast)().Single()
            Dim SawClosing = False
            For i = 1 To 200
                If Expiring.Parent Is Nothing Then Exit For
                If Not Expiring.IsHitTestVisible Then
                    SawClosing = True
                    Require(Expiring.Remaining.ScaleX < 0.05, "expiry keeps progress " & Expiring.Remaining.ScaleX)
                End If
                Await Task.Delay(10)
            Next
            Require(Stack.Children.Count = 0 AndAlso SawClosing, "expiry")
            For i = 1 To 5
                Hint(New String("长"c, 40) & i)
                HintTick()
            Next
            Surface.Height = 235
            Surface.UpdateLayout()
            HintTick()
            Surface.UpdateLayout()
            Require(Stack.ActualHeight + Stack.Margin.Bottom <= Surface.Height AndAlso
                    DirectCast(Stack.Children(Stack.Children.Count - 1), MyToast).Context.EndsWith("5"), "toast overflow")
            Mark("toast right bottom, distinct types, merge, height limit, countdown, hit testing, click/drag close and expiry OK")
        End Using
    End Function

    Private Async Function CheckNavigation() As Task
        Dim Main As New FormMain()
        Require(Main.Width = 850 AndAlso Main.Height = 500, "XAML defaults")
        Require(Settings.GetDefault("WindowWidth") = 850 AndAlso Settings.GetDefault("WindowHeight") = 500, "setting defaults")
        For Each Size As (W As Integer, H As Integer, FinalW As Integer, FinalH As Integer) In {(W:=0, H:=0, FinalW:=850, FinalH:=500), (1030, 0, 1030, 550), (0, 680, 900, 680),
                          (1030, 550, 1030, 550), (900, 0, 850, 500), (0, 550, 850, 500), (900, 550, 850, 500)}
            Settings.Reset("WindowSizeMigrated")
            Settings.Reset("WindowWidth")
            Settings.Reset("WindowHeight")
            If Size.W > 0 Then Settings.Set("WindowWidth", Size.W)
            If Size.H > 0 Then Settings.Set("WindowHeight", Size.H)
            Main.RestoreWindowSize()
            Require(Main.Width = Size.FinalW AndAlso Main.Height = Size.FinalH, "window migration " & Size.ToString() & " " & Main.Width & " x " & Main.Height)
        Next
        Settings.Set("WindowWidth", 900)
        Settings.Set("WindowHeight", 550)
        Main.RestoreWindowSize()
        Require(Main.Width = 900 AndAlso Main.Height = 550, "repeat size migration")
        Main.PageCurrent = FormMain.PageType.InstanceSetup
        Main.PageStack.Add(FormMain.PageType.InstanceSelect)
        Main.PageStack.Add(FormMain.PageType.Launch)
        Main.ShowModificationProgress()
        Require(Main.PageCurrent.Page = FormMain.PageType.TaskManager AndAlso TypeOf Main.PageRight Is PageSpeedRight, "task navigation")
        Require(Main.PageStack.Count = 2 AndAlso Main.PageStack(0).Page = FormMain.PageType.InstanceSelect, "locked page on stack")
        Main.PageBack()
        Require(Main.PageCurrent.Page = FormMain.PageType.InstanceSelect AndAlso TypeOf Main.PageRight Is PageSelectRight AndAlso Main.PageStack.Count = 1, "return to instance selection")
        Mark("default size, saved size and modification progress navigation OK")
        Await CheckToasts(Main)
    End Function

    Private Sub CheckVersionComparer()
        Dim OldMr = New Date(2026, 11, 19, 16, 59, 52, DateTimeKind.Utc)
        Dim Cf122 = New Date(2026, 12, 22, 3, 32, 42, DateTimeKind.Utc)
        Dim Cf120 = New Date(2026, 12, 22, 4, 16, 13, DateTimeKind.Utc)
        'CC: Tweaked 实案：本地 1.122.0（MR 早传、CF 晚传同哈希），CF 搬运项补传更旧的 1.120.0（日期更晚）→ 绝不提示更新
        Require(Not ResourceVersionComparer.IsNewerUpdate(
            "19fcf36b", Cf122, Nothing, "cc-tweaked-1.21.1-forge-1.122.0.jar", "cc-tweaked-1.21.1-forge-1.122.0.jar",
            "d992be39", Cf120, Nothing, "cc-tweaked-1.21.1-forge-1.120.0.jar", "cc-tweaked-1.21.1-forge-1.120.0.jar", "1.21.1"),
            "cc-tweaked downgrade 1.122.0 -> 1.120.0")
        '反向实案：本地 1.120.0（CF 晚传），MR 1.122.0（MR 早传）→ 必须提示升级到 1.122.0
        Require(ResourceVersionComparer.IsNewerUpdate(
            "d992be39", Cf120, Nothing, "cc-tweaked-1.21.1-forge-1.120.0.jar", "cc-tweaked-1.21.1-forge-1.120.0.jar",
            "19fcf36b", OldMr, "1.122.0", "cc-tweaked-1.21.1-forge-1.122.0.jar", "1.122.0", "1.21.1"),
            "cc-tweaked upgrade 1.120.0 -> 1.122.0")
        '同版本不同哈希且日期差 1 天 → 防止跨平台乒乓更新
        Require(Not ResourceVersionComparer.IsNewerUpdate(
            "aaaa", OldMr, "1.5.0", "demo-1.21.1-1.5.0.jar", "demo 1.5.0",
            "bbbb", Cf120, "1.5.0+neoforge", "demo-neoforge-1.21.1-1.5.0.jar", "demo 1.5.0", "1.21.1"),
            "same version anti-ping-pong")
        '双候选比较：版本号更高者胜过发布时间更晚者
        Require(ResourceVersionComparer.CompareCandidates(
            OldMr, "1.6.1+build.3249", "anvilcraft-neoforge-1.21.1-1.6.1+build.3249.jar", "1.6.1",
            Cf120, "1.6.0", "anvilcraft-neoforge-1.21.1-1.6.0.jar", "1.6.0", "1.21.1") > 0,
            "candidate semantic order")
        '无语义版本号资源包（如 Faithful 32x）→ 回退 ReleaseDate
        Require(ResourceVersionComparer.Extract(Nothing, "Faithful 32x - 1.21.1.zip", "Faithful 32x", "1.21.1") Is Nothing,
            "versionless resource pack extract")
        Require(ResourceVersionComparer.IsNewerUpdate(
            "1111", OldMr, Nothing, "Faithful 32x - 1.21.1.zip", "Faithful 32x",
            "2222", Cf120, Nothing, "Faithful 32x - 1.21.1.zip", "Faithful 32x", "1.21.1"),
            "versionless fallback date")
        '归并校验：任一平台本地哈希匹配候选即拒绝，且拦截 1.120.0 倒挂
        Dim MrLocal As New ResourceVersion With {.Hash = "19fcf36b", .ReleaseDate = OldMr, .Version = "1.122.0", .FileName = "cc-tweaked-1.21.1-forge-1.122.0.jar"}
        Dim CfLocal As New ResourceVersion With {.Hash = "19fcf36b", .ReleaseDate = Cf122, .FileName = "cc-tweaked-1.21.1-forge-1.122.0.jar"}
        Dim BadCfUpd As New ResourceVersion With {.Hash = "d992be39", .ReleaseDate = Cf120, .FileName = "cc-tweaked-1.21.1-forge-1.120.0.jar"}
        Require(Not LocalResourceLoaders.IsValidMergedUpdate(BadCfUpd, MrLocal, Cf122, MrLocal, CfLocal, "1.21.1"),
            "merged update rejects cc-tweaked downgrade")
        '禁用后缀 .jar.disabled / .jar.old 版本提取与防 ReDoS 回溯检查
        Require(ResourceVersionComparer.Extract(Nothing, "mod-2.1.0.jar.disabled", Nothing, "1.21.1") = "2.1.0",
            "disabled jar suffix extract")
        Require(ResourceVersionComparer.Extract(Nothing, "mod-2.1.0.jar.old", Nothing, "1.21.1") = "2.1.0",
            "old jar suffix extract")
        Dim Watch = Diagnostics.Stopwatch.StartNew()
        Dim Evil = "Mod-1.0" & String.Concat(Enumerable.Repeat("-a1", 40)) & "[1.21.1]"
        Dim Unused = ResourceVersionComparer.Extract(Evil, Evil, Evil, "1.21.1")
        Watch.Stop()
        Require(Watch.ElapsedMilliseconds < 250, "version regex ReDoS " & Watch.ElapsedMilliseconds & "ms")
        '归并校验：命中 CfLocal 同哈希时拒绝
        Dim SameCfUpd As New ResourceVersion With {.Hash = "19fcf36b", .ReleaseDate = Cf120, .Version = "1.123.0", .FileName = "cc-tweaked-1.21.1-forge-1.123.0.jar"}
        Require(Not LocalResourceLoaders.IsValidMergedUpdate(SameCfUpd, MrLocal, Cf122, MrLocal, CfLocal, "1.21.1"),
            "merged update rejects same CfLocal hash")
        'Create: Dragons Plus 实案：末尾单字母修订号 1.11.0d 且展示名含 "for Create 1.21.1-6.0.10" 依赖版本
        Require(ResourceVersionComparer.Extract(Nothing, "CreateDragonsPlus-1.11.0d.jar", "Create: Dragons Plus 1.11.0d for Create 1.21.1-6.0.10", "1.21.1") = "1.11.0d",
            "create dragons plus file extract 1.11.0d")
        Require(ResourceVersionComparer.Extract(Nothing, Nothing, "Create: Dragons Plus 1.11.0d for Create 1.21.1-6.0.10", "1.21.1") = "1.11.0d",
            "create dragons plus display extract 1.11.0d")
        Require(ResourceVersionComparer.Extract(Nothing, Nothing, "Create: Dragons Plus for Create 1.21.1-6.0.10", "1.21.1") Is Nothing,
            "create dragons plus dependency version ignored")
        Dim CdpCurDate = New Date(2026, 9, 17, 0, 0, 0, DateTimeKind.Utc)
        Dim CdpOldDate = New Date(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc)
        Require(Not ResourceVersionComparer.IsNewerUpdate(
            "a", CdpCurDate, "1.11.9", "CreateDragonsPlus-1.11.9.jar", "Create: Dragons Plus 1.11.9 for Create 1.21.1-6.0.10",
            "b", CdpOldDate, Nothing, "CreateDragonsPlus-1.11.0d.jar", "Create: Dragons Plus 1.11.0d for Create 1.21.1-6.0.10",
            "1.21.1", requireNewerDate:=True),
            "create dragons plus rejects older 1.11.0d (requireNewerDate=true)")
        Require(Not ResourceVersionComparer.IsNewerUpdate(
            "a", CdpCurDate, "1.11.9", "CreateDragonsPlus-1.11.9.jar", "Create: Dragons Plus 1.11.9 for Create 1.21.1-6.0.10",
            "b", CdpOldDate, Nothing, "CreateDragonsPlus-1.11.0d.jar", "Create: Dragons Plus 1.11.0d for Create 1.21.1-6.0.10",
            "1.21.1", requireNewerDate:=False),
            "create dragons plus rejects lower 1.11.0d (requireNewerDate=false)")
        'Too Fast 实案：同平台发布时间更早的 0.7.5.7（2025-07-02）不得更新 0.4.3.6（2025-07-28）
        Dim TfCurDate = New Date(2025, 7, 28, 0, 0, 0, DateTimeKind.Utc)
        Dim TfOldDate = New Date(2025, 7, 2, 0, 0, 0, DateTimeKind.Utc)
        Require(Not ResourceVersionComparer.IsNewerUpdate(
            "a", TfCurDate, Nothing, "toofast-1.21.0-0.4.3.6.jar", "toofast-1.21.0-0.4.3.6.jar",
            "b", TfOldDate, Nothing, "toofast-0.7.5.7.jar", "toofast 0.7.5.7",
            "1.21.1", requireNewerDate:=True),
            "too fast rejects older release date on same platform")
        'AnvilCraft 实案：+build.3249 与 -build.3236/.build.3236/_build.3236 归一化比较（故意将 +build.3249 日期设为更早以验证版本号主导排序）
        Dim AcMrDate = New Date(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc)
        Dim AcCfDate = New Date(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)
        Require(ResourceVersionComparer.CompareCandidates(
            AcMrDate, "1.6.1+build.3249", "anvilcraft-neoforge-1.21.1-1.6.1+build.3249.jar", "AnvilCraft 1.6.1",
            AcCfDate, Nothing, "anvilcraft-neoforge-1.21.1-1.6.1-build.3236.jar", "AnvilCraft 1.6.1", "1.21.1") > 0,
            "anvilcraft +build.3249 beats newer-dated -build.3236")
        Require(ResourceVersionComparer.CompareCandidates(
            AcCfDate, Nothing, "anvilcraft-neoforge-1.21.1-1.6.1-build.3236.jar", "AnvilCraft 1.6.1",
            AcMrDate, "1.6.1+build.3249", "anvilcraft-neoforge-1.21.1-1.6.1+build.3249.jar", "AnvilCraft 1.6.1", "1.21.1") < 0,
            "anvilcraft -build.3236 loses to +build.3249")
        Require(ResourceVersionComparer.Extract(Nothing, "anvilcraft-neoforge-1.21.1-1.6.1.build.3236.jar", Nothing, "1.21.1") = "1.6.1.build.3236",
            "anvilcraft .build.3236 extract")
        Require(ResourceVersionComparer.Extract(Nothing, "anvilcraft-neoforge-1.21.1-1.6.1_build.3236.jar", Nothing, "1.21.1") = "1.6.1_build.3236",
            "anvilcraft _build.3236 extract")
        Require(ResourceVersionComparer.CompareCandidates(
            AcMrDate, "1.6.1+build.3249", "anvilcraft-neoforge-1.21.1-1.6.1+build.3249.jar", "AnvilCraft 1.6.1",
            AcCfDate, Nothing, "anvilcraft-neoforge-1.21.1-1.6.1.build.3236.jar", "AnvilCraft 1.6.1", "1.21.1") > 0,
            "anvilcraft +build.3249 beats .build.3236")
        Require(ResourceVersionComparer.CompareCandidates(
            AcMrDate, "1.6.1+build.3249", "anvilcraft-neoforge-1.21.1-1.6.1+build.3249.jar", "AnvilCraft 1.6.1",
            AcCfDate, Nothing, "anvilcraft-neoforge-1.21.1-1.6.1_build.3236.jar", "AnvilCraft 1.6.1", "1.21.1") > 0,
            "anvilcraft +build.3249 beats _build.3236")
        '修订字母与展示名边界检查
        Require(ResourceVersionComparer.CompareCandidates(
            CdpOldDate, "1.11.0d", "m-1.11.0d.jar", Nothing,
            CdpCurDate, "1.11.0", "m-1.11.0.jar", Nothing, "1.21.1") > 0,
            "1.11.0d beats 1.11.0")
        Require(ResourceVersionComparer.Extract(Nothing, Nothing, "Create: Dragons Plus 1.11.0d (for Create 1.21.1-6.0.10)", "1.21.1") = "1.11.0d",
            "parenthesized dependency clause stripped")
        Require(ResourceVersionComparer.Extract(Nothing, Nothing, "1000 Things for Fun 1.5.2", "1.21.1") = "1.5.2",
            "title containing digits and for keeps version")
        Require(ResourceVersionComparer.Extract(Nothing, Nothing, "Mod4All on Realms 1.5.2", "1.21.1") = "1.5.2",
            "title containing digits and on keeps version")
        Mark("cross-platform version comparer and anti-downgrade OK")
    End Sub

    Private Sub CheckModSearchVersion()
        Dim Previous = DlClientListLoader.Output
        Dim Cached = Settings.Get(Of String)("ToolUpdateReleaseLast")
        Try
            DlClientListLoader.Output = Nothing
            Settings.Set("ToolUpdateReleaseLast", "26.4")
            Dim ModPage As PageResource = (New PageDownloadMod()).Content
            Dim Versions = ModPage.FilterVersion
            Dim Count = Versions.Options.Count
            Dim First = Function() CStr(Versions.Options.First.Header)
            ModPage.RefreshModVersion()
            Require(First() = "26.4.1" AndAlso Versions.Options.Count = Count, "patch fallback")
            Versions.Options.First.IsChecked = True
            Dim Request = ModPage.Loader.StartGetInput()
            Require(Request.GameVersion = "26.4.1" AndAlso Request.GetCurseForgeAddresses("").Any(Function(u) Uri.UnescapeDataString(u).Contains("""26.4.1""")) AndAlso
                Uri.UnescapeDataString(Request.GetModrinthAddress("")).Contains("versions:26.4.1"), "Mod patch search request " & String.Join(",", Versions.Selected))
            Settings.Set("ToolUpdateReleaseLast", "26.4.2")
            DlClientListLoader.Output = New DlClientListResult With {
                .Value = JObject.FromObject(New With {.latest = New With {.release = "26.4.10", .snapshot = "26.5-rc-1"}})}
            ModPage.RefreshModVersion()
            Require(First() = "26.4.10" AndAlso Versions.Selected.SequenceEqual({"26.4.1"}), "numeric patch ordering and preserved filter")
            Versions.ClearSelection()
            Dim ManualItem As New MyMenuItem With {.Header = "26.4", .IsChecked = True}
            Versions.Options.Add(ManualItem)
            ModPage.RefreshModVersion()
            Require(ModPage.Loader.StartGetInput().GameVersion = "26.4", "manual Mod version")
            Dim Offline As New PageResource With {.PageType = ResourceTypes.Mod}
            DlClientListLoader.Output = Nothing
            Offline.RefreshModVersion()
            Require(CStr(Offline.FilterVersion.Options.First.Header) = "26.4.2", "cached patch")
            Dim Other As New PageResource With {.PageType = ResourceTypes.Shader}
            Dim OtherCount = Other.FilterVersion.Options.Count
            Other.RefreshModVersion()
            Require(Other.FilterVersion.Options.Count = OtherCount, "non-Mod filter unchanged")
            Mark("Mod search exact latest patch, offline cache and manual version OK")
        Finally
            DlClientListLoader.Output = Previous
            Settings.Set("ToolUpdateReleaseLast", Cached)
        End Try
    End Sub

    Private Async Sub MainRun()
        Try
            Dim Instance As New McInstance(Home & "game\versions\packs") With {.Version = New McVersion("1.21.1")}
            IO.Directory.CreateDirectory(Instance.PathVersion & "PCL")
            IO.File.WriteAllText(Instance.PathVersion & "PCL\Setup.ini", "VersionArgumentIndieV2:True" & vbCrLf)
            PageInstanceLeft.Instance = Instance
            Settings.Entries("SystemDebugSkipCopy").Set(True, Nothing)
            CheckVersionComparer()
            CheckModSearchVersion()
            '取消还在等待前置任务的下载时，文件尚未登记到管理器。
            Dim Unstarted As New LoaderDownload("waiting", {New NetFile({Url & "/resource"}, Home & "never.zip")})
            Dim Before = NetManager.FileRemain
            Unstarted.Cancel()
            Require(NetManager.FileRemain = Before, "cancel waiting changed count " & Before & " to " & NetManager.FileRemain)
            '同步停在下载去重与标记 Loading 之间，完成父任务取消和清理后再放行。
            Dim Pending As New LoaderDownload("cancel-dedup", {New NetFile({Url & "/resource"}, Home & "never.zip")})
            Dim Parent As New LoaderCombo(Of Integer)("parent", {DirectCast(Pending, LoaderBase)})
            Parent.State = LoadState.Loading
            Await Task.Run(Sub() Pending.Start())
            Require(Pending.State = LoadState.Canceled AndAlso Pending.Files.Single().Tasks.Count = 0 AndAlso
                    NetManager.FileRemain = Before, "download revived after parent cancellation")
            Mark("cancel before registration and after deduplication OK")
            Await MainPage(Instance)
            Dim sensitive As New NetSource With {.Url = "https://user:pass@example.com/file?token=sample"}
            Require(sensitive.LogAddress = "https://example.com/…", "signed addresses")
            sensitive.Url = "https://example.com/t/private-token/pack.zip"
            Require(sensitive.LogAddress = "https://example.com/…" AndAlso sensitive.Url.Contains("private-token"), "signed path")
            Dim Limit = Settings.Get(Of Integer)("ToolDownloadThread")
            Try
                Settings.Entries("ToolDownloadThread").Set(0, Nothing)
                For Each PathPart In {"resume-full", "resume-two", "resume-last", "resume-no-range", "resume-backup"}
                    Dim Target = Home & PathPart & ".part"
                    Dim sources = If(PathPart = "resume-backup", {Url & "/404-not-found", Url & "/resume-full"}, {Url & "/" & PathPart})
                    Dim Item As New NetFile(sources, Target, New FileChecker With {.Hash = "365a47fc50e609d87d069813987adb8b96982781"})
                    Using Deadline As New CancellationTokenSource(13000)
                        Await Task.Run(Sub() ModpackManager.RunStep(New LoaderDownload("下载变更资源", {Item}), Deadline.Token))
                    End Using
                    Require(ModpackArchive.VerifyHash(Target, "365a47fc50e609d87d069813987adb8b96982781"), "续传内容不符")
                Next
                Dim emptyTail As New NetFile({Url & "/resume-empty"}, Home & "empty.part", New FileChecker With {.Hash = "365a47fc50e609d87d069813987adb8b96982781"})
                Using deadline As New CancellationTokenSource(13000)
                    Dim failedEmpty As Boolean
                    Try
                        Await Task.Run(Sub() ModpackManager.RunStep(New LoaderDownload("空尾响应", {emptyTail}), deadline.Token))
                    Catch ex As Exception When Not deadline.IsCancellationRequested AndAlso Not TypeOf ex Is OperationCanceledException
                        failedEmpty = True
                    End Try
                    Require(failedEmpty AndAlso Not File.Exists(Home & "empty.part"), "空尾响应未及时失败")
                End Using
            Finally
                Settings.Entries("ToolDownloadThread").Set(Limit, Nothing)
            End Try
            Mark("完整下载、尾部 2/1 字节续传、无 Range 与 404 备用源校验通过")
            Await CheckIncompatible(Instance)
            Await ExerciseFailures(Instance)
            Await ExitDuringInstall(Instance)
            Await CheckNavigation()
            Await ModpackProbe.ExerciseModpacks()
            Mark("DONE")
            Environment.Exit(0)
        Catch ex As Exception
            Failed(ex)
        End Try
    End Sub
End Module
